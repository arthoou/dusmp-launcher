using System.Runtime.InteropServices;
using System.Text.Json;
using DusmpLauncher.Core;

namespace DusmpLauncher.Configuration;

/// <summary>
/// Raised when the config file could not be written. Carries a translation key
/// because every failure the player can see has to be expressible in their own
/// language; <see cref="Detail"/> stays untranslated for the log pane.
/// </summary>
public sealed class ConfigStoreException : Exception
{
    public ConfigStoreException(string errorKey, string detail, Exception? inner = null)
        : base($"{errorKey}: {detail}", inner)
    {
        ErrorKey = errorKey;
        Detail = detail;
    }

    public string ErrorKey { get; }

    /// <summary>Technical description, never translated and never shown alone.</summary>
    public string Detail { get; }
}

/// <summary>
/// Owns <c>config.json</c>. The player's whole setup — language, account choice,
/// optional mods, heap — lives in that one file, so losing it means dragging them
/// back through onboarding. Every write therefore lands atomically and every
/// unreadable file is kept aside instead of being overwritten.
/// </summary>
public sealed partial class ConfigStore : IConfigStore
{
    /// <summary>Heap the launcher falls back to when the machine will not say how much RAM it has.</summary>
    public const int FallbackMaxRamMb = 4096;

    /// <summary>Never hand the JVM less than this, or the game cannot even reach the title screen.</summary>
    private const int MinHeapFloorMb = 256;

    private const int MaxHeapFloorMb = 1024;
    private const int MaxHeapCeilingMb = 65536;

    private const int MinWindowWidth = 320;
    private const int MinWindowHeight = 240;
    private const int MaxWindowWidth = 7680;
    private const int MaxWindowHeight = 4320;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        // The file is hand-editable in practice: players paste JVM args into it,
        // so tolerate comments and a trailing comma rather than declaring the
        // whole setup lost over a stray character.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private readonly LauncherPaths _paths;

    /// <summary>
    /// Serialises the whole load/save cycle. Several screens can save at once
    /// (language picker, optional mods, settings) and two interleaved writes to
    /// the same temp file would produce exactly the corrupt file this class
    /// exists to prevent.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LauncherConfig _current = new();

