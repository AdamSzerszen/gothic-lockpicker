using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace GothicLockpicker.Vision.Ocr;

/// <summary>A recognised word with its bounding box in the OCR'd image.</summary>
public sealed record OcrWord(string Text, Rect2d Bounds);

/// <summary>A recognised line.</summary>
public sealed record OcrLine(IReadOnlyList<OcrWord> Words)
{
    public string Text => string.Join(' ', Words.Select(w => w.Text));
}

/// <summary>Thin wrapper over Windows.Media.Ocr.</summary>
public static class WindowsOcr
{
    /// <summary>Creates an engine for the first available language of <paramref name="languageTags"/>, else the user profile languages, else English. Null if none.</summary>
    public static OcrEngine? CreateEngine(IEnumerable<string>? languageTags = null)
    {
        try
        {
            foreach (var tag in languageTags ?? [])
            {
                if (string.IsNullOrWhiteSpace(tag))
                    continue;
                try
                {
                    var lang = new Language(tag);
                    if (OcrEngine.IsLanguageSupported(lang) && OcrEngine.TryCreateFromLanguage(lang) is { } e)
                        return e;
                }
                catch (Exception)
                {
                    // Invalid tag: try the next one.
                }
            }

            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is not null)
                return engine;
            foreach (var tag in new[] { "en-US", "en-GB", "en" })
            {
                try
                {
                    var lang = new Language(tag);
                    if (OcrEngine.IsLanguageSupported(lang) && OcrEngine.TryCreateFromLanguage(lang) is { } e)
                        return e;
                }
                catch (Exception)
                {
                    // Ignore.
                }
            }

            return OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(e => e is not null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Recognises text in a BGR / gray / BGRA image. Images larger than the engine limit are downscaled (boxes are mapped back).</summary>
    public static async Task<IReadOnlyList<OcrLine>> RecognizeAsync(OcrEngine engine, Mat image, CancellationToken ct)
    {
        using var bgra = new Mat();
        switch (image.Channels())
        {
            case 1:
                Cv2.CvtColor(image, bgra, ColorConversionCodes.GRAY2BGRA);
                break;
            case 3:
                Cv2.CvtColor(image, bgra, ColorConversionCodes.BGR2BGRA);
                break;
            default:
                image.CopyTo(bgra);
                break;
        }

        var max = (double)OcrEngine.MaxImageDimension;
        var scale = 1.0;
        if (bgra.Width > max || bgra.Height > max)
        {
            scale = Math.Min(max / bgra.Width, max / bgra.Height);
            Cv2.Resize(bgra, bgra, new Size(), scale, scale, InterpolationFlags.Area);
        }

        var bytes = new byte[bgra.Width * bgra.Height * 4];
        using (var copy = bgra.IsContinuous() ? null : bgra.Clone())
            System.Runtime.InteropServices.Marshal.Copy((copy ?? bgra).Data, bytes, 0, bytes.Length);
        var buffer = CryptographicBuffer.CreateFromByteArray(bytes);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, bgra.Width, bgra.Height, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
        var lines = new List<OcrLine>();
        foreach (var line in result.Lines)
        {
            var words = line.Words
                .Select(w => new OcrWord(w.Text, new Rect2d(w.BoundingRect.X / scale, w.BoundingRect.Y / scale, w.BoundingRect.Width / scale, w.BoundingRect.Height / scale)))
                .ToList();
            if (words.Count > 0)
                lines.Add(new OcrLine(words));
        }

        return lines;
    }
}
