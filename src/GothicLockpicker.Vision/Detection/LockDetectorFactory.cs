using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.Vision.Detection;

/// <summary>
/// Creates the <see cref="ILockDetector"/> named by <see cref="VisionProfile.Detector"/>.
/// "Row" = <see cref="RowLockDetector"/> (generic flat rows of holes, synthetic renderer).
/// "Perspective" = <see cref="PerspectiveLockDetector"/> (3D lock model of Gothic 1 Remake).
/// Unknown / unregistered names fall back to <see cref="RowLockDetector"/> with a warning.
/// </summary>
public static class LockDetectorFactory
{
    private static readonly Dictionary<string, Func<VisionProfile, ILoggerFactory, ILockDetector>> Registry =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Row"] = (p, lf) => new RowLockDetector(p, lf.CreateLogger<RowLockDetector>()),
            ["Perspective"] = (p, lf) => new PerspectiveLockDetector(p, lf.CreateLogger<PerspectiveLockDetector>()),
        };

    private static readonly object Gate = new();

    /// <summary>Registers (or replaces) a detector implementation under <paramref name="name"/>.</summary>
    public static void Register(string name, Func<VisionProfile, ILoggerFactory, ILockDetector> create)
    {
        lock (Gate)
            Registry[name] = create;
    }

    public static bool IsRegistered(string name)
    {
        lock (Gate)
            return Registry.ContainsKey(name);
    }

    public static ILockDetector Create(VisionProfile profile, ILoggerFactory? loggerFactory = null)
    {
        loggerFactory ??= NullLoggerFactory.Instance;
        Func<VisionProfile, ILoggerFactory, ILockDetector>? create;
        lock (Gate)
            Registry.TryGetValue(profile.Detector ?? "Row", out create);
        if (create is null)
        {
            loggerFactory.CreateLogger(typeof(LockDetectorFactory)).LogWarning(
                "Lock detector '{Name}' is not available, falling back to 'Row'", profile.Detector);
            create = Registry["Row"];
        }

        return create(profile, loggerFactory);
    }
}
