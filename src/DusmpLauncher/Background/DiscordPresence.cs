using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DusmpLauncher.Background;

/// <summary>What the Discord profile shows. Null fields are left out.</summary>
public sealed record PresenceActivity(
    string Details,
    string? State,
    DateTimeOffset Started,
    string LargeImage,
    string? LargeText,
    string? SmallImage = null,
    string? SmallText = null);

/// <summary>
/// Discord Rich Presence over the local IPC the desktop client opens: a named
/// pipe on Windows, a unix socket elsewhere. Nothing leaves the machine and no
/// account token is involved — the client only needs the application id.
/// A failed connection is retried on the next update, so Discord starting
/// after the launcher (or restarting) needs no special handling.
/// </summary>
public sealed class DiscordPresence : IDisposable
{
    private const int OpHandshake = 0, OpFrame = 1, OpClose = 2, OpPing = 3, OpPong = 4;

    private readonly string _clientId;
    private Stream? _stream;
    private Socket? _socket;
    private string? _lastPayload;
    private DateTime _lastSent;

    /// <summary>Discord forgets nothing on its own, but a restarted client has no idea of us; resending is cheap.</summary>
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(60);

    public DiscordPresence(string clientId) => _clientId = clientId;

    public bool Connected => _stream is not null;

    /// <summary>Shows the activity, or clears the profile line when it is null. Returns false when Discord is not reachable.</summary>
    public bool Update(PresenceActivity? activity)
    {
        var payload = Build(activity);
        // The nonce differs every time, so sameness is judged on the activity alone.
        var signature = Build(activity, "-");
        // The same activity is not resent, but the connection is checked every time: a Discord
        // that was closed or restarted leaves a dead stream that nothing would ever notice.
        if (_stream is not null && IsDead()) Drop();
        if (_stream is not null && signature == _lastPayload && DateTime.UtcNow - _lastSent < Refresh) { return true; }
        try
        {
            _stream ??= Connect();
            if (_stream is null) return false;
            Send(OpFrame, payload);
            ReadReply();
            _lastPayload = signature;
            _lastSent = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException or TimeoutException or JsonException)
        {
            Drop();
            return false;
        }
    }

    public void Clear() => Update(null);

    // Readable with nothing to read means the other end hung up.
    private bool IsDead()
    {
        try { return _socket is { } socket && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0; }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return true; }
    }

    public void Dispose()
    {
        try { if (_stream is not null) Send(OpClose, "{}"); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
        Drop();
    }

    internal static string Build(PresenceActivity? activity, string? nonce = null)
    {
        var args = new JsonObject { ["pid"] = Environment.ProcessId };
        if (activity is not null)
        {
            var assets = new JsonObject { ["large_image"] = activity.LargeImage };
            if (activity.LargeText is not null) assets["large_text"] = Clamp(activity.LargeText);
            if (activity.SmallImage is not null) assets["small_image"] = activity.SmallImage;
            if (activity.SmallText is not null) assets["small_text"] = Clamp(activity.SmallText);
            var body = new JsonObject
            {
                ["details"] = Clamp(activity.Details),
                ["timestamps"] = new JsonObject { ["start"] = activity.Started.ToUnixTimeMilliseconds() },
                ["assets"] = assets,
            };
            if (!string.IsNullOrWhiteSpace(activity.State)) body["state"] = Clamp(activity.State);
            args["activity"] = body;
        }
        return new JsonObject { ["cmd"] = "SET_ACTIVITY", ["args"] = args, ["nonce"] = nonce ?? Guid.NewGuid().ToString("N") }.ToJsonString();
    }

    // Discord rejects text under two characters and over 128 bytes.
    private static string Clamp(string text)
    {
        text = text.Trim();
        if (text.Length < 2) text += "  ";
        return text.Length > 120 ? text[..120] : text;
    }

    private Stream? Connect()
    {
        foreach (var candidate in Endpoints())
        {
            Stream? stream = null;
            try
            {
                stream = Open(candidate, out var socket);
                Send(OpHandshake, new JsonObject { ["v"] = 1, ["client_id"] = _clientId }.ToJsonString(), stream);
                var (op, _) = Read(stream);
                if (op == OpClose) { stream.Dispose(); continue; }
                _lastPayload = null;
                _socket = socket;
                return stream;
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                stream?.Dispose();
            }
        }
        return null;
    }

    private static Stream Open(string endpoint, out Socket? connected)
    {
        connected = null;
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(300);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        {
            SendTimeout = 2000,
            ReceiveTimeout = 2000,
        };
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(endpoint));
            connected = socket;
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>Every place a Discord client may have put discord-ipc-0..9, plain installs first.</summary>
    internal static IEnumerable<string> Endpoints()
    {
        if (OperatingSystem.IsWindows())
        {
            for (var i = 0; i < 10; i++) yield return $"discord-ipc-{i}";
            yield break;
        }
        var roots = new List<string>();
        foreach (var name in new[] { "XDG_RUNTIME_DIR", "TMPDIR", "TMP", "TEMP" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) roots.Add(value.TrimEnd('/'));
        roots.Add("/tmp");

        var bases = new List<string>();
        foreach (var root in roots.Distinct())
        {
            bases.Add(root);
            bases.Add(root + "/app/com.discordapp.Discord");   // Flatpak
            bases.Add(root + "/app/com.discordapp.DiscordCanary");
            bases.Add(root + "/snap.discord");                   // Snap
            bases.Add(root + "/snap.discord-canary");
        }
        foreach (var directory in bases.Distinct())
            for (var i = 0; i < 10; i++) yield return $"{directory}/discord-ipc-{i}";
    }

    private void Send(int op, string json, Stream? stream = null)
    {
        stream ??= _stream ?? throw new IOException("not connected");
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), body.Length);
        body.CopyTo(frame, 8);
        stream.Write(frame);
        stream.Flush();
    }

    private static (int Op, string Json) Read(Stream stream)
    {
        var header = new byte[8];
        ReadExactly(stream, header);
        var op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (length < 0 || length > 1 << 20) throw new InvalidDataException("bad frame");
        var body = new byte[length];
        ReadExactly(stream, body);
        return (op, Encoding.UTF8.GetString(body));
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var read = stream.Read(buffer, done, buffer.Length - done);
            if (read <= 0) throw new IOException("Discord closed the connection");
            done += read;
        }
    }

    private void ReadReply()
    {
        // Pings can arrive before the answer to our command.
        for (var i = 0; i < 4; i++)
        {
            var (op, json) = Read(_stream!);
            if (op == OpPing) { Send(OpPong, json); continue; }
            if (op == OpClose) throw new IOException("Discord closed the connection");
            return;
        }
    }

    private void Drop()
    {
        try { _stream?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _stream = null;
        _socket = null;
        _lastPayload = null;
    }
}
