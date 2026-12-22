using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using DusmpLauncher.Core;
using DusmpLauncher.Updates;

namespace DusmpLauncher.Background;

/// <summary>What is known about one updatable thing: the launcher, or a profile in an external one.</summary>
public sealed record ComponentStatus
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Edition { get; init; }
    public string? InstalledVersion { get; init; }
    public string? LatestVersion { get; init; }
    public string State { get; init; } = UpdatePhase.Idle;
    public string? ErrorKey { get; init; }
}

public static class UpdatePhase
{
    public const string Idle = "upToDate";
    public const string Checking = "checking";
    public const string Updating = "updating";
    public const string Available = "available";
    public const string Deferred = "deferred";
    public const string Offline = "offline";
    public const string Error = "error";
    public const string Missing = "missing";
    public const string Restarting = "restarting";
}

/// <summary>Shared by the agent and the window, so either can show what the other last did.</summary>
public sealed record UpdateSnapshot
{
    public string Phase { get; init; } = UpdatePhase.Idle;
    public double? Percent { get; init; }
    public DateTimeOffset? LastCheck { get; init; }
    public DateTimeOffset? NextRetry { get; init; }
    public string? ErrorKey { get; init; }
    public ComponentStatus Launcher { get; init; } = new() { Id = "launcher", Name = "DUSMP Launcher" };
    public IReadOnlyList<ComponentStatus> Externals { get; init; } = Array.Empty<ComponentStatus>();
    public bool TrayAvailable { get; init; }
}

public sealed class UpdateStatusStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly object _gate = new();

    public UpdateStatusStore(string updateRoot) => _path = Path.Combine(updateRoot, "status.json");

    public UpdateSnapshot Read()
    {
        lock (_gate)
        {
            try { return JsonSerializer.Deserialize<UpdateSnapshot>(File.ReadAllText(_path), Json) ?? new(); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
        }
    }

    public UpdateSnapshot Change(Func<UpdateSnapshot, UpdateSnapshot> change)
    {
        lock (_gate)
        {
            var next = change(Read());
            try
            {
                var temporary = _path + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"update status not saved: {ex.Message}");
            }
            return next;
        }
    }
}

/// <summary>Turns a failure into a message key the player can act on.</summary>
public static class UpdateErrors
{
    public const string Offline = "updates.error.offline";
    public const string Server = "updates.error.server";
    public const string Disk = "updates.error.disk";
    public const string Permission = "updates.error.permission";
    public const string InUse = "updates.error.inUse";
    public const string Integrity = "updates.error.integrity";
    public const string Interrupted = "updates.error.interrupted";
    public const string Incompatible = "updates.error.incompatible";
    public const string Recovered = "updates.error.recovered";
    public const string Unknown = "updates.error.unknown";

    public static string Classify(Exception error) => error switch
    {
        LauncherUpdateException { ErrorKey: "error.launcher.updateSpace" } => Disk,
        LauncherUpdateException { ErrorKey: "error.launcher.updatePermissions" } => Permission,
        LauncherUpdateException { ErrorKey: "error.launcher.updatePlatform" } => Incompatible,
        LauncherUpdateException { ErrorKey: "error.launcher.updateRecovered" } => Recovered,
        LauncherUpdateException { ErrorKey: "error.launcher.updateUnavailable" or "error.launcher.updateRequired" } => Server,
        LauncherUpdateException { ErrorKey: "error.launcher.updateDownload" or "error.launcher.updateTimeout" } => Interrupted,
        LauncherUpdateException => Integrity,
        LauncherException { ErrorKey: "error.game.running" } => InUse,
        LauncherException { ErrorKey: "error.download.failed" } => Interrupted,
        // The DUSMP API down (Cloudflare 52x while the VPS restarts) or not answering: nothing the
        // player can fix, and the next check retries on its own. These used to land in "unknown".
        Network.ApiException { HttpStatus: >= 500 } => Server,
        Network.ApiException { ErrorKey: Network.ApiErrorKeys.Timeout or Network.ApiErrorKeys.Unreachable } => Offline,
        LauncherException { ErrorKey: "error.external.profileUnreadable" } => Interrupted,
        _ when IsNetwork(error) => Offline,
        HttpRequestException { StatusCode: not null } => Server,
        HttpRequestException => Offline,
        CryptographicException or InvalidDataException => Integrity,
        UnauthorizedAccessException => Permission,
        IOException io when IsDiskFull(io) => Disk,
        IOException io when io.Message.Contains("SHA-256", StringComparison.Ordinal) => Integrity,
        IOException => Interrupted,
        _ => Unknown,
    };

    /// <summary>The failures only the player can solve, worth interrupting them for.</summary>
    public static bool NeedsAttention(string key) => key is Disk or Permission or Integrity or Incompatible or Recovered;

    /// <summary>A timeout or a dropped connection anywhere in the chain (Mojang, NeoForge, the API).</summary>
    private static bool IsNetwork(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
            if (cause is TimeoutException or System.Net.Sockets.SocketException or HttpRequestException
                || cause is TaskCanceledException { InnerException: TimeoutException })
                return true;
        return false;
    }

    // ENOSPC on Linux, ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL on Windows.
    private static bool IsDiskFull(IOException error) =>
        (error.HResult & 0xFFFF) is 28 or 112 or 39 || error.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase);
}
