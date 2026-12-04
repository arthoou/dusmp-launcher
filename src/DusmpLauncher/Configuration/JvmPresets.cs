using CmlLib.Core.CommandParser;

namespace DusmpLauncher.Configuration;

/// <summary>
/// Device presets supply collector selection and starting heap values. Applying
/// a preset sets its defaults once; subsequent launches keep the player's RAM.
/// </summary>
public static class JvmPresets
{
    public const string LowEnd = "low-end";
    // This is the stored ID for the profile already shown to players as Standard.
    public const string Smooth = "smooth";
    public const int ProfileRevision = 1;

    /// <summary>
    /// Where ZGC starts collecting hard, while -Xmx stays the real ceiling. A collector
    /// that is only told "up to 15 GB" fills 15 GB before it bothers to clean, which left a
    /// 32 GB PC with nothing free. With a soft limit it keeps the game near this size and
    /// only goes past it when an allocation really needs the room.
    /// </summary>
    public const int SmoothSoftMaxHeapMb = 6144;

    /// <summary>Seconds ZGC waits before giving unused heap back to the system (its default is 300).</summary>
    private const int SmoothUncommitDelaySeconds = 60;

    private static readonly HashSet<string> CollectorOptions = new(StringComparer.Ordinal)
    {
        "UseG1GC", "UseZGC", "UseSerialGC", "UseParallelGC", "UseParallelOldGC",
        "UseConcMarkSweepGC", "UseParNewGC", "UseShenandoahGC", "UseEpsilonGC",
        "ZGenerational",
    };

    // ZGC-specific knobs must not override or accompany the G1 preset. Keep
    // unrelated flags such as ZeroTLAB intact rather than removing every Z* flag.
    private static readonly HashSet<string> ZgcOptions = new(StringComparer.Ordinal)
    {
        "ZAllocationSpikeTolerance", "ZCollectionInterval", "ZCollectionIntervalMajor",
        "ZCollectionIntervalMinor", "ZFragmentationLimit", "ZMarkStackSpaceLimit",
        "ZProactive", "ZUncommit", "ZUncommitDelay", "ZVerifyRoots", "ZVerifyViews",
        "ZStatisticsInterval", "SoftMaxHeapSize",
    };

    public static bool IsKnown(string? id) => Normalize(id) is LowEnd or Smooth;

    internal static bool UsesOldDefaultHeap(string? id, int maxRamMb) => id?.Trim().ToLowerInvariant() switch
    {
        "low8gb" => maxRamMb == 4096,
        "default" or "standard" => maxRamMb is 6144 or 8192,
        Smooth => maxRamMb == 10240,
        _ => false,
    };

