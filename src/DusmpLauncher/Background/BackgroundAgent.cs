using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using DusmpLauncher.Configuration;
using DusmpLauncher.Core;
using DusmpLauncher.Diagnostics;
using DusmpLauncher.Localization;
using DusmpLauncher.Network;
using DusmpLauncher.Updates;

namespace DusmpLauncher.Background;

/// <summary>
/// The process behind <c>--background</c>: tray icon plus the update loop. It is
/// separate from the window so that closing the window leaves it running and so
/// that neither one needs the other to keep itself up to date.
/// </summary>
public sealed class BackgroundAgent
{
    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60),
    };

    private readonly LauncherPaths _paths;
    private readonly string _updateRoot;
    private readonly string _executable;
    private readonly UpdateStatusStore _status;
    private readonly LanguageManager _languages = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ITrayIcon _tray;
    private CancellationTokenSource? _currentRun;
    private DiscordPresence? _discord;
    private volatile bool _windowFocused;
    private readonly SemaphoreSlim _presenceWake = new(0, 1);
    private readonly bool _trayShown;
    private string? _lastNotifiedError;
    private bool _yielded;

    private BackgroundAgent(LauncherPaths paths, string updateRoot, string executable, ITrayIcon tray, bool trayShown)
    {
        _trayShown = trayShown;
        _paths = paths;
        _updateRoot = updateRoot;
        _executable = executable;
        _status = new UpdateStatusStore(updateRoot);
        _tray = tray;
    }

    public static string AgentLockPath(string updateRoot) => Path.Combine(updateRoot, "agent.lock");

    public static int Run(LauncherPaths paths, string updateRoot, string executable, string? confirmPlan, string? confirmNonce, string? macConfirm = null)
    {
        using var single = UpdateProcessLock.TryAcquire(AgentLockPath(updateRoot));
        if (single is null) return 0;

        var startup = new ConfigStore(paths);
        try { startup.LoadAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception ex) { LauncherDiagnostics.Record("startup", "LoadAgentConfiguration", ex); }
        var enabled = startup.Current.KeepInBackground;
        if (!enabled && confirmPlan is null && macConfirm is null) return 0;

        AgentLog.Start(Path.Combine(paths.Logs, "agent.log"));
        Console.WriteLine($"agent {LauncherCore.LauncherVersion} starting, pid {Environment.ProcessId}");
        var showTray = enabled && TrayPolicy.ShouldShow(startup.Current);
        Console.WriteLine($"tray icon: {(showTray ? "shown" : "hidden")} ({startup.Current.TrayIcon}, {startup.Current.PlayMode})");
        using var tray = showTray ? TrayIconFactory.Create(ExtractTrayIcons(paths)) : new NoTrayIcon();
        var agent = new BackgroundAgent(paths, updateRoot, executable, tray, showTray);
        using var channel = LocalChannel.Serve(LocalChannel.AgentName(paths), agent.HandleCommand);
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; agent.Shutdown(); });
        var worker = Task.Run(() => agent.WorkAsync(confirmPlan, confirmNonce, macConfirm));
        var presence = enabled ? Task.Run(() => agent.PresenceLoopAsync()) : Task.CompletedTask;
        var playTime = enabled ? Task.Run(() => agent.PlayTimeLoopAsync()) : Task.CompletedTask;
        tray.Run();
        agent._stop.Cancel();
        try { presence.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        try { playTime.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        agent._discord?.Dispose();
        try { worker.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException ex) { Console.Error.WriteLine($"agent stopped with: {ex.InnerException?.Message}"); }
        Console.WriteLine("agent stopped");
        return 0;
    }

    private string HandleCommand(string command)
    {
        switch (command)
        {
            case "ping": return LauncherCore.LauncherVersion;
            case "check": Wake(); return "ok";
            case "tray": return _trayShown ? "1" : "0";
            case "focus 1": _windowFocused = true; WakePresence(); return "ok";
            case "focus 0": _windowFocused = false; WakePresence(); return "ok";
            case "presence": WakePresence(); return "ok";
            case "quit": Shutdown(); return "ok";
            case "yield":
                _yielded = true;
                try { _currentRun?.Cancel(); } catch (ObjectDisposedException) { }
                return "ok";
            default: return "unknown";
        }
    }

    private void WakePresence() { try { _presenceWake.Release(); } catch (SemaphoreFullException) { } }

    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

    private void Shutdown()
    {
        _stop.Cancel();
        _tray.Quit();
    }

    private async Task WorkAsync(string? confirmPlan, string? confirmNonce, string? macConfirm)
    {
        var config = new ConfigStore(_paths);
        await config.LoadAsync(_stop.Token).ConfigureAwait(false);
        await _languages.SetLanguageAsync(config.Current.Language ?? "en-US", _stop.Token).ConfigureAwait(false);
        BuildMenu();
        _status.Change(s => s with { TrayAvailable = _tray.Visible, Launcher = s.Launcher with { InstalledVersion = LauncherCore.LauncherVersion } });

        if (macConfirm is not null)
        {
            try
            {
                await MacBundleUpdate.ConfirmAsync(macConfirm, _updateRoot, LauncherCore.LauncherVersion).ConfigureAwait(false);
                _tray.Notify(T("notify.updated.title"), T("notify.updated.body", ("name", "DUSMP Launcher"), ("version", LauncherCore.LauncherVersion)), false);
            }
            catch (Exception ex) { Console.Error.WriteLine($"update confirmation failed: {ex.Message}"); }
        }

        if (confirmPlan is not null && confirmNonce is not null)
        {
            try
            {
                await UpdateTransaction.ConfirmAsync(confirmPlan, confirmNonce).ConfigureAwait(false);
                _tray.Notify(T("notify.launcherUpdated.title"), T("notify.updated.body", ("name", "DUSMP Launcher"), ("version", LauncherCore.LauncherVersion)), false);
            }
            catch (Exception ex)
            {
                // Without the confirmation the helper rolls this version back.
                Console.Error.WriteLine($"update confirmation failed: {ex.Message}");
                Shutdown();
                return;
            }
        }

        // An update helper may restart us just to confirm the installed executable.
        if (!config.Current.KeepInBackground) { Shutdown(); return; }

        // A session that has just opened is busy, and the network may still be coming up.
        await Sleep(StartupDelay()).ConfigureAwait(false);
        var failures = 0;
        var poll = PollInterval();
        while (!_stop.IsCancellationRequested)
        {
            var outcome = await CycleAsync(config).ConfigureAwait(false);
            if (outcome == UpdateOutcome.Restarting) { Shutdown(); return; }
            failures = outcome is UpdateOutcome.Offline or UpdateOutcome.Failed ? failures + 1 : 0;
            var delay = outcome switch
            {
                UpdateOutcome.Offline or UpdateOutcome.Failed => RetryDelay(failures),
                UpdateOutcome.Deferred or UpdateOutcome.Busy => TimeSpan.FromMinutes(5),
                _ => poll,
            };
            _status.Change(s => s with { NextRetry = DateTimeOffset.UtcNow + delay });
            await WaitForNextAsync(delay).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the Discord profile line in step with what the player is doing, for as long as the agent lives.</summary>
    private async Task PresenceLoopAsync()
    {
        var applicationId = PresenceTracker.ApplicationId();
        if (applicationId is null) { Console.WriteLine("discord presence: no application id, disabled"); return; }
        var config = new ConfigStore(_paths);
        var tracker = new PresenceTracker(_paths.Root, () =>
        {
            // The agent holds this lock only while it updates; anyone else holding it is the window.
            if (_currentRun is not null) return false;
            using var probe = UpdateProcessLock.TryAcquire(Path.Combine(_updateRoot, "instance.lock"));
            return probe is null;
        }, () => _windowFocused);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await config.LoadAsync(_stop.Token).ConfigureAwait(false);
                if (config.Current.DiscordPresence)
                {
                    _discord ??= new DiscordPresence(applicationId);
                    var activity = tracker.Current(config.Current.Language);
                    // No activity clears the profile, and a closed Discord is simply tried again later.
                    if (activity is null && _discord.Connected) _discord.Clear();
                    else if (activity is not null) _discord.Update(activity);
                }
                else if (_discord is not null && _discord.Connected) { _discord.Clear(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.Error.WriteLine($"discord presence: {ex.Message}"); }
            // Focus changes wake this at once; otherwise a pass every few seconds is plenty.
            try { await _presenceWake.WaitAsync(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false); await Task.Delay(1500, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Counts the time a DUSMP game is running, by the edition it belongs to. The agent sees every
    /// launch (this launcher or an external one) and keeps going with the window closed.
    /// </summary>
    private async Task PlayTimeLoopAsync()
    {
        var store = new PlayTimeStore(_paths);
        var last = Stopwatch.GetTimestamp();
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            // Real elapsed time, but never more than a pass or two: a sleeping computer is not play time.
            var now = Stopwatch.GetTimestamp();
            var elapsed = Math.Min(Stopwatch.GetElapsedTime(last, now).TotalSeconds, 30);
            last = now;
            try
            {
                if (MinecraftProcesses.FindClient(arguments => PresenceTracker.IsOurs(arguments, _paths.Root)) is { } game)
                    store.Add(PlayTimeStore.FromEdition(PresenceTracker.EditionOf(game.Arguments)), elapsed);
            }
            catch (Exception ex) { Console.Error.WriteLine($"play time: {ex.Message}"); }
        }
    }

    private async Task<UpdateOutcome> CycleAsync(ConfigStore config)
    {
        // The window owns the installation while it is open and runs its own checks.
        using var window = UpdateProcessLock.TryAcquire(Path.Combine(_updateRoot, "instance.lock"));
        if (window is null) { RefreshTray(); return UpdateOutcome.UpToDate; }

        _yielded = false;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _currentRun = run;
        try
        {
            await config.LoadAsync(run.Token).ConfigureAwait(false);
            await _languages.SetLanguageAsync(config.Current.Language ?? "en-US", run.Token).ConfigureAwait(false);
            using var http = Program.CreateHttpClient();
            var api = new ApiClient(http, ApiEndpoints.ResolveBaseUrl());
            using var launcher = Program.CanSelfUpdate(_executable)
                ? new LauncherUpdateService(config, _updateRoot, _executable, LauncherCore.LauncherVersion) { RestartInBackground = true } : null;
            var coordinator = new UpdateCoordinator(_updateRoot, new ConnectivityChecker(api), launcher, _status,
                (progress, ct) => new BackgroundUpdater(_paths, ct, config, ignoreOwnLauncher: true) { Progress = progress }.RunOnceAsync(),
                LauncherCore.LauncherVersion);

            _tray.SetState(TrayState.Updating, T("updates.state.checking"));
            var before = _status.Read();
            var outcome = await coordinator.RunAsync(installLauncher: true, run.Token).ConfigureAwait(false);
            Console.WriteLine($"update run: {outcome}");
            NotifyResult(outcome, before);
            RefreshTray();
            return outcome;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || _yielded) { return UpdateOutcome.Cancelled; }
        catch (Exception ex)
        {
            LauncherDiagnostics.Record("update", "RunAgentUpdate", ex);
            _status.Change(s => s with { Phase = UpdatePhase.Error, ErrorKey = UpdateErrors.Classify(ex), Percent = null });
            RefreshTray();
            return UpdateOutcome.Failed;
        }
        finally { _currentRun = null; }
    }

    private void NotifyResult(UpdateOutcome outcome, UpdateSnapshot before)
    {
        var after = _status.Read();
        if (outcome == UpdateOutcome.Updated)
        {
            var changed = after.Externals.FirstOrDefault(x => x.State == UpdatePhase.Idle
                && before.Externals.FirstOrDefault(p => p.Id == x.Id)?.InstalledVersion != x.InstalledVersion);
            _tray.Notify(T("notify.updated.title"), T("notify.updated.body", ("name", changed?.Name ?? "DUSMP"), ("version", changed?.InstalledVersion ?? "")), false);
        }

        // Once per distinct problem; a retry that fails the same way says nothing new.
        var error = after.ErrorKey ?? after.Externals.Select(x => x.ErrorKey).FirstOrDefault(x => x is not null);
        if (error is not null && error != _lastNotifiedError && UpdateErrors.NeedsAttention(error))
            _tray.Notify(T("notify.problem.title"), T(error), true);
        _lastNotifiedError = error;
    }

    private async Task WaitForNextAsync(TimeSpan delay)
    {
        var due = DateTime.UtcNow + delay;
        var windowOpen = !CanTakeWindowLock();
        while (!_stop.IsCancellationRequested && DateTime.UtcNow < due)
        {
            var step = TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, (due - DateTime.UtcNow).TotalSeconds)));
            try { if (await _wake.WaitAsync(step, _stop.Token).ConfigureAwait(false)) return; }
            catch (OperationCanceledException) { return; }
            var open = !CanTakeWindowLock();
            // The window closing is the moment a launcher update it postponed can go in.
            if (windowOpen && !open && _status.Read().Launcher.State == UpdatePhase.Available) return;
            windowOpen = open;
            RefreshTray();
        }
    }

    private bool CanTakeWindowLock()
    {
        using var probe = UpdateProcessLock.TryAcquire(Path.Combine(_updateRoot, "instance.lock"));
        return probe is not null;
    }

    private async Task Sleep(TimeSpan delay)
    {
        try { if (await _wake.WaitAsync(delay, _stop.Token).ConfigureAwait(false)) return; }
        catch (OperationCanceledException) { }
    }

    private void BuildMenu()
    {
        _tray.SetMenu(new[]
        {
            new TrayItem("open", T("tray.open"), () => Open()),
            new TrayItem("launcher", LauncherLine(), null, SeparatorBefore: true),
            new TrayItem("external", ExternalLine()),
            new TrayItem("check", T("tray.check"), RequestCheck, SeparatorBefore: true),
            new TrayItem("settings", T("tray.settings"), () => Open("--open-settings"), SeparatorBefore: true),
            new TrayItem("quit", T("tray.quit"), Quit, SeparatorBefore: true),
        });
    }

    private void RefreshTray()
    {
        var status = _status.Read();
        _tray.SetLabel("launcher", LauncherLine());
        _tray.SetLabel("external", ExternalLine());
        var error = status.ErrorKey ?? status.Externals.Select(x => x.ErrorKey).FirstOrDefault(x => x is not null);
        var state = status.Phase is UpdatePhase.Checking or UpdatePhase.Updating or UpdatePhase.Restarting ? TrayState.Updating
            : error is not null && error is not (UpdateErrors.Offline or UpdateErrors.Server) ? TrayState.Error : TrayState.Normal;
        _tray.SetState(state, error is not null ? T(error) : "DUSMP Launcher");
    }

    private string LauncherLine()
    {
        var launcher = _status.Read().Launcher;
        return T("tray.status.launcher", ("version", launcher.InstalledVersion ?? LauncherCore.LauncherVersion), ("state", T("updates.state." + launcher.State)));
    }

    private string ExternalLine()
    {
        var externals = _status.Read().Externals;
        if (externals.Count == 0) return T("updates.noExternal");
        return string.Join(" · ", externals.Select(x => T("tray.status.external", ("name", x.Name), ("state", T("updates.state." + x.State)))));
    }

    private void RequestCheck()
    {
        if (LocalChannel.Send(LocalChannel.WindowName(_paths), "check") is null) Wake();
    }

    private void Open(params string[] arguments)
    {
        Console.WriteLine($"opening the launcher {string.Join(' ', arguments)}");
        try
        {
            var start = new ProcessStartInfo(_executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(_executable)! };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"could not open the launcher: {ex.Message}");
        }
    }

    private void Quit()
    {
        LocalChannel.Send(LocalChannel.WindowName(_paths), "quit");
        Shutdown();
    }

    private string T(string key, params (string Name, string Value)[] args) =>
        _languages.Translate(key, args.ToDictionary(x => x.Name, x => x.Value));

    private static TimeSpan StartupDelay() => TestSeconds("DUSMP_AGENT_START_SECONDS") ?? TimeSpan.FromSeconds(20);

    private static TimeSpan PollInterval() =>
        TestSeconds("DUSMP_AGENT_POLL_SECONDS")
        ?? TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("DUSMP_UPDATER_POLL_MINUTES"), out var minutes) ? Math.Clamp(minutes, 5, 1440) : 30);

    private static TimeSpan RetryDelay(int failures) =>
        TestSeconds("DUSMP_AGENT_RETRY_SECONDS") ?? RetryDelays[Math.Min(failures - 1, RetryDelays.Length - 1)];

    private static TimeSpan? TestSeconds(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;

    // The tray needs real files; the single binary only has embedded resources.
    private static string ExtractTrayIcons(LauncherPaths paths)
    {
        var directory = Path.Combine(paths.Cache, "tray-" + LauncherCore.LauncherVersion);
        Directory.CreateDirectory(directory);
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var resource in assembly.GetManifestResourceNames().Where(x => x.Contains(".assets.tray.", StringComparison.Ordinal)))
        {
            var name = resource[(resource.IndexOf(".assets.tray.", StringComparison.Ordinal) + ".assets.tray.".Length)..];
            var target = Path.Combine(directory, name);
            if (File.Exists(target)) continue;
            using var source = assembly.GetManifestResourceStream(resource)!;
            using var output = File.Create(target);
            source.CopyTo(output);
        }
        return directory;
    }
}

/// <summary>Sends the agent's console output to a small file, since nobody is watching a terminal.</summary>
internal static class AgentLog
{
    private const long MaxBytes = 2 * 1024 * 1024;

    public static void Start(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
        var writer = new TimestampWriter(new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true });
        Console.SetOut(writer);
        Console.SetError(writer);
    }

    private sealed class TimestampWriter(TextWriter inner) : TextWriter
    {
        public override System.Text.Encoding Encoding => inner.Encoding;
        public override void WriteLine(string? value) { lock (inner) inner.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {value}"); }
        public override void Write(string? value) { lock (inner) inner.Write(value); }
    }
}
