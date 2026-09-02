using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace MuteMaster.Core.Hotkeys
{
    public readonly record struct HotkeyAction(HotkeyRegistration Registration, bool IsPress)
    {
        public string Name => Registration.Name;
    }

    /// <summary>
    /// Decides what a trigger event means. Deliberately free of P/Invoke and
    /// wall-clock time so the matching, swallow-latching, repeat-suppression
    /// and release-debounce rules can be tested directly.
    /// </summary>
    public sealed class HotkeyDispatcher
    {
        /// <summary>
        /// A held key repeats. Some keyboards and drivers express that as
        /// KEYUP/KEYDOWN pairs rather than repeated KEYDOWNs, which would
        /// release and re-engage a hold binding many times a second — audible
        /// as the mic flickering while the key is still down. Deferring the
        /// release briefly lets the following repeat cancel it.
        /// </summary>
        public const int DefaultReleaseDebounceMs = 60;

        /// <summary>
        /// GetAsyncKeyState can read false for a key that is genuinely held, so
        /// one negative sample must not end a hold. Requiring several makes a
        /// truly lost key-up recover within about a second while a transient
        /// misread changes nothing.
        /// </summary>
        public const int WatchdogMissesBeforeRelease = 3;

        private sealed class Slot
        {
            public required HotkeyRegistration Reg { get; init; }
            public bool IsDown;
            public bool SwallowedDown;
            public bool Engaged;
            public long PendingReleaseAt;   // 0 = none
            public int WatchdogMisses;
        }

        private readonly object _gate = new();
        private readonly Action<HotkeyAction> _emit;
        private readonly Func<long> _nowMs;
        private readonly int _releaseDebounceMs;

        private Slot[] _slots = Array.Empty<Slot>();

        public HotkeyDispatcher(Action<HotkeyAction> emit,
                                Func<long>? nowMs = null,
                                int releaseDebounceMs = DefaultReleaseDebounceMs)
        {
            _emit = emit;
            _nowMs = nowMs ?? (() => Environment.TickCount64);
            _releaseDebounceMs = releaseDebounceMs;
        }

        /// <summary>Stops hiding keys without unbinding — used while Settings is open.</summary>
        public bool SuspendSwallow { get; set; }

        /// <summary>
        /// Optional diagnostic sink for hold-binding decisions. Off unless
        /// MUTEMASTER_TRACE=1, and never invoked while the lock is held.
        /// </summary>
        public Action<string>? Trace { get; set; }

        /// <summary>True while a hold release is waiting out the debounce.</summary>
        public bool HasPendingRelease
        {
            get
            {
                lock (_gate)
                {
                    foreach (var slot in _slots)
                        if (slot.PendingReleaseAt != 0) return true;
                    return false;
                }
            }
        }

        public int ReleaseDebounceMs => _releaseDebounceMs;

        /// <summary>
        /// Replaces the binding set. Any hold that was engaged is released
        /// first, so swapping bindings mid-press cannot leave the mic stuck.
        /// </summary>
        public void SetBindings(IEnumerable<HotkeyRegistration> registrations)
        {
            var releases = new List<HotkeyAction>();
            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    if (slot.Reg.Mode != HotkeyMode.Hold) continue;
                    if (slot.Engaged || slot.PendingReleaseAt != 0)
                        releases.Add(new HotkeyAction(slot.Reg, false));
                }

                var list = new List<Slot>();
                foreach (var r in registrations) list.Add(new Slot { Reg = r });
                _slots = list.ToArray();
            }

            foreach (var r in releases) _emit(r);
        }

        public bool ProcessKey(int virtualKey, bool isDown, ModifierKeys held)
            => Process(TriggerKind.Key, virtualKey, MouseTrigger.None, isDown, held);

        public bool ProcessMouse(MouseTrigger button, bool isDown, ModifierKeys held)
            => Process(TriggerKind.Mouse, InputChord.MouseVirtualKey(button), button, isDown, held);

        /// <returns>True when the event should be hidden from other applications.</returns>
        private bool Process(TriggerKind kind, int virtualKey, MouseTrigger button,
                             bool isDown, ModifierKeys held)
        {
            bool swallow = false;
            var pending = new List<HotkeyAction>();
            var traces = new List<string>();

            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    var chord = slot.Reg.Chord;
                    if (chord.Kind != kind) continue;
                    if (kind == TriggerKind.Key ? chord.VirtualKey != virtualKey
                                                : chord.Mouse != button) continue;

                    if (isDown)
                    {
                        // A repeat arriving inside the debounce window means the
                        // preceding release was an artifact: cancel it and carry
                        // on as though the key never came up.
                        if (slot.PendingReleaseAt != 0)
                        {
                            slot.PendingReleaseAt = 0;
                            slot.IsDown = true;
                            slot.WatchdogMisses = 0;
                            if (slot.SwallowedDown) swallow = true;
                            traces.Add($"{slot.Reg.Name}: repeat cancelled pending release");
                            continue;
                        }

                        if (slot.IsDown)
                        {
                            // Auto-repeat. KBDLLHOOKSTRUCT carries no repeat
                            // bit, so the latch is the only way to spot it.
                            if (slot.SwallowedDown) swallow = true;
                            continue;
                        }

                        if (!ModifiersMatch(chord, slot.Reg.Mode, held)) continue;

                        slot.IsDown = true;
                        slot.WatchdogMisses = 0;
                        slot.SwallowedDown = slot.Reg.Swallow && !SuspendSwallow;
                        if (slot.SwallowedDown) swallow = true;
                        if (slot.Reg.Mode == HotkeyMode.Hold) slot.Engaged = true;

                        pending.Add(new HotkeyAction(slot.Reg, true));
                    }
                    else
                    {
                        // Never saw the press (bound while already held, or the
                        // modifiers did not match) — leave the event alone.
                        if (!slot.IsDown) continue;

                        slot.IsDown = false;

                        // The release is swallowed if and only if the press was,
                        // so a modifier let go mid-press cannot leak an orphan
                        // key-up into the foreground app.
                        if (slot.SwallowedDown) swallow = true;

                        if (slot.Reg.Mode == HotkeyMode.Hold)
                        {
                            if (_releaseDebounceMs > 0)
                            {
                                // Hold the release briefly; a repeat will cancel it.
                                slot.PendingReleaseAt = _nowMs() + _releaseDebounceMs;
                                traces.Add($"{slot.Reg.Name}: key up, release pending");
                            }
                            else
                            {
                                slot.Engaged = false;
                                slot.SwallowedDown = false;
                                pending.Add(new HotkeyAction(slot.Reg, false));
                            }
                        }
                        else
                        {
                            slot.SwallowedDown = false;
                        }
                    }
                }
            }

            foreach (var t in traces) Trace?.Invoke(t);
            foreach (var a in pending) _emit(a);
            return swallow;
        }

        /// <summary>
        /// Emits any release whose debounce has expired. The engine calls this
        /// shortly after a hold key comes up.
        ///
        /// <paramref name="isPhysicallyDown"/> is the authority: auto-repeat can
        /// stall for longer than the debounce window, and releasing during such
        /// a gap unmutes for a frame while the key is still held. If the key is
        /// still down we treat the key-up as an artifact and stay engaged; a
        /// genuinely missed release is then caught by the watchdog.
        /// </summary>
        public void Tick(Func<int, bool>? isPhysicallyDown = null)
        {
            var releases = new List<HotkeyAction>();
            var traces = new List<string>();
            long now = _nowMs();

            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    if (slot.PendingReleaseAt == 0 || now < slot.PendingReleaseAt) continue;

                    if (isPhysicallyDown != null && isPhysicallyDown(PhysicalVk(slot)))
                    {
                        slot.PendingReleaseAt = 0;
                        slot.IsDown = true;
                        slot.WatchdogMisses = 0;
                        traces.Add($"{slot.Reg.Name}: release cancelled, key still down");
                        continue;
                    }

                    slot.PendingReleaseAt = 0;
                    slot.Engaged = false;
                    slot.IsDown = false;
                    slot.SwallowedDown = false;
                    slot.WatchdogMisses = 0;
                    traces.Add($"{slot.Reg.Name}: released after debounce");
                    releases.Add(new HotkeyAction(slot.Reg, false));
                }
            }

            foreach (var t in traces) Trace?.Invoke(t);
            foreach (var r in releases) _emit(r);
        }

        private static int PhysicalVk(Slot slot)
        {
            var chord = slot.Reg.Chord;
            return chord.Kind == TriggerKind.Mouse
                ? InputChord.MouseVirtualKey(chord.Mouse)
                : chord.VirtualKey;
        }

        /// <summary>
        /// Hold bindings match permissively so a stray Shift while talking does
        /// not drop the key. Toggles match exactly, so Ctrl+Shift+Alt+M does not
        /// fire — and does not swallow — a Ctrl+Shift+M binding.
        /// </summary>
        private static bool ModifiersMatch(InputChord chord, HotkeyMode mode, ModifierKeys held)
            => mode == HotkeyMode.Hold
                ? (held & chord.Modifiers) == chord.Modifiers
                : held == chord.Modifiers;

        /// <summary>
        /// Backstop for a key-up that never arrived — eaten by Alt-Tab, a UAC
        /// prompt, or an RDP drop. Requires several consecutive negative samples
        /// so a single misread cannot interrupt a genuine hold.
        /// </summary>
        public void Watchdog(Func<int, bool> isPhysicallyDown)
        {
            var releases = new List<HotkeyAction>();
            var traces = new List<string>();
            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    // A release already scheduled is Tick's business.
                    if (!slot.Engaged || slot.PendingReleaseAt != 0) continue;

                    if (isPhysicallyDown(PhysicalVk(slot)))
                    {
                        slot.WatchdogMisses = 0;
                        continue;
                    }

                    if (++slot.WatchdogMisses < WatchdogMissesBeforeRelease)
                    {
                        traces.Add($"{slot.Reg.Name}: watchdog miss {slot.WatchdogMisses}");
                        continue;
                    }

                    slot.Engaged = false;
                    slot.IsDown = false;
                    slot.SwallowedDown = false;
                    slot.WatchdogMisses = 0;
                    traces.Add($"{slot.Reg.Name}: released by watchdog");
                    releases.Add(new HotkeyAction(slot.Reg, false));
                }
            }

            foreach (var t in traces) Trace?.Invoke(t);
            foreach (var r in releases) _emit(r);
        }

        /// <summary>Releases everything engaged or pending, for shutdown.</summary>
        public void ReleaseAll()
        {
            var releases = new List<HotkeyAction>();
            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    if (!slot.Engaged && slot.PendingReleaseAt == 0) continue;

                    slot.Engaged = false;
                    slot.IsDown = false;
                    slot.SwallowedDown = false;
                    slot.PendingReleaseAt = 0;
                    slot.WatchdogMisses = 0;
                    releases.Add(new HotkeyAction(slot.Reg, false));
                }
            }

            foreach (var r in releases) _emit(r);
        }
    }
}
