using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DusmpLauncher.Core;

namespace DusmpLauncher.Configuration;

/// <summary>Applies the selected low-workload graphics settings without replacing other settings.</summary>
internal static class PerformanceProfile
{
    private const string ModernFixConfig = "config/modernfix-mixins.properties";
    private const string JeiConfig = "config/jei/jei-client.ini";

    private static readonly Dictionary<string, string> Options = new()
    {
        ["renderDistance"] = "6", ["simulationDistance"] = "5", ["maxFps"] = "60",
        ["graphicsMode"] = "0", ["renderClouds"] = "\"false\"", ["particles"] = "2",
        ["mipmapLevels"] = "0", ["biomeBlendRadius"] = "0", ["entityDistanceScaling"] = "0.6",
        ["enableVsync"] = "false"
    };

    internal static bool IsProfileFile(string path) => path.Replace('\\', '/').ToLowerInvariant() is
        "options.txt" or "config/gpu_booster_config.txt" or ModernFixConfig or JeiConfig or
        "config/sodium-options.json" or "config/sodium-extra-options.json" or
        "config/roughlyenoughitems/config.json5" or "config/vista-client.toml";

    internal static bool Apply(string root, string? edition, LauncherConfig config, bool createBackup = true, bool compatibilityOnly = false)
    {
        var warningChanged = StandardConfigs.ApplyCompatibilityWarningDefault(root, config);
        if (config.Game.JvmPreset != JvmPresets.LowEnd) return warningChanged;
        var preSmp = string.Equals(edition, "pre-dusmp", StringComparison.OrdinalIgnoreCase);
        if (compatibilityOnly && !preSmp) return warningChanged;

        root = Path.GetFullPath(root);
        var applied = config.PerformanceProfileApplied ??= new Dictionary<string, int>();
        var generation = config.PerformanceProfileGeneration;
        bool changed = warningChanged;

        // Backups are kept outside the pack files and never overwritten.
        var backup = Path.Combine(root, ".dusmp-profile-backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff"));
        void Change(string relative, Func<string, string> transform, bool create = false)
        {
            var key = root + "|" + relative;
            // Invalidate only the old Pre-SMP ModernFix default. Other settings keep their saved generation.
            var stamp = preSmp && relative == ModernFixConfig ? ~generation : generation;
            if (applied.TryGetValue(key, out var previous) && previous == stamp) return;
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var exists = File.Exists(path);
            if (!exists && !create) return;
            ExternalLauncherManager.EnsureNoLinks(root, path);
            var old = exists ? File.ReadAllText(path) : "";
            var updated = transform(old);
            if (updated != old)
            {
                if (createBackup && exists)
                {
                    var save = Path.Combine(backup, relative.Replace('/', Path.DirectorySeparatorChar));
                    ExternalLauncherManager.EnsureNoLinks(root, save);
                    Directory.CreateDirectory(Path.GetDirectoryName(save)!);
                    File.Copy(path, save, false);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".dusmp.tmp";
                try
                {
                    File.WriteAllText(tmp, updated);
                    File.Move(tmp, path, overwrite: exists);
                }
                finally { File.Delete(tmp); }
            }
            applied[key] = stamp;
            changed = true;
        }

        if (preSmp)
        {
            if (HasMod(root, "modernfix"))
                Change(ModernFixConfig, text => SetLines(text, new() { ["mixin.perf.dynamic_resources"] = "false" }, '='), create: true);
            // The currently shipped Pre-SMP JEI exposes this setting. Islands' JEI does not.
            if (HasMod(root, "jei")) Change(JeiConfig, EnableJeiLowMemorySearch, create: true);
        }
        if (compatibilityOnly) return changed;

        if (!StandardConfigs.IsIslands(edition)) Change("options.txt", text => SetLines(text, Options, ':'), true);
        Change("config/gpu_booster_config.txt", text => SetLines(text, new() { ["renderbuffer_depth"] = "false" }, ':' ));
        if (!preSmp) Change(ModernFixConfig, text => SetLines(text, new() { ["mixin.perf.dynamic_resources"] = "true" }, '='));
        Change("config/sodium-options.json", text => PatchJson(text, """{"quality":{"weather_quality":"FAST","leaves_quality":"FAST","enable_vignette":false},"performance":{"chunk_builder_threads":2},"advanced":{"cpu_render_ahead_limit":2}}"""));
        Change("config/sodium-extra-options.json", text => PatchJson(text, """{"particle_settings":{"rain_splash":false}}"""));
        Change("config/roughlyenoughitems/config.json5", text => PatchJson5Values(text, new() { ["reduceMotion"] = "true", ["hideEntryPanelIfIdle"] = "true", ["horizontalEntriesBoundariesColumns"] = "5", ["verticalEntriesBoundariesRows"] = "8" }));
        Change("config/vista-client.toml", text => PatchToml(text));
        return changed;
    }

