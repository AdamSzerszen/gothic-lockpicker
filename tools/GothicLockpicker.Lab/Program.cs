using System.Diagnostics;
using System.Globalization;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Lab;
using GothicLockpicker.Vision;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Profile;
using GothicLockpicker.Vision.Synthetic;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

return await LabProgram.RunAsync(args);

internal static class LabProgram
{
    private const string Usage = """
        GothicLockpicker.Lab - vision test bench

          detect --image <png|dir> [--profile p.json|synthetic] [--out debug.png|dir] [--dump maskdir]
          detect --live [--process GeForceNOW*|Gothic*] [--profile p.json|synthetic] [--interval 500] [--count N] [--out dir]
          capture --out file.png [--process GeForceNOW*|Gothic*] [--gdi]
          frames --video in.mp4 [--every 0.5] --out dir
          ocr --image <png> [--profile p.json|synthetic] [--full] [--upscale 2]
          ocr --live [--process GeForceNOW*|Gothic*] [--profile p.json|synthetic]
          synth [--plates 5 | --positions 0,5,2,6,1] [--selected 0] [--width 1920] [--height 1080]
                [--scale 1.0] [--keycaps] [--no-hints] [--seed 1] [--noise 4] --out x.png
          watch [--process GeForceNOW*|Gothic*] [--profile p.json|synthetic] [--seconds 30]
          crop --image <png> --rect x,y,w,h --out t.png [--zoom 4] [--nogrid]  (white padding is stripped first; prints the frame size)
          timeline --video <mp4> [--fps 10] [--out timeline.csv] [--debug-dir dir] [--debug-every 2] [--start s] [--end s] [--raw] [--profile p]
          convert --image <png> --out x.jpg [--quality 95] [--height 720]   (white padding stripped; for compact test data)
          digits --image <png> --out dir         (dumps the segmented lockpick-count digits, for templates/digits)
          profile --out vision-profile.json        (writes the built-in default profile)
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var opts = Options.Parse(args.Skip(1));
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "detect" => opts.Has("live") ? await DetectLiveAsync(opts) : Detect(opts),
                "capture" => Capture(opts),
                "frames" => Frames(opts),
                "ocr" => await OcrAsync(opts),
                "synth" => Synth(opts),
                "watch" => await WatchAsync(opts),
                "profile" => WriteProfile(opts),
                "crop" => Crop(opts),
                "probe" => Probe(opts),
                "timeline" => Timeline(opts),
                "digits" => Digits(opts),
                "convert" => Convert(opts),
                _ => Fail($"Unknown command '{args[0]}'.\n{Usage}"),
            };
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Fail($"Error: {ex.Message}");
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    /// <summary>--profile &lt;file.json&gt; | synthetic | (none = default vision-profile.json).</summary>
    private static VisionProfile LoadProfile(Options o)
    {
        var arg = o.Get("profile");
        var p = string.Equals(arg, "synthetic", StringComparison.OrdinalIgnoreCase)
            ? SyntheticLockRenderer.CreateProfile()
            : VisionProfile.Load(arg);
        Console.WriteLine($"Profile: {p.Name} ({arg ?? "default"}), detector {p.Detector}, visibility {p.Visibility.Mode}");
        return p;
    }

    private static ILockDetector CreateDetector(VisionProfile profile) => LockDetectorFactory.Create(profile, ConsoleLog.Factory);

    // ------------------------------------------------------------------ detect

    private static int Detect(Options o)
    {
        var input = o.Require("image");
        var detector = CreateDetector(LoadProfile(o));
        if (detector is RowLockDetector row)
            row.DebugDumpDirectory = o.Get("dump");
        if (detector is PerspectiveLockDetector persp)
        {
            persp.DebugDumpDirectory = o.Get("dump");
            persp.VerboseDiagnostics = o.Has("verbose");
        }
        var files = Directory.Exists(input)
            ? Directory.EnumerateFiles(input).Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f).ToList()
            : [input];
        var outPath = o.Get("out");
        foreach (var file in files)
        {
            using var raw = FileFrameSource.LoadBgr(file);
            using var img = raw is null ? null : ImageUtil.CropWhitePadding(raw);
            if (img is null)
            {
                Console.WriteLine($"{Path.GetFileName(file)}: cannot read");
                continue;
            }

            var sw = Stopwatch.StartNew();
            var r = detector.Detect(img);
            sw.Stop();
            var anchors = new PanelVisibilityChecker(detector.Profile).Score(img);
            Console.WriteLine($"{Path.GetFileName(file)} [{img.Width}x{img.Height}] {sw.ElapsedMilliseconds} ms: {Describe(r)}");
            Console.WriteLine($"    cheap visible={detector.IsPanelVisible(img)} anchors: {string.Join(", ", anchors.Select(a => $"{a.Name}={a.Score:0.00}{(a.Matched ? "*" : "")}"))}");
            if (outPath is not null)
            {
                var target = files.Count > 1 || Directory.Exists(outPath)
                    ? Path.Combine(outPath, Path.GetFileNameWithoutExtension(file) + ".debug.png")
                    : outPath;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
                DetectionOverlay.Draw(img, r);
                Cv2.ImWrite(target, img);
            }
        }

        return 0;
    }

    private static async Task<int> DetectLiveAsync(Options o)
    {
        var window = new ProcessGameWindow(o.Get("process") ?? ProcessGameWindow.DefaultPattern);
        using var source = new WindowCapture(window);
        var detector = CreateDetector(LoadProfile(o));
        var interval = o.GetInt("interval", 500);
        var count = o.GetInt("count", int.MaxValue);
        var outDir = o.Get("out");
        using var cts = ConsoleCancel();
        for (var i = 0; i < count && !cts.IsCancellationRequested; i++)
        {
            using var frame = source.TryCapture();
            if (frame is null)
            {
                Console.WriteLine($"no frame (window {(window.FindWindow() == 0 ? "not found" : "unavailable")})");
            }
            else
            {
                var sw = Stopwatch.StartNew();
                var r = detector.Detect(frame.Image);
                var visible = detector.IsPanelVisible(frame.Image);
                Console.WriteLine($"[{source.Name}] {frame.Width}x{frame.Height} {sw.ElapsedMilliseconds} ms cheap={visible}: {Describe(r)}");
                if (outDir is not null)
                {
                    Directory.CreateDirectory(outDir);
                    DetectionOverlay.Draw(frame.Image, r);
                    Cv2.ImWrite(Path.Combine(outDir, $"live_{i:D4}.png"), frame.Image);
                }
            }

            try
            {
                await Task.Delay(interval, cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return 0;
    }

    // ------------------------------------------------------------------ capture / frames

    private static int Capture(Options o)
    {
        var outPath = o.Require("out");
        var window = new ProcessGameWindow(o.Get("process") ?? ProcessGameWindow.DefaultPattern);
        if (window.FindWindow() == 0)
            return Fail("Window not found.");
        Console.WriteLine($"Window: {window.MatchedProcess}");
        using IFrameSource source = o.Has("gdi")
            ? new GdiWindowCapture(window, ConsoleLog.Factory.CreateLogger<GdiWindowCapture>())
            : new WindowCapture(window, ConsoleLog.Factory.CreateLogger<WindowCapture>());
        var sw = Stopwatch.StartNew();
        using var frame = source.TryCapture();
        if (frame is null)
            return Fail(LabNative.IsIconic(window.FindWindow()) ? "Capture failed: window is minimized." : "Capture failed.");
        Console.WriteLine($"Captured {frame.Width}x{frame.Height} via {source.Name} in {sw.ElapsedMilliseconds} ms");
        // A second capture measures the steady-state cost.
        sw.Restart();
        using (var again = source.TryCapture())
            Console.WriteLine($"Second capture: {(again is null ? "null" : $"{again.Width}x{again.Height}")} in {sw.ElapsedMilliseconds} ms");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        Cv2.ImWrite(outPath, frame.Image);
        Console.WriteLine($"Saved {outPath}");
        return 0;
    }

    private static int Frames(Options o)
    {
        var video = o.Require("video");
        var outDir = o.Require("out");
        var every = o.GetDouble("every", 0.5);
        Directory.CreateDirectory(outDir);
        using var source = new VideoFrameSource(video);
        var n = 0;
        for (var t = 0.0; ; t += every)
        {
            source.PositionMs = t * 1000;
            using var frame = source.TryCapture();
            if (frame is null)
                break;
            var name = Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(video)}_{t.ToString("00000.00", CultureInfo.InvariantCulture)}s.png");
            Cv2.ImWrite(name, frame.Image);
            n++;
        }

        Console.WriteLine($"Wrote {n} frames to {outDir}");
        return 0;
    }

    // ------------------------------------------------------------------ ocr

    private static async Task<int> OcrAsync(Options o)
    {
        var profile = LoadProfile(o);
        if (o.Has("upscale"))
            profile = profile with { Hints = profile.Hints with { Upscale = o.GetDouble("upscale", profile.Hints.Upscale) } };
        IFrameSource source = o.Has("live")
            ? new WindowCapture(new ProcessGameWindow(o.Get("process") ?? ProcessGameWindow.DefaultPattern))
            : new FileFrameSource(o.Require("image"));
        using (source)
        {
            var reader = new KeyHintReader(source, profile, new LabKeyNameResolver());
            using var frame = source.TryCapture();
            if (frame is null)
                return Fail("No frame.");
            Console.WriteLine($"OCR language: {reader.OcrLanguage ?? "(none - install an OCR language pack)"}");
            var sw = Stopwatch.StartNew();
            var lines = await reader.RecognizeLinesAsync(frame.Image, o.Has("full"), CancellationToken.None);
            Console.WriteLine($"OCR ({(o.Has("full") ? "full frame" : "hint ROI")}, {sw.ElapsedMilliseconds} ms):");
            foreach (var l in lines)
                Console.WriteLine($"  | {l}");
            var hints = await reader.ReadFromFrameAsync(frame.Image, CancellationToken.None);
            Console.WriteLine($"Hints (confidence {hints.Confidence:0.00}, complete={hints.IsComplete}):");
            foreach (var (k, v) in hints.Keys.OrderBy(kv => kv.Key))
                Console.WriteLine($"  {k,-11} = {v.DisplayName} (scan 0x{v.ScanCode:X2}{(v.Extended ? " E0" : "")})");
        }

        return 0;
    }

    // ------------------------------------------------------------------ synth / watch / profile

    private static int Synth(Options o)
    {
        var outPath = o.Require("out");
        IReadOnlyList<int> positions;
        if (o.Get("positions") is { } p)
        {
            positions = p.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
        }
        else
        {
            var rnd = new Random(o.GetInt("seed", 1));
            positions = Enumerable.Range(0, o.GetInt("plates", 5)).Select(_ => rnd.Next(LockConstants.HoleCount)).ToList();
        }

        var options = new SyntheticLockOptions
        {
            Width = o.GetInt("width", 1920),
            Height = o.GetInt("height", 1080),
            Positions = positions,
            Selected = o.GetInt("selected", 0),
            UiScaleFactor = o.GetDouble("scale", 1.0),
            KeycapHints = o.Has("keycaps"),
            Hints = o.Has("no-hints") ? null : SyntheticLockOptions.DefaultHints,
            Seed = o.GetInt("seed", 1),
            Noise = o.GetDouble("noise", 4),
        };
        using var mat = SyntheticLockRenderer.Render(options);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        Cv2.ImWrite(outPath, mat);
        Console.WriteLine($"Wrote {outPath}: {options.Width}x{options.Height} positions=[{string.Join(",", positions)}] selected={options.Selected}");
        return 0;
    }

    private static async Task<int> WatchAsync(Options o)
    {
        var window = new ProcessGameWindow(o.Get("process") ?? ProcessGameWindow.DefaultPattern);
        using var source = new WindowCapture(window);
        var settings = new AppSettings();
        using var watcher = new MinigameWatcher(source, CreateDetector(LoadProfile(o)), settings);
        watcher.MinigameAppeared += (_, r) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} APPEARED: {Describe(r)}");
        watcher.MinigameClosed += (_, _) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} CLOSED");
        using var cts = ConsoleCancel();
        watcher.Start();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(o.GetDouble("seconds", 30)), cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        watcher.Stop();
        return 0;
    }

    private static int Crop(Options o)
    {
        using var source = new FileFrameSource(o.Require("image"));
        using var frame = source.TryCapture() ?? throw new InvalidOperationException("Cannot read image.");
        Console.WriteLine($"Frame (padding stripped): {frame.Width}x{frame.Height}");
        if (o.Get("rect") is not { } rectText)
            return 0;
        var v = rectText.Split(',').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        var rect = UiScaler.Clamp(new Rect(v[0], v[1], v[2], v[3]), frame.Width, frame.Height);
        using var sub = new Mat(frame.Image, rect);
        var outPath = o.Require("out");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var zoom = o.GetInt("zoom", 1);
        if (zoom > 1)
        {
            // Magnified view with a grid line every 10 source pixels (for measuring coordinates).
            using var big = new Mat();
            Cv2.Resize(sub, big, new Size(), zoom, zoom, InterpolationFlags.Nearest);
            for (var x = 0; x < rect.Width && !o.Has("nogrid"); x += 10)
                Cv2.Line(big, new Point(x * zoom, 0), new Point(x * zoom, big.Height), new Scalar(0, 255, 0), 1);
            for (var y = 0; y < rect.Height && !o.Has("nogrid"); y += 10)
                Cv2.Line(big, new Point(0, y * zoom), new Point(big.Width, y * zoom), new Scalar(0, 255, 0), 1);
            Cv2.ImWrite(outPath, big);
        }
        else
        {
            Cv2.ImWrite(outPath, sub);
        }

        Console.WriteLine($"Wrote {outPath} ({rect.Width}x{rect.Height}, zoom {zoom})");
        return 0;
    }

    private static int Timeline(Options o)
    {
        var detector = CreateDetector(LoadProfile(o));
        return new TimelineCommand(detector, o.Require("video"), o.GetDouble("fps", 10), o.Get("out"), o.Get("debug-dir"),
            o.GetDouble("debug-every", 2), o.GetDouble("start", 0), o.GetDouble("end", double.MaxValue)) { Raw = o.Has("raw") }.Run();
    }

    private static int Convert(Options o)
    {
        using var source = new FileFrameSource(o.Require("image"));
        using var frame = source.TryCapture() ?? throw new InvalidOperationException("Cannot read image.");
        var outPath = o.Require("out");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        using var img = frame.Image.Clone();
        if (o.Get("height") is not null)
        {
            var h = o.GetInt("height", img.Height);
            Cv2.Resize(img, img, new Size((int)Math.Round(img.Width * (double)h / img.Height), h), 0, 0, InterpolationFlags.Area);
        }

        Cv2.ImWrite(outPath, img, new ImageEncodingParam(ImwriteFlags.JpegQuality, o.GetInt("quality", 95)));
        Console.WriteLine($"Wrote {outPath} ({new FileInfo(outPath).Length / 1024} KB)");
        return 0;
    }

    private static int Digits(Options o)
    {
        using var source = new FileFrameSource(o.Require("image"));
        using var frame = source.TryCapture() ?? throw new InvalidOperationException("Cannot read image.");
        var counter = new LockpickCounter(LoadProfile(o));
        var digits = counter.SegmentDigits(frame.Image);
        var outDir = o.Require("out");
        Directory.CreateDirectory(outDir);
        using (var badge = counter.CropBadge(frame.Image))
        {
            if (badge is not null)
                Cv2.ImWrite(Path.Combine(outDir, "badge.png"), badge);
        }

        for (var i = 0; i < digits.Count; i++)
        {
            Cv2.ImWrite(Path.Combine(outDir, $"digit{i}.png"), digits[i]);
            digits[i].Dispose();
        }

        Console.WriteLine($"{digits.Count} digit(s) written to {outDir}; read value: {counter.Read(frame.Image)?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
        return 0;
    }

    /// <summary>Prints BGR / HSV values of a small grid (tuning colour thresholds).</summary>
    private static int Probe(Options o)
    {
        using var source = new FileFrameSource(o.Require("image"));
        using var frame = source.TryCapture() ?? throw new InvalidOperationException("Cannot read image.");
        var v = o.Require("rect").Split(',').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        var step = o.GetInt("step", 1);
        using var hsv = new Mat();
        Cv2.CvtColor(frame.Image, hsv, ColorConversionCodes.BGR2HSV);
        for (var y = v[1]; y < v[1] + v[3]; y += step)
        {
            var line = new System.Text.StringBuilder($"y{y,4}:");
            for (var x = v[0]; x < v[0] + v[2]; x += step)
            {
                var h = hsv.At<Vec3b>(y, x);
                line.Append($" {h.Item0,3}/{h.Item1,3}/{h.Item2,3}");
            }

            Console.WriteLine(line);
        }

        return 0;
    }

    private static int WriteProfile(Options o)
    {
        var outPath = o.Require("out");
        VisionProfile.LoadEmbeddedDefault().Save(outPath);
        Console.WriteLine($"Wrote {outPath}");
        return 0;
    }

    // ------------------------------------------------------------------ helpers

    private static string Describe(DetectionResult r) => r.MinigameVisible
        ? string.Create(CultureInfo.InvariantCulture, $"VISIBLE plates={r.PlateCount} pos=[{string.Join(",", r.Positions)}] sel={r.SelectedPlate} solved={r.Solved} conf={r.Confidence:0.00} | {r.Diagnostics}")
        : $"NOT VISIBLE | {r.Diagnostics}";

    private static CancellationTokenSource ConsoleCancel()
    {
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        return cts;
    }

    private sealed class Options
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

        public static Options Parse(IEnumerable<string> args)
        {
            var o = new Options();
            string? key = null;
            foreach (var a in args)
            {
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    key = a[2..];
                    o._values[key] = null;
                }
                else if (key is not null)
                {
                    o._values[key] = a;
                    key = null;
                }
                else
                {
                    throw new ArgumentException($"Unexpected argument '{a}'.");
                }
            }

            return o;
        }

        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public string Require(string key) => Get(key) ?? throw new ArgumentException($"Missing --{key}.");

        public int GetInt(string key, int fallback) =>
            Get(key) is { } s ? int.Parse(s, CultureInfo.InvariantCulture) : fallback;

        public double GetDouble(string key, double fallback) =>
            Get(key) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : fallback;
    }
}
