using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using DusmpLauncher.Core;
using DusmpLauncher.Network;
using DusmpLauncher.Updates;

namespace DusmpLauncher.Diagnostics;

/// <summary>Persists structured reports before attempting to send them.</summary>
internal static class LauncherDiagnostics
{
    private const int MaxReports = 100;
    private const int MaxBytes = 8192;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 4096,
    };
    private static readonly SemaphoreSlim UploadGate = new(1);
    private static readonly Timer Retry = new(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
    private static readonly object StorageGate = new();
    private static string? _directory;
    private static DateTimeOffset _retryAfter;

    private static bool CanSend => !ApiEndpoints.UseFixtures() &&
        Environment.GetEnvironmentVariable("DUSMP_DIAGNOSTICS_UPLOAD") != "0";

    public static void Initialize(string root) => _directory = Path.Combine(root, "diagnostics");

    public static void StartUpload()
    {
        if (CanSend) Retry.Change(TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    public static string? Record(string source, string stage, Exception error, string severity = "error", string? code = null) =>
        Record(source, stage, code ?? ErrorCode(error), severity, error);

    public static string? Record(string source, string stage, string code, string severity = "error",
        Exception? error = null, int? exitCode = null, string? diagnosis = null, string? culprit = null)
    {
        if (_directory is null) return null;
        if (IsRepeat(source, stage, code, error)) return null;
        var report = Create(source, stage, code, severity, error, exitCode, diagnosis, culprit);
        Save(report);
        if (CanSend) _ = Task.Run(FlushAsync);
        return report.Id;
    }

    private static readonly Dictionary<string, DateTimeOffset> LastSent = new(StringComparer.Ordinal);
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The API, update and background checks run every few minutes. While the server is down
    /// (Cloudflare 530 on 21 Dec) every one of them filed the same report, hundreds in a day, and
    /// buried everything else in the panel. One report per kind of failure per half hour keeps the
    /// signal; crashes and installs are never folded, each one matters.
    /// </summary>
    private static bool IsRepeat(string source, string stage, string code, Exception? error)
    {
        if (source is not ("api" or "update" or "bridge")) return false;
        int? status = null;
        for (var cause = error; cause is not null && status is null; cause = cause.InnerException)
            status = cause is ApiException api ? api.HttpStatus : cause is HttpRequestException { StatusCode: { } s } ? (int)s : null;
        var key = $"{source}|{stage}|{code}|{status}";
        var now = DateTimeOffset.UtcNow;
        lock (LastSent)
        {
            if (LastSent.TryGetValue(key, out var last) && now - last < RepeatWindow) return true;
            LastSent[key] = now;
            return false;
        }
    }

    public static void Fatal(string source, string stage, Exception error)
    {
        var report = Create(source, stage, ErrorCode(error), "fatal", error, null, null, null);
        var pending = Save(report);
        if (!CanSend) return;

        // A fatal error may exit before the retry timer runs.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var result = SendAsync(report.Id, report.Body, timeout.Token).GetAwaiter().GetResult();
            if (result != UploadResult.Retry && pending is not null)
                Complete(pending, result);
        }
        catch (Exception ex) when (IsUploadFailure(ex)) { }
    }

    private static string ErrorCode(Exception error) => error is LauncherUpdateException update
        ? update.ErrorKey : LauncherErrors.Describe(error).ErrorKey;

    private enum UploadResult { Retry, Stored, Rejected }

    private sealed record Report(string Id, byte[] Body);

    private static Report Create(string source, string stage, string code, string severity,
        Exception? error, int? exitCode, string? diagnosis, string? culprit)
    {
        if (culprit is not null && !System.Text.RegularExpressions.Regex.IsMatch(culprit, "^[a-z0-9_.-]{1,64}$")) culprit = null;
        var id = Guid.NewGuid().ToString("N");
        var types = new List<string>();
        var frames = new List<string>();
        int? httpStatus = null;
        int? nativeCode = null;
        for (var cause = error; cause is not null && types.Count < 6; cause = cause.InnerException)
        {
            types.Add(cause.GetType().Name);
            httpStatus ??= cause switch
            {
                ApiException api => api.HttpStatus,
                HttpRequestException { StatusCode: { } status } => (int)status,
                _ => null,
            };
            nativeCode ??= cause switch
            {
                System.ComponentModel.Win32Exception native => native.NativeErrorCode,
                IOException io => io.HResult & 0xffff,
                _ => null,
            };

            foreach (var frame in new StackTrace(cause).GetFrames())
            {
                if (frames.Count == 8) break;
                var method = frame.GetMethod();
                if (method?.DeclaringType is not { } owner || owner.Assembly != typeof(LauncherDiagnostics).Assembly)
                    continue;
                var name = method.Name;
                if (name == "MoveNext" && owner.DeclaringType is { } enclosing && owner.Name.StartsWith('<'))
                {
                    var end = owner.Name.IndexOf('>');
                    if (end > 1) name = owner.Name[1..end];
                    owner = enclosing;
                }
                var location = $"{owner.FullName}.{name}";
                if (location.StartsWith("DusmpLauncher.", StringComparison.Ordinal) &&
                    location.Length <= 200 && !frames.Contains(location))
                    frames.Add(location);
            }
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1, id, occurredAt = DateTimeOffset.UtcNow, version = LauncherCore.LauncherVersion,
            os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            architecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            source, stage, code, severity, types, frames, httpStatus, nativeCode, exitCode, diagnosis, culprit,
        }, Json);
        Console.Error.WriteLine($"[DUSMP:{id}] {severity} {source}/{stage}: {code}" +
            (types.Count > 0 ? $" ({string.Join(" > ", types)})" : "") +
            (httpStatus.HasValue ? $" HTTP {httpStatus}" : "") +
            (exitCode.HasValue ? $" exit {exitCode}" : ""));
        return new Report(id, body);
    }

    private static IEnumerable<string> Directories()
    {
        if (_directory is not null) yield return _directory;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            var fallback = Path.Combine(local, "DusmpLauncher", "diagnostics-fallback");
            if (fallback != _directory) yield return fallback;
        }
    }

    private static string? Save(Report report)
    {
        lock (StorageGate)
        {
            foreach (var directory in Directories())
            {
                var send = CanSend;
                var path = Path.Combine(directory, report.Id + (send ? ".pending" : ".json"));
                var temp = path + ".tmp";
                try
                {
                    Directory.CreateDirectory(directory);
                    File.WriteAllBytes(temp, report.Body);
                    File.Move(temp, path);
                    Prune(directory);
                    return send ? path : null;
                }
                catch (Exception ex) when (IsStorageFailure(ex))
                {
                    TryDelete(temp);
                }
            }
        }
        Console.Error.WriteLine($"[DUSMP:{report.Id}] Could not save the diagnostic report.");
        return null;
    }

    private static void Prune(string directory)
    {
        var cutoff = DateTime.UtcNow.AddDays(-14);
        foreach (var file in Entries(directory).SkipWhile((file, index) =>
            index < MaxReports && file.LastWriteTimeUtc >= cutoff))
            TryDelete(file.FullName);
    }

    private static IEnumerable<FileInfo> Entries(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles()
                .Where(file => file.Extension is ".pending" or ".json" or ".rejected" &&
                    Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _) &&
                    (file.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { return Array.Empty<FileInfo>(); }
    }

    private static async Task FlushAsync()
    {
        if (!CanSend || !UploadGate.Wait(0)) return;
        try
        {
            if (DateTimeOffset.UtcNow < _retryAfter) return;
            foreach (var directory in Directories())
            {
                Prune(directory);
                foreach (var file in Entries(directory).Where(file => file.Extension == ".pending").Take(15))
                {
                    if (file.Length is <= 0 or > MaxBytes)
                    {
                        Complete(file.FullName, UploadResult.Rejected);
                        continue;
                    }
                    byte[] body;
                    try { body = await File.ReadAllBytesAsync(file.FullName).ConfigureAwait(false); }
                    catch (Exception ex) when (IsStorageFailure(ex)) { continue; }
                    var result = await SendAsync(Path.GetFileNameWithoutExtension(file.Name), body, CancellationToken.None).ConfigureAwait(false);
                    if (result != UploadResult.Retry)
                        Complete(file.FullName, result);
                    else
                    {
                        _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (IsUploadFailure(ex))
        {
            _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        finally { UploadGate.Release(); }
    }

    private static async Task<UploadResult> SendAsync(string id, byte[] body, CancellationToken ct)
    {
        if (!Uri.TryCreate(ApiEndpoints.ResolveBaseUrl() + "/" + ApiEndpoints.LauncherDiagnostics,
                UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)))
            return UploadResult.Retry;

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            // A proxy can return HTML with a 200 even if this endpoint is absent.
            using var reply = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            return reply.RootElement.ValueKind == JsonValueKind.Object &&
                reply.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() == id &&
                reply.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                status.GetString() is "received" or "already_received"
                ? UploadResult.Stored : UploadResult.Retry;
        }

        // These responses reject this report permanently. Keep the local copy.
        return response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
            HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType
            ? UploadResult.Rejected : UploadResult.Retry;
    }

    private static void Complete(string pending, UploadResult result)
    {
        try { File.Move(pending, Path.ChangeExtension(pending, result == UploadResult.Stored ? ".json" : ".rejected")); }
        catch (Exception ex) when (IsStorageFailure(ex)) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (IsStorageFailure(ex)) { }
    }

    private static bool IsStorageFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException;
    private static bool IsUploadFailure(Exception ex) => IsStorageFailure(ex) ||
        ex is OperationCanceledException or HttpRequestException or JsonException or InvalidOperationException;
}
