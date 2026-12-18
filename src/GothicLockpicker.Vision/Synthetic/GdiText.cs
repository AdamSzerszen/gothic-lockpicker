using OpenCvSharp;
using static GothicLockpicker.Vision.Capture.NativeMethods;

namespace GothicLockpicker.Vision.Synthetic;

/// <summary>Unicode, anti-aliased text rendering into a BGR Mat via GDI (OpenCV's Hershey fonts lack Polish/German glyphs).</summary>
public static class GdiText
{
    private const int FW_NORMAL = 400;
    private const int FW_BOLD = 700;
    private const uint DEFAULT_CHARSET = 1;
    private const uint ANTIALIASED_QUALITY = 4;

    /// <summary>Measures text size in pixels.</summary>
    public static Size Measure(string text, int heightPx, bool bold = false, string font = "Segoe UI")
    {
        if (string.IsNullOrEmpty(text) || heightPx <= 0)
            return new Size(0, 0);
        var dc = CreateCompatibleDC(0);
        var hFont = CreateFont(-heightPx, 0, 0, 0, bold ? FW_BOLD : FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, ANTIALIASED_QUALITY, 0, font);
        var old = SelectObject(dc, hFont);
        try
        {
            return GetTextExtentPoint32(dc, text, text.Length, out var size) ? new Size(size.cx, size.cy) : new Size(0, 0);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(hFont);
            DeleteDC(dc);
        }
    }

    /// <summary>Draws <paramref name="text"/> with its top-left corner at <paramref name="topLeft"/>. Returns the text size.</summary>
    public static Size Draw(Mat bgr, string text, Point topLeft, int heightPx, Scalar color, bool bold = false, string font = "Segoe UI")
    {
        var size = Measure(text, heightPx, bold, font);
        if (size.Width <= 0 || size.Height <= 0)
            return size;

        var region = new Rect(topLeft.X, topLeft.Y, size.Width, size.Height);
        var clipped = Profile.UiScaler.Clamp(region, bgr.Width, bgr.Height);
        if (clipped.Width <= 0 || clipped.Height <= 0)
            return size;

        nint dc = 0, hFont = 0, bmp = 0, oldBmp = 0, oldFont = 0;
        try
        {
            dc = CreateCompatibleDC(0);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = clipped.Width,
                biHeight = -clipped.Height,
                biPlanes = 1,
                biBitCount = 32,
            };
            bmp = CreateDIBSection(dc, ref bmi, 0, out var bits, 0, 0);
            if (bmp == 0 || bits == 0)
                return size;
            oldBmp = SelectObject(dc, bmp);
            hFont = CreateFont(-heightPx, 0, 0, 0, bold ? FW_BOLD : FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, ANTIALIASED_QUALITY, 0, font);
            oldFont = SelectObject(dc, hFont);

            using var sub = new Mat(bgr, clipped);
            using var dib = Mat.FromPixelData(clipped.Height, clipped.Width, MatType.CV_8UC4, bits, clipped.Width * 4);
            Cv2.CvtColor(sub, dib, ColorConversionCodes.BGR2BGRA);
            SetBkMode(dc, TRANSPARENT);
            // COLORREF is 0x00BBGGRR; Scalar is (B, G, R).
            var colorRef = (uint)color.Val2 & 0xFF | ((uint)color.Val1 & 0xFF) << 8 | ((uint)color.Val0 & 0xFF) << 16;
            SetTextColor(dc, colorRef);
            TextOut(dc, region.X - clipped.X, region.Y - clipped.Y, text, text.Length);
            GdiFlush();
            Cv2.CvtColor(dib, sub, ColorConversionCodes.BGRA2BGR);
            return size;
        }
        finally
        {
            if (oldFont != 0)
                SelectObject(dc, oldFont);
            if (oldBmp != 0)
                SelectObject(dc, oldBmp);
            if (hFont != 0)
                DeleteObject(hFont);
            if (bmp != 0)
                DeleteObject(bmp);
            if (dc != 0)
                DeleteDC(dc);
        }
    }
}