    public ConfigStore(LauncherPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    /// <summary>
    /// The live config. Callers mutate it in place and then call
    /// <see cref="SaveAsync"/>; the values are already clamped, so a consumer
    /// can use <c>Game.MaxRamMb</c> without re-checking it.
    /// </summary>
    public LauncherConfig Current => _current;
    public string? LastRecoveryKey => LoadWarningKey;

    /// <summary>
    /// Translation key describing a problem found while loading, or null when
    /// the file was fine. Set when the previous config was quarantined, so the
    /// UI can explain why the player is seeing onboarding again.
    /// </summary>
    public string? LoadWarningKey { get; private set; }

    /// <summary>Untranslated detail for <see cref="LoadWarningKey"/>: the backup name and the parse error.</summary>
    public string? LoadWarningDetail { get; private set; }

    /// <summary>
    /// Reads the config from disk. A missing file is normal on a fresh install
    /// and yields <see cref="LauncherConfig.FirstLaunch"/>; a corrupt file is
    /// moved aside so support can still recover it.
    /// </summary>
    public async Task<LauncherConfig> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LoadWarningKey = null;
            LoadWarningDetail = null;

            LauncherConfig? loaded = null;

            if (File.Exists(_paths.ConfigFile))
            {
                try
                {
                    await using var stream = new FileStream(
                        _paths.ConfigFile,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 4096,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);

                    loaded = await JsonSerializer
                        .DeserializeAsync<LauncherConfig>(stream, ReadOptions, ct)
                        .ConfigureAwait(false);

                    if (loaded is null)
                    {
                        // Valid JSON that is not an object (e.g. literal "null"):
                        // nothing to restore, but still worth keeping.
                        Quarantine("the file did not contain a configuration object");
                    }
                }
                catch (JsonException ex)
                {
                    Quarantine(ex.Message);
                    loaded = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked or unreadable is not corruption — do not move a file
                    // we cannot even open, just tell the caller why the setup is
                    // missing this run.
                    LoadWarningKey = "error.config.unreadable";
                    LoadWarningDetail = ex.Message;
                    loaded = null;
                }
            }

            _current = loaded ?? new LauncherConfig { FirstLaunch = true };
            Normalize(_current);
            return _current;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes the config to a temp file and moves it over the real one, so a
    /// crash or a power cut mid-save leaves the previous good file intact
    /// instead of a half-written one the next start cannot parse.
    /// </summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Normalising here as well as on load means a caller that assigned a
            // wild value from the settings screen cannot persist it.
            Normalize(_current);
            await WriteAsync(_current, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Mutates and saves under the same lock, for callers that must not have
    /// another save slip in between their change and the write.
    /// </summary>
    public async Task UpdateAsync(Action<LauncherConfig> mutate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            mutate(_current);
            Normalize(_current);
            await WriteAsync(_current, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forces every stored value into a range the rest of the launcher can rely
    /// on. Anything out of range came from a hand edit or an older schema, and
    /// silently fixing it beats failing to launch over it.
    /// </summary>
    public static void Normalize(LauncherConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.Game ??= new GameSettings();
        config.OptionalMods ??= new Dictionary<string, bool>();
        config.SeenOptionalMods ??= new List<string>();
        config.EditionLaunchers ??= new Dictionary<string, EditionLauncherChoice>();
        if (!config.KeepInBackground) config.StartWithSystem = false;

        // An install from when the launcher was one setting for every edition:
        // that setting describes the edition it was last used with.
        if (config.EditionLaunchers.Count == 0 && !config.FirstLaunch && !string.IsNullOrWhiteSpace(config.Edition))
            config.EditionLaunchers[config.Edition.ToLowerInvariant()] = new EditionLauncherChoice
            {
                PlayMode = config.PlayMode, ExternalLauncherId = config.ExternalLauncherId, ExternalInstancePath = config.ExternalInstancePath,
            };

        var game = config.Game;

        // Unknown hand-edited presets act like a legacy custom setup. Choosing
        // a valid preset is still required before a new installation completes.
        if (config.PresetHeapRevision < 2)
        {
            if (JvmPresets.UsesOldDefaultHeap(game.JvmPreset, game.MaxRamMb)) game.AutomaticRam = true;
            config.PresetHeapRevision = 2;
        }
        game.JvmPreset = JvmPresets.Normalize(game.JvmPreset);

        game.DownloadConcurrency = Math.Clamp(game.DownloadConcurrency, 1, 16);

        if (game.MaxRamMb <= 0) game.AutomaticRam = true;
        if (game.AutomaticRam)
            game.MaxRamMb = DetectDefaultMaxRamMb();

        game.MaxRamMb = Math.Clamp(game.MaxRamMb, MaxHeapFloorMb, MaxHeapCeilingMb);

        // -Xms above -Xmx makes the JVM refuse to start, so the minimum can
        // never win over the maximum.
        game.MinRamMb = Math.Clamp(game.MinRamMb, MinHeapFloorMb, game.MaxRamMb);

        game.ExtraJvmArgs = game.ExtraJvmArgs?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(game.JavaPath))
            game.JavaPath = null;

        // A zero or absurd window size reaches the game as --width/--height and
        // gives an unusable window, so fall back to the documented defaults.
        game.WindowWidth = game.WindowWidth <= 0
            ? new GameSettings().WindowWidth
            : Math.Clamp(game.WindowWidth, MinWindowWidth, MaxWindowWidth);

        game.WindowHeight = game.WindowHeight <= 0
            ? new GameSettings().WindowHeight
            : Math.Clamp(game.WindowHeight, MinWindowHeight, MaxWindowHeight);

        if (config.SchemaVersion <= 0)
            config.SchemaVersion = 1;
    }

    /// <summary>
    /// Half the detected physical RAM, subject to the supported heap range.
    /// </summary>
    public static int DetectDefaultMaxRamMb()
    {
        var totalMb = DetectPhysicalMemoryMb();
        if (totalMb <= 0)
            return FallbackMaxRamMb;

        var half = (int)Math.Min(totalMb / 2, int.MaxValue);
        return Math.Clamp(half, MaxHeapFloorMb, MaxHeapCeilingMb);
    }

    /// <summary>
    /// Installed physical RAM in MB, or 0 when it cannot be determined. Reads
    /// <c>/proc/meminfo</c> on Linux and asks the kernel directly on Windows —
    /// managed APIs report the GC's view, not the machine's.
    /// </summary>
    public static long DetectPhysicalMemoryMb()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return WindowsPhysicalMemoryMb();

            if (OperatingSystem.IsLinux())
                return LinuxPhysicalMemoryMb();

            if (OperatingSystem.IsMacOS())
                return MacPhysicalMemoryMb();
        }
        catch (Exception ex) when (ex is IOException
                                     or UnauthorizedAccessException
                                     or FormatException
                                     or OverflowException
                                     or DllNotFoundException
                                     or EntryPointNotFoundException)
        {
            return 0;
        }

        return 0;
    }

    /// <summary>
    /// Windows refuses to replace a file that an antivirus scan, the background agent or a
    /// second launcher window holds open for a moment, and a config marked read-only by a
    /// backup tool is refused forever. Both made choosing a device profile fail with
    /// "access denied"; a short retry and dropping the read-only flag cover them.
    /// </summary>
    private static void PublishWithRetry(string temp, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(destination) && File.GetAttributes(destination).HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly);
                File.Move(temp, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 6 && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(120 * attempt);
            }
        }
    }

    private async Task WriteAsync(LauncherConfig config, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_paths.ConfigFile);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = _paths.ConfigFile + ".tmp";

        try
        {
            await using (var stream = new FileStream(
                             temp,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, config, WriteOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            // Past this point the temp file is complete, so the move is not
            // cancellable: aborting between "wrote everything" and "published it"
            // would throw away a good save for no benefit.
            PublishWithRetry(temp, _paths.ConfigFile);
        }
        catch (OperationCanceledException)
        {
            // The real file was never touched; drop the partial temp so the next
            // save does not inherit a truncated buffer.
            TryDelete(temp);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            throw new ConfigStoreException("error.config.saveFailed", ex.Message, ex);
        }
    }

    /// <summary>
    /// Moves an unparseable config aside under a numbered name. Numbered rather
    /// than timestamped so a player reading the folder can tell at a glance which
    /// backup is which, and never deleted, because it is the only copy of their
    /// setup that still exists.
    /// </summary>
    private void Quarantine(string reason)
    {
        var target = NextBackupPath();

        try
        {
            File.Move(_paths.ConfigFile, target, overwrite: false);
            LoadWarningKey = "error.config.corrupt";
            LoadWarningDetail = $"{Path.GetFileName(target)}: {reason}";
        }
        catch (Exception move) when (move is IOException or UnauthorizedAccessException)
        {
            try
            {
                // A move can fail where a copy succeeds (different volume, open
                // handle on Windows). Copying still preserves the content, and the
                // next save is then allowed to replace the original.
                File.Copy(_paths.ConfigFile, target, overwrite: false);
                LoadWarningKey = "error.config.corrupt";
                LoadWarningDetail = $"{Path.GetFileName(target)}: {reason}";
            }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException)
            {
                LoadWarningKey = "error.config.corruptBackupFailed";
                LoadWarningDetail = $"{reason}; backup failed: {copy.Message}";
            }
        }
    }

    private string NextBackupPath()
    {
        for (var n = 1; n <= 999; n++)
        {
            var candidate = _paths.ConfigFile + ".bad-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!File.Exists(candidate))
                return candidate;
        }

        // 999 unreadable configs means something is very wrong; fall back to a
        // name that cannot already be taken rather than overwriting a backup.
        return _paths.ConfigFile + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp file is harmless: the next save recreates it with
            // FileMode.Create. Nothing useful to do, and nothing to report.
        }
    }

    private static long MacPhysicalMemoryMb()
    {
        var start = new System.Diagnostics.ProcessStartInfo("/usr/sbin/sysctl") { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("-n");
        start.ArgumentList.Add("hw.memsize");
        using var process = System.Diagnostics.Process.Start(start);
        if (process is null) return 0;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit(3000);
        return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) ? bytes / (1024 * 1024) : 0;
    }

    private static long LinuxPhysicalMemoryMb()
    {
        const string memInfo = "/proc/meminfo";
        if (!File.Exists(memInfo))
            return 0;

        foreach (var line in File.ReadLines(memInfo))
        {
            if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
                continue;

            // Format is "MemTotal:       16316252 kB".
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var kilobytes))
                return 0;

            return kilobytes / 1024;
        }

        return 0;
    }

    private static long WindowsPhysicalMemoryMb()
    {
        if (GetPhysicallyInstalledSystemMemory(out var installedKilobytes) && installedKilobytes > 0)
            return (long)(installedKilobytes / 1024UL);

        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
            return 0;

        return (long)(status.ullTotalPhys / (1024UL * 1024UL));
    }

    /// <summary>Layout of Win32 <c>MEMORYSTATUSEX</c>; field order is part of the ABI.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);
}
