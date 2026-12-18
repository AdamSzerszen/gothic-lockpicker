using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GothicLockpicker.App.Services;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Vision;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace GothicLockpicker.App.Orchestration;

/// <summary>
/// Saves the last analysed frame (PNG) and a JSON dump of the session result / last detection to
/// %LOCALAPPDATA%\GothicLockpicker\snapshots after a failed session.
/// </summary>
public sealed class FailureSnapshotWriter(StableReader reader, AppSettings settings, ILogger<FailureSnapshotWriter> logger, string? directory = null)
    : IFailureSnapshotWriter
{
    private const int MaxSnapshots = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _directory = directory ?? AppPaths.SnapshotsDirectory;

    public string? TrySave(SessionResult result)
    {
        Directory.CreateDirectory(_directory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var basePath = Path.Combine(_directory, $"session-{stamp}-{result.Outcome}");

        using (var frame = reader.GetLastFrameCopy())
        {
            if (frame is not null && !frame.Empty())
                Cv2.ImWrite(basePath + ".png", frame);
        }

        var dump = new
        {
            Timestamp = DateTimeOffset.Now,
            AppVersion = AppInfo.Version,
            result.Outcome,
            result.Message,
            result.KeyPresses,
            DurationMs = (long)result.Duration.TotalMilliseconds,
            result.Replans,
            result.PicksBroken,
            result.LockpicksRemaining,
            InitialState = result.InitialState?.ToString(),
            FinalState = result.FinalState?.ToString(),
            Navigation = result.Navigation?.ToString(),
            EdgeBehavior = result.EdgeBehavior.ToString(),
            Links = result.LearnedLinks?.ToString(),
            LastDetection = reader.LastResult,
            Settings = settings,
        };
        File.WriteAllText(basePath + ".json", JsonSerializer.Serialize(dump, JsonOptions));
        logger.LogInformation("Failure snapshot saved: {Path}", basePath);
        Prune();
        return basePath;
    }

    public string? TrySaveFrame(string label, string reason)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var basePath = Path.Combine(_directory, $"session-{stamp}-{label}");
            using (var frame = reader.GetLastFrameCopy())
            {
                if (frame is null || frame.Empty())
                    return null;
                Cv2.ImWrite(basePath + ".png", frame);
            }
            var dump = new { Timestamp = DateTimeOffset.Now, AppVersion = AppInfo.Version, Reason = reason, LastDetection = reader.LastResult };
            File.WriteAllText(basePath + ".json", JsonSerializer.Serialize(dump, JsonOptions));
            logger.LogInformation("Diagnostic frame saved: {Path} ({Reason})", basePath, reason);
            Prune();
            return basePath;
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Saving a diagnostic frame failed.");
            return null;
        }
    }

    /// <summary>Keeps the snapshot folder bounded.</summary>
    private void Prune()
    {
        try
        {
            var files = new DirectoryInfo(_directory).GetFiles("session-*.json").OrderByDescending(f => f.CreationTimeUtc).Skip(MaxSnapshots);
            foreach (var json in files)
            {
                json.Delete();
                var png = Path.ChangeExtension(json.FullName, ".png");
                if (File.Exists(png)) File.Delete(png);
            }
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Pruning snapshots failed.");
        }
    }
}
