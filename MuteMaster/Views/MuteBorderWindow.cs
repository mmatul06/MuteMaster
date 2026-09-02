using Microsoft.Win32;
using MuteMaster.Core;
using MuteMaster.Models;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MuteMaster.Views
{
    /// <summary>
    /// A screen-edge frame shown while the mic is muted, like the indicator
    /// Teams draws while sharing.
    ///
    /// Rather than a full-screen transparent surface, the middle is carved out
    /// with a window region: the window physically only exists on the frame, so
    /// there is nothing to composite over the desktop and nothing to click
    /// through in the first place.
    ///
    /// Geometry is applied in OnSourceInitialized — after the handle exists but
    /// before the window is painted. Configuring it after Show() briefly
    /// displayed a default-sized solid rectangle before the region was carved.
    /// </summary>
    internal sealed class MuteBorderWindow : Window
    {
        private const int GWL_EXSTYLE       = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE  = 0x08000000;
        private const int WS_EX_TOOLWINDOW  = 0x00000080;

        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOZORDER   = 0x0004;
        private static readonly IntPtr HWND_TOPMOST = new(-1);

        private const int RGN_DIFF = 4;

        /// <summary>Windows 10 2004+; the frame stays visible locally but is absent from captures.</summary>
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const uint WDA_NONE = 0x00000000;

        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
        [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr a, IntPtr b, int mode);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

        private readonly ScreenInfo _screen;
        private readonly int _thicknessDip;
        private readonly bool _hideFromCapture;

        public MuteBorderWindow(ScreenInfo screen, Brush brush, int thicknessDip, bool hideFromCapture)
        {
            _screen = screen;
            _thicknessDip = thicknessDip;
            _hideFromCapture = hideFromCapture;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Title = "MuteMaster Mute Border";
            Background = brush;

            // Placed by SetWindowPos in device pixels, but give WPF matching
            // values so it has nothing of its own to impose on first show.
            double scale = _screen.DpiScale > 0 ? _screen.DpiScale : 1.0;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = _screen.MonitorLeft / scale;
            Top = _screen.MonitorTop / scale;
            Width = _screen.MonitorWidth / scale;
            Height = _screen.MonitorHeight / scale;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyGeometry();
        }

        /// <summary>Re-asserts geometry and z-order; cheap and idempotent.</summary>
        public void Reveal()
        {
            Visibility = Visibility.Visible;
            ApplyGeometry();
        }

        public void Conceal() => Visibility = Visibility.Hidden;

        private void ApplyGeometry()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE,
                style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

            // A shared screen should not show the viewer's own mute frame.
            try { SetWindowDisplayAffinity(hwnd, _hideFromCapture ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE); }
            catch { }

            int w = _screen.MonitorWidth;
            int h = _screen.MonitorHeight;
            try
            {
                SetWindowPos(hwnd, HWND_TOPMOST,
                    _screen.MonitorLeft, _screen.MonitorTop, w, h, SWP_NOACTIVATE);
            }
            catch { }

            double scale = _screen.DpiScale > 0 ? _screen.DpiScale : 1.0;
            ApplyHollowRegion(hwnd, w, h, Math.Max(1, (int)Math.Round(_thicknessDip * scale)));
        }

        private static void ApplyHollowRegion(IntPtr hwnd, int width, int height, int thickness)
        {
            // Never let the frame swallow the whole monitor.
            int t = Math.Min(thickness, Math.Max(1, Math.Min(width, height) / 2 - 1));

            IntPtr outer = IntPtr.Zero, inner = IntPtr.Zero;
            try
            {
                outer = CreateRectRgn(0, 0, width, height);
                inner = CreateRectRgn(t, t, width - t, height - t);
                if (outer == IntPtr.Zero || inner == IntPtr.Zero) return;

                CombineRgn(outer, outer, inner, RGN_DIFF);

                // SetWindowRgn takes ownership of the region it is given.
                if (SetWindowRgn(hwnd, outer, true) != 0) outer = IntPtr.Zero;
            }
            catch { }
            finally
            {
                if (inner != IntPtr.Zero) DeleteObject(inner);
                if (outer != IntPtr.Zero) DeleteObject(outer);
            }
        }
    }

    /// <summary>
    /// Owns one <see cref="MuteBorderWindow"/> per monitor and keeps that set in
    /// step with the mute state, the settings, and the attached displays.
    ///
    /// The windows outlive individual mute toggles and are simply shown and
    /// hidden. Rebuilding them per toggle meant a freshly created window was
    /// briefly visible before its region was carved.
    /// </summary>
    internal sealed class MuteBorderManager : IDisposable
    {
        private readonly List<MuteBorderWindow> _windows = new();
        private DispatcherTimer? _rebuildTimer;
        private bool _muted;
        private bool _disposed;

        // What the current window set was built for, so unrelated settings
        // changes do not tear it down.
        private string _builtColor = string.Empty;
        private int _builtThickness = -1;
        private bool _builtHideFromCapture;
        private int _builtScreenCount = -1;

        public MuteBorderManager()
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        public void SetMuted(bool muted)
        {
            _muted = muted;
            Refresh();
        }

        public void ApplySettings() => Refresh();

        private void Refresh()
        {
            if (_disposed) return;

            var settings = SettingsManager.Current;
            if (!settings.MuteBorderEnabled)
            {
                Teardown();
                return;
            }

            EnsureWindows(settings);

            foreach (var window in _windows)
            {
                if (_muted) window.Reveal();
                else window.Conceal();
            }
        }

        private void EnsureWindows(AppSettings settings)
        {
            var screens = WpfScreen.GetAllScreens();

            bool matches = _windows.Count > 0
                           && _builtScreenCount == screens.Count
                           && _builtThickness == settings.MuteBorderThickness
                           && _builtHideFromCapture == settings.MuteBorderHideFromCapture
                           && _builtColor == settings.MuteBorderColor;
            if (matches) return;

            Teardown();

            var brush = BuildBrush(settings.MuteBorderColor);
            foreach (var screen in screens)
            {
                // Deliberately not shown here: the first Reveal creates the
                // handle, and OnSourceInitialized configures it before paint.
                _windows.Add(new MuteBorderWindow(
                    screen, brush, settings.MuteBorderThickness, settings.MuteBorderHideFromCapture));
            }

            _builtScreenCount = screens.Count;
            _builtThickness = settings.MuteBorderThickness;
            _builtHideFromCapture = settings.MuteBorderHideFromCapture;
            _builtColor = settings.MuteBorderColor;
        }

        private static Brush BuildBrush(string hex)
        {
            try
            {
                var colour = (Color)ColorConverter.ConvertFromString(hex);
                var brush = new SolidColorBrush(colour);
                brush.Freeze();
                return brush;
            }
            catch
            {
                return Brushes.Red;
            }
        }

        private void Teardown()
        {
            foreach (var window in _windows)
            {
                try { window.Close(); } catch { }
            }
            _windows.Clear();

            _builtScreenCount = -1;
            _builtThickness = -1;
            _builtColor = string.Empty;
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            // Monitor changes arrive in bursts and the layout is not final
            // until they settle, so rebuild once afterwards.
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed) return;
                _rebuildTimer?.Stop();
                _rebuildTimer ??= BuildRebuildTimer();
                _rebuildTimer.Start();
            }));
        }

        private DispatcherTimer BuildRebuildTimer()
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(600)
            };
            timer.Tick += (s, e) =>
            {
                _rebuildTimer?.Stop();
                Teardown();
                Refresh();
            };
            return timer;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _rebuildTimer?.Stop();
            _rebuildTimer = null;
            Teardown();
        }
    }
}
