using System.Text;

namespace DusmpLauncher.Background;

/// <summary>
/// Starts the background agent when the user signs in, through what each system
/// offers per user: the Run key on Windows and XDG Autostart on Linux, which both
/// GNOME and KDE honour. Neither needs elevation.
/// </summary>
public sealed class AutostartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "DUSMP Launcher";
    private readonly string _desktopFile;

    public AutostartManager(string? configHome = null)
    {
        var root = configHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        _desktopFile = Path.Combine(root, "autostart", "dusmp-launcher.desktop");
    }

    /// <summary>Writes or removes the entry. Safe to call on every start.</summary>
    public void Apply(bool enabled, string executable, string? iconPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue(RunValue, $"\"{executable}\" --background");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            ApplyMac(enabled, executable);
            return;
        }

        if (!enabled)
        {
            File.Delete(_desktopFile);
            return;
        }

        var content = DesktopEntry(executable, iconPath);
        if (File.Exists(_desktopFile) && File.ReadAllText(_desktopFile) == content) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_desktopFile)!);
        var temporary = _desktopFile + ".tmp";
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        File.Move(temporary, _desktopFile, overwrite: true);
    }

    // A LaunchAgent in the user's folder: macOS starts it at login with no elevation.
    private static string MacAgentFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", MacLabel + ".plist");

    internal const string MacLabel = "online.dusmp.launcher";

    private static void ApplyMac(bool enabled, string executable)
    {
        var file = MacAgentFile();
        if (!enabled) { File.Delete(file); return; }
        var content = LaunchAgentPlist(executable);
        if (File.Exists(file) && File.ReadAllText(file) == content) return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        File.Move(temporary, file, overwrite: true);
    }

    internal static string LaunchAgentPlist(string executable)
    {
        string Escape(string value) => System.Security.SecurityElement.Escape(value) ?? "";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key><string>{MacLabel}</string>
              <key>ProgramArguments</key>
              <array><string>{Escape(executable)}</string><string>--background</string></array>
              <key>RunAtLoad</key><true/>
              <key>LimitLoadToSessionType</key><string>Aqua</string>
              <key>AssociatedBundleIdentifiers</key><string>online.dusmp.launcher</string>
            </dict>
            </plist>
            """ + "\n";
    }

    public bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is not null;
        }
        if (OperatingSystem.IsMacOS()) return File.Exists(MacAgentFile());
        return File.Exists(_desktopFile);
    }

    internal static string DesktopEntry(string executable, string? iconPath)
    {
        var builder = new StringBuilder();
        builder.Append("[Desktop Entry]\nType=Application\nName=DUSMP Launcher\n");
        builder.Append("Comment=Keeps DUSMP up to date in the background\n");
        builder.Append($"Exec=\"{QuoteExec(executable)}\" --background\n");
        if (!string.IsNullOrWhiteSpace(iconPath)) builder.Append($"Icon={iconPath.Replace("\\", "\\\\")}\n");
        builder.Append("Terminal=false\nX-GNOME-Autostart-enabled=true\nX-KDE-autostart-after=panel\n");
        return builder.ToString();
    }

    // Exec has its own quoting, and a literal % would otherwise be a field code.
    private static string QuoteExec(string value) => value
        .Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("$", "\\\\$").Replace("`", "\\\\`").Replace("%", "%%");
}
