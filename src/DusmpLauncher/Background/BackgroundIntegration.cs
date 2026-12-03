using System.Diagnostics;
using DusmpLauncher.Configuration;
using DusmpLauncher.Core;

namespace DusmpLauncher.Background;

/// <summary>What the window does to keep the agent and its autostart entry in step with the settings.</summary>
public sealed class BackgroundIntegration
{
    private readonly LauncherPaths _paths;
    private readonly string _updateRoot;
    private readonly string _executable;
    private readonly AutostartManager _autostart = new();
    private volatile bool _enabled;

    public BackgroundIntegration(LauncherPaths paths, string updateRoot, string executable)
    {
        _paths = paths;
        _updateRoot = updateRoot;
        _executable = executable;
    }

    public bool AgentRunning => _enabled && LocalChannel.Send(LocalChannel.AgentName(_paths), "ping", 150) is not null;

    public void Apply(LauncherConfig config)
    {
        _enabled = config.KeepInBackground;
        try
        {
            // An AppImage's own path is a temporary mount that changes every run.
            var target = Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image ? image : _executable;
            var icon = Path.Combine(Path.GetDirectoryName(_executable)!, "icon.png");
            _autostart.Apply(_enabled && config.StartWithSystem, target, File.Exists(icon) ? icon : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"autostart not updated: {ex.Message}");
        }

        if (!_enabled)
        {
            if (File.Exists(BackgroundAgent.AgentLockPath(_updateRoot)) && IsAgentActive())
                LocalChannel.Send(LocalChannel.AgentName(_paths), "quit");
            return;
        }
        if (!IsAgentActive())
        {
            StartAgent();
            return;
        }
        ReconcileTray(config);
        LocalChannel.Send(LocalChannel.AgentName(_paths), "presence", 150);
    }

    /// <summary>
    /// The icon is decided when the agent starts, so a changed setting (or a switch to an external
    /// launcher) restarts the agent in the background instead of leaving the old choice in place.
    /// </summary>
    private void ReconcileTray(LauncherConfig config)
    {
        var shown = LocalChannel.Send(LocalChannel.AgentName(_paths), "tray", 300);
        if (shown is null || shown == (TrayPolicy.ShouldShow(config) ? "1" : "0")) return;
        _ = Task.Run(() =>
        {
            try
            {
                LocalChannel.Send(LocalChannel.AgentName(_paths), "quit");
                var waited = Stopwatch.StartNew();
                while (waited.Elapsed < TimeSpan.FromSeconds(12))
                {
                    if (!IsAgentActive())
                    {
                        StartAgent();
                        return;
                    }
                    Thread.Sleep(200);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"agent not restarted: {ex.Message}"); }
        });
    }

    /// <summary>Tells the agent whether the window is the one in front, which is when the profile says "idling".</summary>
    public void WindowFocusChanged(bool focused)
    {
        if (_enabled)
            _ = Task.Run(() => LocalChannel.Send(LocalChannel.AgentName(_paths), focused ? "focus 1" : "focus 0", 300));
    }

    public void WindowClosed()
    {
        if (_enabled) LocalChannel.Send(LocalChannel.AgentName(_paths), "focus 0", 300);
    }

    /// <summary>Windows cannot swap an executable that a second process is still running.</summary>
    public void ReleaseExecutable()
    {
        LocalChannel.Send(LocalChannel.AgentName(_paths), "quit");
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(12))
        {
            using (var free = UpdateProcessLockProbe()) if (free is not null) return;
            Thread.Sleep(200);
        }
        Console.Error.WriteLine("the background agent did not stop in time");
    }

    private Updates.UpdateProcessLock? UpdateProcessLockProbe() =>
        Updates.UpdateProcessLock.TryAcquire(BackgroundAgent.AgentLockPath(_updateRoot));

    private bool IsAgentActive()
    {
        using var free = UpdateProcessLockProbe();
        return free is null;
    }

    private void StartAgent()
    {
        if (!_enabled) return;
        try
        {
            var start = new ProcessStartInfo(_executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(_executable)! };
            start.ArgumentList.Add("--background");
            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"background agent not started: {ex.Message}");
        }
    }
}
