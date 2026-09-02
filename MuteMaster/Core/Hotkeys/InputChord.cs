using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace MuteMaster.Core.Hotkeys
{
    public enum TriggerKind { None, Key, Mouse }

    /// <summary>
    /// Mouse buttons we are willing to bind. Left and right are deliberately
    /// absent — binding them makes the machine unusable — and the wheel has no
    /// down/up pair, so it cannot drive a hold-style binding.
    /// </summary>
    public enum MouseTrigger { None, Middle, XButton1, XButton2 }

    /// <summary>
    /// A trigger plus its required modifiers. Stored as a virtual-key code
    /// rather than a WPF <see cref="Key"/> because that is what the low-level
    /// hook delivers; <see cref="Key"/> is only used at the parse and format
    /// boundary so existing settings strings keep working unchanged.
    /// </summary>
    public readonly record struct InputChord(
        TriggerKind Kind, int VirtualKey, MouseTrigger Mouse, ModifierKeys Modifiers)
    {
        public const int VK_MBUTTON  = 0x04;
        public const int VK_XBUTTON1 = 0x05;
        public const int VK_XBUTTON2 = 0x06;

        public static readonly InputChord None =
            new(TriggerKind.None, 0, MouseTrigger.None, ModifierKeys.None);

        public bool IsSet => Kind != TriggerKind.None;

        public static InputChord FromKey(Key key, ModifierKeys modifiers)
            => new(TriggerKind.Key, KeyInterop.VirtualKeyFromKey(key), MouseTrigger.None, modifiers);

        public static InputChord FromMouse(MouseTrigger button, ModifierKeys modifiers)
            => new(TriggerKind.Mouse, MouseVirtualKey(button), button, modifiers);

        public static int MouseVirtualKey(MouseTrigger b) => b switch
        {
            MouseTrigger.Middle    => VK_MBUTTON,
            MouseTrigger.XButton1  => VK_XBUTTON1,
            MouseTrigger.XButton2  => VK_XBUTTON2,
            _ => 0
        };

        // -- Parsing ---------------------------------------------------
        // Legacy format "Ctrl+Shift+M" / "F8" parses unchanged; mouse tokens
        // are prefixed so they can never collide with a Key enum name.

        public static bool TryParse(string? text, out InputChord chord)
        {
            chord = None;
            if (string.IsNullOrWhiteSpace(text)) return false;

            var parts = text.Split('+');
            string trigger = parts[^1].Trim();
            if (trigger.Length == 0) return false;

            var modifiers = ModifierKeys.None;
            foreach (var part in parts[..^1])
            {
                switch (part.Trim().ToLowerInvariant())
                {
                    case "ctrl":
                    case "control": modifiers |= ModifierKeys.Control; break;
                    case "shift":   modifiers |= ModifierKeys.Shift;   break;
                    case "alt":     modifiers |= ModifierKeys.Alt;     break;
                    case "win":
                    case "windows": modifiers |= ModifierKeys.Windows; break;
                    default: return false;
                }
            }

            if (TryParseMouse(trigger, out MouseTrigger button))
            {
                chord = FromMouse(button, modifiers);
                return true;
            }

            if (Enum.TryParse(trigger, ignoreCase: true, out Key key) && key != Key.None)
            {
                int vk = KeyInterop.VirtualKeyFromKey(key);
                if (vk == 0) return false;
                chord = new InputChord(TriggerKind.Key, vk, MouseTrigger.None, modifiers);
                return true;
            }

            return false;
        }

        private static bool TryParseMouse(string token, out MouseTrigger button)
        {
            switch (token.ToLowerInvariant())
            {
                case "mousemiddle":
                case "middlemouse":
                case "mbutton":
                case "mmb": button = MouseTrigger.Middle; return true;

                case "mouse4":
                case "xbutton1": button = MouseTrigger.XButton1; return true;

                case "mouse5":
                case "xbutton2": button = MouseTrigger.XButton2; return true;

                default: button = MouseTrigger.None; return false;
            }
        }

        // -- Formatting ------------------------------------------------

        public string Format()
        {
            if (!IsSet) return string.Empty;

            var parts = new List<string>(5);
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Shift))   parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Alt))     parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

            parts.Add(Kind == TriggerKind.Mouse
                ? Mouse switch
                {
                    MouseTrigger.Middle   => "MouseMiddle",
                    MouseTrigger.XButton1 => "Mouse4",
                    MouseTrigger.XButton2 => "Mouse5",
                    _ => "?"
                }
                : KeyInterop.KeyFromVirtualKey(VirtualKey).ToString());

            return string.Join("+", parts);
        }

        public override string ToString() => Format();

        // -- Policy ----------------------------------------------------

        private static bool IsModifierKey(Key k) =>
            k is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
              or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
              or Key.System or Key.None;

        public Key AsKey() => Kind == TriggerKind.Key
            ? KeyInterop.KeyFromVirtualKey(VirtualKey)
            : Key.None;

        /// <summary>
        /// Chords that must never be bound: a lone modifier can't be detected
        /// meaningfully, and the rest would make the desktop unusable if the
        /// user also chose to swallow them.
        /// </summary>
        public bool IsBlocked()
        {
            if (!IsSet) return true;
            if (Kind == TriggerKind.Mouse) return false;

            var key = AsKey();
            if (IsModifierKey(key)) return true;

            if (Modifiers == ModifierKeys.None)
                return key is Key.Tab or Key.Return or Key.Escape or Key.Space or Key.Back or Key.Delete;

            return false;
        }

        /// <summary>A bare key that people genuinely type or navigate with.</summary>
        public bool IsRiskyToSwallow()
        {
            if (Kind != TriggerKind.Key || Modifiers != ModifierKeys.None) return false;
            var key = AsKey();
            return IsPrintable(key) || IsNavigation(key);
        }

        private static bool IsPrintable(Key k) =>
            (k >= Key.A && k <= Key.Z) ||
            (k >= Key.D0 && k <= Key.D9) ||
            (k >= Key.NumPad0 && k <= Key.Divide) ||
            (k >= Key.Oem1 && k <= Key.OemBackslash) ||
            k == Key.Space;

        private static bool IsNavigation(Key k) =>
            k is Key.PageUp or Key.Next or Key.Home or Key.End
              or Key.Left or Key.Right or Key.Up or Key.Down
              or Key.Insert or Key.Delete;

        /// <summary>
        /// Whether this chord should be hidden from other applications by
        /// default. Mouse 4 and 5 are Back/Forward, so passing them through
        /// would navigate the browser on every press; everything typed stays
        /// visible to the app the user is actually working in.
        /// </summary>
        public bool DefaultSwallow()
        {
            if (!IsSet) return false;

            if (Kind == TriggerKind.Mouse)
                return Mouse is MouseTrigger.XButton1 or MouseTrigger.XButton2;

            if (Modifiers != ModifierKeys.None) return false;

            var key = AsKey();
            if (key >= Key.F13 && key <= Key.F24) return true;
            return key is Key.Pause or Key.Scroll;
        }
    }
}