    private static bool HasMod(string root, string id)
    {
        var mods = Path.Combine(root, "mods");
        return Directory.Exists(mods) && Directory.EnumerateFiles(mods, "*.jar").Any(path =>
            Path.GetFileName(path).StartsWith(id + "-", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Equals(id + ".jar", StringComparison.OrdinalIgnoreCase));
    }

    private static string EnableJeiLowMemorySearch(string text)
    {
        const string setting = "\tlowMemorySlowSearchEnabled = true";
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var section = Regex.Match(text, @"(?m)^[ \t]*\[performance\][ \t]*(?:\r?\n|$)(?<body>(?:(?!^[ \t]*\[)[\s\S])*)");
        if (!section.Success)
            return text + (text.Length > 0 && !text.EndsWith('\n') ? newline : "") + "[performance]" + newline + setting + newline;

        var body = section.Groups["body"];
        var key = Regex.Match(body.Value, @"(?m)^[ \t]*lowMemorySlowSearchEnabled[ \t]*=[ \t]*(?<value>[^ \t#;\r\n]*)");
        if (key.Success)
        {
            var value = key.Groups["value"];
            return text.Remove(body.Index + value.Index, value.Length).Insert(body.Index + value.Index, "true");
        }

        var separator = body.Index > 0 && text[body.Index - 1] != '\n' ? newline : "";
        return text.Insert(body.Index, separator + setting + newline);
    }

    private static string SetLines(string text, Dictionary<string, string> values, char separator)
    {
        foreach (var (key, value) in values)
        {
            var pattern = @"(?m)^\s*" + Regex.Escape(key) + @"\s*" + Regex.Escape(separator.ToString()) + @"[^\r\n]*";
            var line = key + separator + value;
            text = Regex.IsMatch(text, pattern) ? Regex.Replace(text, pattern, _ => line) : text.TrimEnd('\r', '\n') + (text.Length > 0 ? "\n" : "") + line + "\n";
        }
        return text;
    }

    private static string PatchJson(string text, string patch)
    {
        var options = new JsonNodeOptions { PropertyNameCaseInsensitive = false };
        var root = JsonNode.Parse(text, options, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            ?? throw new InvalidDataException("Invalid mod configuration JSON.");
        Merge(root, JsonNode.Parse(patch)!.AsObject());
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
            if (value is JsonObject child)
            {
                if (target[key] is not JsonObject) target[key] = new JsonObject();
                Merge(target[key]!.AsObject(), child);
            }
            else target[key] = value?.DeepClone();
    }
    private static string PatchJson5Values(string text, Dictionary<string, string> values)
    {
        foreach (var (key, value) in values)
        {
            var pattern = @"(?m)([\""']?" + Regex.Escape(key) + @"[\""']?\s*:\s*)(?:true|false|[-+]?\d+(?:\.\d+)?)";
            // Missing keys are left alone rather than guessing where a JSON5 section belongs.
            text = Regex.Replace(text, pattern, match => match.Groups[1].Value + value);
        }
        return text;
    }
    private static string PatchToml(string text)
    {
        var values = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["mirror"] = new() { ["render_distance"] = "24", ["resolution_scale"] = "4" },
            ["mirror.recursion"] = new() { ["mode"] = "\"SHARED\"" },
            ["television"] = new() { ["render_distance"] = "24" },
            ["television.live_feed"] = new() { ["update_fps"] = "5.0", ["min_update_fps"] = "2.0", ["update_distance"] = "12.0", ["resolution_scale"] = "4" },
            ["wave_gate"] = new() { ["resolution_scale"] = "4" }
        };
        var section = "";
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var sectionMatch = Regex.Match(lines[i], @"^\s*\[([^\]]+)\]");
            if (sectionMatch.Success) { section = sectionMatch.Groups[1].Value.Trim(); continue; }
            if (!values.TryGetValue(section, out var fields)) continue;
            var match = Regex.Match(lines[i], @"^(\s*)([A-Za-z0-9_]+)(\s*=\s*)([^#\r\n]*)(.*)$");
            if (match.Success && fields.TryGetValue(match.Groups[2].Value, out var value))
                lines[i] = match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value + value + match.Groups[5].Value;
        }
        return string.Join("\n", lines);
    }
}
