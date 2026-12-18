using System.Diagnostics;
using System.Globalization;
using System.Text;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Detection;
using OpenCvSharp;

namespace GothicLockpicker.Lab;

/// <summary>
/// Runs the detector over a video (sequential decoding, sampled at --fps) and prints a per-frame table plus a
/// debounced event list (visibility, selection changes, plate moves with deltas, lockpick count changes, solved).
/// A state counts as "stable" after it was read on <see cref="StableSamples"/> consecutive samples; events are
/// emitted between stable states, so slide animations do not create spurious events.
/// </summary>
internal sealed class TimelineCommand(ILockDetector detector, string video, double fps, string? csvPath, string? debugDir, double debugEvery, double start, double end)
{
    public int StableSamples { get; init; } = 2;

    /// <summary>Save raw frames (no overlay) to the debug dir.</summary>
    public bool Raw { get; init; }

    private sealed record Sample(double T, DetectionResult R);

    public int Run()
    {
        using var cap = new VideoCapture(video);
        if (!cap.IsOpened())
        {
            Console.Error.WriteLine($"Cannot open {video}");
            return 1;
        }

        var videoFps = cap.Fps > 0 ? cap.Fps : 30;
        var step = Math.Max(1, (int)Math.Round(videoFps / Math.Max(0.1, fps)));
        Console.WriteLine($"Video: {Path.GetFileName(video)} {cap.FrameWidth}x{cap.FrameHeight} @ {videoFps:0.##} fps, {cap.FrameCount} frames; sampling every {step} frame(s) ({videoFps / step:0.##}/s)");
        if (debugDir is not null)
            Directory.CreateDirectory(debugDir);

        StreamWriter? csv = null;
        if (csvPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
            csv = new StreamWriter(csvPath, false, new UTF8Encoding(false));
            csv.WriteLine("t;visible;plates;positions;selected;solved;lockpicks;confidence;ms;diagnostics");
        }

        var events = new List<string>();
        var anomalies = new List<string>();
        int samples = 0, visibleSamples = 0, invalidSamples = 0, moves = 0, badMoves = 0;
        DetectionResult? stable = null;
        DetectionResult? candidate = null;
        var candidateCount = 0;
        double nextDebug = start;
        var frameIndex = -1;
        using var frame = new Mat();
        var sw = new Stopwatch();
        try
        {
            while (true)
            {
                frameIndex++;
                var t = frameIndex / videoFps;
                if (t > end)
                    break;
                if (frameIndex % step != 0 || t < start)
                {
                    if (!cap.Grab())
                        break;
                    continue;
                }

                if (!cap.Read(frame) || frame.Empty())
                    break;
                sw.Restart();
                var r = detector.Detect(frame);
                var ms = sw.ElapsedMilliseconds;
                samples++;
                if (r.MinigameVisible)
                    visibleSamples++;

                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{t,7:0.00}s {(r.MinigameVisible ? "V" : "-")} n={r.PlateCount} pos=[{string.Join(",", r.Positions)}] sel={r.SelectedPlate,2} solved={(r.Solved ? 1 : 0)} picks={r.LockpicksRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?"} conf={r.Confidence:0.00} {ms,3}ms");
                Console.WriteLine(line + (r.MinigameVisible ? "" : "  | " + Short(r.Diagnostics)));
                csv?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{t:0.000};{(r.MinigameVisible ? 1 : 0)};{r.PlateCount};{string.Join(" ", r.Positions)};{r.SelectedPlate};{(r.Solved ? 1 : 0)};{r.LockpicksRemaining};{r.Confidence:0.000};{ms};\"{(r.Diagnostics ?? "").Replace("\"", "'", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)}\""));

                // Invalid readings (lock screen visible but not readable: slide animation, blurred pin) are skipped.
                if (!r.MinigameVisible && !(r.Diagnostics ?? "").StartsWith("ui anchors", StringComparison.Ordinal)
                    && !(r.Diagnostics ?? "").StartsWith("empty", StringComparison.Ordinal))
                {
                    invalidSamples++;
                    continue;
                }

                // Debounce: a new stable state needs StableSamples identical consecutive readings.
                if (candidate is not null && SameReading(candidate, r))
                {
                    candidateCount++;
                }
                else
                {
                    candidate = r;
                    candidateCount = 1;
                }

                var eventHere = false;
                if (candidateCount >= StableSamples && (stable is null || !SameReading(stable, candidate)))
                {
                    var ev = Describe(stable, candidate, ref moves, ref badMoves, anomalies, t);
                    if (ev.Length > 0)
                    {
                        events.Add(string.Create(CultureInfo.InvariantCulture, $"{t,7:0.00}s {ev}"));
                        eventHere = true;
                    }

                    stable = candidate;
                }

                if (debugDir is not null && (eventHere || t >= nextDebug))
                {
                    using var dbg = frame.Clone();
                    if (!Raw)
                        DetectionOverlay.Draw(dbg, r);
                    Cv2.ImWrite(Path.Combine(debugDir, string.Create(CultureInfo.InvariantCulture, $"t{t:000.00}{(eventHere ? "_ev" : "")}.png")), dbg);
                    if (t >= nextDebug)
                        nextDebug = t + debugEvery;
                }
            }
        }
        finally
        {
            csv?.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine("EVENTS (debounced):");
        foreach (var e in events)
            Console.WriteLine("  " + e);
        Console.WriteLine();
        Console.WriteLine($"SUMMARY: samples={samples} valid-visible={visibleSamples} invalid(skipped)={invalidSamples} stable-moves={moves} moves-with-|delta|>1={badMoves}");
        foreach (var a in anomalies)
            Console.WriteLine("  ANOMALY " + a);
        return 0;
    }

    private static string Short(string? s) => s is null ? "" : s.Length > 140 ? s[..140] : s;

    private static bool SameReading(DetectionResult a, DetectionResult b) =>
        a.MinigameVisible == b.MinigameVisible && a.SelectedPlate == b.SelectedPlate && a.Positions.SequenceEqual(b.Positions)
        && a.LockpicksRemaining == b.LockpicksRemaining && a.Solved == b.Solved;

    private static string Describe(DetectionResult? prev, DetectionResult cur, ref int moves, ref int badMoves, List<string> anomalies, double t)
    {
        var parts = new List<string>();
        if (prev is null || prev.MinigameVisible != cur.MinigameVisible)
        {
            parts.Add(cur.MinigameVisible
                ? $"VISIBLE n={cur.PlateCount} pos=[{string.Join(",", cur.Positions)}] sel={cur.SelectedPlate} picks={cur.LockpicksRemaining}"
                : "HIDDEN");
            return string.Join("; ", parts);
        }

        if (!cur.MinigameVisible)
            return string.Empty;

        if (prev.PlateCount != cur.PlateCount)
        {
            parts.Add($"PLATE COUNT {prev.PlateCount}->{cur.PlateCount} pos=[{string.Join(",", cur.Positions)}]");
            anomalies.Add(string.Create(CultureInfo.InvariantCulture, $"{t:0.00}s plate count changed {prev.PlateCount}->{cur.PlateCount}"));
        }
        else
        {
            var changes = new List<string>();
            var maxDelta = 0;
            for (var i = 0; i < cur.PlateCount; i++)
            {
                var d = cur.Positions[i] - prev.Positions[i];
                if (d != 0)
                {
                    changes.Add($"p{i}:{prev.Positions[i]}->{cur.Positions[i]}({(d > 0 ? "+" : "")}{d})");
                    maxDelta = Math.Max(maxDelta, Math.Abs(d));
                }
            }

            if (changes.Count > 0)
            {
                moves++;
                var sel = cur.SelectedPlate >= 0 ? cur.SelectedPlate : prev.SelectedPlate;
                parts.Add($"MOVE sel={sel} {string.Join(" ", changes)} => [{string.Join(",", cur.Positions)}]");
                if (maxDelta > 1)
                {
                    badMoves++;
                    anomalies.Add(string.Create(CultureInfo.InvariantCulture, $"{t:0.00}s jump |delta|={maxDelta}: {string.Join(" ", changes)}"));
                }
            }
        }

        if (prev.SelectedPlate != cur.SelectedPlate)
            parts.Add($"SELECT {prev.SelectedPlate}->{cur.SelectedPlate}");
        if (prev.LockpicksRemaining != cur.LockpicksRemaining)
            parts.Add($"PICKS {prev.LockpicksRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?"}->{cur.LockpicksRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
        if (prev.Solved != cur.Solved)
            parts.Add(cur.Solved ? "SOLVED" : "UNSOLVED");
        return string.Join("; ", parts);
    }
}
