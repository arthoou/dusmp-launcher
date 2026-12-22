namespace DusmpLauncher.Core;

/// <summary>
/// The grass-block icon shipped with the launcher, written once to the cache so
/// the game can be pointed at it. macOS takes the Dock icon of a Java program
/// from <c>-Xdock:icon</c>; Windows and Linux already get theirs elsewhere.
/// </summary>
public static class MinecraftIcon
{
    public static string CachePath => Path.Combine(LauncherPaths.Resolve().Cache, "minecraft-icon.png");

    public static void EnsureFile(Func<string, Stream?> openAsset)
    {
        try
        {
            using var source = openAsset("minecraft.png");
            if (source is null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (!File.Exists(CachePath) || !File.ReadAllBytes(CachePath).AsSpan().SequenceEqual(bytes))
                File.WriteAllBytes(CachePath, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A missing icon is cosmetic.
        }
    }

    /// <summary>The extra JVM arguments that give the game its Dock icon on macOS.</summary>
    public static IEnumerable<string> MacDockArguments()
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(CachePath)) return Array.Empty<string>();
        return new[] { "-Xdock:name=Minecraft", "-Xdock:icon=" + CachePath };
    }
}