    /// <summary>Applies a chosen preset without discarding unrelated custom arguments.</summary>
    public static void Apply(GameSettings settings, string id)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var preset = RequireKnown(id);
        settings.JvmPreset = preset;
        settings.AutomaticRam = true;
        settings.MaxRamMb = ConfigStore.DetectDefaultMaxRamMb();
        settings.MinRamMb = Math.Min(preset == Smooth ? 2048 : 1024, settings.MaxRamMb);
    }

    /// <summary>
    /// Builds the effective extra arguments. Heap switches are supplied once by
    /// MLaunchOption's memory fields, and the preset owns collector selection.
    /// Legacy configurations without a preset retain their original arguments.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(GameSettings settings, bool useLowMemoryTuning = true, int maxRamMb = 0)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var custom = string.IsNullOrWhiteSpace(settings.ExtraJvmArgs)
            ? Array.Empty<string>()
            : Parser.ParseCommandLineToArguments(settings.ExtraJvmArgs)
                .Where(token => !string.IsNullOrWhiteSpace(token)).ToArray();

        if (string.IsNullOrWhiteSpace(settings.JvmPreset))
            return WithCodeCacheRelief(custom, custom, settings);

        var preset = RequireKnown(settings.JvmPreset);
        var arguments = custom.Where(argument => !ConflictsWithPreset(argument, preset, useLowMemoryTuning)).ToList();
        if (preset == Smooth)
        {
            arguments.Add("-XX:+UseZGC");
            arguments.Add("-XX:+ZGenerational");
            // A player's own value for either one wins; a heap that is already small needs no soft limit.
            if (!custom.Any(IsZgcSizing("SoftMaxHeapSize")) && maxRamMb > SmoothSoftMaxHeapMb)
                arguments.Add($"-XX:SoftMaxHeapSize={SmoothSoftMaxHeapMb}m");
            if (!custom.Any(IsZgcSizing("ZUncommitDelay")))
                arguments.Add($"-XX:ZUncommitDelay={SmoothUncommitDelaySeconds}");
        }
        else
        {
            arguments.Add("-XX:+UseG1GC");
            if (preset == LowEnd && useLowMemoryTuning)
            {
                arguments.Add("-XX:-ClassUnloadingWithConcurrentMark");
                arguments.Add("-XX:MinHeapFreeRatio=10");
                arguments.Add("-XX:MaxHeapFreeRatio=20");
                arguments.Add("-XX:G1PeriodicGCInterval=30000");
            }
        }
        return WithCodeCacheRelief(arguments, custom, settings);
    }

    /// <summary>
    /// Only for a computer that has already crashed this way, since it is not
    /// proven on low-end machines. The adapters named in that crash live in the
    /// small non-nmethods segment, which raising the total alone leaves at 7 MB.
    /// The heap is not touched, and anything the player set themselves wins.
    /// PrintCodeCache records at exit which segment filled.
    /// </summary>
    private static IReadOnlyList<string> WithCodeCacheRelief(IReadOnlyList<string> arguments, IReadOnlyList<string> custom, GameSettings settings)
    {
        if (!settings.CodeCacheRelief) return arguments;
        var result = arguments.ToList();
        if (!custom.Any(IsCodeCacheSetting))
        {
            result.Add("-XX:ReservedCodeCacheSize=512m");
            result.Add("-XX:NonNMethodCodeHeapSize=32m");
        }
        if (!custom.Any(x => x.EndsWith("PrintCodeCache", StringComparison.Ordinal))) result.Add("-XX:+PrintCodeCache");
        return result;
    }

    private static Func<string, bool> IsZgcSizing(string name) => argument =>
        argument.StartsWith("-XX:", StringComparison.Ordinal) && argument[4..].TrimStart('+', '-').StartsWith(name, StringComparison.Ordinal);

    private static bool IsCodeCacheSetting(string argument) =>
        argument.Contains("CodeCache", StringComparison.Ordinal) && !argument.EndsWith("PrintCodeCache", StringComparison.Ordinal)
        || argument.Contains("CodeHeapSize", StringComparison.Ordinal);

    private static bool ConflictsWithPreset(string argument, string preset, bool useLowMemoryTuning)
    {
        if (argument.StartsWith("-Xms", StringComparison.Ordinal)
            || argument.StartsWith("-Xmx", StringComparison.Ordinal))
            return true;

        if (!argument.StartsWith("-XX:", StringComparison.Ordinal))
            return false;

        var name = argument[4..].TrimStart('+', '-');
        var equals = name.IndexOf('=');
        if (equals >= 0) name = name[..equals];

        return (name is "ClassUnloadingWithConcurrentMark" or "MinHeapFreeRatio" or "MaxHeapFreeRatio" or "G1PeriodicGCInterval" or "G1PeriodicGCInvokesConcurrent" && preset == LowEnd && useLowMemoryTuning)
            || CollectorOptions.Contains(name)
            || name is "InitialHeapSize" or "MinHeapSize" or "MaxHeapSize"
            || (preset == Smooth && name.StartsWith("G1", StringComparison.Ordinal))
            || (preset != Smooth && ZgcOptions.Contains(name));
    }

    internal static string? Normalize(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "low8gb" or "default" or "standard" or LowEnd => LowEnd,
        Smooth => Smooth,
        _ => null,
    };

    private static string RequireKnown(string? id)
    {
        var preset = Normalize(id);
        if (preset is null)
            throw new ArgumentException("Unknown JVM device preset.", nameof(id));
        return preset;
    }
}
