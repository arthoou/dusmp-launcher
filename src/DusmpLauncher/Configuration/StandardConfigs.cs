using System.Reflection;
using System.Text.RegularExpressions;
using DusmpLauncher.Core;

namespace DusmpLauncher.Configuration;

/// <summary>Seeds local defaults without taking ownership of the player's settings.</summary>
internal static class StandardConfigs
{
    private const string IslandsOptions = "options.txt";
    private const string DistantHorizons = "config/DistantHorizons.toml";
    private static readonly Lazy<string> IslandsTemplate = new(() => ReadResource("Islands.options.txt"));
    private static readonly Lazy<string> StandardDistantHorizons = new(() => ReadResource("DistantHorizons.toml"));
    private static readonly Lazy<string> LowDistantHorizons = new(BuildLowDistantHorizons);

    public static bool IsIslands(string? edition) => string.Equals(edition, "islands", StringComparison.OrdinalIgnoreCase);

    internal static bool ApplyCompatibilityWarningDefault(string root, LauncherConfig config)
    {
        root = Path.GetFullPath(root);
        var path = Path.Combine(root, DistantHorizons.Replace('/', Path.DirectorySeparatorChar));
        ExternalLauncherManager.EnsureNoLinks(root, path);
        if (!File.Exists(path)) return false;
        var applied = config.PerformanceProfileApplied ??= new Dictionary<string, int>();
        var key = root + "|distant-horizons-compatibility-warning-v1";
        if (applied.ContainsKey(key)) return false;

        var text = File.ReadAllText(path);
        var section = Regex.Match(text, @"(?m)^\s*\[common\.logging\.warning\]\s*(?:\r?\n|$)(?<body>(?:(?!^\s*\[)[\s\S])*)");
        if (!section.Success) return false;
        var setting = Regex.Match(section.Groups["body"].Value, @"(?m)^(?<prefix>[ \t]*showModCompatibilityWarningsOnStartup[ \t]*=[ \t]*)(?<value>true|false)(?<suffix>[ \t]*(?:\#.*)?\r?)$");
        if (!setting.Success) return false;
        var value = setting.Groups["value"];
        var position = section.Groups["body"].Index + value.Index;
        var updated = text.Remove(position, value.Length).Insert(position, "false");
        if (updated != text)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".dusmp.tmp";
            try { File.WriteAllText(temp, updated); File.Move(temp, path, overwrite: true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        applied[key] = 1;
        return true;
    }

    public static bool Owns(string? edition, string relative)
    {
        var normalized = relative.Replace('\\', '/');
        return normalized.Equals(DistantHorizons, StringComparison.OrdinalIgnoreCase)
            || IsIslands(edition) && normalized.Equals(IslandsOptions, StringComparison.OrdinalIgnoreCase);
    }

    public static void ApplyDefaults(string root, string? edition, bool lowEnd)
    {
        if (IsIslands(edition))
            Seed(root, IslandsOptions, IslandsTemplate.Value);

        var mods = Path.Combine(root, "mods");
        if (!Directory.Exists(mods) || !Directory.EnumerateFiles(mods, "*.jar").Any(file =>
                Path.GetFileName(file).StartsWith("DistantHorizons", StringComparison.OrdinalIgnoreCase))) return;

        var template = lowEnd ? LowDistantHorizons : StandardDistantHorizons;
        var otherTemplate = lowEnd ? StandardDistantHorizons : LowDistantHorizons;
        Seed(root, DistantHorizons, template.Value, otherTemplate.Value);
    }

    private static string BuildLowDistantHorizons()
    {
        // The settings that differ in the VPS project's DH-low-end template.
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["enableSsao"] = "false",
            ["enableAntiAliasing"] = "false",
            ["lodChunkRenderDistanceRadius"] = "32",
            ["horizontalQuality"] = "\"LOW\"",
            ["maxHorizontalResolution"] = "\"FOUR_BLOCKS\"",
            ["verticalQuality"] = "\"LOW\"",
            ["increaseQualityWhenZoomedIn"] = "false",
            ["enableNoiseTexture"] = "false",
            ["showLevelStatus"] = "true",
            ["showGenerationProgress"] = "\"OVERLAY\"",
            ["numberOfThreads"] = "2",
            ["generationRequestRateLimit"] = "20",
            ["syncOnLoadRateLimit"] = "50",
        };
        return Regex.Replace(StandardDistantHorizons.Value, @"^([ \t]*(\w+)[ \t]*=[ \t]*)[^\r\n]*", match =>
            overrides.TryGetValue(match.Groups[2].Value, out var value) ? match.Groups[1].Value + value : match.Value,
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
    }

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"DusmpLauncher.Resources.{name}")
            ?? throw new InvalidOperationException($"The launcher is missing the default config {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Seed(string root, string relative, string template, string? previousTemplate = null)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(path)!;
        if (IsLink(root) || IsLink(directory) || IsLink(path)) return;

        var exists = File.Exists(path);
        // Only a byte-for-byte match (ignoring line endings) is safe to migrate.
        // An existing Islands options file always belongs to the player.
        if (exists && (previousTemplate is null || !MatchesTemplate(path, previousTemplate))) return;

        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".dusmp.tmp";
        try
        {
            File.WriteAllText(temp, template);
            if (exists && (!File.Exists(path) || IsLink(path) || !MatchesTemplate(path, previousTemplate!))) return;
            try { File.Move(temp, path, overwrite: exists); }
            catch (IOException) when (!exists && File.Exists(path)) { }
        }
        finally { File.Delete(temp); }
    }

    private static bool MatchesTemplate(string path, string template) =>
        File.ReadAllText(path).ReplaceLineEndings("\n") == template.ReplaceLineEndings("\n");

    private static bool IsLink(string path) => Path.Exists(path)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
