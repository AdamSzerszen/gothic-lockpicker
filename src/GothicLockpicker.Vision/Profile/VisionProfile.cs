using System.Text.Json;
using System.Text.Json.Serialization;

namespace GothicLockpicker.Vision.Profile;

/// <summary>Horizontal anchoring of a UI element when the frame aspect ratio differs from the reference (16:9).</summary>
public enum HorizontalAnchor
{
    Left,
    Center,
    Right,
}

/// <summary>Vertical anchoring of a UI element. UE UMG scales with height, so for the reference aspect both are equivalent.</summary>
public enum VerticalAnchor
{
    Top,
    Center,
    Bottom,
}

/// <summary>How dark hole candidates are extracted.</summary>
public enum HoleMethod
{
    /// <summary>Threshold (black-hat AND absolute darkness), then contours filtered by circularity.</summary>
    Contours,
    /// <summary>OpenCV HoughCircles on the blurred gray image.</summary>
    Hough,
}

/// <summary>Rectangle in reference-resolution pixels (ReferenceWidth x ReferenceHeight, normally 1920x1080).</summary>
public sealed record RefRect
{
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public HorizontalAnchor HAnchor { get; init; } = HorizontalAnchor.Center;
    public VerticalAnchor VAnchor { get; init; } = VerticalAnchor.Center;

    public RefRect() { }

    public RefRect(double x, double y, double width, double height,
        HorizontalAnchor hAnchor = HorizontalAnchor.Center, VerticalAnchor vAnchor = VerticalAnchor.Center)
    {
        X = x; Y = y; Width = width; Height = height; HAnchor = hAnchor; VAnchor = vAnchor;
    }
}

/// <summary>One HSV range in OpenCV units: H 0..180, S 0..255, V 0..255. If HMin &gt; HMax the hue range wraps around 180.</summary>
public sealed record HsvRange
{
    public int HMin { get; init; }
    public int HMax { get; init; } = 180;
    public int SMin { get; init; }
    public int SMax { get; init; } = 255;
    public int VMin { get; init; }
    public int VMax { get; init; } = 255;

    public HsvRange() { }

    public HsvRange(int hMin, int hMax, int sMin, int sMax, int vMin, int vMax)
    {
        HMin = hMin; HMax = hMax; SMin = sMin; SMax = sMax; VMin = vMin; VMax = vMax;
    }
}

public sealed record PanelSettings
{
    /// <summary>Search region of the panel (generous). Everything outside is ignored on the fast path.</summary>
    public RefRect Roi { get; init; } = new(1300, 240, 600, 550);
    /// <summary>Optional template image (relative to the profile directory) of a distinctive panel part; null = use the ROI only.</summary>
    public string? TemplateFile { get; init; }
    /// <summary>Minimum normalised correlation for a template hit.</summary>
    public double TemplateThreshold { get; init; } = 0.7;
    /// <summary>Reference pixels added around a template hit to form the search ROI.</summary>
    public double TemplatePadding { get; init; } = 300;
    /// <summary>If nothing is found in the ROI, search the whole frame (slower).</summary>
    public bool FullFrameFallback { get; init; } = true;
    /// <summary>Extra UI scale factors tried when nominal scale (frameHeight/ReferenceHeight) fails.</summary>
    public double[] ScaleSearch { get; init; } = [0.85, 1.18, 0.7, 1.4];
}

public sealed record HoleSettings
{
    public HoleMethod Method { get; init; } = HoleMethod.Contours;
    /// <summary>Hole radius limits in reference pixels.</summary>
    public double MinRadius { get; init; } = 6;
    public double MaxRadius { get; init; } = 28;
    /// <summary>Hole pixels must have V (brightness) at most this value. 255 disables.</summary>
    public int MaxValue { get; init; } = 90;
    /// <summary>Black-hat (local darkness) threshold; 0 disables the black-hat test.</summary>
    public int BlackHatThreshold { get; init; } = 25;
    /// <summary>Black-hat structuring element size in reference pixels (must exceed the hole diameter).</summary>
    public double BlackHatKernel { get; init; } = 61;
    /// <summary>4*pi*Area/Perimeter^2 lower bound.</summary>
    public double MinCircularity { get; init; } = 0.7;
    /// <summary>Contour area / enclosing circle area lower bound.</summary>
    public double MinFillRatio { get; init; } = 0.6;
    /// <summary>Hough: Canny high threshold (param1) and accumulator threshold (param2).</summary>
    public double HoughParam1 { get; init; } = 100;
    public double HoughParam2 { get; init; } = 18;
}

