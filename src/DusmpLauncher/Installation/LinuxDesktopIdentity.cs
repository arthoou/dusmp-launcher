using System.Text;

namespace DusmpLauncher.Installation;

/// <summary>
/// Linux only. The dock (GNOME, Dash to Dock, KDE...) ties a window to its icon
/// and to its pinned slot by matching the window's application id against a
/// <c>.desktop</c> file. Without a match the launcher shows up as a second,
/// unpinned entry with a generic icon that cannot be reordered, and the game
/// window, which Minecraft names "Minecraft* &lt;version&gt;", gets no icon at all.
/// </summary>
public static class LinuxDesktopIdentity
{
    public const string LauncherId = "dusmp-launcher";

    // GTK names the window after the executable, and WebKit keeps the page data
    // in a folder with that same name, so the name must not be changed: the dock
    // is taught to recognise it instead.
    private const string WindowClass = "DusmpLauncher";

    /// <summary>
    /// Writes the icons and the launcher's own desktop entry. It only touches an
    /// entry that already points at this executable (or that sits in the install
    /// folder), so a build run from somewhere else never hijacks the real one.
    /// </summary>
    public static void EnsureEntries(Func<string, Stream?> openAsset)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !Path.GetFileName(exe).Equals("DusmpLauncher", StringComparison.Ordinal)) return;

            var launcherIcon = WriteIcon(openAsset, "icon.png", "512x512", LauncherId);
            WriteIcon(openAsset, "minecraft.png", "256x256", "dusmp-minecraft");

            var entry = Path.Combine(ApplicationsDirectory(), LauncherId + ".desktop");
            var installDir = Path.Combine(Home(), ".local", "lib", "DUSMPLauncher");
            var ours = File.Exists(entry)
                ? File.ReadAllText(entry).Contains(Quote(exe), StringComparison.Ordinal)
                : string.Equals(Path.GetDirectoryName(exe), installDir, StringComparison.Ordinal);
            if (!ours) return;

            WriteIfChanged(entry, Entry("DUSMP Launcher", "Play DUSMP Minecraft", exe, launcherIcon ?? "application-x-executable", WindowClass));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not update the desktop entry: {ex.Message}");
        }
    }

    /// <summary>
    /// Minecraft names its window "Minecraft* 1.21.1" and sets no icon of its own,
    /// so a desktop entry with exactly that class gives it the grass block.
    /// </summary>
    public static void EnsureGameEntry(string? minecraftVersion)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(minecraftVersion)) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || minecraftVersion.Any(c => char.IsControl(c) || c == '"' || c == '\\')) return;
            var icon = Path.Combine(IconsDirectory("256x256"), "dusmp-minecraft.png");
            if (!File.Exists(icon)) return;

            var entry = Path.Combine(ApplicationsDirectory(), $"dusmp-minecraft-{minecraftVersion}.desktop");
            WriteIfChanged(entry, Entry($"Minecraft {minecraftVersion} (DUSMP)", "Minecraft started by the DUSMP Launcher", exe, icon, $"Minecraft* {minecraftVersion}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not update the game desktop entry: {ex.Message}");
        }
    }

    private static string Entry(string name, string comment, string exe, string icon, string wmClass) =>
        "[Desktop Entry]\nType=Application\n" +
        $"Name={name}\nComment={comment}\nExec={Quote(exe)}\nIcon={icon}\n" +
        $"Terminal=false\nCategories=Game;\nStartupNotify=true\nStartupWMClass={wmClass}\n";

    private static string Quote(string path) =>
        "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`").Replace("%", "%%") + "\"";

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string DataHome() =>
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x && Path.IsPathRooted(x)
            ? x : Path.Combine(Home(), ".local", "share");

    private static string ApplicationsDirectory() => Directory.CreateDirectory(Path.Combine(DataHome(), "applications")).FullName;

    private static string IconsDirectory(string size) => Path.Combine(DataHome(), "icons", "hicolor", size, "apps");

    private static string? WriteIcon(Func<string, Stream?> openAsset, string asset, string size, string name)
    {
        using var source = openAsset(asset);
        if (source is null) return null;
        var directory = Directory.CreateDirectory(IconsDirectory(size)).FullName;
        var target = Path.Combine(directory, name + ".png");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
        {
            var temp = target + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        return target;
    }

    private static void WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content) return;
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
