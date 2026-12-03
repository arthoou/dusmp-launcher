using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DusmpLauncher.Background;

// Discord Rich Presence against a stand-in for the Discord client: the handshake, the activity it
// receives, a client that starts late, one that restarts, and which game edition is which.

if (OperatingSystem.IsWindows()) { Console.WriteLine("PASS: (so unix)"); return 0; }

void Expect(bool ok, string what) { if (!ok) throw new Exception("FALHOU: " + what); }

Expect(PresenceTrackerEdition("--version 1.21.11 --gameDir x") == "public", "1.21.11 e Public");
Expect(PresenceTrackerEdition("neoforge-21.1.172 --fml.mcVersion 1.21.1 --x") == "islands", "1.21.1 e Islands");
Expect(PresenceTrackerEdition("/home/a/1.21.10/x 1.20.1") is null, "outra versao nao e nenhuma");
Expect(PresenceTrackerEdition("libs/1.21.1.2/a") is null, "1.21.1.2 nao e Islands");

var runtime = Path.Combine(Path.GetTempPath(), "dusmp-rpc-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(runtime);
Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtime);
Environment.SetEnvironmentVariable("TMPDIR", runtime);
var socketPath = Path.Combine(runtime, "discord-ipc-0");
try
{
    var activity = new PresenceActivity("Jogando no DUSMP Islands", "Minecraft 1.21.1", DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), "islands", "Islands", "dusmp", "Launcher");

    using var presence = new DiscordPresence("123456789012345678");
    Expect(!presence.Update(activity), "sem Discord aberto nao conecta, sem lancar excecao");

    var received = new List<JsonNode>();
    using (var fake = FakeDiscord.Start(socketPath, received))
    {
        Expect(presence.Update(activity), "conecta quando o Discord abre depois");
        Expect(presence.Update(activity), "mesma atividade nao reenvia");
        Expect(presence.Update(new PresenceActivity("No DUSMP Launcher", "Parado", DateTimeOffset.UtcNow, "dusmp", null)), "muda a atividade");
        presence.Clear();
    }
    Expect(received.Count == 4, $"handshake + 3 comandos, veio {received.Count}");
    Expect(received[0]["client_id"]!.ToString() == "123456789012345678", "client id no handshake");
    var first = received[1]["args"]!["activity"]!;
    Expect(first["details"]!.ToString() == "Jogando no DUSMP Islands", "details");
    Expect(first["state"]!.ToString() == "Minecraft 1.21.1", "state");
    Expect((long)first["timestamps"]!["start"]! == 1_700_000_000_000, "inicio em milissegundos");
    Expect(first["assets"]!["large_image"]!.ToString() == "islands" && first["assets"]!["small_image"]!.ToString() == "dusmp", "imagens");
    Expect(received[3]["args"]!["activity"] is null, "clear tira a atividade");

    // The client went away: the next update must fail quietly and then work again after it is back.
    Expect(!presence.Update(new PresenceActivity("Outra coisa", null, DateTimeOffset.UtcNow, "dusmp", null)), "cliente fechado");
    var again = new List<JsonNode>();
    using (FakeDiscord.Start(socketPath, again))
        Expect(presence.Update(new PresenceActivity("Outra coisa", null, DateTimeOffset.UtcNow, "dusmp", null)), "reconecta depois que o Discord reinicia");
    Expect(again.Count == 2, "reconexao refaz o handshake");

    // Discord restarting under an unchanged activity: the dead connection must be noticed and the
    // same activity sent again, which is what silently stopped the profile from updating.
    var same = new PresenceActivity("Mesma atividade", null, DateTimeOffset.FromUnixTimeSeconds(1_700_000_100), "dusmp", null);
    var before = new List<JsonNode>(); var after = new List<JsonNode>();
    using var restartPresence = new DiscordPresence("123456789012345678");
    FakeDiscord? serverA = FakeDiscord.Start(socketPath, before);
    Expect(restartPresence.Update(same), "primeira conexao");
    serverA.Dispose(); serverA = null;
    Thread.Sleep(200);
    using (FakeDiscord.Start(socketPath, after))
    {
        Expect(restartPresence.Update(same), "reconecta com a mesma atividade depois de o Discord reiniciar");
        Expect(after.Count == 2 && after[1]["args"]!["activity"]!["details"]!.ToString() == "Mesma atividade", $"o Discord novo recebe a atividade de novo (recebeu {after.Count})");
    }

    // What the profile says: nothing in the tray, "idling" only with the window in front.
    var open = true; var focused = true;
    var tracker = new PresenceTracker("/nonexistent/dusmp", () => open, () => focused);
    Expect(tracker.Current("pt-BR") is { State: "Parado no launcher" }, "janela em foco mostra parado");
    focused = false; Expect(tracker.Current("pt-BR") is null, "janela sem foco nao mostra nada");
    open = false; focused = true; Expect(tracker.Current("en") is null, "janela fechada (bandeja) nao mostra nada");
    open = true; focused = true; Expect(tracker.Current("en") is { State: "Idling" }, "em ingles diz Idling");

    var cfg = new DusmpLauncher.Configuration.LauncherConfig();
    Expect(!TrayPolicy.ShouldShow(cfg), "launcher DUSMP: sem icone na bandeja por padrao");
    cfg.PlayMode = "external"; Expect(TrayPolicy.ShouldShow(cfg), "launcher externo: icone na bandeja");
    cfg.TrayIcon = "never"; Expect(!TrayPolicy.ShouldShow(cfg), "never esconde mesmo com externo");
    cfg.PlayMode = "dusmp"; cfg.TrayIcon = "always"; Expect(TrayPolicy.ShouldShow(cfg), "always mostra mesmo com launcher DUSMP");
    Expect(TrayPolicy.IsValid("auto") && !TrayPolicy.IsValid("x"), "valores validos");

    var id = PresenceTracker.ApplicationId();
    Expect(id == "1577073221214146610", "id do aplicativo DUSMP embutido");
    Environment.SetEnvironmentVariable("DUSMP_DISCORD_APP_ID", "98765");
    Expect(PresenceTracker.ApplicationId() == "98765", "id pela variavel de ambiente");
    Environment.SetEnvironmentVariable("DUSMP_DISCORD_APP_ID", "abc");
    Expect(PresenceTracker.ApplicationId() is null, "id invalido desliga a presenca");

    Console.WriteLine("PASS: Discord Rich Presence (handshake, atividade com horario de inicio, nao reenvia igual, limpa, reconecta quando o Discord abre depois ou reinicia, 1.21.1 = Islands e 1.21.11 = Public)");
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
finally { try { Directory.Delete(runtime, true); } catch (IOException) { } }