public sealed record RowSettings
{
    /// <summary>Holes whose centres differ in Y by less than this many hole radii belong to one row.</summary>
    public double RowYToleranceFactor { get; init; } = 0.8;
    /// <summary>Allowed deviation of hole spacing, as a fraction of the spacing.</summary>
    public double SpacingTolerance { get; init; } = 0.22;
    /// <summary>Minimum detected holes (plus pin) per row to accept it as a plate.</summary>
    public int MinHolesPerRow { get; init; } = 4;
    /// <summary>Hole spacing limits in reference pixels.</summary>
    public double MinSpacing { get; init; } = 20;
    public double MaxSpacing { get; init; } = 120;
    /// <summary>Accepted number of plates.</summary>
    public int MinPlates { get; init; } = 3;
    public int MaxPlates { get; init; } = 8;
    /// <summary>Half height of a plate row as a fraction of the hole spacing (for geometry / selection measurement).</summary>
    public double PlateHalfHeightFactor { get; init; } = 0.45;
    /// <summary>Plate bounds extend this many hole spacings beyond the outer holes.</summary>
    public double PlateSideMarginFactor { get; init; } = 0.75;
}

public sealed record PinSettings
{
    /// <summary>Copper / gold pin (not centered).</summary>
    public HsvRange[] Normal { get; init; } =
    [
        new HsvRange(8, 35, 90, 255, 90, 255),
    ];
    /// <summary>Red pin (popped up in the center hole).</summary>
    public HsvRange[] Centered { get; init; } =
    [
        new HsvRange(0, 6, 120, 255, 80, 255),
        new HsvRange(170, 180, 120, 255, 80, 255),
    ];
    /// <summary>Minimum blob area of a pin in reference pixels^2.</summary>
    public double MinArea { get; init; } = 120;
    /// <summary>Maximum blob area of a pin in reference pixels^2 (rejects large copper decorations).</summary>
    public double MaxArea { get; init; } = 4000;
    /// <summary>Max distance of the pin centre from the nearest hole column, as a fraction of hole spacing.</summary>
    public double MaxColumnDistance { get; init; } = 0.45;
}

public sealed record SelectionSettings
{
    public HsvRange[] Highlight { get; init; } =
    [
        new HsvRange(95, 130, 100, 255, 80, 255),
    ];
    /// <summary>Minimum fraction of highlight pixels inside the (expanded) plate bounds.</summary>
    public double MinRatio { get; init; } = 0.02;
    /// <summary>The best plate must have at least this multiple of the runner-up's ratio.</summary>
    public double MinMargin { get; init; } = 1.5;
    /// <summary>Plate bounds are expanded by this many hole spacings when measuring the highlight.</summary>
    public double ExpandFactor { get; init; } = 0.2;
}

public sealed record SolvedSettings
{
    /// <summary>Solved requires every pin at the center position.</summary>
    public bool RequireAllCentered { get; init; } = true;
    /// <summary>Solved additionally requires every pin to be red.</summary>
    public bool RequireAllRed { get; init; } = true;
}

/// <summary>How the cheap "is the minigame on screen" check works.</summary>
public enum VisibilityMode
{
    /// <summary>Fixed 2D UI elements found by template matching (<see cref="VisibilitySettings.Anchors"/>).</summary>
    Anchors,
    /// <summary>Rows of holes found by the row detector (synthetic / flat 2D layouts).</summary>
    Rows,
    /// <summary>Either of the above.</summary>
    Any,
}

/// <summary>A fixed 2D UI element of the minigame screen, found by normalised template matching inside <see cref="Roi"/>.</summary>
public sealed record UiAnchor
{
    public string Name { get; init; } = string.Empty;
    /// <summary>Template image (relative to the profile directory), cut from a reference-resolution (1080p) frame.</summary>
    public string TemplateFile { get; init; } = string.Empty;
    /// <summary>Search region (template position plus a margin).</summary>
    public RefRect Roi { get; init; } = new();
    /// <summary>Minimum TM_CCOEFF_NORMED score.</summary>
    public double Threshold { get; init; } = 0.6;

    public UiAnchor() { }

    public UiAnchor(string name, string templateFile, RefRect roi, double threshold)
    {
        Name = name; TemplateFile = templateFile; Roi = roi; Threshold = threshold;
    }
}

