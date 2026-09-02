using System;

namespace MuteMaster.Core.Hotkeys
{
    public enum HotkeyMode
    {
        /// <summary>Fires once per press. Every press is delivered.</summary>
        Toggle,
        /// <summary>Fires on press and again on release (push to talk / mute).</summary>
        Hold
    }

    public enum BindingResult
    {
        /// <summary>No chord configured for this action.</summary>
        NotSet,
        Registered,
        /// <summary>The stored string could not be parsed.</summary>
        Invalid,
        /// <summary>A chord we refuse to bind (lone modifier, Enter, Escape…).</summary>
        Blocked,
        /// <summary>Another binding in the same set already uses this chord.</summary>
        Duplicate,
        /// <summary>The keyboard hook is not installed.</summary>
        KeyboardUnavailable,
        /// <summary>The mouse hook is not installed.</summary>
        MouseUnavailable
    }

    [Flags]
    public enum HookStatus
    {
        Ok = 0,
        KeyboardFailed = 1,
        MouseFailed = 2
    }

    public sealed class HotkeyRegistration
    {
        public required string Name { get; init; }
        public required InputChord Chord { get; init; }
        public required HotkeyMode Mode { get; init; }

        /// <summary>Hide the trigger from other applications while bound.</summary>
        public bool Swallow { get; init; }

        public Action? OnPressed { get; init; }

        /// <summary>Only used by <see cref="HotkeyMode.Hold"/>.</summary>
        public Action? OnReleased { get; init; }
    }
}
