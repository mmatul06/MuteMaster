using Hardcodet.Wpf.TaskbarNotification;
using MuteMaster.Core;
using MuteMaster.Core.Hotkeys;
using MuteMaster.Core.Meetings;
using MuteMaster.Views;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace MuteMaster
{
    public partial class App : Application
    {
        // Held for the process lifetime. As a local it was collectable, and a
        // collected mutex releases the name — letting a second instance start.
        private static Mutex? _singleInstanceMutex;
        private static bool _ownsMutex;

        private TaskbarIcon? _trayIcon;
        private OverlayWindow? _overlay;
        private MuteBorderManager? _muteBorder;
        private SettingsWindow? _settingsWindow;

        // Push to talk state, so a settings change does not re-arm (and
        // re-mute) an already running push to talk hook.
        private bool _pttArmed;

        // Push to mute restores whatever the mic was before the key went
        // down, so holding it while already muted does not unmute on release.
        private bool _micMutedBeforePush;
        private readonly Dictionary<string, string> _hotkeyLabels = new();
        private string _lastHotkeyWarning = string.Empty;


        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _singleInstanceMutex = new Mutex(true, "MuteMaster_SingleInstance", out bool isNew);
            _ownsMutex = isNew;
            if (!isNew)
            {
                MessageBox.Show("MuteMaster is already running.", "MuteMaster",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            // The overlay is only ever hidden, never closed, but do not let
            // window bookkeeping decide the process lifetime.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            SettingsManager.Load();

            if (SettingsManager.Current.HighPriorityEnabled)
            {
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; }
                catch { }
            }

            // Endpoints may not be ready yet when we autostart with Windows;
            // AudioManager recovers via device notifications rather than by
            // blocking the UI thread on a fixed sleep.
            AudioManager.Initialize(
                SettingsManager.Current.InputDeviceId,
                SettingsManager.Current.OutputDeviceId);

            InitTrayIcon();

            _overlay = new OverlayWindow();
            _overlay.PositionCommitted += () => OverlayPositionChanged?.Invoke();
            _overlay.Show();

            _muteBorder = new MuteBorderManager();
            _muteBorder.SetMuted(AudioManager.IsMicMuted());

            ApplyMicUsageWatcher();

            ReloadHotkeys();

            // Keep the stored flag honest if the Run key was changed elsewhere.
            bool startupEnabled = StartupManager.IsStartupEnabled();
            if (SettingsManager.Current.AutostartEnabled != startupEnabled)
            {
                SettingsManager.Current.AutostartEnabled = startupEnabled;
                SettingsManager.Save();
            }
        }

        // -- Tray icon --------------------------------------------------

        private void InitTrayIcon()
        {
            _trayIcon = new TaskbarIcon();
            _trayIcon.ToolTipText = "MuteMaster";
            _trayIcon.TrayMouseDoubleClick += (s, e) => OpenSettings();

            UpdateTrayIcon(AudioManager.IsMicMuted());
            RebuildTrayMenu();

            AudioManager.MicMuteChanged    += OnMicMuteChanged;
            AudioManager.OutputMuteChanged += OnOutputMuteChanged;
            AudioManager.DevicesChanged    += OnDevicesChanged;

            UpdateTrayTooltip();
        }

        private void OnMicMuteChanged(bool muted)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateTrayIcon(muted);
                UpdateTrayTooltip();
                RebuildTrayMenu();
                _muteBorder?.SetMuted(muted);
            }));
        }

        private void OnOutputMuteChanged(bool muted)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateTrayTooltip();
                RebuildTrayMenu();
            }));
        }

        private void OnDevicesChanged()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateTrayTooltip();
                RebuildTrayMenu();
            }));
        }

        private void UpdateTrayIcon(bool muted)
        {
            try
            {
                string iconPath = muted
                    ? "pack://application:,,,/Assets/tray_muted.ico"
                    : "pack://application:,,,/Assets/tray_active.ico";

                var stream = Application.GetResourceStream(new Uri(iconPath))?.Stream;
                if (stream != null)
                    _trayIcon!.Icon = new System.Drawing.Icon(stream);
            }
            catch { }
        }

        public void RebuildTrayMenu()
        {
            if (_trayIcon == null) return;

            bool micMuted = AudioManager.IsMicMuted();
            bool outMuted = AudioManager.IsOutputMuted();
            bool overlayVisible = _overlay?.IsOverlayShown == true;

            // Load styles from merged resource dictionary
            var menuStyle = TryFindResource("TrayContextMenuStyle") as Style;
            var itemStyle = TryFindResource("TrayMenuItemStyle") as Style;
            var sepStyle  = TryFindResource("TraySeparatorStyle") as Style;
            var subStyle  = TryFindResource("TraySubmenuItemStyle") as Style;

            var menu = new ContextMenu();
            if (menuStyle != null) menu.Style = menuStyle;

            menu.Items.Add(MakeItem(
                micMuted ? "✓  Mic muted" : "Mute microphone",
                () => { AudioManager.ToggleMicMute(); RebuildTrayMenu(); },
                itemStyle, isDanger: false));

            menu.Items.Add(MakeItem(
                outMuted ? "✓  Speakers muted" : "Mute speakers",
                () => { AudioManager.ToggleOutputMute(); RebuildTrayMenu(); },
                itemStyle, isDanger: false));

            menu.Items.Add(MakeSep(sepStyle));

            menu.Items.Add(MakeDeviceSubmenu("Microphone", input: true, itemStyle, subStyle));
            menu.Items.Add(MakeDeviceSubmenu("Speakers", input: false, itemStyle, subStyle));

            menu.Items.Add(MakeSep(sepStyle));

            menu.Items.Add(MakeItem(
                overlayVisible ? "Hide overlay" : "Show overlay",
                () => { _overlay?.SetVisible(!overlayVisible); RebuildTrayMenu(); },
                itemStyle));

            menu.Items.Add(MakeSep(sepStyle));
            menu.Items.Add(MakeItem("Open settings", OpenSettings, itemStyle));
            menu.Items.Add(MakeItem("About MuteMaster", OpenAbout, itemStyle));
            menu.Items.Add(MakeSep(sepStyle));
            menu.Items.Add(MakeItem("Quit", () => Shutdown(), itemStyle, isDanger: true));

            _trayIcon.ContextMenu = menu;
        }

        /// <summary>
        /// Device lists are filled in when the submenu opens, not on every tray
        /// rebuild — enumerating endpoints on each mute toggle would be wasteful.
        /// </summary>
        private MenuItem MakeDeviceSubmenu(string header, bool input, Style? itemStyle, Style? subStyle)
        {
            var parent = new MenuItem
            {
                Header = header,
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(28, 28, 28)),
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(240, 240, 240)),
                FontSize = 13,
                Padding = new Thickness(16, 8, 16, 8)
            };
            if (subStyle != null) parent.Style = subStyle;

            // A submenu with no children never opens, so seed a placeholder.
            parent.Items.Add(MakeItem("Loading…", () => { }, itemStyle));
            parent.SubmenuOpened += (s, e) => PopulateDeviceSubmenu(parent, input, itemStyle);
            return parent;
        }

        private void PopulateDeviceSubmenu(MenuItem parent, bool input, Style? itemStyle)
        {
            parent.Items.Clear();

            var devices = input ? AudioManager.GetInputDevices() : AudioManager.GetOutputDevices();
            string defaultId = AudioManager.GetDefaultDeviceId(input);
            bool any = false;

            foreach (var device in devices)
            {
                // Skip the synthetic "Windows Default" row; it is a selection
                // for MuteMaster, not a real endpoint to switch to.
                if (string.IsNullOrEmpty(device.Id)) continue;

                any = true;
                bool isDefault = string.Equals(device.Id, defaultId, StringComparison.OrdinalIgnoreCase);
                var target = device;

                parent.Items.Add(MakeItem(
                    (isDefault ? "●  " : "     ") + target.Name,
                    () => SwitchDefaultDevice(target, input),
                    itemStyle));
            }

            if (!any) parent.Items.Add(MakeItem("No devices found", () => { }, itemStyle));
        }

        private void SwitchDefaultDevice(AudioDevice device, bool input)
        {
            if (DefaultDeviceSwitcher.TrySetDefault(device.Id, input))
            {
                // AudioManager picks the change up through its endpoint
                // notifications and refreshes the tray from DevicesChanged.
                return;
            }

            try
            {
                _trayIcon?.ShowBalloonTip("MuteMaster",
                    $"Windows would not make \"{device.Name}\" the default device.",
                    BalloonIcon.Warning);
            }
            catch { }
        }

        private MenuItem MakeItem(string header, Action action, Style? style,
            bool isDanger = false)
        {
            var item = new MenuItem
            {
                Header = header,
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(28, 28, 28)),
                Foreground = new System.Windows.Media.SolidColorBrush(
                    isDanger
                        ? System.Windows.Media.Color.FromRgb(220, 80, 80)
                        : System.Windows.Media.Color.FromRgb(240, 240, 240)),
                FontSize = 13,
                Padding = new Thickness(16, 8, 16, 8)
            };
            if (style != null) item.Style = style;
            item.Click += (s, e) => action();
            return item;
        }

        private Separator MakeSep(Style? style)
        {
            var sep = new Separator();
            if (style != null) sep.Style = style;
            return sep;
        }

        private void UpdateTrayTooltip()
        {
            bool micMuted = AudioManager.IsMicMuted();
            bool outputMuted = AudioManager.IsOutputMuted();
            if (_trayIcon != null)
                _trayIcon.ToolTipText = $"MuteMaster  |  Mic: {(micMuted ? "Muted" : "Active")}  ·  Speakers: {(outputMuted ? "Muted" : "On")}";
        }

        // -- Hotkeys ----------------------------------------------------

        public void ReloadHotkeys()
        {
            var s = SettingsManager.Current;
            var problems = new List<string>();
            var registrations = new List<HotkeyRegistration>();
            _hotkeyLabels.Clear();

            void Add(string name, string label, string chordText, bool passThrough,
                     HotkeyMode mode, Action? onPressed, Action? onReleased = null)
            {
                if (string.IsNullOrWhiteSpace(chordText)) return;

                if (!InputChord.TryParse(chordText, out var chord))
                {
                    problems.Add($"{label} ({chordText}) is not a valid combination.");
                    return;
                }

                _hotkeyLabels[name] = $"{label} ({chord.Format()})";
                registrations.Add(new HotkeyRegistration
                {
                    Name = name,
                    Chord = chord,
                    Mode = mode,
                    Swallow = !passThrough,
                    OnPressed = onPressed,
                    OnReleased = onReleased
                });
            }

            Add("MuteMic", "Mute microphone", s.HotKeyMuteMic, s.HotKeyMuteMicPassThrough,
                HotkeyMode.Toggle, () => AudioManager.ToggleMicMute());

            Add("MuteOutput", "Mute speakers", s.HotKeyMuteOutput, s.HotKeyMuteOutputPassThrough,
                HotkeyMode.Toggle, () => AudioManager.ToggleOutputMute());

            Add("ToggleOverlay", "Toggle overlay", s.HotKeyToggleOverlay, s.HotKeyToggleOverlayPassThrough,
                HotkeyMode.Toggle, () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    bool shown = _overlay?.IsOverlayShown == true;
                    // Session-only: a global hotkey fires from anywhere, so an
                    // accidental press must not hide the overlay for good.
                    _overlay?.SetVisible(!shown, persist: false);
                    RebuildTrayMenu();
                })));

            bool pttWanted = s.PushToTalkEnabled && !string.IsNullOrWhiteSpace(s.HotKeyPushToTalk);
            if (pttWanted)
            {
                Add("PushToTalk", "Push to talk", s.HotKeyPushToTalk, s.HotKeyPushToTalkPassThrough,
                    HotkeyMode.Hold,
                    () => AudioManager.SetMicMuteNoSound(false),
                    () => AudioManager.SetMicMuteNoSound(true));
            }

            // Push to mute is the inverse of push to talk, so the two cannot
            // both be armed: one assumes the mic rests muted, the other unmuted.
            bool ptmWanted = s.PushToMuteEnabled && !string.IsNullOrWhiteSpace(s.HotKeyPushToMute);
            if (ptmWanted && pttWanted)
            {
                problems.Add("Push to mute is ignored while push to talk is enabled.");
            }
            else if (ptmWanted)
            {
                Add("PushToMute", "Push to mute", s.HotKeyPushToMute, s.HotKeyPushToMutePassThrough,
                    HotkeyMode.Hold,
                    () =>
                    {
                        _micMutedBeforePush = AudioManager.IsMicMuted();
                        AudioManager.SetMicMuteNoSound(true);
                    },
                    () => AudioManager.SetMicMuteNoSound(_micMutedBeforePush));
            }

            var results = InputHotkeyEngine.Apply(registrations);

            foreach (var pair in results)
            {
                string label = _hotkeyLabels.TryGetValue(pair.Key, out var l) ? l : pair.Key;
                switch (pair.Value)
                {
                    case BindingResult.Blocked:
                        problems.Add($"{label} cannot be used as a hotkey."); break;
                    case BindingResult.Duplicate:
                        problems.Add($"{label} is assigned to more than one action."); break;
                    case BindingResult.KeyboardUnavailable:
                        problems.Add("The keyboard hook could not be installed, so keyboard hotkeys are inactive."); break;
                    case BindingResult.MouseUnavailable:
                        problems.Add("The mouse hook could not be installed, so mouse buttons are inactive."); break;
                }
            }

            // Push to talk starts from a muted mic, but only when it is newly
            // armed. Re-muting on every settings change was the old bug.
            bool pttArmed = pttWanted
                            && results.TryGetValue("PushToTalk", out var pttResult)
                            && pttResult == BindingResult.Registered;
            if (pttArmed && !_pttArmed) AudioManager.SetMicMuteNoSound(true);
            _pttArmed = pttArmed;

            ReportHotkeyProblems(problems);
        }

        private void ReportHotkeyProblems(List<string> problems)
        {
            string warning = problems.Count == 0 ? string.Empty : string.Join("\n", problems);

            // Only notify when the situation changes, so adjusting an unrelated
            // slider does not pop a balloon on every tick.
            if (warning == _lastHotkeyWarning) return;
            _lastHotkeyWarning = warning;

            if (warning.Length == 0 || _trayIcon == null) return;

            try { _trayIcon.ShowBalloonTip("MuteMaster — hotkey problem", warning, BalloonIcon.Warning); }
            catch { }
        }

        // -- Settings & overlay -----------------------------------------

        public void ApplyAudioDevices()
        {
            var s = SettingsManager.Current;
            AudioManager.SetActiveDevices(s.InputDeviceId, s.OutputDeviceId);
        }

        public void ApplyOverlaySettings()
        {
            _overlay?.ApplySettings();
            _muteBorder?.ApplySettings();
            ApplyMicUsageWatcher();
        }

        /// <summary>Polling costs nothing when nobody asked for the feature.</summary>
        private void ApplyMicUsageWatcher()
        {
            if (SettingsManager.Current.MicUsersEnabled) MicUsageWatcher.Start();
            else MicUsageWatcher.Stop();
        }

        // -- Drag to position -------------------------------------------

        /// <summary>Raised when a drag settles the overlay on a new corner.</summary>
        public event Action? OverlayPositionChanged;

        public bool IsOverlayPositioning => _overlay?.IsPositioning == true;

        public void BeginOverlayPositioning() => _overlay?.BeginPositioning();

        public void EndOverlayPositioning() => _overlay?.EndPositioning();

        // -- Windows ----------------------------------------------------

        public void OpenSettings()
        {
            if (_settingsWindow == null || !_settingsWindow.IsLoaded)
                _settingsWindow = new SettingsWindow();
            _settingsWindow.Show();
            _settingsWindow.Activate();
        }

        private void OpenAbout()
        {
            new AboutWindow().Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            AudioManager.MicMuteChanged    -= OnMicMuteChanged;
            AudioManager.OutputMuteChanged -= OnOutputMuteChanged;
            AudioManager.DevicesChanged    -= OnDevicesChanged;

            MicUsageWatcher.Stop();

            _muteBorder?.Dispose();
            _muteBorder = null;

            InputHotkeyEngine.Shutdown();
            AudioManager.Dispose();
            _trayIcon?.Dispose();

            SettingsManager.Flush();

            if (_singleInstanceMutex != null)
            {
                try { if (_ownsMutex) _singleInstanceMutex.ReleaseMutex(); } catch { }
                try { _singleInstanceMutex.Dispose(); } catch { }
                _singleInstanceMutex = null;
            }

            base.OnExit(e);
        }
    }
}