static string? PresenceTrackerEdition(string arguments) => PresenceTracker.EditionOf(arguments);

sealed class FakeDiscord : IDisposable
{
    private readonly Socket _listener;
    private readonly string _path;
    private readonly List<JsonNode> _received;
    private readonly List<Socket> _clients = new();

    private FakeDiscord(string path, List<JsonNode> received)
    {
        _path = path;
        _received = received;
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(path));
        _listener.Listen(4);
        _ = Task.Run(Accept);
    }

    public static FakeDiscord Start(string path, List<JsonNode> received) { if (File.Exists(path)) File.Delete(path); return new(path, received); }

    private void Accept()
    {
        try
        {
            while (true)
            {
                var client = _listener.Accept();
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => Serve(client));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private void Serve(Socket client)
    {
        try
        {
            using var stream = new NetworkStream(client);
            var header = new byte[8];
            while (true)
            {
                var read = 0;
                while (read < 8) { var n = stream.Read(header, read, 8 - read); if (n <= 0) return; read += n; }
                var op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                var body = new byte[length];
                read = 0;
                while (read < length) { var n = stream.Read(body, read, length - read); if (n <= 0) return; read += n; }
                lock (_received) _received.Add(JsonNode.Parse(Encoding.UTF8.GetString(body))!);
                var reply = Encoding.UTF8.GetBytes(op == 0 ? "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\"}" : "{\"cmd\":\"SET_ACTIVITY\",\"evt\":null}");
                var frame = new byte[8 + reply.Length];
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), 1);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), reply.Length);
                reply.CopyTo(frame, 8);
                stream.Write(frame);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _listener.Dispose();
        lock (_clients) foreach (var c in _clients) { try { c.Dispose(); } catch (ObjectDisposedException) { } }
        try { File.Delete(_path); } catch (IOException) { }
    }
}