public sealed record VisibilitySettings
{
    public VisibilityMode Mode { get; init; } = VisibilityMode.Anchors;
    /// <summary>Anchors mode: fixed UI elements of the lockpicking screen.</summary>
    public UiAnchor[] Anchors { get; init; } =
    [
        new UiAnchor("title-ornament", "templates/ui/title-ornament.png", new RefRect(1330, 100, 440, 110), 0.6),
        new UiAnchor("lockpick-icon", "templates/ui/lockpick-icon.png", new RefRect(1460, 710, 170, 170), 0.6),
        new UiAnchor("esc-keycap", "templates/ui/esc-keycap.png", new RefRect(1390, 945, 100, 95), 0.6),
    ];
    /// <summary>Anchors mode: how many anchors must match.</summary>
    public int MinAnchors { get; init; } = 2;
    /// <summary>
    /// Anchors mode: matched region contrast (std-dev) relative to the template; lower = screen fading in/out → not visible.
    /// </summary>
    public double MinContrast { get; init; } = 0.7;
    /// <summary>Rows mode: processing scale relative to the reference resolution.</summary>
    public double WorkScale { get; init; } = 0.5;
    /// <summary>Rows mode: minimum plates (rows of holes) for "visible".</summary>
    public int MinPlates { get; init; } = 3;
}

/// <summary>
/// Video content rectangle inside the captured client area (streaming clients such as GeForce NOW letterbox /
/// pillarbox the 16:9 stream with black bars). All UI geometry is relative to the content rectangle.
/// </summary>
public sealed record ContentRectSettings
{
    public bool Enabled { get; init; } = true;
    /// <summary>Columns / rows whose brightest (blurred) pixel is at most this value are black bars.</summary>
    public int BlackThreshold { get; init; } = 14;
    /// <summary>Re-detect the rectangle after this many seconds (and on every frame size change).</summary>
    public double RedetectSeconds { get; init; } = 5;
    /// <summary>Aspect of the stream; a detection close to the centred rectangle of this aspect snaps to it. 0 = no snapping.</summary>
    public double ExpectedAspect { get; init; } = 16.0 / 9.0;
    /// <summary>Snap tolerance as a fraction of the frame size.</summary>
    public double SnapTolerance { get; init; } = 0.02;
}

/// <summary>
/// Gothic 1 Remake 3D lock model: plates stacked front (lower-left) to back, each plate's top bar runs from upper-left
/// to lower-right with 7 holes; pins are fixed in screen space and the bars slide under them.
/// </summary>
public sealed record PerspectiveSettings
{
    /// <summary>Region containing all bars and pins.</summary>
    public RefRect MechanismRoi { get; init; } = new(1330, 250, 560, 520);
    /// <summary>Processing pixels per reference pixel (holes are small: ~12x9 ref px).</summary>
    public double WorkScale { get; init; } = 2.0;
    /// <summary>Brass pin body / cap.</summary>
    public HsvRange[] PinColors { get; init; } = [new HsvRange(10, 28, 50, 255, 55, 255)];
    /// <summary>Red cap of a centered pin.</summary>
    public HsvRange[] RedCapColors { get; init; } = [new HsvRange(0, 11, 90, 255, 60, 255), new HsvRange(170, 180, 90, 255, 60, 255)];
    /// <summary>Pin blob area limits (reference px^2).</summary>
    public double PinMinArea { get; init; } = 20;
    public double PinMaxArea { get; init; } = 500;
    /// <summary>Pins of the stacked plates form one evenly spaced row: tolerance (ref px) of a pin's place in that row.</summary>
    public double PinChainTolerance { get; init; } = 10;
    /// <summary>Distance (ref px) between the pins of neighbouring plates, and its relative tolerance.</summary>
    public double PinSpacing { get; init; } = 36;
    public double PinSpacingTolerance { get; init; } = 0.3;
    /// <summary>Blobs paler than this fraction of the pins' median saturation are rust, not pins.</summary>
    public double PinMinRelativeSaturation { get; init; } = 0.8;
    /// <summary>Fraction of red pixels in a pin blob for "red cap".</summary>
    public double RedCapFraction { get; init; } = 0.12;
    /// <summary>Hole blobs: black-hat (local darkness) kernel (ref px), threshold, max brightness, area limits (ref px^2), max elongation.</summary>
    public double HoleBlackHatKernel { get; init; } = 15;
    public int HoleBlackHatThreshold { get; init; } = 22;
    public int HoleMaxValue { get; init; } = 120;
    public double HoleMinArea { get; init; } = 12;
    public double HoleMaxArea { get; init; } = 260;
    public double HoleMaxAspect { get; init; } = 3.0;
    /// <summary>Bar axis direction (degrees below horizontal, image y down) and the search range around it.</summary>
    public double AxisAngleDeg { get; init; } = 30;
    public double AxisAngleRange { get; init; } = 12;
    /// <summary>Hole pitch along the bar (ref px) and accepted relative deviation.</summary>
    public double HolePitch { get; init; } = 24;
    public double HolePitchTolerance { get; init; } = 0.3;
    /// <summary>Perpendicular distance (ref px) of holes from the pin's bar line: first pass (from the pin) / final pass.</summary>
    public double PinLineTolerance { get; init; } = 10;
    public double LineTolerance { get; init; } = 4;
    /// <summary>Accepted plate (pin) count.</summary>
    public int MinPlates { get; init; } = 3;
    public int MaxPlates { get; init; } = 8;
    /// <summary>Selected bar = highest mean (B - R) of its metal; must exceed the runner-up by this margin.</summary>
    public double SelectionMinMargin { get; init; } = 4;
    /// <summary>Lockpick count badge (dark digits on a light box).</summary>
    public RefRect LockpickBadgeRoi { get; init; } = new(1550, 800, 42, 42);
    /// <summary>Digit templates folder (files 0.png .. 9.png); unknown digits fall back to OCR.</summary>
    public string? DigitTemplatesFolder { get; init; } = "templates/digits";
    public double DigitTemplateThreshold { get; init; } = 0.8;
}

