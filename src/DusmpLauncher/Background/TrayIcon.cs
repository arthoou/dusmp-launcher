namespace DusmpLauncher.Background;

public enum TrayState { Normal, Updating, Error }

/// <summary>A menu line. Without an action it is a status line and cannot be clicked.</summary>
public sealed record TrayItem(string Id, string Label, Action? Activate = null, bool SeparatorBefore = false);

public interface ITrayIcon : IDisposable
{
    /// <summary>False when the desktop has nowhere to show the icon.</summary>
    bool Visible { get; }
    void SetMenu(IReadOnlyList<TrayItem> items);
    void SetLabel(string id, string label);
    void SetState(TrayState state, string tooltip);
    void Notify(string title, string body, bool isError);

    /// <summary>Owns the calling thread until <see cref="Quit"/>.</summary>
    void Run();
    void Quit();
}

/// <summary>For sessions with no tray: the updates keep running and the launcher window manages them.</summary>
public sealed class NoTrayIcon : ITrayIcon
{
    private readonly ManualResetEventSlim _quit = new();
    public bool Visible => false;
    public void SetMenu(IReadOnlyList<TrayItem> items) { }
    public void SetLabel(string id, string label) { }
    public void SetState(TrayState state, string tooltip) { }
    public void Notify(string title, string body, bool isError) => DesktopNotifier.Show(title, body, null);
    public void Run() => _quit.Wait();
    public void Quit() => _quit.Set();
    public void Dispose() => _quit.Dispose();
}

public static class TrayIconFactory
{
    public static ITrayIcon Create(string iconDirectory)
    {
        try
        {
            // An escape hatch for a desktop where the icon misbehaves: the updates keep running without it.
            if (Environment.GetEnvironmentVariable("DUSMP_NO_TRAY") is "1" or "true") return new NoTrayIcon();
            if (OperatingSystem.IsWindows()) return new WindowsTrayIcon(iconDirectory);
            if (OperatingSystem.IsLinux()) return new LinuxTrayIcon(iconDirectory);
            if (OperatingSystem.IsMacOS()) return new MacTrayIcon(iconDirectory);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine($"no tray icon: {ex.Message}");
        }
        return new NoTrayIcon();
    }
}

public static class DesktopNotifier
{
    // Inside an AppleScript string only the quote and the backslash mean anything.
    internal static string AppleScriptText(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");

    /// <summary>Linux and macOS: Windows shows these as balloons from the tray icon.</summary>
    public static void Show(string title, string body, string? iconPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var script = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false };
                script.ArgumentList.Add("-e");
                script.ArgumentList.Add($"display notification \"{AppleScriptText(body)}\" with title \"{AppleScriptText(title)}\"");
                using var process = System.Diagnostics.Process.Start(script);
            }
            catch (System.ComponentModel.Win32Exception ex) { Console.Error.WriteLine($"no desktop notification: {ex.Message}"); }
            return;
        }
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("notify-send") { UseShellExecute = false };
            start.ArgumentList.Add("--app-name=DUSMP Launcher");
            if (iconPath is not null) start.ArgumentList.Add("--icon=" + iconPath);
            start.ArgumentList.Add(title);
            start.ArgumentList.Add(body);
            using var process = System.Diagnostics.Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception ex) { Console.Error.WriteLine($"no desktop notification: {ex.Message}"); }
    }
}
