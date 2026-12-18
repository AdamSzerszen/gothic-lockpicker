using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Synthetic;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

/// <summary>Integration tests over Windows.Media.Ocr; they pass trivially when no OCR language is installed.</summary>
public class KeyHintReaderTests
{
    private static bool OcrAvailable => WindowsOcr.CreateEngine() is not null;

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(1280, 720)]
    public async Task Reads_Synthetic_Plain_Hints(int w, int h)
    {
        if (!OcrAvailable)
            return;
        using var frame = SyntheticLockRenderer.Render(new SyntheticLockOptions { Width = w, Height = h });
        using var source = new InMemoryFrameSource(frame);
        var reader = new KeyHintReader(source, Synth.Profile, new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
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
