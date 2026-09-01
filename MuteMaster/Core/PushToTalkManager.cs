using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;

namespace MuteMaster.Core
{
    /// <summary>
    /// Low-level keyboard hook driving push to talk. The hook callback itself
    /// only records intent and signals a worker thread — Windows silently drops
    /// hooks that are slow to return, and talking to WASAPI is far too slow to
    /// do inline.
    /// </summary>
    public static class PushToTalkManager
    {
        private static IntPtr _hookHandle = IntPtr.Zero;
        private static NativeHookProc? _hookProc;
        private static Key _pttKey = Key.None;
        private static ModifierKeys _pttModifiers = ModifierKeys.None;
        private static bool _isActive;
        private static bool _keyIsDown;        // prevent repeat firing
        private static bool _engaged;          // we have unmuted at least once

        private static Thread? _worker;
        private static AutoResetEvent? _signal;
        private static volatile bool _workerRun;
        private static volatile bool _wantUnmuted;

        private delegate IntPtr NativeHookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, NativeHookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN    = 0x0100;
        private const int WM_KEYUP      = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP   = 0x0105;

        private const int VK_SHIFT   = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU    = 0x12;
        private const int VK_LWIN    = 0x5B;
        private const int VK_RWIN    = 0x5C;

        /// <summary>True while the hook is installed.</summary>
        public static bool IsRunning => _isActive;

        public static void Start(string hotkeyString, ModifierKeys modifiers, Key key)
        {
            Stop();
            if (key == Key.None) return;

            _pttKey       = key;
            _pttModifiers = modifiers;
            _isActive     = true;
            _keyIsDown    = false;
            _engaged      = false;
            _hookProc     = HookCallback;

            StartWorker();

            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
            if (_hookHandle == IntPtr.Zero)
            {
                // Hook could not be installed — do not pretend push to talk works.
                _isActive = false;
                StopWorker();
                _hookProc = null;
            }
        }

        /// <summary>Convenience overload that parses the stored hotkey string.</summary>
        public static bool Start(string hotkeyString)
        {
            if (string.IsNullOrEmpty(hotkeyString)) return false;
            if (!HotkeyManager.TryParse(hotkeyString, out Key key, out ModifierKeys mods)) return false;
            Start(hotkeyString, mods, key);
            return _isActive;
        }

        public static void Stop()
        {
            bool wasEngaged = _engaged;

            _isActive = false;
            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { }
                _hookHandle = IntPtr.Zero;
            }
            _hookProc = null;

            // If we had unmuted for a held key, put the mic back. This must run
            // for the "Windows Default" device too, whose id is an empty string.
            if (wasEngaged)
            {
                try { AudioManager.SetMicMuteNoSound(true); } catch { }
            }

            StopWorker();

            _pttKey       = Key.None;
            _pttModifiers = ModifierKeys.None;
            _keyIsDown    = false;
            _engaged      = false;
        }

        // -- Worker --------------------------------------------------------

        private static void StartWorker()
        {
            StopWorker();
            _signal    = new AutoResetEvent(false);
            _workerRun = true;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "MuteMaster.PushToTalk"
            };
            _worker.Start();
        }

        private static void StopWorker()
        {
            _workerRun = false;
            try { _signal?.Set(); } catch { }
            try { _worker?.Join(500); } catch { }
            _worker = null;
            try { _signal?.Dispose(); } catch { }
            _signal = null;
        }

        private static void WorkerLoop()
        {
            var signal = _signal;
            if (signal == null) return;

            while (_workerRun)
            {
                try { signal.WaitOne(); } catch { return; }
                if (!_workerRun) return;

                // Always apply the latest requested state; AudioManager is a
                // no-op when the endpoint already matches.
                try { AudioManager.SetMicMuteNoSound(!_wantUnmuted); } catch { }
            }
        }

        private static void RequestUnmuted(bool unmuted)
        {
            _wantUnmuted = unmuted;
            try { _signal?.Set(); } catch { }
        }

        // -- Hook ----------------------------------------------------------

        private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        /// <summary>
        /// Required modifiers must be held. Extra modifiers are tolerated so a
        /// stray Shift while talking does not drop the key.
        /// </summary>
        private static bool ModifiersHeld(ModifierKeys required)
        {
            if (required.HasFlag(ModifierKeys.Control) && !Down(VK_CONTROL)) return false;
            if (required.HasFlag(ModifierKeys.Shift)   && !Down(VK_SHIFT))   return false;
            if (required.HasFlag(ModifierKeys.Alt)     && !Down(VK_MENU))    return false;
            if (required.HasFlag(ModifierKeys.Windows) && !Down(VK_LWIN) && !Down(VK_RWIN)) return false;
            return true;
        }

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            IntPtr next = _hookHandle;
            try
            {
                if (nCode >= 0 && _isActive && _pttKey != Key.None)
                {
                    var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    Key pressedKey;
                    try { pressedKey = KeyInterop.KeyFromVirtualKey((int)kb.vkCode); }
                    catch { pressedKey = Key.None; }

                    if (pressedKey == _pttKey)
                    {
                        int msg = (int)wParam;
                        if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && !_keyIsDown)
                        {
                            if (ModifiersHeld(_pttModifiers))
                            {
                                _keyIsDown = true;
                                _engaged = true;
                                RequestUnmuted(true);
                            }
                        }
                        else if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
                        {
                            // Release always remutes, even if a modifier was let
                            // go first, so the mic can never stay stuck open.
                            if (_keyIsDown)
                            {
                                _keyIsDown = false;
                                RequestUnmuted(false);
                            }
                        }
                    }
                }
            }
            catch { }

            return CallNextHookEx(next, nCode, wParam, lParam);
        }
    }
}
