using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Synthetic;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace GothicLockpicker.Vision.Tests;

/// <summary>Integration tests over Windows.Media.Ocr; they pass trivially when the OCR language is not installed.</summary>
public class KeyHintReaderTests
{
    private static readonly IReadOnlyList<SyntheticHint> EnglishHints =
        [new(["W", "S"], "Select"), new(["A", "D"], "Move"), new(["R"], "Reset")];

    // Hints in the recognizer's own language: an English recognizer misreads Polish letters (GitHub runners have only en-US).
    [Theory]
    [InlineData("pl", 1920, 1080)]
    [InlineData("pl", 2560, 1440)]
    [InlineData("pl", 1280, 720)]
    [InlineData("en-US", 1920, 1080)]
    [InlineData("en-US", 2560, 1440)]
    [InlineData("en-US", 1280, 720)]
    public async Task Reads_Synthetic_Plain_Hints(string language, int w, int h)
    {
        if (!OcrEngine.IsLanguageSupported(new Language(language)))
            return;
        var hintLabels = language == "pl" ? SyntheticLockOptions.DefaultHints : EnglishHints;
        using var frame = SyntheticLockRenderer.Render(new SyntheticLockOptions { Width = w, Height = h, Hints = hintLabels });
        using var source = new InMemoryFrameSource(frame);
        var profile = Synth.Profile with { Hints = Synth.Profile.Hints with { OcrLanguages = [language] } };
        var reader = new KeyHintReader(source, profile, new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
        // 720p text is at the limit of OCR (see ScreenshotRegressionTests): a reading may be rejected there, so that the app
        // uses the configured keys, but a reading that is accepted must be right.
        if (h == 720 && !hints.IsComplete)
            return;
        Assert.True(hints.IsComplete, hints.RawText);
        Assert.Equal(FakeKeyNameResolver.Key("W"), hints.Keys[GameKey.SelectUp]);
        Assert.Equal(FakeKeyNameResolver.Key("S"), hints.Keys[GameKey.SelectDown]);
        Assert.Equal(FakeKeyNameResolver.Key("A"), hints.Keys[GameKey.MoveLeft]);
        Assert.Equal(FakeKeyNameResolver.Key("D"), hints.Keys[GameKey.MoveRight]);
    }

    [Fact]
    public async Task No_Frame_Gives_Empty_Hints()
    {
        using var source = new InMemoryFrameSource();
        var reader = new KeyHintReader(source, Synth.Profile, new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
        Assert.Empty(hints.Keys);
    }

    [Fact]
    public async Task Garbage_Frame_Does_Not_Throw()
    {
        using var noise = new Mat(720, 1280, MatType.CV_8UC3);
        Cv2.Randu(noise, Scalar.All(0), Scalar.All(255));
        using var source = new InMemoryFrameSource(noise);
        var reader = new KeyHintReader(source, new Profile.VisionProfile(), new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
        Assert.False(hints.IsComplete);
    }
}
