using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Profile;
using GothicLockpicker.Vision.Synthetic;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

internal static class TestPaths
{
    /// <summary>Repository root (folder with GothicLockpicker.slnx), or null.</summary>
    public static string? RepoRoot { get; } = FindRepoRoot();

    public static string? ScreenshotsDir =>
        RepoRoot is null ? null : Path.Combine(RepoRoot, "testdata", "screenshots");

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GothicLockpicker.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return null;
    }
}

/// <summary>Key-name resolver fake (US layout scan codes) for parser / reader tests.</summary>
internal sealed class FakeKeyNameResolver : IKeyNameResolver
{
    private static readonly Dictionary<string, KeyBinding> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = new("Space", 0x39),
        ["Enter"] = new("Enter", 0x1C),
        ["Tab"] = new("Tab", 0x0F),
        ["Esc"] = new("Esc", 0x01),
        ["Escape"] = new("Esc", 0x01),
        ["Up"] = new("Up Arrow", 0x48, true),
        ["Down"] = new("Down Arrow", 0x50, true),
        ["Left"] = new("Left Arrow", 0x4B, true),
        ["Right"] = new("Right Arrow", 0x4D, true),
        ["↑"] = new("Up Arrow", 0x48, true),
        ["↓"] = new("Down Arrow", 0x50, true),
        ["←"] = new("Left Arrow", 0x4B, true),
        ["→"] = new("Right Arrow", 0x4D, true),
    };

    private static readonly Dictionary<char, ushort> Letters = new()
    {
        ['Q'] = 0x10, ['W'] = 0x11, ['E'] = 0x12, ['R'] = 0x13, ['T'] = 0x14, ['Y'] = 0x15, ['U'] = 0x16, ['I'] = 0x17, ['O'] = 0x18, ['P'] = 0x19,
        ['A'] = 0x1E, ['S'] = 0x1F, ['D'] = 0x20, ['F'] = 0x21, ['G'] = 0x22, ['H'] = 0x23, ['J'] = 0x24, ['K'] = 0x25, ['L'] = 0x26,
        ['Z'] = 0x2C, ['X'] = 0x2D, ['C'] = 0x2E, ['V'] = 0x2F, ['B'] = 0x30, ['N'] = 0x31, ['M'] = 0x32,
    };

    public bool TryResolve(string name, out KeyBinding binding)
    {
        if (Named.TryGetValue(name.Trim(), out var named))
        {
            binding = named;
            return true;
        }

        if (name.Length == 1 && Letters.TryGetValue(char.ToUpperInvariant(name[0]), out var sc))
        {
            binding = new KeyBinding(char.ToUpperInvariant(name[0]).ToString(), sc);
            return true;
        }

        if (name.Length == 1 && char.IsDigit(name[0]))
        {
            binding = new KeyBinding(name, (ushort)(name[0] == '0' ? 0x0B : 0x02 + (name[0] - '1')));
            return true;
        }

        binding = null!;
        return false;
    }

    public static KeyBinding Key(string name) => new FakeKeyNameResolver().TryResolve(name, out var b) ? b : throw new ArgumentException(name);
}

internal static class Synth
{
    public static VisionProfile Profile { get; } = SyntheticLockRenderer.CreateProfile();

    public static Mat Render(int width, int height, int[] positions, int selected, int seed = 1, double scale = 1.0) =>
        SyntheticLockRenderer.Render(new SyntheticLockOptions
        {
            Width = width,
            Height = height,
            Positions = positions,
            Selected = selected,
            Seed = seed,
            UiScaleFactor = scale,
        });

    public static Mat Background(int width = 1920, int height = 1080, int seed = 3) =>
        SyntheticLockRenderer.Render(new SyntheticLockOptions { Width = width, Height = height, Positions = [], Seed = seed });
}
