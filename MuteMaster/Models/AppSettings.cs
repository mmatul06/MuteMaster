using System.Text.Json.Serialization;

namespace MuteMaster.Models
{
    public class AppSettings
    {
        // Audio
        [JsonPropertyName("inputDeviceId")]
        public string InputDeviceId { get; set; } = string.Empty;

        [JsonPropertyName("outputDeviceId")]
        public string OutputDeviceId { get; set; } = string.Empty;

        [JsonPropertyName("pushToTalkEnabled")]
        public bool PushToTalkEnabled { get; set; } = false;

        /// <summary>Hold to mute temporarily — the inverse of push to talk.</summary>
        [JsonPropertyName("pushToMuteEnabled")]
        public bool PushToMuteEnabled { get; set; } = false;

        [JsonPropertyName("toggleSoundEnabled")]
        public bool ToggleSoundEnabled { get; set; } = true;

        [JsonPropertyName("customMuteSound")]
        public string CustomMuteSound { get; set; } = string.Empty;

        [JsonPropertyName("customUnmuteSound")]
        public string CustomUnmuteSound { get; set; } = string.Empty;

        // Keep for backward compat
        [JsonPropertyName("customSoundPath")]
        public string CustomSoundPath { get; set; } = string.Empty;

        // Hotkeys
        [JsonPropertyName("hotKeyMuteMic")]
        public string HotKeyMuteMic { get; set; } = "Ctrl+Shift+M";

        [JsonPropertyName("hotKeyMuteOutput")]
        public string HotKeyMuteOutput { get; set; } = "Ctrl+Shift+S";

        [JsonPropertyName("hotKeyToggleOverlay")]
        public string HotKeyToggleOverlay { get; set; } = "Ctrl+Shift+O";

        [JsonPropertyName("hotKeyPushToTalk")]
        public string HotKeyPushToTalk { get; set; } = string.Empty;

        [JsonPropertyName("hotKeyPushToMute")]
        public string HotKeyPushToMute { get; set; } = string.Empty;

        // Whether the mic mute hotkey still reaches the app in front. Only
        // this one is optional: every other binding hides its key, so a held
        // cough key cannot type into whatever has focus.
        [JsonPropertyName("hotKeyMuteMicPassThrough")]
        public bool HotKeyMuteMicPassThrough { get; set; } = true;

        /// <summary>0 = written before pass-through existed. See SettingsManager.</summary>
        [JsonPropertyName("hotkeySchemaVersion")]
        public int HotkeySchemaVersion { get; set; } = 0;

        // Overlay appearance
        [JsonPropertyName("overlaySize")]
        public double OverlaySize { get; set; } = 55;

        [JsonPropertyName("overlayTransparency")]
        public double OverlayTransparency { get; set; } = 0.72;

        /// <summary>Which mic indicator the overlay draws.</summary>
        [JsonPropertyName("overlayIconStyle")]
        public OverlayIconStyle OverlayIconStyle { get; set; } = OverlayIconStyle.Classic;

        /// <summary>Draw the dark pill behind the indicator. Off leaves the
        /// icon floating on the desktop with no backdrop.</summary>
        [JsonPropertyName("overlayBackgroundEnabled")]
        public bool OverlayBackgroundEnabled { get; set; } = true;

        [JsonPropertyName("overlayLevelBarsEnabled")]
        public bool OverlayLevelBarsEnabled { get; set; } = true;

        [JsonPropertyName("overlayAutoHide")]
        public bool OverlayAutoHide { get; set; } = false;

        [JsonPropertyName("overlayClickThrough")]
        public bool OverlayClickThrough { get; set; } = true;

        [JsonPropertyName("overlayFollowCursorMonitor")]
        public bool OverlayFollowCursorMonitor { get; set; } = true;

        [JsonPropertyName("overlayVisible")]
        public bool OverlayVisible { get; set; } = true;

        /// <summary>Show which apps are holding the microphone open.</summary>
        [JsonPropertyName("micUsersEnabled")]
        public bool MicUsersEnabled { get; set; } = false;

        // Screen-edge frame shown while muted. Opt-in: it is deliberately
        // intrusive, so it should never appear without being asked for.
        [JsonPropertyName("muteBorderEnabled")]
        public bool MuteBorderEnabled { get; set; } = false;

        [JsonPropertyName("muteBorderThickness")]
        public int MuteBorderThickness { get; set; } = 4;

        [JsonPropertyName("muteBorderColor")]
        public string MuteBorderColor { get; set; } = "#E24B4A";

        /// <summary>Keep the frame out of screen shares and recordings.</summary>
        [JsonPropertyName("muteBorderHideFromCapture")]
        public bool MuteBorderHideFromCapture { get; set; } = true;

        // Overlay position
        [JsonPropertyName("overlayCorner")]
        public OverlayCorner OverlayCorner { get; set; } = OverlayCorner.TopLeft;

        [JsonPropertyName("overlayOffsetX")]
        public double OverlayOffsetX { get; set; } = 20;

        [JsonPropertyName("overlayOffsetY")]
        public double OverlayOffsetY { get; set; } = 20;

        // System
        [JsonPropertyName("autostartEnabled")]
        public bool AutostartEnabled { get; set; } = false;

        [JsonPropertyName("highPriorityEnabled")]
        public bool HighPriorityEnabled { get; set; } = false;

        [JsonPropertyName("minimizeToTray")]
        public bool MinimizeToTray { get; set; } = true;

        [JsonPropertyName("theme")]
        public AppTheme Theme { get; set; } = AppTheme.Dark;
    }

    public enum OverlayIconStyle
    {
        /// <summary>Tinted disc behind an outline mic.</summary>
        Classic,
        /// <summary>The mic outline on its own.</summary>
        Glyph,
        /// <summary>Filled tile with a knocked-out mic.</summary>
        Badge,
        /// <summary>Colour only.</summary>
        Dot,
        /// <summary>Ring that thickens with your voice; replaces the level bars.</summary>
        Ring,
        /// <summary>Words rather than a symbol.</summary>
        Label
    }

    public enum OverlayCorner
    {
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }

    public enum AppTheme
    {
        Light,
        Dark
    }
}
