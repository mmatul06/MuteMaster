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
    /// threading so the matching, swallow-latching and repeat-suppression rules
    /// can be tested directly.
    /// </summary>
    public sealed class HotkeyDispatcher
    {
        private sealed class Slot
        {
            public required HotkeyRegistration Reg { get; init; }
            public bool IsDown;
            public bool SwallowedDown;
            public bool Engaged;
        }

        private readonly object _gate = new();
        private readonly Action<HotkeyAction> _emit;
        private Slot[] _slots = Array.Empty<Slot>();

        public HotkeyDispatcher(Action<HotkeyAction> emit) => _emit = emit;

        /// <summary>Stops hiding keys without unbinding — used while Settings is open.</summary>
        public bool SuspendSwallow { get; set; }

        /// <summary>
        /// Replaces the binding set. Any hold binding that was engaged is
        /// released first, so swapping bindings mid-press can never leave the
        /// mic stuck open.
        /// </summary>
        public void SetBindings(IEnumerable<HotkeyRegistration> registrations)
        {
            var releases = new List<HotkeyAction>();
            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    if (slot.Engaged && slot.Reg.Mode == HotkeyMode.Hold)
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
                        if (slot.IsDown)
                        {
                            // Auto-repeat. KBDLLHOOKSTRUCT carries no repeat
                            // bit, so the latch is the only way to spot it.
                            // Keep swallowing so the repeats stay hidden too.
                            if (slot.SwallowedDown) swallow = true;
                            continue;
                        }

                        if (!ModifiersMatch(chord, slot.Reg.Mode, held)) continue;

                        slot.IsDown = true;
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
                        if (slot.SwallowedDown)
                        {
                            swallow = true;
                            slot.SwallowedDown = false;
                        }

                        if (slot.Reg.Mode == HotkeyMode.Hold)
                        {
                            slot.Engaged = false;
                            pending.Add(new HotkeyAction(slot.Reg, false));
                        }
                    }
                }
            }

            foreach (var a in pending) _emit(a);
            return swallow;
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
        /// Releases any hold whose trigger is no longer physically down. Covers
        /// the key-up being eaten by Alt-Tab, a UAC prompt, or an RDP drop —
        /// otherwise push to talk would leave the mic open indefinitely.
        /// </summary>
        public void Watchdog(Func<int, bool> isPhysicallyDown)
        {
            var releases = new List<HotkeyAction>();
            lock (_gate)
            {
                foreach (var slot in _slots)
                {
                    if (!slot.Engaged) continue;

                    var chord = slot.Reg.Chord;
                    int vk = chord.Kind == TriggerKind.Mouse
                        ? InputChord.MouseVirtualKey(chord.Mouse)
                        : chord.VirtualKey;

                    if (isPhysicallyDown(vk)) continue;

                    slot.Engaged = false;
                    slot.IsDown = false;
                    slot.SwallowedDown = false;
                    releases.Add(new HotkeyAction(slot.Reg, false));
                }
            }

            foreach (var r in releases) _emit(r);
        }

        /// <summary>Releases everything engaged, for shutdown.</summary>
        public void ReleaseAll() => Watchdog(_ => false);
    }
}
