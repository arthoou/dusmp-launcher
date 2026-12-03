using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace DusmpLauncher.Updates;

/// <summary>
/// Updates an installed macOS app. The signed archive is unpacked and checked beside
/// the app, then a small shell helper swaps the bundle once the launcher has exited,
/// starts the new one, and puts the old one back if the new one never confirms that
/// it came up.
///
/// A running app can be replaced on macOS, so unlike Windows nothing has to be copied
/// around to get a program that is allowed to overwrite the one in use.
/// </summary>
public static class MacBundleUpdate
{
    public const string ConfirmArgument = "--confirm-mac-update";
    public const string AppFolderName = "DUSMP Launcher.app";
    private const string ExecutableInBundle = "Contents/MacOS/DusmpLauncher";
    private const long MaxExtractedBytes = 1_500_000_000;
    private const int MaxEntries = 5000;
    private const uint MachX64 = 0x01000007, MachArm64 = 0x0100000c;

    /// <summary>"…/X.app" when the executable sits in "X.app/Contents/MacOS/".</summary>
    public static string? BundleOf(string executable)
    {
        var macos = Path.GetDirectoryName(Path.GetFullPath(executable));
        var contents = macos is null ? null : Path.GetDirectoryName(macos);
        var bundle = contents is null ? null : Path.GetDirectoryName(contents);
        return macos is not null && contents is not null && bundle is not null
            && Path.GetFileName(macos) == "MacOS" && Path.GetFileName(contents) == "Contents"
            && bundle.EndsWith(".app", StringComparison.Ordinal) ? bundle : null;
    }

    public static bool IsInstalledBundle(string executable) => OperatingSystem.IsMacOS() && BundleOf(executable) is not null;

