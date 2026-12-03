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
