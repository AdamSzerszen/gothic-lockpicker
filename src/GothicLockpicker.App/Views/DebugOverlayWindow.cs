using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using GothicLockpicker.App.Native;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.App.Views;

/// <summary>
/// Transparent, topmost, click-through window over the game's client area drawing the detection geometry.
/// Never activates (WS_EX_NOACTIVATE, ShowActivated = false), so it cannot steal focus from the game.
/// Positioned in physical pixels with SetWindowPos; content is scaled from frame pixels to the window size.
/// </summary>
public sealed class DebugOverlayWindow : Window
{
    private readonly OverlayCanvas _canvas = new();
    private nint _hwnd;
    private (int X, int Y, int W, int H) _lastRect;

    public DebugOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        Title = "GothicLockpicker overlay";
        Width = 100;
        Height = 100;
        Left = -32000;
        Top = -32000;
        Content = _canvas;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        ex |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW
              | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, ex);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WM_MOUSEACTIVATE:
                handled = true;
                return NativeMethods.MA_NOACTIVATE;
            case NativeMethods.WM_NCHITTEST:
                handled = true;
                return NativeMethods.HTTRANSPARENT;
        }
        return 0;
    }

    /// <summary>Moves the overlay over the given screen rectangle (physical pixels).</summary>
    public void PlaceOver(int x, int y, int width, int height)
    {
        if (_hwnd == 0) return;
        var rect = (x, y, width, height);
        if (rect == _lastRect) return;
        _lastRect = rect;
        NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, x, y, width, height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_SHOWWINDOW);
    }

    public void ResetPlacement() => _lastRect = default;

    public void SetResult(DetectionResult? result, string? status)
    {
        _canvas.Result = result;
        _canvas.Status = status;
        _canvas.InvalidateVisual();
    }

    /// <summary>Renders the detection in frame coordinates scaled to the element size.</summary>
    private sealed class OverlayCanvas : FrameworkElement
    {
        private static readonly Pen FramePen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 200, 0)), 1));
        private static readonly Pen PanelPen = Freeze(new Pen(Brushes.Cyan, 2));
        private static readonly Pen PlatePen = Freeze(new Pen(Brushes.LimeGreen, 1.5));
        private static readonly Pen SelectedPen = Freeze(new Pen(Brushes.Magenta, 3));
        private static readonly Pen HolePen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 200, 0)), 1));
        private static readonly Pen CenterPen = Freeze(new Pen(Brushes.Yellow, 1.5));
        private static readonly Brush PinBrush = Freeze(new SolidColorBrush(Color.FromArgb(150, 255, 40, 40)));
        private static readonly Brush TextBack = Freeze(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)));
        private static readonly Typeface Face = new("Consolas");

        public DetectionResult? Result { get; set; }
        public string? Status { get; set; }

        private static T Freeze<T>(T f) where T : Freezable
        {
            f.Freeze();
            return f;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            dc.DrawRectangle(null, FramePen, new Rect(0.5, 0.5, w - 1, h - 1));
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            var r = Result;
            var text = Status ?? "GothicLockpicker debug overlay";
            if (r is not null)
            {
                text += r.MinigameVisible
                    ? string.Create(CultureInfo.InvariantCulture, $" | plates={r.PlateCount} pos=[{string.Join(",", r.Positions)}] sel={r.SelectedPlate} picks={r.LockpicksRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?"} conf={r.Confidence:0.00}")
                    : " | not visible";
            }

            if (r is { MinigameVisible: true, FrameWidth: > 0, FrameHeight: > 0 })
            {
                var sx = w / r.FrameWidth;
                var sy = h / r.FrameHeight;
                Rect Map(PixelRect p) => new(p.X * sx, p.Y * sy, p.Width * sx, p.Height * sy);

                if (r.PanelBounds is { } pb) dc.DrawRectangle(null, PanelPen, Map(pb));
                if (r.Plates is { } plates)
                {
                    for (var i = 0; i < plates.Count; i++)
                    {
                        var plate = plates[i];
                        var bounds = Map(plate.Bounds);
                        dc.DrawRectangle(null, i == r.SelectedPlate ? SelectedPen : PlatePen, bounds);
                        var pos = i < r.Positions.Count ? r.Positions[i] : -1;
                        for (var k = 0; k < plate.Holes.Count; k++)
                        {
                            var hole = Map(plate.Holes[k]);
                            if (k == pos) dc.DrawEllipse(PinBrush, null, new Point(hole.X + hole.Width / 2, hole.Y + hole.Height / 2), hole.Width / 2, hole.Height / 2);
                            dc.DrawRectangle(null, k == LockConstants.Center ? CenterPen : HolePen, hole);
                        }
                        var label = new FormattedText($"{i + 1}: {pos}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 13, Brushes.White, dpi);
                        var at = new Point(bounds.Right + 6, bounds.Top + (bounds.Height - label.Height) / 2);
                        dc.DrawRectangle(TextBack, null, new Rect(at, new Size(label.Width + 4, label.Height)));
                        dc.DrawText(label, new Point(at.X + 2, at.Y));
                    }
                }
            }

            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, 13, Brushes.White, dpi);
            dc.DrawRectangle(TextBack, null, new Rect(4, 4, ft.Width + 8, ft.Height + 4));
            dc.DrawText(ft, new Point(8, 6));
        }
    }
}
