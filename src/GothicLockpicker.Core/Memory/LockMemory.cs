using System.Text.Json;
using System.Text.Json.Serialization;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.Core.Memory;

/// <summary>One observed move press: pin layout before and after.</summary>
public sealed record RememberedMove(int Plate, Direction Direction, int[] Before, int[] After);

/// <summary>A move press that was blocked in this layout.</summary>
public sealed record RememberedBlock(int Plate, Direction Direction, int[] Before);

/// <summary>
/// What is known about one lock. Holds observations, not conclusions, so that a newer version of the app can draw better
/// conclusions from them.
/// </summary>
public sealed record LockRecord
{
    public required string Id { get; init; }
    /// <summary>Layout of the untouched lock; identifies it (the same after loading a save and after reopening the lock).</summary>
    public required int[] Initial { get; init; }
    /// <summary>Layout when the last session ended, in case the game keeps it.</summary>
    public int[]? Last { get; init; }
    public IReadOnlyList<RememberedMove> Moves { get; init; } = [];
    public IReadOnlyList<RememberedBlock> Blocks { get; init; } = [];
    /// <summary>False when Left and Right were seen to have different links.</summary>
    public bool Mirrored { get; init; } = true;
    public bool Solved { get; init; }
    public DateTimeOffset LastUsed { get; init; }
}

/// <summary>Remembers locks between sessions, so that an interrupted or repeated attempt does not start from scratch.</summary>
public interface ILockMemory
{
    /// <summary>Records that may describe a lock showing <paramref name="layout"/>, most likely first.</summary>
    IReadOnlyList<LockRecord> Find(LockState layout);

    /// <summary>Adds the record or replaces the one with the same id. Never throws.</summary>
    void Save(LockRecord record);
}

/// <summary>
/// <see cref="ILockMemory"/> of the last <see cref="DefaultMaxLocks"/> locks in a JSON file. Every change is written at once and atomically, so nothing is lost when the app or
/// the game is closed in the middle of a lock. A damaged file is set aside and the memory starts empty. Thread-safe.
/// </summary>
public sealed class LockMemoryFile : ILockMemory
{
    /// <summary>Enough to come back to a lock after an interruption or after loading a save.</summary>
    public const int DefaultMaxLocks = 5;

    /// <summary>Different locks can start with the same layout; more than a few is noise.</summary>
    private const int MaxPerLayout = 3;

    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly string? _path;
    private readonly int _maxLocks;
    private readonly ILogger _log;
    private readonly object _sync = new();
    private List<LockRecord> _records;

    /// <param name="path">File to use; null keeps everything in memory only.</param>
    public LockMemoryFile(string? path, ILogger<LockMemoryFile>? logger = null, int maxLocks = DefaultMaxLocks)
    {
        _path = path;
        _maxLocks = maxLocks;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _records = Load();
    }

    public int Count { get { lock (_sync) return _records.Count; } }

    public IReadOnlyList<LockRecord> Find(LockState layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        lock (_sync)
        {
            return _records
                .Where(r => layout.Positions.SequenceEqual(r.Initial) || (r.Last is { } last && layout.Positions.SequenceEqual(last)))
                .OrderByDescending(r => layout.Positions.SequenceEqual(r.Initial))
                .ThenByDescending(r => r.LastUsed)
                .ToArray();
        }
    }

    public void Save(LockRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_sync)
        {
            _records.RemoveAll(r => r.Id == record.Id);
            _records.Add(record);
            foreach (var old in _records.Where(r => r.Initial.SequenceEqual(record.Initial)).OrderByDescending(r => r.LastUsed).Skip(MaxPerLayout).ToArray())
                _records.Remove(old);
            if (_records.Count > _maxLocks)
                _records = _records.OrderByDescending(r => r.LastUsed).Take(_maxLocks).ToList();
            Write();
        }
    }

    private void Write()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_records, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Saving the lock memory to {Path} failed.", _path);
        }
    }

    private List<LockRecord> Load()
    {
        if (_path is null || !File.Exists(_path)) return [];
        try
        {
            var records = JsonSerializer.Deserialize<List<LockRecord>>(File.ReadAllText(_path), Json) ?? [];
            var valid = records.Where(IsValid).ToList();
            _log.LogInformation("Lock memory: {Count} locks known ({Path}).", valid.Count, _path);
            return valid;
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "The lock memory {Path} is damaged; starting with an empty one.", _path);
            try { File.Move(_path, _path + ".corrupt", overwrite: true); }
            catch (Exception) { /* it is overwritten by the next save */ }
            return [];
        }
    }

    private static bool IsValid(LockRecord? r)
    {
        if (r is null || string.IsNullOrEmpty(r.Id) || r.Initial is null || r.Moves is null || r.Blocks is null) return false;
        var n = r.Initial.Length;
        bool Layout(int[]? p) => p is not null && p.Length == n && p.All(x => x is >= 0 and < LockConstants.HoleCount);
        return n is >= LockConstants.MinPlates and <= LockConstants.MaxPlates && Layout(r.Initial) && (r.Last is null || Layout(r.Last))
            && r.Moves.All(m => m is not null && m.Plate >= 0 && m.Plate < n && Layout(m.Before) && Layout(m.After))
            && r.Blocks.All(b => b is not null && b.Plate >= 0 && b.Plate < n && Layout(b.Before));
    }
}
