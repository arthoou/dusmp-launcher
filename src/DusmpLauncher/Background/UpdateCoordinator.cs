using DusmpLauncher.Models;
using DusmpLauncher.Core;
using DusmpLauncher.Diagnostics;
using DusmpLauncher.Network;
using DusmpLauncher.Updates;

namespace DusmpLauncher.Background;

public enum UpdateOutcome { UpToDate, Updated, Offline, Deferred, Failed, Busy, Restarting, Cancelled }

/// <summary>
/// The one sequence every update takes, whether the agent or the window asked:
/// connection, the launcher itself, then the modpack and each external profile.
/// Downloading, signatures, swaps and rollback stay in the services that already
/// do them; this decides the order, keeps two runs apart and records the result.
/// </summary>
public sealed class UpdateCoordinator
{
    public delegate Task<UpdateReport> PackRunner(Action<double?> progress, CancellationToken ct);

    private readonly string _updateRoot;
    private readonly ConnectivityChecker _connectivity;
    private readonly LauncherUpdateService? _launcher;
    private readonly UpdateStatusStore _status;
    private readonly PackRunner _pack;
    private readonly string _installedVersion;
    private readonly SemaphoreSlim _running = new(1, 1);

    public UpdateCoordinator(string updateRoot, ConnectivityChecker connectivity, LauncherUpdateService? launcher,
        UpdateStatusStore status, PackRunner pack, string installedVersion)
    {
        _updateRoot = updateRoot;
        _connectivity = connectivity;
        _launcher = launcher;
        _status = status;
        _pack = pack;
        _installedVersion = installedVersion;
    }

    /// <param name="installLauncher">False keeps the running window alive: a new launcher is only reported.</param>
    public async Task<UpdateOutcome> RunAsync(bool installLauncher, CancellationToken ct)
    {
        if (!await _running.WaitAsync(0, ct).ConfigureAwait(false)) return UpdateOutcome.Busy;
        try
        {
            using var exclusive = UpdateProcessLock.TryAcquire(Path.Combine(_updateRoot, "update-run.lock"));
            if (exclusive is null) return UpdateOutcome.Busy;
            return await RunExclusiveAsync(installLauncher, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _status.Change(s => s with { Phase = UpdatePhase.Idle, Percent = null });
            return UpdateOutcome.Cancelled;
        }
        finally { _running.Release(); }
    }

    private async Task<UpdateOutcome> RunExclusiveAsync(bool installLauncher, CancellationToken ct)
    {
        _status.Change(s => s with
        {
            Phase = UpdatePhase.Checking, Percent = null, ErrorKey = null,
            Launcher = s.Launcher with { InstalledVersion = _installedVersion },
        });

        if (!await _connectivity.IsOnlineAsync(ct).ConfigureAwait(false))
        {
            var key = await NameResolvesAsync(ct).ConfigureAwait(false) ? UpdateErrors.Server : UpdateErrors.Offline;
            Console.WriteLine($"update check: unreachable ({key})");
            _status.Change(s => s with { Phase = key == UpdateErrors.Offline ? UpdatePhase.Offline : UpdatePhase.Error, ErrorKey = key, LastCheck = DateTimeOffset.UtcNow });
            return UpdateOutcome.Offline;
        }

        // The two halves fail separately: a release host that is down must not
        // stop the modpack from updating, nor the other way round.
        string? firstError = null;
        var launcherChanged = false;
        if (_launcher is not null)
        {
            try
            {
                var latest = await _launcher.PeekLatestVersionAsync(ct).ConfigureAwait(false);
                var newer = ReleaseManifest.ParseVersion(latest) > ReleaseManifest.ParseVersion(_installedVersion);
                Console.WriteLine($"update check: launcher {_installedVersion}, latest {latest}");
                _status.Change(s => s with { Launcher = s.Launcher with { LatestVersion = latest, ErrorKey = null,
                    State = newer ? UpdatePhase.Available : UpdatePhase.Idle } });
                if (newer && installLauncher)
                {
                    _status.Change(s => s with { Phase = UpdatePhase.Updating, Launcher = s.Launcher with { State = UpdatePhase.Updating } });
                    launcherChanged = await _launcher.CheckAsync(new Progress<ProgressSnapshot>(p =>
                        _status.Change(s => s with { Percent = p.Percent })), ct).ConfigureAwait(false);
                    if (launcherChanged)
                    {
                        _status.Change(s => s with { Phase = UpdatePhase.Restarting, Launcher = s.Launcher with { State = UpdatePhase.Restarting } });
                        return UpdateOutcome.Restarting;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                firstError = UpdateErrors.Classify(ex);
                var key = firstError;
                LauncherDiagnostics.Record("update", "CheckLauncher", ex, code: key);
                _status.Change(s => s with { Launcher = s.Launcher with { State = UpdatePhase.Error, ErrorKey = key } });
            }
        }

        UpdateReport report;
        try
        {
            _status.Change(s => s with { Phase = UpdatePhase.Updating, Percent = null });
            report = await _pack(percent => _status.Change(s => s with { Percent = percent }), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            report = new UpdateReport();
            report.Failures.Add(ex);
        }

        foreach (var failure in report.Failures)
        {
            var key = UpdateErrors.Classify(failure);
            LauncherDiagnostics.Record("update", "VerifyModpack", failure, code: key);
            firstError ??= key;
        }
        var outcome = firstError is not null ? UpdateOutcome.Failed
            : report.Deferred ? UpdateOutcome.Deferred
            : report.Changed ? UpdateOutcome.Updated
            : UpdateOutcome.UpToDate;
        var error = firstError;
        _status.Change(s => s with
        {
            Phase = error is not null ? UpdatePhase.Error : report.Deferred ? UpdatePhase.Deferred : UpdatePhase.Idle,
            Percent = null,
            ErrorKey = error,
            LastCheck = DateTimeOffset.UtcNow,
            Externals = report.Deferred && report.Externals.Count == 0 ? s.Externals : Merge(s.Externals, report.Externals),
        });
        return outcome;
    }

    // Telling "no internet" from "our server is down" decides which message is true.
    private static async Task<bool> NameResolvesAsync(CancellationToken ct)
    {
        try
        {
            var host = new Uri(ApiEndpoints.ResolveBaseUrl()).Host;
            return (await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).Length > 0;
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }

    // A profile that failed this time keeps the version it still has.
    private static IReadOnlyList<ComponentStatus> Merge(IReadOnlyList<ComponentStatus> previous, IReadOnlyList<ComponentStatus> current) =>
        current.Select(item => item.InstalledVersion is not null ? item
            : item with { InstalledVersion = previous.FirstOrDefault(p => p.Id == item.Id)?.InstalledVersion }).ToArray();
}
