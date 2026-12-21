using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Ether.Services;

namespace Ether.Views;

// Reader and examples keep their native, resizable caption. Scale only if the
// original minimum size would put controls outside the work area.
internal static class ToolWindowLayout
{
    internal static void Attach(Window window, FrameworkElement body)
    {
        var minimum = new Size(window.MinWidth, window.MinHeight);
        HwndSource? source = null;
        void Fit()
        {
            if (source == null || window.WindowState == WindowState.Minimized) return;
            var handle = source.Handle;
            var display = Win32Interop.DisplayOf(handle);
            FitContent(window, body, minimum, new Size(display.WidthDip, display.HeightDip));
            if (window.WindowState != WindowState.Normal || !window.IsVisible ||
                !Win32Interop.GetWindowRect(handle, out var rect)) return;
            var point = display.Fit(rect.Left, rect.Top, display.Pixels(window.Width), display.Pixels(window.Height));
            if (point.X != rect.Left || point.Y != rect.Top)
                Win32Interop.SetPixelBounds(handle, point.X, point.Y);
        }

        nint OnMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
        {
            const int displayChanged = 0x007E, exitSizeMove = 0x0232;
            if (message is displayChanged or exitSizeMove)
                window.Dispatcher.InvokeAsync(Fit, DispatcherPriority.Loaded);
            return 0;
        }

        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            Win32Interop.ApplyChromeTheme(handle);
            source = HwndSource.FromHwnd(handle);
            source?.AddHook(OnMessage);
            Fit();
        };
        window.Loaded += (_, _) => Fit();
        window.DpiChanged += (_, _) => window.Dispatcher.InvokeAsync(Fit, DispatcherPriority.Loaded);
        window.Closed += (_, _) =>
        {
            if (source is { IsDisposed: false }) source.RemoveHook(OnMessage);
            source = null;
        };
    }

    internal static void FitContent(Window window, FrameworkElement body, Size minimum, Size work)
    {
        if (work.Width <= 0 || work.Height <= 0) return;
        var edge = SystemParameters.WindowNonClientFrameThickness;
        double Ratio(double available, double baseline, double frame) =>
            (available - frame) / Math.Max(1, baseline - frame);
        double scale = Math.Clamp(Math.Min(
            Ratio(work.Width, minimum.Width, edge.Left + edge.Right),
            Ratio(work.Height, minimum.Height, edge.Top + edge.Bottom)), .5, 1);
        if (Math.Abs(body.LayoutTransform.Value.M11 - scale) > .0001)
        {
            body.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
            TextOptions.SetTextFormattingMode(body, scale < 1 ? TextFormattingMode.Ideal : TextFormattingMode.Display);
        }
        window.MinWidth = Math.Min(minimum.Width, work.Width);
        window.MinHeight = Math.Min(minimum.Height, work.Height);
        if (window.WindowState != WindowState.Normal) return;
        window.Width = Math.Clamp(window.Width, window.MinWidth, work.Width);
        window.Height = Math.Clamp(window.Height, window.MinHeight, work.Height);
    }
}
