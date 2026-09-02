using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;

namespace MuteMaster.Core.Hotkeys
{
    /// <summary>
    /// Global hotkeys built on low-level hooks rather than RegisterHotKey, so
    /// bindings can pass keys through to the foreground application and mouse
    /// buttons can be bound at all.
    ///
    /// The hooks live on their own thread with its own message pump. Installing
    /// them on the UI thread means every keystroke on the machine runs a
    /// callback there, and Windows silently unhooks a callback that exceeds
    /// LowLevelHooksTimeout — which a busy UI thread will.
    /// </summary>
    public static class InputHotkeyEngine
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL    = 14;

        private const int WM_QUIT        = 0x0012;
        private const int WM_KEYDOWN     = 0x0100;
        private const int WM_KEYUP       = 0x0101;
        private const int WM_SYSKEYDOWN  = 0x0104;
        private const int WM_SYSKEYUP    = 0x0105;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_MBUTTONDOWN = 0x0207;
        private const int WM_MBUTTONUP   = 0x0208;
        private const int WM_XBUTTONDOWN = 0x020B;
        private const int WM_XBUTTONUP   = 0x020C;

        private const int VK_SHIFT   = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU    = 0x12;
        private const int VK_LWIN    = 0x5B;
        private const int VK_RWIN    = 0x5C;

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd; public uint message; public IntPtr wParam;
            public IntPtr lParam; public uint time; public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode; public uint scanCode; public uint flags;
            public uint time; public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt; public uint mouseData; public uint flags;
            public uint time; public IntPtr dwExtraInfo;
        }

        private static readonly object _startGate = new();
        private static readonly ManualResetEventSlim _ready = new(false);
        private static readonly BlockingCollection<HotkeyAction> _queue =
            new(new ConcurrentQueue<HotkeyAction>(), boundedCapacity: 64);

        private static readonly HotkeyDispatcher _dispatcher = new(Emit);

        private static Thread? _hookThread;
        private static Thread? _dispatchThread;
        private static Timer? _watchdog;
        private static Timer? _flushTimer;
        private static uint _hookThreadId;
        private static bool _started;

        // Held in static fields so the GC cannot collect the delegates the OS
        // is holding a raw pointer to.
        private static HookProc? _keyboardProc;
        private static HookProc? _mouseProc;
        private static IntPtr _keyboardHook;
        private static IntPtr _mouseHook;

        private static CaptureRequest? _capture;
        private static int _captureSwallowUpVk;
        private static MouseTrigger _captureSwallowUpMouse = MouseTrigger.None;

        public static HookStatus Status { get; private set; } = HookStatus.Ok;

        /// <summary>Stops hiding keys without unbinding — used while Settings is open.</summary>
        public static bool SuspendSwallow
        {
            get => _dispatcher.SuspendSwallow;
            set => _dispatcher.SuspendSwallow = value;
        }

        private sealed class CaptureRequest
        {
            public required Action<InputChord?> Callback { get; init; }
            public Timer? Timeout { get; set; }
        }

        // -- Lifecycle -------------------------------------------------

        private static void EnsureStarted()
        {
            lock (_startGate)
            {
                if (_started) return;
                _started = true;

                _dispatchThread = new Thread(DispatchLoop)
                { IsBackground = true, Name = "MuteMaster.HotkeyDispatch" };
                _dispatchThread.Start();

                _hookThread = new Thread(HookLoop)
                { IsBackground = true, Name = "MuteMaster.InputHook" };
                _hookThread.SetApartmentState(ApartmentState.STA);
                _hookThread.Start();

                // If the hook thread never reports in, treat both hooks as
                // failed rather than silently accepting bindings that can
                // never fire.
                if (!_ready.Wait(3000))
                    Status = HookStatus.KeyboardFailed | HookStatus.MouseFailed;

                EnableTraceIfRequested();

                _watchdog = new Timer(_ => SafeWatchdog(), null, 250, 250);
                _flushTimer = new Timer(_ => SafeTick(), null,
                    System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            }
        }

        public static void Shutdown()
        {
            lock (_startGate)
            {
                if (!_started) return;
                _started = false;

                CancelCapture();
                try { _watchdog?.Dispose(); } catch { }
                _watchdog = null;
                try { _flushTimer?.Dispose(); } catch { }
                _flushTimer = null;

                // Release anything still held so a hold binding cannot leave
                // the mic open past exit.
                try { _dispatcher.ReleaseAll(); } catch { }
                try { _dispatcher.SetBindings(Array.Empty<HotkeyRegistration>()); } catch { }

                if (_hookThreadId != 0)
                    try { PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
                try { _hookThread?.Join(1000); } catch { }
                _hookThread = null;

                try { _queue.CompleteAdding(); } catch { }
                try { _dispatchThread?.Join(1000); } catch { }
                _dispatchThread = null;
            }
        }

        private static void HookLoop()
        {
            _hookThreadId = GetCurrentThreadId();

            // Force the message queue into existence before anyone posts to it.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

            _keyboardProc = KeyboardCallback;
            _mouseProc    = MouseCallback;
            IntPtr module = GetModuleHandle(null);

            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
            _mouseHook    = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);

            var status = HookStatus.Ok;
            if (_keyboardHook == IntPtr.Zero) status |= HookStatus.KeyboardFailed;
            if (_mouseHook == IntPtr.Zero)    status |= HookStatus.MouseFailed;
            Status = status;

            _ready.Set();

            try
            {
                // Windows delivers hook callbacks to this thread, so it must
                // keep pumping for the hooks to fire at all.
                while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch
            {
                // The pump died, so the hooks are effectively gone. Say so
                // rather than leaving Status claiming they work.
                Status = HookStatus.KeyboardFailed | HookStatus.MouseFailed;
            }
            finally
            {
                if (_keyboardHook != IntPtr.Zero) { try { UnhookWindowsHookEx(_keyboardHook); } catch { } _keyboardHook = IntPtr.Zero; }
                if (_mouseHook != IntPtr.Zero)    { try { UnhookWindowsHookEx(_mouseHook); } catch { } _mouseHook = IntPtr.Zero; }
            }
        }

        private static void DispatchLoop()
        {
            try
            {
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (action.IsPress) action.Registration.OnPressed?.Invoke();
                        else                action.Registration.OnReleased?.Invoke();
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Never blocks: a full queue means something is badly wrong, and
        /// stalling here would stall every keystroke on the desktop.
        /// </summary>
        private static void Emit(HotkeyAction action)
        {
            try { _queue.TryAdd(action); } catch { }
        }

        private static void SafeWatchdog()
        {
            try { _dispatcher.Watchdog(vk => vk != 0 && Down(vk)); } catch { }
            FlushTrace();
        }

        // -- Optional tracing ------------------------------------------
        // Hold bindings are hard to diagnose after the fact, so allow an
        // opt-in log. Messages are queued and written from the watchdog
        // timer; the hook callback must never touch the disk.

        private static readonly ConcurrentQueue<string> _trace = new();
        private static string? _tracePath;

        private static void EnableTraceIfRequested()
        {
            if (Environment.GetEnvironmentVariable("MUTEMASTER_TRACE") != "1") return;

            _tracePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mutemaster-trace.log");
            _dispatcher.Trace = msg =>
                _trace.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {msg}");
        }

        private static void FlushTrace()
        {
            if (_tracePath == null || _trace.IsEmpty) return;
            try
            {
                var lines = new List<string>();
                while (_trace.TryDequeue(out var line)) lines.Add(line);
                if (lines.Count > 0) System.IO.File.AppendAllLines(_tracePath, lines);
            }
            catch { }
        }

        private static void SafeTick()
        {
            try
            {
                _dispatcher.Tick(vk => vk != 0 && Down(vk));
                // A repeat may have re-armed another pending release.
                if (_dispatcher.HasPendingRelease) ArmFlush();
            }
            catch { }
        }

        /// <summary>
        /// Schedules the deferred release of a hold binding. Called from the
        /// hook callback, so it must do nothing but poke a timer.
        /// </summary>
        private static void ArmFlush()
        {
            try
            {
                _flushTimer?.Change(_dispatcher.ReleaseDebounceMs + 5,
                                    System.Threading.Timeout.Infinite);
            }
            catch { }
        }

        // -- Binding ---------------------------------------------------

        public static IReadOnlyDictionary<string, BindingResult> Apply(
            IReadOnlyList<HotkeyRegistration> registrations)
        {
            EnsureStarted();

            var results = new Dictionary<string, BindingResult>();
            var accepted = new List<HotkeyRegistration>();
            var seen = new HashSet<InputChord>();

            foreach (var r in registrations)
            {
                if (!r.Chord.IsSet)      { results[r.Name] = BindingResult.NotSet;   continue; }
                if (r.Chord.IsBlocked()) { results[r.Name] = BindingResult.Blocked;  continue; }
                if (!seen.Add(r.Chord))  { results[r.Name] = BindingResult.Duplicate; continue; }

                if (r.Chord.Kind == TriggerKind.Key && Status.HasFlag(HookStatus.KeyboardFailed))
                { results[r.Name] = BindingResult.KeyboardUnavailable; continue; }

                if (r.Chord.Kind == TriggerKind.Mouse && Status.HasFlag(HookStatus.MouseFailed))
                { results[r.Name] = BindingResult.MouseUnavailable; continue; }

                accepted.Add(r);
                results[r.Name] = BindingResult.Registered;
            }

            _dispatcher.SetBindings(accepted);
            return results;
        }

        // -- Capture ---------------------------------------------------

        /// <summary>
        /// Reads the next chord straight off the hook, so what is captured
        /// travels the same decode path that will later match it — and a middle
        /// click gets swallowed instead of autoscrolling the page underneath.
        /// </summary>
        public static void BeginCapture(Action<InputChord?> onCaptured, int timeoutMs = 5000)
        {
            EnsureStarted();
            CancelCapture();

            var request = new CaptureRequest { Callback = onCaptured };
            request.Timeout = new Timer(_ => CompleteCapture(null), null, timeoutMs, System.Threading.Timeout.Infinite);
            Volatile.Write(ref _capture, request);
        }

        public static void CancelCapture() => CompleteCapture(null);

        private static void CompleteCapture(InputChord? chord)
        {
            var request = Interlocked.Exchange(ref _capture, null);
            if (request == null) return;
            try { request.Timeout?.Dispose(); } catch { }
            try { request.Callback(chord); } catch { }
        }

        // -- Hook callbacks --------------------------------------------

        private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private static bool IsModifierVk(int vk) =>
            vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN
               or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

        private static ModifierKeys CurrentModifiers()
        {
            var m = ModifierKeys.None;
            if (Down(VK_CONTROL)) m |= ModifierKeys.Control;
            if (Down(VK_SHIFT))   m |= ModifierKeys.Shift;
            if (Down(VK_MENU))    m |= ModifierKeys.Alt;
            if (Down(VK_LWIN) || Down(VK_RWIN)) m |= ModifierKeys.Windows;
            return m;
        }

        private static IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            IntPtr next = _keyboardHook;
            try
            {
                if (nCode >= 0)
                {
                    int message = (int)wParam;
                    bool down = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                    bool up   = message is WM_KEYUP or WM_SYSKEYUP;

                    if (down || up)
                    {
                        var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                        int vk = (int)kb.vkCode;

                        // Swallow the release of a key whose press we consumed
                        // during capture, so no orphan key-up escapes.
                        if (up && _captureSwallowUpVk != 0 && vk == _captureSwallowUpVk)
                        {
                            _captureSwallowUpVk = 0;
                            return (IntPtr)1;
                        }

                        if (Volatile.Read(ref _capture) != null)
                        {
                            if (HandleCaptureKey(vk, down)) return (IntPtr)1;
                        }
                        else
                        {
                            bool hide = _dispatcher.ProcessKey(vk, down, CurrentModifiers());
                            if (up && _dispatcher.HasPendingRelease) ArmFlush();
                            if (hide) return (IntPtr)1;
                        }
                    }
                }
            }
            catch { }

            return CallNextHookEx(next, nCode, wParam, lParam);
        }

        private static bool HandleCaptureKey(int vk, bool down)
        {
            if (!down) return false;

            // Modifiers pass through and keep the capture open so the user can
            // hold them while choosing the trigger.
            if (IsModifierVk(vk)) return false;

            _captureSwallowUpVk = vk;

            if (KeyInterop.KeyFromVirtualKey(vk) == Key.Escape)
            {
                CompleteCapture(null);
                return true;
            }

            CompleteCapture(new InputChord(TriggerKind.Key, vk, MouseTrigger.None, CurrentModifiers()));
            return true;
        }

        private static IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            IntPtr next = _mouseHook;
            try
            {
                if (nCode >= 0)
                {
                    int message = (int)wParam;
                    var button = MouseTrigger.None;
                    bool down = false, relevant = false;

                    switch (message)
                    {
                        case WM_MBUTTONDOWN: button = MouseTrigger.Middle; down = true;  relevant = true; break;
                        case WM_MBUTTONUP:   button = MouseTrigger.Middle; down = false; relevant = true; break;

                        case WM_XBUTTONDOWN:
                        case WM_XBUTTONUP:
                        {
                            var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                            int which = (int)((ms.mouseData >> 16) & 0xFFFF);
                            button = which == 1 ? MouseTrigger.XButton1
                                   : which == 2 ? MouseTrigger.XButton2
                                   : MouseTrigger.None;
                            down = message == WM_XBUTTONDOWN;
                            relevant = button != MouseTrigger.None;
                            break;
                        }

                        case WM_LBUTTONDOWN:
                        case WM_RBUTTONDOWN:
                            // Clicking elsewhere abandons capture naturally.
                            if (Volatile.Read(ref _capture) != null) CompleteCapture(null);
                            break;
                    }

                    if (relevant)
                    {
                        if (!down && _captureSwallowUpMouse == button)
                        {
                            _captureSwallowUpMouse = MouseTrigger.None;
                            return (IntPtr)1;
                        }

                        if (Volatile.Read(ref _capture) != null)
                        {
                            if (down)
                            {
                                _captureSwallowUpMouse = button;
                                CompleteCapture(InputChord.FromMouse(button, CurrentModifiers()));
                                return (IntPtr)1;
                            }
                        }
                        else
                        {
                            bool hide = _dispatcher.ProcessMouse(button, down, CurrentModifiers());
                            if (!down && _dispatcher.HasPendingRelease) ArmFlush();
                            if (hide) return (IntPtr)1;
                        }
                    }
                }
            }
            catch { }

            return CallNextHookEx(next, nCode, wParam, lParam);
        }
    }
}
