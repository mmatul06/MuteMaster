using Microsoft.Win32;
using MuteMaster.Core;
using MuteMaster.Models;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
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

        private bool _positioning;
        private bool _dragging;
        private int _dragCursorX, _dragCursorY;
        private int _dragWindowX, _dragWindowY;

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

            RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            RootBorder.BorderThickness = new Thickness(0.5);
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

            AudioManager.MicMuteChanged  -= OnMicMuteChanged;
            AudioManager.MicLevelChanged -= OnMicLevelChanged;
            AudioManager.StopLevelMonitoring();

            base.OnClosed(e);
        }
    }
}
