using System.Reflection;

namespace DusmpLauncher.Configuration;

/// <summary>
/// Configs the launcher ships as the standard for every profile, whatever the device preset.
/// A profile gets them once per <see cref="Revision"/> (after a backup of what was there), and
/// again whenever the player switches the matching optional mod on, since that is an explicit
/// "set it up for me".
/// </summary>
internal static class StandardConfigs
{
    /// <summary>Raise it to push a changed template to profiles that already took the old one.</summary>
    public const int Revision = 1;

    public const string DistantHorizonsPath = "config/DistantHorizons.toml";
    private const string DistantHorizonsResource = "DusmpLauncher.Resources.DistantHorizons.toml";

    /// <summary>Files this class writes, so a modpack update that replaces one makes it apply again.</summary>
    public static bool Owns(string relative) => string.Equals(relative.Replace('\\', '/'), DistantHorizonsPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The optional-mod ids carry the version (distanthorizons-3-3-2-...), so they are matched by name.</summary>
    public static bool IsDistantHorizonsMod(string? modId) => modId?.StartsWith("distanthorizons", StringComparison.OrdinalIgnoreCase) == true;

    public static string Key(string root, string relative) => root + "|" + relative;

    /// <summary>Distant Horizons only reads its config when its jar is there and switched on.</summary>
    public static bool HasDistantHorizons(string root)
    {
        var mods = Path.Combine(root, "mods");
        return Directory.Exists(mods) && Directory.EnumerateFiles(mods, "*.jar").Any(file =>
            Path.GetFileName(file).StartsWith("DistantHorizons", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Writes the standard to profiles that have not taken this revision yet.</summary>
    public static void ApplyDefaults(string root, Func<string, bool> shouldApply, Action<string> applied, bool createBackup = true)
    {
        if (!HasDistantHorizons(root) || !shouldApply(DistantHorizonsPath)) return;
        Write(root, DistantHorizonsPath, DistantHorizonsResource, createBackup);
        applied(DistantHorizonsPath);
    }

    /// <summary>Replaces the config with the standard, keeping a copy of what the player had.</summary>
    public static void Overwrite(string root, string relative, bool createBackup = true)
    {
        if (!Owns(relative)) throw new ArgumentException("Not a standard config.", nameof(relative));
        Write(root, DistantHorizonsPath, DistantHorizonsResource, createBackup);
    }

    private static void Write(string root, string relative, string resource, bool createBackup)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The standard config {resource} is missing from the launcher.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();

        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path))
        {
            if (File.ReadAllText(path) == text) return;
            if (createBackup)
            {
                var save = Path.Combine(root, ".dusmp-profile-backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff"), relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(save)!);
                File.Copy(path, save, false);
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".dusmp-profile.tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, true);
    }
}
