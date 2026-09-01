using MuteMaster.Core;
using MuteMaster.Models;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
        private const uint SWP_NOZORDER   = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private const double FadedOpacity = 0.08;

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private bool _isMuted;
        private bool _initialised;
        private DispatcherTimer? _autoHideTimer;
        private DispatcherTimer? _followCursorTimer;
        private IntPtr _currentMonitor = IntPtr.Zero;

        private float _pendingLevel;
        private int _levelQueued;

        private static readonly Random _rng = new();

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

            _initialised = true;
            SyncLevelMonitoring();
            UpdatePosition();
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
            }));
        }

        private void UpdateMuteVisuals(bool muted)
        {
            MutedCircle.Visibility  = muted ? Visibility.Visible : Visibility.Collapsed;
            ActiveCircle.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
            MutedIcon.Visibility    = muted ? Visibility.Visible : Visibility.Collapsed;
            ActiveIcon.Visibility   = muted ? Visibility.Collapsed : Visibility.Visible;

            // Hide bars when muted
            bool barsVisible = !muted && SettingsManager.Current.OverlayLevelBarsEnabled;
            LevelBarsPanel.Visibility = barsVisible ? Visibility.Visible : Visibility.Collapsed;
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
                    if (!_isMuted) Opacity = FadedOpacity;
                };
                _autoHideTimer.Start();
            }
            // When muted, stay visible at full opacity (no timer needed)
        }

        // -- Apply settings ---------------------------------------------

        public void ApplySettings()
        {
            var s = SettingsManager.Current;

            // Scale icon viewbox and bar heights proportionally
            double scale = s.OverlaySize / 55.0;
            double iconSize = 32 * scale;
            IconViewbox.Width  = iconSize;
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

            // Only keep the faded opacity if auto-hide is on and the mic is live.
            if (!s.OverlayAutoHide || _isMuted)
                Opacity = s.OverlayTransparency;
            else if (Opacity > FadedOpacity)
                Opacity = s.OverlayTransparency;

            ApplyClickThrough();
            Visibility = s.OverlayVisible ? Visibility.Visible : Visibility.Hidden;

            bool barsVisible = !_isMuted && s.OverlayLevelBarsEnabled;
            LevelBarsPanel.Visibility = barsVisible ? Visibility.Visible : Visibility.Collapsed;

            // PTT indicator
            PttIndicator.Visibility = s.PushToTalkEnabled ? Visibility.Visible : Visibility.Collapsed;

            SyncFollowCursorTimer();
            SyncLevelMonitoring();
            UpdatePosition();
        }

        // -- Position ---------------------------------------------------

        /// <summary>
        /// Placed with SetWindowPos in raw device pixels. WPF's Left/Top are
        /// interpreted in the DPI context of the window's current monitor,
        /// which puts the overlay in the wrong place on mixed-DPI desktops.
        /// </summary>
        public void UpdatePosition()
        {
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

            _currentMonitor = screen.Handle;

            // ActualWidth/Height are DPI-independent; convert with the scale of
            // the monitor we are moving to, not the one we are currently on.
            double wDip = ActualWidth  > 0 ? ActualWidth  : 80;
            double hDip = ActualHeight > 0 ? ActualHeight : 52;
            int w = (int)Math.Round(wDip * screen.DpiScale);
            int h = (int)Math.Round(hDip * screen.DpiScale);

            int ox = (int)Math.Round(s.OverlayOffsetX * screen.DpiScale);
            int oy = (int)Math.Round(s.OverlayOffsetY * screen.DpiScale);

            int x, y;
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

            try { SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); }
            catch { }
        }

        /// <summary>
        /// "Follow cursor monitor" has to be polled — there is no notification
        /// for the pointer crossing to another display.
        /// </summary>
        private void SyncFollowCursorTimer()
        {
            bool wanted = SettingsManager.Current.OverlayFollowCursorMonitor && IsOverlayShown;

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

        // -- Click-through ----------------------------------------------

        private void ApplyClickThrough()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            if (SettingsManager.Current.OverlayClickThrough)
                style |= WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            else
                style &= ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);

            SetWindowLong(hwnd, GWL_EXSTYLE, style);
        }

        // -- Visible toggle ---------------------------------------------

        public void SetVisible(bool visible)
        {
            Visibility = visible ? Visibility.Visible : Visibility.Hidden;
            SettingsManager.Current.OverlayVisible = visible;
            SettingsManager.Save();

            SyncFollowCursorTimer();
            SyncLevelMonitoring();
            if (visible) UpdatePosition();
        }

        protected override void OnClosed(EventArgs e)
        {
            _autoHideTimer?.Stop();
            _autoHideTimer = null;
            _followCursorTimer?.Stop();
            _followCursorTimer = null;

            AudioManager.MicMuteChanged  -= OnMicMuteChanged;
            AudioManager.MicLevelChanged -= OnMicLevelChanged;
            AudioManager.StopLevelMonitoring();

            base.OnClosed(e);
        }
    }
}
