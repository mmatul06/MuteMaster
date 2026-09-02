using Microsoft.Win32;
using MuteMaster.Core;
using MuteMaster.Core.Meetings;
using MuteMaster.Models;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MuteMaster.Views
{
    public partial class OverlayWindow : Window
    {
        private const int GWL_EXSTYLE       = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED     = 0x00080000;
        private const int WS_EX_NOACTIVATE  = 0x08000000;

        private const uint SWP_NOSIZE     = 0x0001;
        private const uint SWP_NOMOVE     = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        private static readonly IntPtr HWND_TOPMOST = new(-1);

        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_SETTINGCHANGE = 0x001A;

        private const double FadedOpacity = 0.08;

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private bool _isMuted;
        private bool _initialised;
        private DispatcherTimer? _autoHideTimer;
        private DispatcherTimer? _followCursorTimer;
        private DispatcherTimer? _repositionTimer;
        private DispatcherTimer? _topmostTimer;
        private HwndSource? _hwndSource;
        private IntPtr _currentMonitor = IntPtr.Zero;

        private float _pendingLevel;
        private int _levelQueued;

        private DispatcherTimer? _hoverTimer;
        private IReadOnlyList<MicUser> _micUsers = Array.Empty<MicUser>();
        private static readonly Dictionary<string, ImageSource?> _iconCache = new();
        private const int MaxMicUserIcons = 3;

        private bool _positioning;
        private bool _dragging;
        private int _dragCursorX, _dragCursorY;
        private int _dragWindowX, _dragWindowY;

        private static readonly Random _rng = new();

        // Mic outline, authored in a 24x24 box and scaled per style.
        private static readonly Geometry MicBody  = Geometry.Parse("M12 3a3 3 0 0 0-3 3v5a3 3 0 0 0 6 0V6a3 3 0 0 0-3-3z");
        private static readonly Geometry MicArc   = Geometry.Parse("M5 11a7 7 0 0 0 14 0");
        private static readonly Geometry MicStand = Geometry.Parse("M12 18v3");
        private static readonly Geometry MicSlash = Geometry.Parse("M4 4 20 20");

        private const double RingMinThickness = 2.0;
        private const double RingMaxThickness = 6.0;

        private Ellipse? _levelRing;

        public OverlayWindow()
        {
            InitializeComponent();
            SizeChanged += (s, e) => UpdatePosition();
        }

        /// <summary>Whether the overlay is currently on screen (ignores auto-hide fade).</summary>
        public bool IsOverlayShown => Visibility == Visibility.Visible;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            _isMuted = AudioManager.IsMicMuted();

            ApplyClickThrough();
            ApplySettings();
            UpdateMuteVisuals(_isMuted);

            AudioManager.MicMuteChanged  += OnMicMuteChanged;
            AudioManager.MicLevelChanged += OnMicLevelChanged;
            MicUsageWatcher.UsersChanged += OnMicUsersChanged;
            _micUsers = MicUsageWatcher.Current;

            // Resolution changes, docking, Win+P and taskbar moves all shift the
            // work area out from under us. Without these the overlay silently
            // ends up off-screen while still reporting itself as visible.
            _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwndSource?.AddHook(WndProc);
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch          += OnSessionSwitch;

            // Topmost can be lost to a full-screen app or an explorer restart.
            _topmostTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(10)
            };
            _topmostTimer.Tick += (s, e) => ReassertTopmost();
            _topmostTimer.Start();

            _initialised = true;
            SyncLevelMonitoring();
            RenderMicUsers();
            UpdatePosition();
        }

        // -- Display / session changes ----------------------------------

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_DISPLAYCHANGE || msg == WM_SETTINGCHANGE)
                ScheduleReposition();
            return IntPtr.Zero;
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleReposition();

        private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
        {
            if (e.Reason is SessionSwitchReason.SessionUnlock
                          or SessionSwitchReason.ConsoleConnect
                          or SessionSwitchReason.RemoteConnect)
                ScheduleReposition();
        }

        /// <summary>
        /// A display change fires several messages and the work area is not
        /// final until they settle, so coalesce and reposition once.
        /// </summary>
        private void ScheduleReposition()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _repositionTimer?.Stop();
                _repositionTimer ??= BuildRepositionTimer();
                _repositionTimer.Start();
            }));
        }

        private DispatcherTimer BuildRepositionTimer()
        {
            var t = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(600)
            };
            t.Tick += (s, e) =>
            {
                _repositionTimer?.Stop();
                UpdatePosition();
                ReassertTopmost();
            };
            return t;
        }

        private void ReassertTopmost()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            try { SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
            catch { }
        }

        // -- Mute state -------------------------------------------------

        private void OnMicMuteChanged(bool muted)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _isMuted = muted;
                UpdateMuteVisuals(muted);
                HandleAutoHide(muted);
                SyncLevelMonitoring();
                RenderMicUsers();
            }));
        }

        private void UpdateMuteVisuals(bool muted)
        {
            RebuildIcon();

            var s = SettingsManager.Current;
            // Bars are hidden when muted, and permanently when the ring style is
            // showing the level itself.
            bool barsVisible = !muted
                               && s.OverlayLevelBarsEnabled
                               && s.OverlayIconStyle != OverlayIconStyle.Ring;
            LevelBarsPanel.Visibility = barsVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        // -- Icon styles ------------------------------------------------

        private void RebuildIcon()
        {
            _levelRing = null;
            IconViewbox.Child = BuildIcon(SettingsManager.Current.OverlayIconStyle, _isMuted);
        }

        private static SolidColorBrush Col(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Each style is authored 32 units tall; the Viewbox scales it to the
        /// configured size and widths differ, so the label style can be wider.
        /// </summary>
        private FrameworkElement BuildIcon(OverlayIconStyle style, bool muted)
        {
            Brush accent = Col(muted ? "#E24B4A" : "#1D9E75");
            Brush tint   = Col(muted ? "#33E24B4A" : "#331D9E75");
            Brush onFill = Col(muted ? "#2B0B0B" : "#04241B");

            switch (style)
            {
                case OverlayIconStyle.Glyph:
                    return Host(MicGlyph(accent, 1.9, muted, true, 28));

                case OverlayIconStyle.Badge:
                    return Host(new Border
                    {
                        Width = 26,
                        Height = 26,
                        CornerRadius = new CornerRadius(7),
                        Background = accent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = MicGlyph(onFill, 2.2, muted, false, 17)
                    });

                case OverlayIconStyle.Dot:
                    return Host(new Ellipse
                    {
                        Width = 14,
                        Height = 14,
                        Fill = accent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });

                case OverlayIconStyle.Ring:
                {
                    _levelRing = new Ellipse
                    {
                        Width = 28,
                        Height = 28,
                        Stroke = accent,
                        StrokeThickness = RingMinThickness,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var ring = new Grid { Width = 32, Height = 32 };
                    ring.Children.Add(_levelRing);
                    ring.Children.Add(MicGlyph(accent, 2.3, muted, false, 13));
                    return ring;
                }

                case OverlayIconStyle.Label:
                    return Host(new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Background = muted ? accent : tint,
                        Padding = new Thickness(9, 4, 9, 4),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = muted ? "MUTED" : "LIVE",
                            FontSize = 11,
                            FontWeight = FontWeights.Medium,
                            Foreground = muted ? onFill : accent
                        }
                    }, fixedWidth: false);

                case OverlayIconStyle.Classic:
                default:
                {
                    var classic = new Grid { Width = 32, Height = 32 };
                    classic.Children.Add(new Ellipse { Fill = tint });
                    classic.Children.Add(MicGlyph(accent, 1.9, muted, true, 18));
                    return classic;
                }
            }
        }

        private static Grid Host(UIElement child, bool fixedWidth = true)
        {
            var grid = new Grid { Height = 32 };
            if (fixedWidth) grid.Width = 32;
            grid.Children.Add(child);
            return grid;
        }

        private static FrameworkElement MicGlyph(Brush stroke, double thickness,
                                                 bool slash, bool stand, double size)
        {
            var canvas = new Canvas { Width = 24, Height = 24 };

            void Add(Geometry geometry) => canvas.Children.Add(new Path
            {
                Data = geometry,
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            });

            Add(MicBody);
            Add(MicArc);
            if (stand) Add(MicStand);
            if (slash) Add(MicSlash);

            return new Viewbox
            {
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = canvas
            };
        }

        // -- Level bars -------------------------------------------------

        private void OnMicLevelChanged(float level)
        {
            _pendingLevel = level;

            // Coalesce: the level ticks at 20fps from a timer thread and must
            // never queue up behind a busy UI thread.
            if (Interlocked.CompareExchange(ref _levelQueued, 1, 0) != 0) return;

            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                Interlocked.Exchange(ref _levelQueued, 0);
                RenderLevel(_pendingLevel);
            }));
        }

        private void RenderLevel(float level)
        {
            if (_isMuted || !SettingsManager.Current.OverlayLevelBarsEnabled) return;

            double strength = Math.Min(1, Math.Pow(Math.Max(0, level), 0.3));

            // The ring style carries the level itself instead of the bars.
            if (_levelRing != null)
            {
                _levelRing.StrokeThickness =
                    RingMinThickness + (RingMaxThickness - RingMinThickness) * strength;
                return;
            }

            double amp = Math.Pow(Math.Max(0, level), 0.3) * 22;
            double noise = level > 0.005 ? (_rng.NextDouble() * 5 - 1) : 0;

            Bar1.Height = Math.Max(3, amp * 0.75 + noise);
            Bar2.Height = Math.Max(3, amp * 1.00 + noise);
            Bar3.Height = Math.Max(3, amp * 0.88 + noise);
            Bar4.Height = Math.Max(3, amp * 1.00 + noise);
            Bar5.Height = Math.Max(3, amp * 0.80 + noise);
        }

        /// <summary>
        /// Capture is expensive and makes Windows report the mic as in use, so
        /// it only runs while the bars can actually be seen.
        /// </summary>
        private void SyncLevelMonitoring()
        {
            if (!_initialised) return;
            var s = SettingsManager.Current;
            AudioManager.SetLevelMonitoring(IsOverlayShown && s.OverlayLevelBarsEnabled && !_isMuted);
        }

        // -- Auto-hide --------------------------------------------------

        private void HandleAutoHide(bool muted)
        {
            _autoHideTimer?.Stop();
            _autoHideTimer = null;

            if (!SettingsManager.Current.OverlayAutoHide)
            {
                Opacity = SettingsManager.Current.OverlayTransparency;
                return;
            }

            // Always show at full opacity immediately on any mute toggle
            Opacity = SettingsManager.Current.OverlayTransparency;

            if (!muted)
            {
                // Schedule fade after 2s when mic becomes active (unmuted)
                _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _autoHideTimer.Tick += (s, e) =>
                {
                    _autoHideTimer?.Stop();
                    _autoHideTimer = null;
                    if (!_isMuted && !HasMicUsers) Opacity = FadedOpacity;
                };
                _autoHideTimer.Start();
            }
            // When muted, stay visible at full opacity (no timer needed)
        }

        // -- Apps using the mic -----------------------------------------

        private bool HasMicUsers => SettingsManager.Current.MicUsersEnabled && _micUsers.Count > 0;

        private void OnMicUsersChanged(IReadOnlyList<MicUser> users)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _micUsers = users;
                RenderMicUsers();
            }));
        }

        private void RenderMicUsers()
        {
            if (!_initialised) return;

            MicUserIcons.Children.Clear();
            MicUsersList.Children.Clear();

            if (!HasMicUsers)
            {
                MicUsersPanel.Visibility = Visibility.Collapsed;
                MicUsersPopup.IsOpen = false;
                SyncHoverTimer();
                UpdatePosition();
                return;
            }

            int shown = Math.Min(MaxMicUserIcons, _micUsers.Count);
            for (int i = 0; i < shown; i++)
                MicUserIcons.Children.Add(BuildIcon(_micUsers[i], 16));

            int extra = _micUsers.Count - shown;
            MicUserOverflow.Text = extra > 0 ? $"+{extra}" : string.Empty;
            MicUserOverflow.Visibility = extra > 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var user in _micUsers)
                MicUsersList.Children.Add(BuildListRow(user));

            // Dimmed while muted: those apps still hold the device open, they
            // are simply not receiving anything.
            MicUserIcons.Opacity = _isMuted ? 0.45 : 1.0;
            MicUsersPanel.Visibility = Visibility.Visible;

            // An app grabbing the mic is worth surfacing even if we had faded.
            if (SettingsManager.Current.OverlayAutoHide && Opacity <= FadedOpacity)
                Opacity = SettingsManager.Current.OverlayTransparency;

            SyncHoverTimer();
            UpdatePosition();
        }

        private static UIElement BuildIcon(MicUser user, double size)
        {
            var image = LoadIcon(user.ExecutablePath);
            if (image != null)
            {
                return new Image
                {
                    Source = image,
                    Width = size,
                    Height = size,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    SnapsToDevicePixels = true
                };
            }

            // No extractable icon (a packaged app, or no read access) — fall
            // back to an initial so the row still says how many are listening.
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x41)),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = string.IsNullOrEmpty(user.DisplayName) ? "?" : user.DisplayName.Substring(0, 1).ToUpperInvariant(),
                    FontSize = size * 0.62,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private static UIElement BuildListRow(MicUser user)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 0, 2)
            };
            row.Children.Add(BuildIcon(user, 14));
            row.Children.Add(new TextBlock
            {
                Text = user.DisplayName,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0)
            });
            return row;
        }

        private static ImageSource? LoadIcon(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            lock (_iconCache)
            {
                if (_iconCache.TryGetValue(path, out var cached)) return cached;
            }

            ImageSource? source = null;
            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon != null)
                {
                    source = Imaging.CreateBitmapSourceFromHIcon(
                        icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                }
            }
            catch { }

            lock (_iconCache)
            {
                if (_iconCache.Count > 64) _iconCache.Clear();
                _iconCache[path] = source;
            }
            return source;
        }

        /// <summary>
        /// The overlay is click-through, so WPF never receives mouse enter or
        /// leave. Hover is detected by comparing the cursor against the window
        /// rectangle instead, and only while there is something to reveal.
        /// </summary>
        private void SyncHoverTimer()
        {
            bool wanted = HasMicUsers && IsOverlayShown && !_positioning;

            if (!wanted)
            {
                _hoverTimer?.Stop();
                _hoverTimer = null;
                MicUsersPopup.IsOpen = false;
                return;
            }

            if (_hoverTimer != null) return;

            _hoverTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _hoverTimer.Tick += (s, e) => UpdateHover();
            _hoverTimer.Start();
        }

        private void UpdateHover()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            bool over = false;

            if (hwnd != IntPtr.Zero
                && WpfScreen.TryGetCursorPos(out int cx, out int cy)
                && GetWindowRect(hwnd, out RECT r))
            {
                over = cx >= r.Left && cx < r.Right && cy >= r.Top && cy < r.Bottom;
            }

            if (MicUsersPopup.IsOpen != over) MicUsersPopup.IsOpen = over;
        }

        // -- Apply settings ---------------------------------------------

        public void ApplySettings()
        {
            var s = SettingsManager.Current;

            // Scale icon viewbox and bar heights proportionally
            double scale = s.OverlaySize / 55.0;
            double iconSize = 32 * scale;
            // Width is left to the Viewbox: the label style is wider than tall.
            IconViewbox.Width  = double.NaN;
            IconViewbox.Height = iconSize;

            // Scale bar dimensions
            double barW = Math.Max(2, 3 * scale);
            double barR = barW / 2;
            foreach (var bar in new[] { Bar1, Bar2, Bar3, Bar4, Bar5 })
            {
                bar.Width   = barW;
                bar.RadiusX = barR;
                bar.RadiusY = barR;
            }
            LevelBarsPanel.Margin = new Thickness(Math.Max(4, 8 * scale), 0, 0, 2);

            if (!s.OverlayAutoHide)
            {
                // A fade armed before auto-hide was switched off would still
                // tick and blank the overlay with auto-hide showing as off.
                _autoHideTimer?.Stop();
                _autoHideTimer = null;
                Opacity = s.OverlayTransparency;
            }
            else if (_isMuted || Opacity > FadedOpacity)
            {
                Opacity = s.OverlayTransparency;
            }

            ApplyBackdrop();

            ApplyClickThrough();
            Visibility = s.OverlayVisible ? Visibility.Visible : Visibility.Hidden;

            UpdateMuteVisuals(_isMuted);

            // PTT indicator
            PttIndicator.Visibility = s.PushToTalkEnabled ? Visibility.Visible : Visibility.Collapsed;

            SyncFollowCursorTimer();
            SyncLevelMonitoring();
            RenderMicUsers();
            UpdatePosition();
        }

        /// <summary>
        /// Shows or hides the dark pill behind the indicator. Hidden still
        /// means a Transparent brush rather than null: a null Background does
        /// not hit-test, which would break drag positioning and the hover
        /// check behind the mic-user list.
        /// </summary>
        private void ApplyBackdrop()
        {
            // Drag mode paints its own highlight; leave it be.
            if (_positioning) return;

            bool show = SettingsManager.Current.OverlayBackgroundEnabled;

            RootBorder.Background = show
                ? new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18))
                : Brushes.Transparent;
            RootBorder.BorderBrush = show
                ? new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF))
                : Brushes.Transparent;
            RootBorder.BorderThickness = new Thickness(0.5);
        }

        // -- Position ---------------------------------------------------

        /// <summary>
        /// Placed with SetWindowPos in raw device pixels. WPF's Left/Top are
        /// interpreted in the DPI context of the window's current monitor,
        /// which puts the overlay in the wrong place on mixed-DPI desktops.
        /// </summary>
        public void UpdatePosition()
        {
            // While the user is dragging, they decide where it goes.
            if (_positioning) return;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var s = SettingsManager.Current;

            // Make sure ActualWidth/Height reflect the current content — the
            // size changes whenever OverlaySize or the bars are toggled.
            UpdateLayout();

            ScreenInfo? screen = s.OverlayFollowCursorMonitor
                ? WpfScreen.GetScreenFromCursor()
                : WpfScreen.GetPrimaryScreen();
            screen ??= WpfScreen.GetScreenFromWindow(hwnd);
            if (screen == null) return;

            double wDip = ActualWidth  > 0 ? ActualWidth  : 80;
            double hDip = ActualHeight > 0 ? ActualHeight : 52;

            if (!TryPlaceOn(screen, s, wDip, hDip, out int x, out int y, out int w, out int h))
            {
                // The target monitor is gone or the corner now falls outside
                // every display. Fall back to the primary screen rather than
                // leaving the overlay stranded where nobody can see it.
                var primary = WpfScreen.GetPrimaryScreen();
                if (primary == null) return;
                if (!TryPlaceOn(primary, s, wDip, hDip, out x, out y, out w, out h))
                    return;
                screen = primary;
            }

            _currentMonitor = screen.Handle;

            // Re-assert topmost on every move: z-order can be lost to a
            // full-screen app or an explorer restart.
            try { SetWindowPos(hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE); }
            catch { }
        }

        /// <summary>
        /// Computes the corner position on <paramref name="screen"/> in device
        /// pixels. Returns false when the result lands on no monitor at all.
        /// </summary>
        private static bool TryPlaceOn(ScreenInfo screen, AppSettings s, double wDip, double hDip,
                                       out int x, out int y, out int w, out int h)
        {
            // ActualWidth/Height are DPI-independent; convert with the scale of
            // the monitor we are moving to, not the one we are currently on.
            w = (int)Math.Round(wDip * screen.DpiScale);
            h = (int)Math.Round(hDip * screen.DpiScale);

            int ox = (int)Math.Round(s.OverlayOffsetX * screen.DpiScale);
            int oy = (int)Math.Round(s.OverlayOffsetY * screen.DpiScale);

            switch (s.OverlayCorner)
            {
                case OverlayCorner.TopRight:
                    x = screen.WorkRight - w - ox; y = screen.WorkTop + oy; break;
                case OverlayCorner.BottomLeft:
                    x = screen.WorkLeft + ox; y = screen.WorkBottom - h - oy; break;
                case OverlayCorner.BottomRight:
                    x = screen.WorkRight - w - ox; y = screen.WorkBottom - h - oy; break;
                case OverlayCorner.TopLeft:
                default:
                    x = screen.WorkLeft + ox; y = screen.WorkTop + oy; break;
            }

            return WpfScreen.IsRectOnAnyMonitor(x, y, w, h);
        }

        /// <summary>
        /// "Follow cursor monitor" has to be polled — there is no notification
        /// for the pointer crossing to another display.
        /// </summary>
        private void SyncFollowCursorTimer()
        {
            bool wanted = SettingsManager.Current.OverlayFollowCursorMonitor
                          && IsOverlayShown && !_positioning;

            if (!wanted)
            {
                _followCursorTimer?.Stop();
                _followCursorTimer = null;
                return;
            }

            if (_followCursorTimer != null) return;

            _followCursorTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _followCursorTimer.Tick += (s, e) =>
            {
                var screen = WpfScreen.GetScreenFromCursor();
                if (screen != null && screen.Handle != _currentMonitor)
                    UpdatePosition();
            };
            _followCursorTimer.Start();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            UpdatePosition();
        }

        // -- Drag to position -------------------------------------------

        /// <summary>Raised after a drag settles on a new corner and offset.</summary>
        public event Action? PositionCommitted;

        public bool IsPositioning => _positioning;

        /// <summary>
        /// Makes the overlay draggable: click-through comes off so it can be
        /// grabbed, and automatic repositioning stands down so it does not
        /// fight the drag.
        /// </summary>
        public void BeginPositioning()
        {
            if (_positioning) return;
            _positioning = true;

            Visibility = Visibility.Visible;
            Opacity = 1.0;
            RootBorder.Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18));
            RootBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0x1D, 0x9E, 0x75));
            RootBorder.BorderThickness = new Thickness(1.5);
            Cursor = Cursors.SizeAll;

            ApplyClickThrough();
            SyncFollowCursorTimer();
        }

        public void EndPositioning()
        {
            if (!_positioning) return;
            _positioning = false;
            _dragging = false;
            ReleaseMouseCapture();

            Cursor = Cursors.Arrow;

            ApplySettings();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (!_positioning) return;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (!WpfScreen.TryGetCursorPos(out int cx, out int cy)) return;
            if (!GetWindowRect(hwnd, out RECT r)) return;

            _dragCursorX = cx; _dragCursorY = cy;
            _dragWindowX = r.Left; _dragWindowY = r.Top;
            _dragging = true;
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (!WpfScreen.TryGetCursorPos(out int cx, out int cy)) return;

            // Cursor and window rect are both raw device pixels, so the drag
            // stays correct across monitors with different scaling.
            int x = _dragWindowX + (cx - _dragCursorX);
            int y = _dragWindowY + (cy - _dragCursorY);
            try { SetWindowPos(hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE); }
            catch { }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_dragging) return;

            _dragging = false;
            ReleaseMouseCapture();
            CommitDraggedPosition();
            e.Handled = true;
        }

        /// <summary>
        /// Converts the dropped position back into a corner plus offset, so the
        /// stored settings stay the single source of truth and the overlay keeps
        /// behaving sensibly when the work area or monitor changes.
        /// </summary>
        private void CommitDraggedPosition()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (!GetWindowRect(hwnd, out RECT r)) return;

            var screen = WpfScreen.GetScreenFromWindow(hwnd);
            if (screen == null) return;

            var placement = OverlayPlacer.SnapToNearestCorner(
                r.Left, r.Top, r.Right, r.Bottom,
                screen.WorkLeft, screen.WorkTop, screen.WorkRight, screen.WorkBottom,
                screen.DpiScale);

            var s = SettingsManager.Current;
            s.OverlayCorner  = placement.Corner;
            s.OverlayOffsetX = placement.OffsetX;
            s.OverlayOffsetY = placement.OffsetY;

            SettingsManager.Save();
            PositionCommitted?.Invoke();
        }

        // -- Click-through ----------------------------------------------

        private void ApplyClickThrough()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int style = GetWindowLong(hwnd, GWL_EXSTYLE);

            // Positioning mode must be grabbable regardless of the setting.
            if (SettingsManager.Current.OverlayClickThrough && !_positioning)
                style |= WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            else
                style &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);

            SetWindowLong(hwnd, GWL_EXSTYLE, style);
        }

        // -- Visible toggle ---------------------------------------------

        /// <summary>
        /// Shows or hides the overlay. <paramref name="persist"/> is false for
        /// hotkey toggles: a global hotkey can be pressed accidentally (or be
        /// claimed from another app entirely), and writing that to disk left
        /// the overlay hidden across restarts with no obvious cause.
        /// </summary>
        public void SetVisible(bool visible, bool persist = true)
        {
            Visibility = visible ? Visibility.Visible : Visibility.Hidden;

            if (persist)
            {
                SettingsManager.Current.OverlayVisible = visible;
                SettingsManager.Save();
            }

            SyncFollowCursorTimer();
            SyncLevelMonitoring();
            if (visible)
            {
                UpdatePosition();
                ReassertTopmost();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _autoHideTimer?.Stop();
            _autoHideTimer = null;
            _followCursorTimer?.Stop();
            _followCursorTimer = null;
            _repositionTimer?.Stop();
            _repositionTimer = null;
            _topmostTimer?.Stop();
            _topmostTimer = null;

            // SystemEvents holds static handlers — leaking these keeps the
            // window alive for the life of the process.
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch          -= OnSessionSwitch;
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;

            _hoverTimer?.Stop();
            _hoverTimer = null;
            MicUsageWatcher.UsersChanged -= OnMicUsersChanged;

            AudioManager.MicMuteChanged  -= OnMicMuteChanged;
            AudioManager.MicLevelChanged -= OnMicLevelChanged;
            AudioManager.StopLevelMonitoring();

            base.OnClosed(e);
        }
    }
}