    /// <summary>False when the app sits somewhere the player has not let it change itself.</summary>
    public static bool CanReplace(string executable)
    {
        if (BundleOf(executable) is not { } bundle) return false;
        // Opened straight from a download, macOS runs the app from a read-only copy.
        if (bundle.Contains("/AppTranslocation/", StringComparison.Ordinal)) return false;
        var parent = Path.GetDirectoryName(bundle)!;
        var probe = Path.Combine(parent, ".dusmp-write-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>
    /// Unpacks the verified archive next to the installed app and checks what came out.
    /// Returns the folder holding the new app. Nothing installed is touched.
    /// </summary>
    public static string Extract(string zipPath, string parentDirectory, string version, string arch)
    {
        var stage = Path.Combine(parentDirectory, ".dusmp-update-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(stage);
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            long total = 0;
            var count = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName;
                if (name.Length == 0 || name == "LEIA-ME.txt") continue;
                if (!name.StartsWith(AppFolderName + "/", StringComparison.Ordinal) || name.Contains("..", StringComparison.Ordinal)
                    || name.Contains('\\') || name.Contains('\0'))
                    throw new InvalidDataException("The archive holds a path outside the app.");
                // The high half of the attributes is the Unix mode: 0xA000 marks a symbolic link.
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException("The archive holds a symbolic link.");
                var destination = Path.GetFullPath(Path.Combine(stage, name));
                if (!destination.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException("The archive holds a path outside the app.");
                if (name.EndsWith('/')) { Directory.CreateDirectory(destination); continue; }
                total += entry.Length;
                if (total > MaxExtractedBytes || ++count > MaxEntries) throw new InvalidDataException("The archive is larger than any release.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }

            var app = Path.Combine(stage, AppFolderName);
            var executable = Path.Combine(app, ExecutableInBundle);
            if (!File.Exists(executable)) throw new InvalidDataException("The archive holds no program.");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            Validate(app, version, arch);
            return stage;
        }
        catch
        {
            try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>The unpacked app must be the version that was signed, built for this Mac.</summary>
    public static void Validate(string app, string version, string arch)
    {
        var plistPath = Path.Combine(app, "Contents", "Info.plist");
        if (!File.Exists(plistPath)) throw new InvalidDataException("The app has no Info.plist.");
        var values = PlistStrings(plistPath);
        if (values.GetValueOrDefault("CFBundleShortVersionString") != version || values.GetValueOrDefault("CFBundleVersion") != version)
            throw new InvalidDataException("The unpacked app is not the signed version.");
        if (values.GetValueOrDefault("CFBundleExecutable") != "DusmpLauncher") throw new InvalidDataException("Unexpected app program.");

        var executable = Path.Combine(app, ExecutableInBundle);
        Span<byte> header = stackalloc byte[8];
        using (var stream = File.OpenRead(executable))
            if (stream.Read(header) != 8) throw new InvalidDataException("The program is too short.");
        var magic = BitConverter.ToUInt32(header[..4]);
        var cpu = BitConverter.ToUInt32(header[4..]);
        if (magic != 0xfeedfacf || cpu != (arch == "x64" ? MachX64 : MachArm64))
            throw new InvalidDataException($"The program is not a {arch} macOS executable.");
        foreach (var required in new[] { "Photino.Native.dylib", "libcoreclr.dylib", "DusmpLauncher.dll" })
            if (!File.Exists(Path.Combine(app, "Contents", "MacOS", required))) throw new InvalidDataException($"The app is missing {required}.");
    }

    private static Dictionary<string, string> PlistStrings(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var dict = XDocument.Load(path).Root?.Element("dict") ?? throw new InvalidDataException("Unreadable Info.plist.");
        var items = dict.Elements().ToList();
        for (var i = 0; i + 1 < items.Count; i += 2)
            if (items[i].Name == "key" && items[i + 1].Name == "string") result[items[i].Value] = items[i + 1].Value;
        return result;
    }

    /// <summary>
    /// Hands over to the helper, which waits for this process to exit. The caller closes
    /// the launcher right after. <paramref name="stage"/> is what <see cref="Extract"/> returned.
    /// </summary>
    public static void StartHelper(string executable, string stage, string version, string updateRoot, bool restartInBackground, int confirmSeconds = 60)
    {
        var bundle = BundleOf(executable) ?? throw new InvalidOperationException("The launcher is not running from an app bundle.");
        var id = Guid.NewGuid().ToString("N")[..12];
        var script = Path.Combine(updateRoot, "mac-update-helper.sh");
        File.WriteAllText(script, HelperScript);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = "/" };
        foreach (var argument in new[]
        {
            script,
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            bundle,
            stage,
            Path.Combine(Path.GetDirectoryName(bundle)!, "." + Path.GetFileName(bundle) + ".dusmp-backup-" + id),
            Path.Combine(updateRoot, "mac-health-" + id),
            Path.Combine(updateRoot, "mac-update.log"),
            Path.Combine(updateRoot, "failed-version.json"),
            version,
            confirmSeconds.ToString(CultureInfo.InvariantCulture),
        }) start.ArgumentList.Add(argument);
        if (restartInBackground) start.ArgumentList.Add("--background");
        if (StartOverride is { } replacement) { replacement(start); return; }
        using var process = Process.Start(start) ?? throw new IOException("The update helper could not be started.");
    }

    /// <summary>For the checks, which run the helper themselves once the launcher is "gone".</summary>
    internal static Action<ProcessStartInfo>? StartOverride;

    /// <summary>The new version's answer to the helper: it came up.</summary>
    public static async Task ConfirmAsync(string healthFile, string updateRoot, string version)
    {
        var path = Path.GetFullPath(healthFile);
        var root = Path.GetFullPath(updateRoot);
        if (Path.GetDirectoryName(path) != root || !Path.GetFileName(path).StartsWith("mac-health-", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid update confirmation.");
        UpdateProcessLock.RejectLinks(path);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, version).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The archives of versions that are installed (or older) are not needed any more.</summary>
    public static void CleanupStaging(string updateRoot, string installedVersion)
    {
        var staging = Path.Combine(updateRoot, "staging");
        if (!Directory.Exists(staging)) return;
        try
        {
            var installed = ReleaseManifest.ParseVersion(installedVersion);
            foreach (var path in Directory.EnumerateDirectories(staging))
                if (Version.TryParse(Path.GetFileName(path), out var version) && version <= installed) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
    }

    /// <summary>Leftovers of an update that was interrupted, once nothing could still be using them.</summary>
    public static void CleanupStale(string executable)
    {
        if (BundleOf(executable) is not { } bundle) return;
        var parent = Path.GetDirectoryName(bundle)!;
        try
        {
            foreach (var path in Directory.EnumerateDirectories(parent, ".*dusmp-*"))
            {
                var name = Path.GetFileName(path);
                if ((name.StartsWith(".dusmp-update-", StringComparison.Ordinal) || name.Contains(".dusmp-backup-", StringComparison.Ordinal))
                    && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1))
                    Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // POSIX sh, because that is what macOS ships. Arguments:
    //   parent-pid app stage backup health log failed-record version confirm-seconds [relaunch-arguments…]
    internal const string HelperScript = """
        #!/bin/sh
        # DUSMP macOS update helper. It runs after the launcher exits, swaps the app, starts the
        # new one and rolls back when the new one does not confirm that it came up.
        parent="$1"; app="$2"; stage="$3"; backup="$4"; health="$5"; log="$6"; failed="$7"; version="$8"; limit="$9"
        shift 9
        OPEN="${DUSMP_OPEN:-/usr/bin/open}"
        trap '' HUP
        exec >/dev/null 2>&1 </dev/null
        say() { printf '%s %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*" >>"$log"; }

        # The launcher has to be gone before its app can be replaced.
        n=0
        while kill -0 "$parent" 2>/dev/null; do
          n=$((n + 1))
          if [ "$n" -gt 120 ]; then say "the launcher did not exit; update $version abandoned"; rm -rf "$stage"; exit 3; fi
          sleep 0.5
        done

        # An update that could not be applied must not leave the player without a launcher, nor be tried
        # again on every start: the old one is opened as it was and the version is remembered as failed.
        give_up() {
          say "$1"; shift
          rm -rf "$stage"
          printf '{"version":"%s"}\n' "$version" >"$failed"
          "$OPEN" -n "$app" --args "$@"
        }

        [ -e "$backup" ] && rm -rf "$backup"
        if ! mv "$app" "$backup"; then give_up "cannot move the current app aside; update $version abandoned" "$@"; exit 4; fi
        # The folder keeps its old modification time through the move; a fresh one keeps it from looking stale.
        touch "$backup"
        if ! mv "$stage/DUSMP Launcher.app" "$app"; then
          mv "$backup" "$app" || say "RESTORE FAILED: the old app is at $backup"
          give_up "cannot put $version in place; restored the old one" "$@"
          exit 5
        fi
        rm -rf "$stage"
        rm -f "$health"
        say "installed $version; starting it"

        rollback() {
          msg="$1"; shift
          say "$msg; rolling back to the previous version"
          pkill -f -- "$app/Contents/MacOS/DusmpLauncher" 2>/dev/null
          sleep 2
          bad="$app.failed.$$"
          if mv "$app" "$bad" && mv "$backup" "$app"; then
            rm -rf "$bad"
            printf '{"version":"%s"}\n' "$version" >"$failed"
            "$OPEN" -n "$app" --args "$@"
            say "previous version restored"
            exit 6
          fi
          say "ROLLBACK FAILED: the previous app is at $backup"
          exit 7
        }

        "$OPEN" -n "$app" --args --confirm-mac-update "$health" "$@" || rollback "the new version would not open" "$@"
        t=0
        while [ ! -f "$health" ]; do
          t=$((t + 1))
          [ "$t" -ge "$limit" ] && break
          sleep 1
        done
        [ -f "$health" ] || rollback "no confirmation after ${limit}s" "$@"
        rm -rf "$backup"
        say "confirmed $version"
        exit 0
        """;
}
