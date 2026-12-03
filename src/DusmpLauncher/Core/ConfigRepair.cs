namespace DusmpLauncher.Core;

/// <summary>
/// Clears JSON config files that hold nothing, before the game starts.
///
/// Several mods write their config by truncating the file and then filling it,
/// so a game killed at the wrong moment leaves it empty. Gson reads an empty file
/// as null, the mod saves that null back, and from then on the file says
/// <c>null</c> on every start: the mod dereferences it during construction, and
/// the whole game comes down with it. Removing the file is lossless, since it held
/// no settings, and the mod writes its defaults when the file is absent.
/// </summary>
public static class ConfigRepair
{
    /// <summary>Anything longer than this has content, and is not read at all.</summary>
    private const long LargestEmptyFile = 16;

    /// <summary>Returns the removed paths, relative to <paramref name="gameDirectory"/>.</summary>
    public static IReadOnlyList<string> RemoveEmptyJson(string gameDirectory)
    {
        var removed = new List<string>();
        var config = Path.Combine(gameDirectory, "config");
        if (!Directory.Exists(config)) return removed;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var path in Directory.EnumerateFiles(config, "*", options))
        {
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".json5", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                if (new FileInfo(path).Length > LargestEmptyFile) continue;
                var text = File.ReadAllText(path).Trim().Trim('﻿').Trim();
                if (text.Length != 0 && text != "null") continue;

                File.Delete(path);
                removed.Add(Path.GetRelativePath(gameDirectory, path).Replace('\\', '/'));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be touched must not stop the game from starting.
                Console.Error.WriteLine($"could not check {path}: {ex.GetType().Name}");
            }
        }

        return removed;
    }
}
