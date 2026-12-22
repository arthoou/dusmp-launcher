namespace DusmpLauncher.Core;

/// <summary>
/// The grass-block icon shipped with the launcher, written once to the cache so
/// the game can be pointed at it. macOS takes the Dock icon of a Java program
/// from <c>-Xdock:icon</c>; Windows and Linux already get theirs elsewhere.
/// </summary>
public static class MinecraftIcon
{
    public static string CachePath => Path.Combine(LauncherPaths.Resolve().Cache, "minecraft-icon.png");

    /// <summary>The same icon pre-baked as 32/64/128 px ARGB, ready for X11's _NET_WM_ICON.</summary>
    public static string ArgbPath => Path.Combine(LauncherPaths.Resolve().Cache, "minecraft-icon.argb");

    public static void EnsureFile(Func<string, Stream?> openAsset)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            Copy(openAsset, "minecraft.png", CachePath);
            if (OperatingSystem.IsLinux()) Copy(openAsset, "minecraft-icon.argb", ArgbPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A missing icon is cosmetic.
        }
    }

    private static void Copy(Func<string, Stream?> openAsset, string asset, string target)
    {
        using var source = openAsset(asset);
        if (source is null) return;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
            File.WriteAllBytes(target, bytes);
    }

    /// <summary>The extra JVM arguments that give the game its Dock icon on macOS.</summary>
    public static IEnumerable<string> MacDockArguments()
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(CachePath)) return Array.Empty<string>();
        return new[] { "-Xdock:name=Minecraft", "-Xdock:icon=" + CachePath };
    }
}