/// <summary>Maps text found in the control hints to a role.</summary>
public enum HintRole
{
    /// <summary>Pair of keys: first = SelectUp, second = SelectDown.</summary>
    Select,
    /// <summary>Pair of keys: first = MoveLeft, second = MoveRight.</summary>
    Move,
    Reset,
    Up,
    Down,
    Left,
    Right,
    /// <summary>Known hint words that are not ours (exit, use...); they consume their keys.</summary>
    Ignore,
}

public sealed record HintKeyword
{
    public HintRole Role { get; init; }
    /// <summary>Words or short phrases (case / diacritics insensitive).</summary>
    public string[] Words { get; init; } = [];

    public HintKeyword() { }

    public HintKeyword(HintRole role, params string[] words)
    {
        Role = role; Words = words;
    }
}

public sealed record HintSettings
{
    /// <summary>Region with the control hints.</summary>
    public RefRect Roi { get; init; } = new(1400, 865, 300, 155);
    /// <summary>When the ROI yields nothing useful, OCR the whole frame.</summary>
    public bool FullFrameFallback { get; init; } = true;
    /// <summary>Upscale factor applied to the ROI (after normalising to reference scale) before OCR.</summary>
    public double Upscale { get; init; } = 2.0;
    /// <summary>Invert the image before OCR (light text on dark background becomes dark on light).</summary>
    public bool Invert { get; init; } = true;
    /// <summary>OCR language tags tried first (e.g. "pl", "en-US"); empty = user profile languages, then English.</summary>
    public string[] OcrLanguages { get; init; } = [];
    /// <summary>Optional keycap templates folder (relative to profile dir), files named after the key, e.g. W.png.</summary>
    public string? KeyTemplatesFolder { get; init; } = "templates/keys";
    public double KeyTemplateThreshold { get; init; } = 0.8;
    public HintKeyword[] Keywords { get; init; } = DefaultKeywords();

    public static HintKeyword[] DefaultKeywords() =>
    [
        // Gothic 1 Remake (PL): "[A][D] Ruch w lewo/prawo", "[W][S] Ruch w dół/górę", "[ESC] Anuluj", "[R] Reset".
        new(HintRole.Select, "ruch w dół", "ruch w górę", "ruch w dol", "ruch w gore", "w dół/górę",
            "select", "choose", "pick plate", "change plate", "switch", "move up/down", "move down/up",
            "wybierz", "wybór", "wybor", "zmień", "zmien", "płytka", "plytka",
            "wählen", "auswählen", "wechseln"),
        new(HintRole.Move, "ruch w lewo", "ruch w prawo", "move left/right",
            "move", "slide", "shift", "rotate", "turn",
            "przesuń", "przesun", "przesuwaj", "obróć", "obroc",
            "bewegen", "verschieben", "drehen"),
        new(HintRole.Reset, "reset", "restart", "zresetuj", "resetuj", "od nowa",
            "zurücksetzen", "neustart"),
        new(HintRole.Up, "up", "góra", "gora", "górę", "gore", "w górę", "w gore", "do góry", "hoch", "oben", "nach oben"),
        new(HintRole.Down, "down", "dół", "dol", "w dół", "w dol", "na dół", "runter", "unten", "nach unten"),
        new(HintRole.Left, "left", "lewo", "w lewo", "links", "nach links"),
        new(HintRole.Right, "right", "prawo", "w prawo", "rechts", "nach rechts"),
        new(HintRole.Ignore, "anuluj", "exit", "quit", "back", "cancel", "close", "leave", "use",
            "wyjdź", "wyjdz", "wyjście", "wyjscie", "zamknij", "wróć", "wroc", "powrót", "powrot", "użyj", "uzyj",
            "beenden", "verlassen", "zurück", "abbrechen", "schließen", "benutzen"),
    ];
}

