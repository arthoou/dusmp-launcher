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
    Expect(File.ReadAllText(options).Contains("renderDistance:6"), "Islands should seed the captured options.");

    const string editedOptions = "renderDistance:12\n";
    File.WriteAllText(options, editedOptions);
    StandardConfigs.ApplyDefaults(islands, "islands", lowEnd: true);
    var low = File.ReadAllText(dh);
    Expect(low.Contains("lodChunkRenderDistanceRadius = 32") && low.Contains("syncOnLoadRateLimit = 50"), "Low-end should replace the unchanged Standard template.");
    Expect(File.ReadAllText(options) == editedOptions, "An Islands options file must survive a preset change.");

    var editedDh = low.Replace("syncOnLoadRateLimit = 50", "syncOnLoadRateLimit = 45");
    File.WriteAllText(dh, editedDh);
    StandardConfigs.ApplyDefaults(islands, "islands", lowEnd: false);
    Expect(File.ReadAllText(dh) == editedDh, "A customized Distant Horizons config must survive a preset change.");

    var disabled = Profile("disabled", enabled: false);
    StandardConfigs.ApplyDefaults(disabled, "pre-dusmp", lowEnd: true);
    Expect(!File.Exists(Path.Combine(disabled, "config", "DistantHorizons.toml")), "A disabled mod should not get a config.");
    Expect(!File.Exists(Path.Combine(disabled, "options.txt")), "Islands options must not be used by Pre-DUSMP.");

    Console.WriteLine("PASS: Islands options and Distant Horizons profile defaults preserve player edits.");
}
finally { Directory.Delete(work, recursive: true); }
