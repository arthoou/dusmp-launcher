using DusmpLauncher.Configuration;

static void Expect(bool ok, string detail)
{
    if (!ok) throw new InvalidOperationException(detail);
}

var work = Path.Combine(Path.GetTempPath(), "dusmp-stdcfg-" + Guid.NewGuid().ToString("N"));
try
{
    string Profile(string name, bool enabled = true)
    {
        var root = Path.Combine(work, name);
        var mods = Directory.CreateDirectory(Path.Combine(root, "mods"));
        File.WriteAllText(Path.Combine(mods.FullName, enabled ? "DistantHorizons-example.jar" : "DistantHorizons-example.jar.disabled"), "");
        return root;
    }

    var islands = Profile("islands");
    var dh = Path.Combine(islands, "config", "DistantHorizons.toml");
    var options = Path.Combine(islands, "options.txt");
    StandardConfigs.ApplyDefaults(islands, "islands", lowEnd: false);
    Expect(File.ReadAllText(dh).Contains("syncOnLoadRateLimit = 100"), "Standard should seed the fast-sync template.");
    Expect(File.ReadAllText(dh).Contains("showModCompatibilityWarningsOnStartup = false"), "New standard profiles should disable the compatibility warning.");
    Expect(File.ReadAllText(options).Contains("renderDistance:6"), "Islands should seed the captured options.");

    const string editedOptions = "renderDistance:12\n";
    File.WriteAllText(options, editedOptions);
    StandardConfigs.ApplyDefaults(islands, "islands", lowEnd: true);
    var low = File.ReadAllText(dh);
    Expect(low.Contains("lodChunkRenderDistanceRadius = 32") && low.Contains("syncOnLoadRateLimit = 50"), "Low-end should replace the unchanged Standard template.");
    Expect(low.Contains("showModCompatibilityWarningsOnStartup = false"), "New low-end profiles should disable the compatibility warning.");
    Expect(File.ReadAllText(options) == editedOptions, "An Islands options file must survive a preset change.");

    var editedDh = low.Replace("syncOnLoadRateLimit = 50", "syncOnLoadRateLimit = 45");
    File.WriteAllText(dh, editedDh);
    StandardConfigs.ApplyDefaults(islands, "islands", lowEnd: false);
    Expect(File.ReadAllText(dh) == editedDh, "A customized Distant Horizons config must survive a preset change.");

    foreach (var preset in new[] { JvmPresets.LowEnd, JvmPresets.Smooth })
    {
        var existing = Profile("existing-" + preset);
        var configPath = Path.Combine(existing, "config", "DistantHorizons.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        const string original = "[common.logging.warning]\r\n  showModCompatibilityWarningsOnStartup = true # player note\r\n  showLowMemoryWarningOnStartup = true\r\n[other]\r\n  customSetting = 7\r\n";
        File.WriteAllText(configPath, original);
        var config = new LauncherConfig { Game = new GameSettings { JvmPreset = preset } };
        Expect(PerformanceProfile.Apply(existing, "islands", config, compatibilityOnly: true), "Update existing profiles for both device presets.");
        var updated = original.Replace("showModCompatibilityWarningsOnStartup = true", "showModCompatibilityWarningsOnStartup = false");
        Expect(File.ReadAllText(configPath) == updated, "Only the requested setting should change.");
        File.WriteAllText(configPath, original);
        Expect(!PerformanceProfile.Apply(existing, "islands", config, compatibilityOnly: true), "Respect a later player change.");
        Expect(File.ReadAllText(configPath) == original, "Do not repeatedly disable a player-enabled warning.");
    }

    var disabled = Profile("disabled", enabled: false);
    StandardConfigs.ApplyDefaults(disabled, "pre-dusmp", lowEnd: true);
    Expect(!File.Exists(Path.Combine(disabled, "config", "DistantHorizons.toml")), "A disabled mod should not get a config.");
    Expect(!File.Exists(Path.Combine(disabled, "options.txt")), "Islands options must not be used by Pre-DUSMP.");

    var preSmp = Profile("pre-smp");
    File.WriteAllText(Path.Combine(preSmp, "mods", "modernfix-neoforge.jar"), "");
    File.WriteAllText(Path.Combine(preSmp, "mods", "jei-neoforge.jar"), "");
    Directory.CreateDirectory(Path.Combine(preSmp, "config", "jei"));
    const string modernFixRelative = "config/modernfix-mixins.properties";
    var modernFix = Path.Combine(preSmp, modernFixRelative);
    var jei = Path.Combine(preSmp, "config", "jei", "jei-client.ini");
    File.WriteAllText(modernFix, "mixin.perf.dynamic_resources=true\notherSetting=true\n");
    File.WriteAllText(jei, "[performance]\r\n\tlowMemorySlowSearchEnabled = false  # keep\r\n[lookups]\r\n\tlookupBlockTagsEnabled = false\r\n");
    var profileConfig = new LauncherConfig { Game = new GameSettings { JvmPreset = JvmPresets.LowEnd } };
    profileConfig.PerformanceProfileApplied[Path.GetFullPath(preSmp) + "|" + modernFixRelative] = profileConfig.PerformanceProfileGeneration;
    Expect(PerformanceProfile.Apply(preSmp, "pre-dusmp", profileConfig, compatibilityOnly: true), "Migrate the previous Pre-SMP defaults.");
    Expect(File.ReadAllText(modernFix) == "mixin.perf.dynamic_resources=false\notherSetting=true\n", "Disable Dynamic Resources without changing other flags.");
    Expect(File.ReadAllText(jei) == "[performance]\r\n\tlowMemorySlowSearchEnabled = true  # keep\r\n[lookups]\r\n\tlookupBlockTagsEnabled = false\r\n", "Keep unrelated JEI settings and comments.");
    Expect(!PerformanceProfile.Apply(preSmp, "pre-dusmp", profileConfig, compatibilityOnly: true), "Apply the new settings once per profile.");
    PerformanceProfile.Apply(islands, "islands", profileConfig, compatibilityOnly: true);
    Expect(!File.Exists(Path.Combine(islands, "config", "jei", "jei-client.ini")),
        "Do not apply Pre-SMP compatibility settings to Islands.");

    Console.WriteLine("PASS: Islands options and Distant Horizons profile defaults preserve player edits.");
}
finally { Directory.Delete(work, recursive: true); }