/// <summary>
/// All tunables of the vision pipeline. Loaded from vision-profile.json (JSON with // comments allowed).
/// Geometry is expressed in reference pixels (ReferenceWidth x ReferenceHeight, 1920x1080 by default) and is
/// scaled by frameHeight / ReferenceHeight (UE UMG "shortest side" DPI rule) and anchored horizontally.
/// </summary>
public sealed record VisionProfile
{
    public const string DefaultFileName = "vision-profile.json";

    /// <summary>Free text, shown in logs.</summary>
    public string Name { get; init; } = "gothic-remake-1080p";
    /// <summary>Lock-state detector implementation: "Row" (generic flat rows of holes) or "Perspective" (3D lock model).
    /// Unknown / not yet available names fall back to "Row". See <c>LockDetectorFactory</c>.</summary>
    public string Detector { get; init; } = "Perspective";
    public double ReferenceWidth { get; init; } = 1920;
    public double ReferenceHeight { get; init; } = 1080;
    public ContentRectSettings Content { get; init; } = new();
    public PanelSettings Panel { get; init; } = new();
    public HoleSettings Holes { get; init; } = new();
    public RowSettings Rows { get; init; } = new();
    public PerspectiveSettings Perspective { get; init; } = new();
    public PinSettings Pins { get; init; } = new();
    public SelectionSettings Selection { get; init; } = new();
    public SolvedSettings Solved { get; init; } = new();
    public VisibilitySettings Visibility { get; init; } = new();
    public HintSettings Hints { get; init; } = new();

    /// <summary>Directory the profile was loaded from (template paths are relative to it). Not serialised.</summary>
    [JsonIgnore]
    public string? BaseDirectory { get; init; }

    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var o = new JsonSerializerOptions
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    /// <summary>Resolves a path relative to <see cref="BaseDirectory"/> (or the app directory).</summary>
    public string? ResolvePath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return null;
        if (Path.IsPathRooted(relative))
            return relative;
        return Path.GetFullPath(Path.Combine(BaseDirectory ?? AppContext.BaseDirectory, relative));
    }

    public static VisionProfile FromJson(string json, string? baseDirectory = null)
    {
        var p = JsonSerializer.Deserialize<VisionProfile>(json, JsonOptions)
                ?? throw new InvalidDataException("Vision profile JSON is empty.");
        return p with { BaseDirectory = baseDirectory };
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public void Save(string path) => File.WriteAllText(path, ToJson());

    public static VisionProfile LoadFile(string path)
    {
        var full = Path.GetFullPath(path);
        return FromJson(File.ReadAllText(full), Path.GetDirectoryName(full));
    }

    /// <summary>
    /// Loads <paramref name="customPath"/> if given; otherwise vision-profile.json next to the executable;
    /// otherwise the embedded default. Never returns null; throws only for an explicitly given, invalid custom file.
    /// </summary>
    public static VisionProfile Load(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
            return LoadFile(customPath);

        var local = Path.Combine(AppContext.BaseDirectory, DefaultFileName);
        if (File.Exists(local))
        {
            try
            {
                return LoadFile(local);
            }
            catch (Exception)
            {
                // Corrupted local copy: fall through to the embedded default.
            }
        }

        return LoadEmbeddedDefault();
    }

    /// <summary>The default profile shipped inside the assembly (identical to the copied vision-profile.json).</summary>
    public static VisionProfile LoadEmbeddedDefault()
    {
        var asm = typeof(VisionProfile).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(DefaultFileName, StringComparison.OrdinalIgnoreCase));
        if (name is null)
            return new VisionProfile { BaseDirectory = AppContext.BaseDirectory };
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return FromJson(reader.ReadToEnd(), AppContext.BaseDirectory);
    }
}
