using MuteMaster.Core;
using MuteMaster.Core.Hotkeys;
using MuteMaster.Models;
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using TextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using MessageBox = System.Windows.MessageBox;
using Application = System.Windows.Application;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace MuteMaster.Views
{
    public partial class SettingsWindow : Window
    {
        private const string CapturePrompt = "Press a key…";

        private sealed record IconStyleOption(string Label, OverlayIconStyle Value)
        {
            public override string ToString() => Label;
        }

        private static readonly IconStyleOption[] IconStyles =
        {
            new("Classic disc", OverlayIconStyle.Classic),
            new("Bare glyph", OverlayIconStyle.Glyph),
            new("Solid badge", OverlayIconStyle.Badge),
            new("Dot", OverlayIconStyle.Dot),
            new("Level ring", OverlayIconStyle.Ring),
            new("Status label", OverlayIconStyle.Label)
        };

        private bool _loading = true;
        private TextBox? _activeHotkeyBox;

        public SettingsWindow()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Closing += OnClosing;
            Closed += OnClosedWindow;

            // While Settings has focus, bindings still fire but stop hiding
            // keys, so a badly chosen chord can always be reached and undone.
            Activated   += (s, e) => InputHotkeyEngine.SuspendSwallow = true;
            Deactivated += (s, e) => InputHotkeyEngine.SuspendSwallow = false;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            LoadDevices();
            LoadSettings();
            ApplyTheme();
            _loading = false;

            AudioManager.DevicesChanged += OnDevicesChanged;
            if (Application.Current is App app)
                app.OverlayPositionChanged += OnOverlayPositionChanged;
        }

        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            SettingsManager.Flush();
            InputHotkeyEngine.CancelCapture();
            InputHotkeyEngine.SuspendSwallow = false;
            StopPositioning();

            if (SettingsManager.Current.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
            }
        }

        private void OnClosedWindow(object? sender, EventArgs e)
        {
            InputHotkeyEngine.SuspendSwallow = false;
            AudioManager.DevicesChanged -= OnDevicesChanged;
            if (Application.Current is App app)
            {
                app.OverlayPositionChanged -= OnOverlayPositionChanged;
                app.EndOverlayPositioning();
            }
        }

        /// <summary>A device was plugged in, removed or made default.</summary>
        private void OnDevicesChanged()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool wasLoading = _loading;
                _loading = true;
                LoadDevices();
                _loading = wasLoading;
            }));
        }

        // -- Load devices into combos --------------------------------------

        private void LoadDevices()
        {
            var inputs = AudioManager.GetInputDevices();
            InputDeviceCombo.ItemsSource = inputs;
            InputDeviceCombo.DisplayMemberPath = "Name";
            InputDeviceCombo.SelectedItem = inputs.Find(d => d.Id == SettingsManager.Current.InputDeviceId)
                ?? (inputs.Count > 0 ? inputs[0] : null);

            var outputs = AudioManager.GetOutputDevices();
            OutputDeviceCombo.ItemsSource = outputs;
            OutputDeviceCombo.DisplayMemberPath = "Name";
            OutputDeviceCombo.SelectedItem = outputs.Find(d => d.Id == SettingsManager.Current.OutputDeviceId)
                ?? (outputs.Count > 0 ? outputs[0] : null);
        }

        // -- Load all settings into controls -------------------------------

        private void LoadSettings()
        {
            var s = SettingsManager.Current;

            PushToTalkToggle.IsChecked = s.PushToTalkEnabled;
            PushToMuteToggle.IsChecked = s.PushToMuteEnabled;
            ToggleSoundToggle.IsChecked = s.ToggleSoundEnabled;
            MuteSoundLabel.Text = string.IsNullOrEmpty(s.CustomMuteSound) ? "Default" :
                System.IO.Path.GetFileName(s.CustomMuteSound);
            UnmuteSoundLabel.Text = string.IsNullOrEmpty(s.CustomUnmuteSound) ? "Default" :
                System.IO.Path.GetFileName(s.CustomUnmuteSound);

            HotkeyMicBox.Text = s.HotKeyMuteMic;
            HotkeyOutputBox.Text = s.HotKeyMuteOutput;
            HotkeyOverlayBox.Text = s.HotKeyToggleOverlay;
            HotkeyPTTBox.Text = s.HotKeyPushToTalk;
            HotkeyPTMBox.Text = s.HotKeyPushToMute;

            SizeSlider.Value = s.OverlaySize;
            SizeLabel.Text = ((int)s.OverlaySize).ToString();
            TransparencySlider.Value = s.OverlayTransparency * 100;
            TransparencyLabel.Text = $"{(int)(s.OverlayTransparency * 100)}%";

            MicUsersToggle.IsChecked = s.MicUsersEnabled;
            MuteBorderToggle.IsChecked = s.MuteBorderEnabled;
            BorderThicknessSlider.Value = s.MuteBorderThickness;
            BorderThicknessLabel.Text = $"{s.MuteBorderThickness}px";

            if (IconStyleCombo.ItemsSource == null) IconStyleCombo.ItemsSource = IconStyles;
            IconStyleCombo.SelectedItem =
                Array.Find(IconStyles, o => o.Value == s.OverlayIconStyle) ?? IconStyles[0];

            OverlayBackgroundToggle.IsChecked = s.OverlayBackgroundEnabled;
            LevelBarsToggle.IsChecked = s.OverlayLevelBarsEnabled;
            AutoHideToggle.IsChecked = s.OverlayAutoHide;
            ClickThroughToggle.IsChecked = s.OverlayClickThrough;
            FollowMonitorToggle.IsChecked = s.OverlayFollowCursorMonitor;

            LoadOffsets(s.OverlayOffsetX, s.OverlayOffsetY);

            UpdateCornerButtons(s.OverlayCorner);

            AutostartToggle.IsChecked = s.AutostartEnabled;
            HighPriorityToggle.IsChecked = s.HighPriorityEnabled;
            MinimizeToTrayToggle.IsChecked = s.MinimizeToTray;

            ThemeLight.IsChecked = s.Theme == AppTheme.Light;
            ThemeDark.IsChecked = s.Theme == AppTheme.Dark;

            SyncPassThroughChecks();
        }

        /// <summary>
        /// Dragging can place the overlay further from a corner than the slider
        /// range allows, so widen it rather than clamp — otherwise touching a
        /// slider afterwards would jump the overlay somewhere else.
        /// </summary>
        private void LoadOffsets(double x, double y)
        {
            OffsetXSlider.Maximum = Math.Max(200, x);
            OffsetXSlider.Value = x;
            OffsetXLabel.Text = $"{(int)x}px";

            OffsetYSlider.Maximum = Math.Max(200, y);
            OffsetYSlider.Value = y;
            OffsetYLabel.Text = $"{(int)y}px";
        }

        private void PositionOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current is not App app) return;

            if (app.IsOverlayPositioning) StopPositioning();
            else
            {
                app.BeginOverlayPositioning();
                PositionOverlayBtn.Content = "Done";
            }
        }

        private void StopPositioning()
        {
            if (Application.Current is App app) app.EndOverlayPositioning();
            PositionOverlayBtn.Content = "Drag to position";
        }

        /// <summary>The overlay was dropped somewhere; mirror it in the controls.</summary>
        private void OnOverlayPositionChanged()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool wasLoading = _loading;
                _loading = true;
                var s = SettingsManager.Current;
                UpdateCornerButtons(s.OverlayCorner);
                LoadOffsets(s.OverlayOffsetX, s.OverlayOffsetY);
                _loading = wasLoading;
            }));
        }

        // -- Event handlers ------------------------------------------------

        private void InputDevice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (InputDeviceCombo.SelectedItem is AudioDevice d)
            {
                SettingsManager.Current.InputDeviceId = d.Id;
                SaveAndApply(devicesChanged: true);
            }
        }

        private void OutputDevice_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (OutputDeviceCombo.SelectedItem is AudioDevice d)
            {
                SettingsManager.Current.OutputDeviceId = d.Id;
                SaveAndApply(devicesChanged: true);
            }
        }

        private void PushToTalk_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool on = PushToTalkToggle.IsChecked == true;
            SettingsManager.Current.PushToTalkEnabled = on;

            // The two hold modes are opposites; arming one disarms the other.
            if (on && SettingsManager.Current.PushToMuteEnabled)
            {
                SettingsManager.Current.PushToMuteEnabled = false;
                _loading = true;
                PushToMuteToggle.IsChecked = false;
                _loading = false;
            }

            SaveAndApply(hotkeysChanged: true);
        }

        private void PushToMute_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool on = PushToMuteToggle.IsChecked == true;
            SettingsManager.Current.PushToMuteEnabled = on;

            if (on && SettingsManager.Current.PushToTalkEnabled)
            {
                SettingsManager.Current.PushToTalkEnabled = false;
                _loading = true;
                PushToTalkToggle.IsChecked = false;
                _loading = false;
            }

            SaveAndApply(hotkeysChanged: true);
        }

        private void ToggleSound_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.ToggleSoundEnabled = ToggleSoundToggle.IsChecked == true;
            SettingsManager.Save();
        }

        private void BrowseMuteSound_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Audio files|*.wav;*.mp3|All files|*.*", Title = "Select mute sound" };
            if (dlg.ShowDialog() == true)
            {
                SettingsManager.Current.CustomMuteSound = dlg.FileName;
                MuteSoundLabel.Text = System.IO.Path.GetFileName(dlg.FileName);
                SettingsManager.Save();
            }
        }

        private void BrowseUnmuteSound_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Audio files|*.wav;*.mp3|All files|*.*", Title = "Select unmute sound" };
            if (dlg.ShowDialog() == true)
            {
                SettingsManager.Current.CustomUnmuteSound = dlg.FileName;
                UnmuteSoundLabel.Text = System.IO.Path.GetFileName(dlg.FileName);
                SettingsManager.Save();
            }
        }

        private void RefreshDevices_Click(object sender, RoutedEventArgs e)
        {
            _loading = true;
            LoadDevices();
            _loading = false;
        }

        // -- Hotkey capture ------------------------------------------------
        // Captured through the input engine rather than WPF key/mouse events,
        // so the chord travels the same decode path that will later match it,
        // and a middle click is swallowed instead of autoscrolling.

        private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
        {
            _activeHotkeyBox = sender as TextBox;
            if (_activeHotkeyBox == null) return;
            _activeHotkeyBox.Text = CapturePrompt;

            // No keyboard hook means no engine capture; fall back to the WPF
            // key handler below.
            if (InputHotkeyEngine.Status.HasFlag(HookStatus.KeyboardFailed)) return;

            var box = _activeHotkeyBox;
            InputHotkeyEngine.BeginCapture(chord =>
                Dispatcher.BeginInvoke(new Action(() => OnChordCaptured(box, chord))));
        }

        private void OnChordCaptured(TextBox box, InputChord? captured)
        {
            if (ReferenceEquals(_activeHotkeyBox, box)) _activeHotkeyBox = null;

            if (captured is not InputChord chord)
            {
                // Cancelled with Escape, clicked away, or timed out.
                box.Text = CurrentHotkeyFor(box);
                Keyboard.ClearFocus();
                return;
            }

            if (chord.IsBlocked())
            {
                box.Text = CurrentHotkeyFor(box);
                Keyboard.ClearFocus();
                MessageBox.Show($"{chord.Format()} cannot be used as a hotkey.",
                    "MuteMaster", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string tag = box.Tag?.ToString() ?? "";
            Keyboard.ClearFocus();

            // Bindings other than mic mute always hide their key, so a bare
            // typing key needs the same confirmation the checkbox gives.
            if (AlwaysSwallows(tag) && !ConfirmSwallow(chord.Format()))
            {
                box.Text = CurrentHotkeyFor(box);
                return;
            }

            box.Text = chord.Format();
            if (!AlwaysSwallows(tag))
            {
                SettingsManager.Current.HotKeyMuteMicPassThrough = !chord.DefaultSwallow();
                SyncPassThroughChecks();
            }
            ApplyHotkeyChange(box, chord.Format());
        }

        /// <summary>
        /// Clicking away without pressing anything used to leave the prompt
        /// text sitting in the box, hiding the hotkey that is actually bound.
        /// </summary>
        private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox box) return;
            InputHotkeyEngine.CancelCapture();
            if (box.Text == CapturePrompt)
                box.Text = CurrentHotkeyFor(box);
            if (ReferenceEquals(_activeHotkeyBox, box))
                _activeHotkeyBox = null;
        }

        /// <summary>Warns before a chord is hidden from every other application.</summary>
        private static bool ConfirmSwallow(string chordText)
        {
            if (!InputChord.TryParse(chordText, out var chord)) return true;
            if (!chord.IsRiskyToSwallow()) return true;

            return MessageBox.Show(
                $"MuteMaster will block {chord.Format()} in every application while it is running." +
                Environment.NewLine + Environment.NewLine + "Continue?",
                "MuteMaster", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }

        private static string CurrentHotkeyFor(TextBox box) => HotkeyTextFor(box.Tag?.ToString() ?? "");

        private static string HotkeyTextFor(string tag) => tag switch
        {
            "HotKeyMuteMic"       => SettingsManager.Current.HotKeyMuteMic,
            "HotKeyMuteOutput"    => SettingsManager.Current.HotKeyMuteOutput,
            "HotKeyToggleOverlay" => SettingsManager.Current.HotKeyToggleOverlay,
            "HotKeyPushToTalk"    => SettingsManager.Current.HotKeyPushToTalk,
            "HotKeyPushToMute"    => SettingsManager.Current.HotKeyPushToMute,
            _ => string.Empty
        };

        /// <summary>
        /// Only the mic mute chord is optional. Every other binding hides its
        /// key from other applications, so a held cough key cannot type.
        /// </summary>
        private static bool AlwaysSwallows(string tag) => tag != "HotKeyMuteMic";

        private void SyncPassThroughChecks()
        {
            bool wasLoading = _loading;
            _loading = true;
            PassThroughMic.IsChecked = SettingsManager.Current.HotKeyMuteMicPassThrough;
            _loading = wasLoading;
        }

        private void PassThrough_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            if (sender is not CheckBox box || box.Tag is not string tag) return;

            bool passThrough = box.IsChecked == true;

            // Hiding a bare printable or navigation key removes it from every
            // application on the machine — exactly the trap that made Ctrl+O
            // and PageUp unusable before.
            if (!passThrough && !ConfirmSwallow(HotkeyTextFor(tag)))
            {
                _loading = true;
                box.IsChecked = true;
                _loading = false;
                return;
            }

            SettingsManager.Current.HotKeyMuteMicPassThrough = passThrough;
            SaveAndApply(hotkeysChanged: true);
        }

        /// <summary>
        /// Fallback used only when the keyboard hook is unavailable, so the
        /// settings screen still works with hotkeys disabled.
        /// </summary>
        private void HotkeyBox_KeyDown(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            if (_activeHotkeyBox == null) return;
            if (!InputHotkeyEngine.Status.HasFlag(HookStatus.KeyboardFailed)) return;

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape)
            {
                _activeHotkeyBox.Text = "";
                ApplyHotkeyChange(_activeHotkeyBox, "");
                _activeHotkeyBox = null;
                return;
            }

            // Ignore lone modifiers
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                    or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;

            var chord = InputChord.FromKey(key, Keyboard.Modifiers);
            if (chord.IsBlocked()) return;

            _activeHotkeyBox.Text = chord.Format();
            ApplyHotkeyChange(_activeHotkeyBox, chord.Format());
            _activeHotkeyBox = null;
            Keyboard.ClearFocus();
        }

        private void ApplyHotkeyChange(TextBox box, string value)
        {
            switch (box.Tag?.ToString() ?? "")
            {
                case "HotKeyMuteMic":
                    SettingsManager.Current.HotKeyMuteMic = value; break;
                case "HotKeyMuteOutput":
                    SettingsManager.Current.HotKeyMuteOutput = value; break;
                case "HotKeyToggleOverlay":
                    SettingsManager.Current.HotKeyToggleOverlay = value; break;
                case "HotKeyPushToTalk":
                    SettingsManager.Current.HotKeyPushToTalk = value; break;
                case "HotKeyPushToMute":
                    SettingsManager.Current.HotKeyPushToMute = value; break;
            }
            SaveAndApply(hotkeysChanged: true);
        }

        // -- Overlay sliders -----------------------------------------------

        private void Size_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlaySize = SizeSlider.Value;
            SizeLabel.Text = ((int)SizeSlider.Value).ToString();
            SaveAndApply(debounceSave: true);
        }

        private void Transparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayTransparency = TransparencySlider.Value / 100.0;
            TransparencyLabel.Text = $"{(int)TransparencySlider.Value}%";
            SaveAndApply(debounceSave: true);
        }

        private void MicUsers_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.MicUsersEnabled = MicUsersToggle.IsChecked == true;
            SaveAndApply();
        }

        private void MuteBorder_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.MuteBorderEnabled = MuteBorderToggle.IsChecked == true;
            SaveAndApply();
        }

        private void BorderThickness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SettingsManager.Current.MuteBorderThickness = (int)BorderThicknessSlider.Value;
            BorderThicknessLabel.Text = $"{(int)BorderThicknessSlider.Value}px";
            SaveAndApply(debounceSave: true);
        }

        private void IconStyle_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            if (IconStyleCombo.SelectedItem is IconStyleOption option)
            {
                SettingsManager.Current.OverlayIconStyle = option.Value;
                SaveAndApply();
            }
        }

        private void OverlayBackground_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayBackgroundEnabled = OverlayBackgroundToggle.IsChecked == true;
            SaveAndApply();
        }

        private void LevelBars_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayLevelBarsEnabled = LevelBarsToggle.IsChecked == true;
            SaveAndApply();
        }

        private void AutoHide_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayAutoHide = AutoHideToggle.IsChecked == true;
            SaveAndApply();
        }

        private void ClickThrough_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayClickThrough = ClickThroughToggle.IsChecked == true;
            SaveAndApply();
        }

        private void FollowMonitor_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayFollowCursorMonitor = FollowMonitorToggle.IsChecked == true;
            SaveAndApply();
        }

        // -- Corner buttons ------------------------------------------------

        private void Corner_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                if (Enum.TryParse<OverlayCorner>(tag, out var corner))
                {
                    SettingsManager.Current.OverlayCorner = corner;
                    UpdateCornerButtons(corner);
                    SaveAndApply();
                }
            }
        }

        private void UpdateCornerButtons(OverlayCorner active)
        {
            CornerTL.Style = active == OverlayCorner.TopLeft ? (Style)Resources["CornerBtnActive"] : (Style)Resources["CornerBtn"];
            CornerTR.Style = active == OverlayCorner.TopRight ? (Style)Resources["CornerBtnActive"] : (Style)Resources["CornerBtn"];
            CornerBL.Style = active == OverlayCorner.BottomLeft ? (Style)Resources["CornerBtnActive"] : (Style)Resources["CornerBtn"];
            CornerBR.Style = active == OverlayCorner.BottomRight ? (Style)Resources["CornerBtnActive"] : (Style)Resources["CornerBtn"];
        }

        private void OffsetX_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayOffsetX = OffsetXSlider.Value;
            OffsetXLabel.Text = $"{(int)OffsetXSlider.Value}px";
            SaveAndApply(debounceSave: true);
        }

        private void OffsetY_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SettingsManager.Current.OverlayOffsetY = OffsetYSlider.Value;
            OffsetYLabel.Text = $"{(int)OffsetYSlider.Value}px";
            SaveAndApply(debounceSave: true);
        }

        // -- System --------------------------------------------------------

        private void Autostart_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool enabled = AutostartToggle.IsChecked == true;
            StartupManager.SetStartup(enabled);

            // Reflect what the registry actually ended up holding.
            bool actual = StartupManager.IsStartupEnabled();
            SettingsManager.Current.AutostartEnabled = actual;
            if (actual != enabled)
            {
                _loading = true;
                AutostartToggle.IsChecked = actual;
                _loading = false;
                MessageBox.Show("Could not update the Windows startup entry.", "MuteMaster",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            SettingsManager.Save();
        }

        private void HighPriority_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool enabled = HighPriorityToggle.IsChecked == true;
            SettingsManager.Current.HighPriorityEnabled = enabled;
            try
            {
                Process.GetCurrentProcess().PriorityClass = enabled
                    ? ProcessPriorityClass.High
                    : ProcessPriorityClass.Normal;
            }
            catch { }
            SettingsManager.Save();
        }

        private void MinimizeToTray_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.MinimizeToTray = MinimizeToTrayToggle.IsChecked == true;
            SettingsManager.Save();
        }

        private void Theme_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            SettingsManager.Current.Theme = ThemeDark.IsChecked == true ? AppTheme.Dark : AppTheme.Light;
            SettingsManager.Save();
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            var s = SettingsManager.Current;
            bool dark = s.Theme == AppTheme.Dark;

            // Window & card backgrounds
            Resources["WindowBg"]   = Brush(dark ? "1E1E1E" : "F2F0EB");
            Resources["CardBg"]     = Brush(dark ? "2A2A2A" : "FFFFFF");
            Resources["TitleBg"]    = Brush(dark ? "252525" : "E8E6E0");

            // Text
            Resources["TextPrimary"]    = Brush(dark ? "F0F0F0" : "2C2C2A");
            Resources["TextSecondary"]  = Brush(dark ? "888888" : "888780");

            // Borders & separators
            Resources["BorderColor"]    = Brush(dark ? "3A3A3A" : "D3D1C7");
            Resources["SepColor"]       = Brush(dark ? "333333" : "EBEBEB");

            // Input controls
            Resources["HotkeyBg"]       = Brush(dark ? "333333" : "F8F7F4");
            Resources["CornerBtnBg"]    = Brush(dark ? "333333" : "F2F0EB");

            // Toggle & slider
            Resources["SliderTrack"]    = Brush(dark ? "555555" : "D3D1C7");
            Resources["ToggleOff"]      = Brush(dark ? "555555" : "B4B2A9");
        }

        private static System.Windows.Media.SolidColorBrush Brush(string hex)
        {
            byte r = Convert.ToByte(hex.Substring(0, 2), 16);
            byte g = Convert.ToByte(hex.Substring(2, 2), 16);
            byte b = Convert.ToByte(hex.Substring(4, 2), 16);
            return new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(r, g, b));
        }

        private void ImportSettings_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "JSON files|*.json|All files|*.*",
                Title = "Import settings"
            };
            if (dlg.ShowDialog() == true)
            {
                if (SettingsManager.ImportFrom(dlg.FileName))
                {
                    _loading = true;
                    LoadSettings();
                    LoadDevices();
                    _loading = false;
                    SaveAndApply(hotkeysChanged: true, devicesChanged: true);
                    MessageBox.Show("Settings imported successfully.", "MuteMaster", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show("Could not import settings. The file may be invalid.", "MuteMaster", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private void ExportSettings_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "JSON files|*.json|All files|*.*",
                FileName = "MuteMaster_settings.json",
                Title = "Export settings"
            };
            if (dlg.ShowDialog() == true)
            {
                if (SettingsManager.ExportTo(dlg.FileName))
                    MessageBox.Show("Settings exported successfully.", "MuteMaster", MessageBoxButton.OK, MessageBoxImage.Information);
                else
                    MessageBox.Show("Could not export settings.", "MuteMaster", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void AboutBtn_Click(object sender, RoutedEventArgs e)
        {
            new AboutWindow { Owner = this }.ShowDialog();
        }

        private void ClearHotkey_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;

            switch (tag)
            {
                case "HotKeyMuteMic":
                    SettingsManager.Current.HotKeyMuteMic = "";
                    HotkeyMicBox.Text = "";
                    break;
                case "HotKeyMuteOutput":
                    SettingsManager.Current.HotKeyMuteOutput = "";
                    HotkeyOutputBox.Text = "";
                    break;
                case "HotKeyToggleOverlay":
                    SettingsManager.Current.HotKeyToggleOverlay = "";
                    HotkeyOverlayBox.Text = "";
                    break;
                case "HotKeyPushToTalk":
                    SettingsManager.Current.HotKeyPushToTalk = "";
                    HotkeyPTTBox.Text = "";
                    break;
                case "HotKeyPushToMute":
                    SettingsManager.Current.HotKeyPushToMute = "";
                    HotkeyPTMBox.Text = "";
                    break;
            }

            _activeHotkeyBox = null;
            SaveAndApply(hotkeysChanged: true);
        }

        // -- Save and notify the rest of the app ---------------------------

        /// <summary>
        /// Only does the expensive work that the change actually needs.
        /// Re-registering hotkeys on every slider tick used to tear down the
        /// push to talk hook (and re-mute the mic) dozens of times per drag.
        /// </summary>
        private void SaveAndApply(bool hotkeysChanged = false, bool devicesChanged = false, bool debounceSave = false)
        {
            if (debounceSave) SettingsManager.SaveDebounced();
            else SettingsManager.Save();

            var app = Application.Current as App;
            if (devicesChanged) app?.ApplyAudioDevices();
            app?.ApplyOverlaySettings();
            if (hotkeysChanged) app?.ReloadHotkeys();
        }
    }
}
