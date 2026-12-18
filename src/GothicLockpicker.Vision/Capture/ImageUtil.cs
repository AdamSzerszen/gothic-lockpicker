using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

public static class ImageUtil
{
    /// <summary>
    /// Bounding box of the content when the image has uniform near-white padding at the bottom / right
    /// (quirk of some screenshot tools, e.g. a 1917x4000 PNG holding a 1917x1078 frame). Returns the full rect if none.
    /// </summary>
    public static Rect ContentBounds(Mat bgr, byte whiteLevel = 250)
    {
        if (bgr.Empty())
            return default;
        using var gray = new Mat();
        if (bgr.Channels() == 1)
            bgr.CopyTo(gray);
        else
            Cv2.CvtColor(bgr, gray, bgr.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        using var notWhite = new Mat();
        Cv2.Threshold(gray, notWhite, whiteLevel - 1, 255, ThresholdTypes.BinaryInv);
        using var rows = new Mat();
        using var cols = new Mat();
        Cv2.Reduce(notWhite, rows, ReduceDimension.Column, ReduceTypes.Max, MatType.CV_8U); // one value per row
        Cv2.Reduce(notWhite, cols, ReduceDimension.Row, ReduceTypes.Max, MatType.CV_8U); // one value per column
        var h = LastNonZero(rows, rows.Rows, true) + 1;
        var w = LastNonZero(cols, cols.Cols, false) + 1;
        if (h <= 0 || w <= 0)
            return new Rect(0, 0, bgr.Width, bgr.Height);
        // Ignore thin white borders: only real padding (>= 8 px) is removed.
        if (bgr.Height - h < 8)
            h = bgr.Height;
        if (bgr.Width - w < 8)
            w = bgr.Width;
        return new Rect(0, 0, w, h);
    }

    private static int LastNonZero(Mat vector, int length, bool isColumn)
    {
        for (var i = length - 1; i >= 0; i--)
        {
            if ((isColumn ? vector.At<byte>(i, 0) : vector.At<byte>(0, i)) != 0)
                return i;
        }

        return -1;
    }

    /// <summary>Returns a copy without white bottom/right padding (or the image itself, cloned, if there is none).</summary>
    public static Mat CropWhitePadding(Mat bgr)
    {
        var r = ContentBounds(bgr);
        if (r.Width <= 0 || r.Height <= 0)
            return bgr.Clone();
        using var sub = new Mat(bgr, r);
        return sub.Clone();
    }
}
