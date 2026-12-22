using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace DusmpLauncher.Core;

/// <summary>
/// Recognises the memory failures that look alike to a player but have different
/// remedies. In particular the code cache is not the Java heap, so "give it more
/// RAM" does nothing for it and can make an 8 GB machine worse.
/// </summary>
public static class CrashDiagnosis
{
    public const string CodeCache = "crash.codeCache";
    public const string JavaHeap = "crash.heap";
    public const string NativeMemory = "crash.native";

    private const int MaxBytesRead = 8 * 1024 * 1024;

    /// <summary>The message key for this text, or null when it is some other failure.</summary>
    public static string? Classify(string text)
    {
        // A fatal error outranks the warning below, which a run can survive for
        // hours before dying of something unrelated.
        if (text.Contains("Out of space in CodeCache", StringComparison.Ordinal)) return CodeCache;
        if (text.Contains("OutOfMemoryError: Java heap space", StringComparison.Ordinal)
            || text.Contains("OutOfMemoryError: GC overhead limit exceeded", StringComparison.Ordinal)) return JavaHeap;
        if (text.Contains("There is insufficient memory for the Java Runtime", StringComparison.Ordinal)
            || text.Contains("Native memory allocation", StringComparison.Ordinal)
            || text.Contains("unable to create native thread", StringComparison.Ordinal)
            || text.Contains("OutOfMemoryError: Direct buffer memory", StringComparison.Ordinal)
            || text.Contains("OutOfMemoryError: Metaspace", StringComparison.Ordinal)) return NativeMemory;
        if (text.Contains("CodeCache is full", StringComparison.Ordinal)
            || Regex.IsMatch(text, @"CodeHeap '[^']+' is full", RegexOptions.CultureInvariant)) return CodeCache;
        return null;
    }

    private static readonly HashSet<string> NotCulprits = new(StringComparer.Ordinal)
        { "minecraft", "neoforge", "forge", "fml", "java", "mixin", "mixinextras", "none", "unknown" };

    /// <summary>
    /// The mod a crash report names as suspect, or the native library a JVM error file names as the
    /// crashing frame (a graphics driver, usually). Only that identifier leaves the machine, never
    /// the report itself: it is what the panel needs to tell a mod crash from a driver crash.
    /// </summary>
    public static string? FindCulprit(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var text = ReadTail(file);
            if (text.Length == 0) continue;
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.StartsWith("Suspected Mod", StringComparison.Ordinal))
                {
                    var block = string.Join(' ', lines.Skip(i).Take(4));
                    foreach (Match id in Regex.Matches(block, @"\(([a-z0-9_.-]{2,64})\)", RegexOptions.CultureInvariant))
                        if (!NotCulprits.Contains(id.Groups[1].Value)) return id.Groups[1].Value;
                }
                var mixin = Regex.Match(line, @"Mixin apply for mod ([a-z0-9_.-]{2,64}) failed", RegexOptions.CultureInvariant);
                if (mixin.Success && !NotCulprits.Contains(mixin.Groups[1].Value)) return mixin.Groups[1].Value;
                if (line.StartsWith("# Problematic frame:", StringComparison.Ordinal) && i + 1 < lines.Length)
                {
                    var native = Regex.Match(lines[i + 1], @"^#\s+C\s+\[([A-Za-z0-9_.-]{2,60}\.(?:dll|so|dylib))", RegexOptions.CultureInvariant);
                    if (native.Success) return native.Groups[1].Value.ToLowerInvariant();
                }
            }
        }
        return null;
    }

    /// <summary>What this run left behind: crash reports, JVM error files and the launcher's log.</summary>
    public static IReadOnlyList<string> EvidenceFiles(string gameDirectory, string? launcherLog, DateTime startedUtc)
    {
        var found = new List<string>();
        var reports = Path.Combine(gameDirectory, "crash-reports");
        if (Directory.Exists(reports))
            found.AddRange(Directory.EnumerateFiles(reports, "*.txt").Where(x => File.GetLastWriteTimeUtc(x) >= startedUtc));
        if (Directory.Exists(gameDirectory))
            found.AddRange(Directory.EnumerateFiles(gameDirectory, "hs_err_pid*.log").Where(x => File.GetLastWriteTimeUtc(x) >= startedUtc));
        if (launcherLog is not null && File.Exists(launcherLog)) found.Add(launcherLog);
        return found;
    }

    /// <summary>Reads the evidence. The crash files are only read, never moved or changed.</summary>
    public static string? ClassifyFiles(IEnumerable<string> files)
    {
        string? best = null;
        foreach (var file in files)
        {
            var key = Classify(ReadTail(file));
            if (key is CodeCache) return key;
            best ??= key;
        }
        return best;
    }

    private static string ReadTail(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxBytesRead) stream.Position = stream.Length - MaxBytesRead;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Zips copies of the evidence with accounts and home folders removed.</summary>
    public static string CreateBundle(IReadOnlyList<string> files, string outputDirectory, string? playerName)
    {
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, $"dusmp-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using var zip = ZipFile.Open(target, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            var entry = zip.CreateEntry(Path.GetFileName(file));
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(Sanitize(ReadTail(file), playerName));
        }
        return target;
    }

    internal static string Sanitize(string text, string? playerName)
    {
        text = Regex.Replace(text, @"eyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_-]+){0,2}", "[hidden]", RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"(--(?:accessToken|uuid|xuid|clientId)\s+)\S+", "$1[hidden]", RegexOptions.CultureInvariant);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 1) text = text.Replace(home, "~", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(playerName)) text = Regex.Replace(text, $@"\b{Regex.Escape(playerName)}\b", "[player]", RegexOptions.CultureInvariant);
        return text;
    }
}
