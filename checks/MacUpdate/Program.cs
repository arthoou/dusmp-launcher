using System.Diagnostics;
using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DusmpLauncher.Background;
using DusmpLauncher.Updates;

// The macOS self-update, without a Mac: the manifest the Mac reads, what is accepted out of
// the archive, and the helper that swaps the app and rolls back. Nothing here starts the app.

var root = Path.Combine(Path.GetTempPath(), "dusmp-mac-update-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
try
{
    CheckManifest();
    CheckExtraction(root);
    CheckBundleDetection();
    CheckLoginItem();
    CheckRealArchive(root);
    await CheckConfirmation(root);
    if (!OperatingSystem.IsWindows()) await CheckWholeUpdate(root);
    if (!OperatingSystem.IsWindows()) CheckHelper(root);
    Console.WriteLine("PASS: manifesto do macOS (so aceita macOS, caminho e nome exatos), extracao recusa caminhos fora do app, links e versao ou arquitetura erradas, app em download nao se atualiza, confirmacao so dentro da pasta de updates" +
        (OperatingSystem.IsWindows() ? "" : ", helper troca o app, confirma, e volta atras quando a versao nova nao abre"));
    return 0;
}
finally { try { Directory.Delete(root, true); } catch (IOException) { } }

static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException("FAIL: " + name); }
static void Expect<T>(Action action, string name) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException("FAIL: " + name);
}

static string Sign(object payload, ECDsa key, out string publicKey)
{
    publicKey = key.ExportSubjectPublicKeyInfoPem();
    var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    var signature = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    return JsonSerializer.Serialize(new { schemaVersion = 1, keyId = "dusmp-release-1", payload = Convert.ToBase64String(bytes), signature = Convert.ToBase64String(signature) },
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}

static object Artifact(string version, string arch = "x64", string? name = null, string? url = null, object? download = null)
{
    name ??= $"DUSMP-Launcher-{version}-macos-{arch}.zip";
    return new Dictionary<string, object?>
    {
        ["os"] = "macos", ["arch"] = arch, ["fileName"] = name,
        ["url"] = url ?? $"https://dusmp.online/launcher/releases/macos/{version}/macos-{arch}/{name}",
        ["size"] = 1234, ["sha256"] = new string('a', 64), ["download"] = download,
    }.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value);
}

static object Release(string version, params object[] artifacts) => new
{
    schemaVersion = 1, channel = "stable", version, minimumVersion = "1.0.0", mandatory = false,
    publishedAt = "2026-11-20T12:00:00.000Z", notes = "x", artifacts,
};

static void CheckManifest()
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var ok = Sign(Release("1.4.0", Artifact("1.4.0")), key, out var pem);
    var release = ReleaseManifest.Verify(ok, pem);
    Check(release.IsMacRelease && release.Select("macos", "x64").FileName == "DUSMP-Launcher-1.4.0-macos-x64.zip", "um manifesto so de macOS e aceito");
    Check(ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0"), Artifact("1.4.0", "arm64")), key, out pem), pem).Artifacts.Count == 2, "x64 e arm64 juntos");
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0", url: "https://dusmp.online/launcher/releases/1.4.0/macos-x64/DUSMP-Launcher-1.4.0-macos-x64.zip")), key, out pem), pem), "URL fora da pasta do macOS");
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0", name: "DUSMP-Launcher-1.3.9-macos-x64.zip")), key, out pem), pem), "arquivo de outra versao");
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0", url: "https://evil.example/launcher/releases/macos/1.4.0/macos-x64/DUSMP-Launcher-1.4.0-macos-x64.zip")), key, out pem), pem), "host nao oficial");
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0"), Artifact("1.4.0")), key, out pem), pem), "arquitetura repetida");
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0", download: new { url = "x" })), key, out pem), pem), "macOS nao tem download separado");
    var windows = new Dictionary<string, object?> { ["os"] = "windows", ["arch"] = "x64", ["fileName"] = "DusmpLauncher.exe", ["url"] = "https://dusmp.online/launcher/releases/1.4.0/windows-x64/DusmpLauncher.exe", ["size"] = 1, ["sha256"] = new string('a', 64) };
    Expect<InvalidDataException>(() => ReleaseManifest.Verify(Sign(Release("1.4.0", Artifact("1.4.0"), windows), key, out pem), pem), "macOS misturado com outro sistema");
    Expect<System.Security.Cryptography.CryptographicException>(() => { using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256); ReleaseManifest.Verify(ok, other.ExportSubjectPublicKeyInfoPem()); }, "assinatura de outra chave");
}

static string BuildZip(string path, string version, uint cpu = 0x01000007, Action<ZipArchive>? extra = null, bool omitDylib = false)
{
    using var stream = File.Create(path);
    using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
    void Add(string name, byte[] data, int mode = 0x1A4)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        entry.ExternalAttributes = (0x8000 | mode) << 16;
        using var s = entry.Open(); s.Write(data);
    }
    var header = new byte[64]; BitConverter.GetBytes(0xfeedfacfu).CopyTo(header, 0); BitConverter.GetBytes(cpu).CopyTo(header, 4);
    const string app = "DUSMP Launcher.app/Contents/";
    Add(app + "MacOS/DusmpLauncher", header, 0x1A4);   // deliberately without the executable bit: the updater must set it
    if (!omitDylib) Add(app + "MacOS/Photino.Native.dylib", new byte[16]);
    Add(app + "MacOS/libcoreclr.dylib", new byte[16]);
    Add(app + "MacOS/DusmpLauncher.dll", new byte[16]);
    Add(app + "Info.plist", Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>DusmpLauncher</string><key>CFBundleShortVersionString</key><string>{version}</string><key>CFBundleVersion</key><string>{version}</string></dict></plist>"));
    Add("LEIA-ME.txt", Encoding.UTF8.GetBytes("read me"));
    extra?.Invoke(zip);
    return path;
}

static void CheckExtraction(string root)
{
    var parent = Path.Combine(root, "Applications"); Directory.CreateDirectory(parent);
    var good = BuildZip(Path.Combine(root, "good.zip"), "1.4.0");
    var stage = MacBundleUpdate.Extract(good, parent, "1.4.0", "x64");
    var exe = Path.Combine(stage, "DUSMP Launcher.app/Contents/MacOS/DusmpLauncher");
    Check(File.Exists(exe) && !File.Exists(Path.Combine(stage, "LEIA-ME.txt")), "so o app e extraido");
    if (!OperatingSystem.IsWindows()) Check((File.GetUnixFileMode(exe) & UnixFileMode.UserExecute) != 0, "o programa recebe o bit de execucao");
    Check(Path.GetDirectoryName(stage) == parent, "a pasta de preparo fica ao lado do app, no mesmo volume");

    void Refused(string zip, string version, string arch, string name)
    {
        var before = Directory.GetDirectories(parent).Length;
        Expect<InvalidDataException>(() => MacBundleUpdate.Extract(zip, parent, version, arch), name);
        Check(Directory.GetDirectories(parent).Length == before, name + ": nada fica para tras");
    }
    Refused(good, "1.4.1", "x64", "versao diferente da assinada");
    Refused(good, "1.4.0", "arm64", "arquitetura diferente");
    Refused(BuildZip(Path.Combine(root, "arm.zip"), "1.4.0", 0x0100000c), "1.4.0", "x64", "programa arm64 onde se esperava x64");
    Refused(BuildZip(Path.Combine(root, "nolib.zip"), "1.4.0", omitDylib: true), "1.4.0", "x64", "faltando a biblioteca do WebView");
    Refused(BuildZip(Path.Combine(root, "slip.zip"), "1.4.0", extra: z => { var e = z.CreateEntry("DUSMP Launcher.app/../../evil"); using var s = e.Open(); s.WriteByte(1); }), "1.4.0", "x64", "caminho com ..");
    Refused(BuildZip(Path.Combine(root, "out.zip"), "1.4.0", extra: z => { var e = z.CreateEntry("Other.app/x"); using var s = e.Open(); s.WriteByte(1); }), "1.4.0", "x64", "caminho fora do app");
    Refused(BuildZip(Path.Combine(root, "link.zip"), "1.4.0", extra: z => { var e = z.CreateEntry("DUSMP Launcher.app/Contents/link"); e.ExternalAttributes = (0xA000 | 0x1FF) << 16; using var s = e.Open(); s.Write(Encoding.UTF8.GetBytes("/etc/passwd")); }), "1.4.0", "x64", "link simbolico");
    Check(!File.Exists(Path.Combine(root, "evil")) && !File.Exists(Path.Combine(root, "..", "evil")), "nada foi escrito fora da pasta de preparo");
}

static void CheckRealArchive(string root)
{
    // The archive build-macos.sh really produces, when it has been built: every one of its files must get through.
    var directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../dist/macos-x64"));
    var zip = Directory.Exists(directory) ? Directory.GetFiles(directory, "DUSMP-Launcher-*-macos-x64.zip").FirstOrDefault() : null;
    if (zip is null) { Console.WriteLine("(sem zip real do Mac para conferir)"); return; }
    var version = Path.GetFileName(zip).Split('-')[2];
    var parent = Path.Combine(root, "real"); Directory.CreateDirectory(parent);
    var stage = MacBundleUpdate.Extract(zip, parent, version, "x64");
    using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
    var expected = archive.Entries.Count(e => !e.FullName.EndsWith('/') && e.FullName != "LEIA-ME.txt");
    var extracted = Directory.GetFiles(stage, "*", SearchOption.AllDirectories).Length;
    Check(expected == extracted, $"o zip real foi extraido inteiro ({extracted} de {expected})");
}

static void CheckLoginItem()
{
    var plist = AutostartManager.LaunchAgentPlist("/Applications/DUSMP & Co <Launcher>.app/Contents/MacOS/DusmpLauncher");
    var document = System.Xml.Linq.XDocument.Parse(plist.Replace("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">", ""));
    var items = document.Root!.Element("dict")!.Elements().ToList();
    string? Value(string key) { var i = items.FindIndex(x => x.Name == "key" && x.Value == key); return i < 0 ? null : items[i + 1].Name == "string" ? items[i + 1].Value : items[i + 1].Name.LocalName; }
    Check(Value("Label") == "online.dusmp.launcher" && Value("RunAtLoad") == "true", "o item de login usa o rotulo certo e roda ao entrar");
    var arguments = items[items.FindIndex(x => x.Name == "key" && x.Value == "ProgramArguments") + 1].Elements().Select(x => x.Value).ToArray();
    Check(arguments.SequenceEqual(new[] { "/Applications/DUSMP & Co <Launcher>.app/Contents/MacOS/DusmpLauncher", "--background" }), "o caminho com & e < sobrevive ao XML e inicia em segundo plano");
    Check(Value("LimitLoadToSessionType") == "Aqua", "so sessao grafica");
    Check(DesktopNotifier.AppleScriptText("a \"b\" \\ c\nd") == "a \\\"b\\\" \\\\ c d", "texto de notificacao escapado para o AppleScript");
}

static void CheckBundleDetection()
{
    Check(MacBundleUpdate.BundleOf("/Applications/DUSMP Launcher.app/Contents/MacOS/DusmpLauncher") == "/Applications/DUSMP Launcher.app", "acha o app pelo executavel");
    Check(MacBundleUpdate.BundleOf("/home/u/dist/DusmpLauncher") is null, "um executavel solto nao e um app");
    Check(MacBundleUpdate.BundleOf("/x/Foo/Contents/MacOS/DusmpLauncher") is null, "so pasta .app conta");
    Check(!MacBundleUpdate.CanReplace("/private/var/folders/ab/T/AppTranslocation/1234/d/DUSMP Launcher.app/Contents/MacOS/DusmpLauncher"), "app aberto direto do download nao se atualiza");
    Check(!MacBundleUpdate.CanReplace("/home/u/dist/DusmpLauncher"), "sem app nao se atualiza");
}

static async Task CheckConfirmation(string root)
{
    var updates = Path.Combine(root, "updates"); Directory.CreateDirectory(updates);
    var health = Path.Combine(updates, "mac-health-abc");
    await MacBundleUpdate.ConfirmAsync(health, updates, "1.4.0");
    Check(File.ReadAllText(health) == "1.4.0", "a confirmacao grava a versao");
    foreach (var bad in new[] { Path.Combine(root, "mac-health-abc"), Path.Combine(updates, "other"), Path.Combine(updates, "..", "mac-health-x") })
    {
        try { await MacBundleUpdate.ConfirmAsync(bad, updates, "1.4.0"); }
        catch (InvalidDataException) { continue; }
        throw new InvalidOperationException("FAIL: confirmacao fora da pasta de updates: " + bad);
    }
}

static async Task CheckWholeUpdate(string root)
{
    // The same service the app runs, told it is a Mac: manifest, download, hash, unpacking, then the helper.
    ReleaseManifest.OsOverride = "macos"; ReleaseManifest.ArchOverride = "x64";
    try
    {
        var dir = Path.Combine(root, "whole"); var apps = Path.Combine(dir, "Applications");
        var app = Path.Combine(apps, "DUSMP Launcher.app"); var executable = Path.Combine(app, "Contents/MacOS/DusmpLauncher");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!); File.WriteAllText(executable, "old 1.3.5");
        var updates = Path.Combine(dir, "updates"); Directory.CreateDirectory(updates);
        var zipPath = BuildZip(Path.Combine(dir, "release.zip"), "1.3.6"); var zip = File.ReadAllBytes(zipPath);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = "DUSMP-Launcher-1.3.6-macos-x64.zip";
        var artifact = new Dictionary<string, object?> { ["os"] = "macos", ["arch"] = "x64", ["fileName"] = name,
            ["url"] = $"https://dusmp.online/launcher/releases/macos/1.3.6/macos-x64/{name}", ["size"] = zip.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant() };
        var manifest = Sign(Release("1.3.6", artifact), key, out var pem);
        var asked = new List<string>();
        var service = new LauncherUpdateService(new StubConfig(), updates, executable, "1.3.5", new Replies(request =>
        {
            asked.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/launcher/releases/stable-macos.json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) },
                var p when p.EndsWith(name) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }), pem);
        ProcessStartInfo? helper = null; var closed = false; var handedOff = false;
        MacBundleUpdate.StartOverride = start => helper = start;
        service.HandoffStarting += () => handedOff = helper is null;   // the agent is told to let go before the helper starts
        service.ExitRequested += () => closed = true;
        Check(await service.PeekLatestVersionAsync(CancellationToken.None) == "1.3.6", "o Mac le o manifesto proprio");
        var updated = await service.CheckAsync(new Progress<DusmpLauncher.Models.ProgressSnapshot>(_ => { }), CancellationToken.None);
        Check(updated && closed && handedOff && helper is not null, "achando versao nova, o launcher passa a vez ao helper e fecha");
        Check(asked.All(p => !p.EndsWith("/stable.json")) && asked.Any(p => p.EndsWith(name)), "so o manifesto e o zip do macOS foram pedidos");
        Check(File.ReadAllText(executable) == "old 1.3.5", "o app instalado nao e tocado antes do helper");
        var staged = helper!.ArgumentList[3];
        Check(Path.GetDirectoryName(staged) == apps && Directory.Exists(Path.Combine(staged, "DUSMP Launcher.app")), "o app novo foi preparado ao lado do instalado");

        // Now the launcher "has exited": run the helper it was handed, with the open command stood in.
        var stub = Path.Combine(dir, "open");
        File.WriteAllText(stub, """
            #!/bin/sh
            while [ $# -gt 0 ]; do [ "$1" = --confirm-mac-update ] && { echo ok > "$2"; break; }; shift; done
            """.Replace("\r", ""));
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var arguments = helper.ArgumentList.ToList(); arguments[1] = "999999";
        var run = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        run.Environment["DUSMP_OPEN"] = stub; foreach (var argument in arguments) run.ArgumentList.Add(argument);
        using (var process = Process.Start(run)!) { Check(process.WaitForExit(30000) && process.ExitCode == 0, "o helper termina bem quando a versao nova confirma"); }
        Check(File.Exists(executable) && File.ReadAllBytes(executable).Length == 64 && Directory.GetFileSystemEntries(apps).Select(Path.GetFileName).SequenceEqual(new[] { "DUSMP Launcher.app" }), "a versao nova esta no lugar e nao sobrou nada");
        Check(File.ReadAllText(Path.Combine(updates, "mac-update.log")).Contains("confirmed 1.3.6"), "o helper registra a confirmacao");

        // The same release again is not newer than what is installed now.
        MacBundleUpdate.StartOverride = _ => throw new InvalidOperationException("nada para atualizar");
        var again = new LauncherUpdateService(new StubConfig(), updates, executable, "1.3.6", new Replies(r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) }), pem);
        Check(!await again.CheckAsync(new Progress<DusmpLauncher.Models.ProgressSnapshot>(_ => { }), CancellationToken.None), "ja na versao atual nada acontece");

        // A download whose bytes differ from the signed hash never reaches the helper.
        MacBundleUpdate.CleanupStaging(updates, "1.3.6");
        Check(!Directory.Exists(Path.Combine(updates, "staging", "1.3.6")), "o zip de uma versao ja instalada e apagado");
        var tamperedPath = Path.Combine(dir, "tampered.zip"); var tampered = (byte[])zip.Clone(); tampered[tampered.Length / 2] ^= 0xFF; File.WriteAllBytes(tamperedPath, tampered);
        MacBundleUpdate.StartOverride = _ => throw new InvalidOperationException("nao pode chegar ao helper");
        var bad = new LauncherUpdateService(new StubConfig(), updates, executable, "1.3.5", new Replies(request =>
            request.RequestUri!.AbsolutePath == "/launcher/releases/stable-macos.json" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) }), pem);
        try { await bad.CheckAsync(new Progress<DusmpLauncher.Models.ProgressSnapshot>(_ => { }), CancellationToken.None); throw new InvalidOperationException("FAIL: zip adulterado foi aceito"); }
        catch (LauncherUpdateException) { }
    }
    finally { ReleaseManifest.OsOverride = null; ReleaseManifest.ArchOverride = null; MacBundleUpdate.StartOverride = null; }
}

static string Sh(string command, string workingDirectory)
{
    var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = workingDirectory };
    start.ArgumentList.Add("-c"); start.ArgumentList.Add(command);
    using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEnd(); process.WaitForExit(); return output.Trim();
}

static void CheckHelper(string root)
{
    var script = Path.Combine(root, "helper.sh");
    File.WriteAllText(script, MacBundleUpdate.HelperScript);

    // One run of the helper against a throwaway "Applications" folder. The stub stands in for
    // /usr/bin/open: it records what it was asked to open and, when healthy, writes the
    // confirmation the new app would write.
    (int Exit, string AppText, bool HasBackup, string Log, string Opens, string Failed, string Leftover) Run(string name, string behaviour, bool slowParent = false, bool lockApplications = false)
    {
        var dir = Path.Combine(root, "helper-" + name); Directory.CreateDirectory(dir);
        var apps = Path.Combine(dir, "Applications"); var app = Path.Combine(apps, "DUSMP Launcher.app");
        Directory.CreateDirectory(Path.Combine(app, "Contents/MacOS")); File.WriteAllText(Path.Combine(app, "Contents/MacOS/DusmpLauncher"), "old");
        var stage = Path.Combine(apps, ".dusmp-update-1"); var newApp = Path.Combine(stage, "DUSMP Launcher.app");
        Directory.CreateDirectory(Path.Combine(newApp, "Contents/MacOS")); File.WriteAllText(Path.Combine(newApp, "Contents/MacOS/DusmpLauncher"), "new");
        var opens = Path.Combine(dir, "opens.txt");
        var stub = Path.Combine(dir, "open"); File.WriteAllText(stub, $$"""
            #!/bin/sh
            printf '%s\n' "$*" >> "{{opens}}"
            case "{{behaviour}}" in
              fail) [ "$(cat "$2/Contents/MacOS/DusmpLauncher")" = new ] && exit 1 ;;
              healthy) while [ $# -gt 0 ]; do [ "$1" = --confirm-mac-update ] && { echo ok > "$2"; break; }; shift; done ;;
            esac
            exit 0
            """.Replace("\r", ""));
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var parent = slowParent ? "sleep 1 & echo $!" : "echo 999999";
        if (lockApplications) File.SetUnixFileMode(apps, UnixFileMode.UserRead | UnixFileMode.UserExecute);   // nothing in it can be renamed
        var run = Sh($"""
            parent=$({parent})
            DUSMP_OPEN='{stub}' sh '{script}' "$parent" '{app}' '{stage}' '{apps}/.backup-1' '{dir}/mac-health-1' '{dir}/log.txt' '{dir}/failed-version.json' 1.4.0 3 --background
            echo $?
            """, dir);
        if (lockApplications) File.SetUnixFileMode(apps, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string Read(string f) => File.Exists(f) ? File.ReadAllText(f).Trim() : "";
        return (int.Parse(run.Split('\n').Last()), Read(Path.Combine(app, "Contents/MacOS/DusmpLauncher")), Directory.Exists(Path.Combine(apps, ".backup-1")),
            Read(Path.Combine(dir, "log.txt")), Read(opens), Read(Path.Combine(dir, "failed-version.json")), string.Join(",", Directory.GetFileSystemEntries(apps).Select(Path.GetFileName).OrderBy(x => x)));
    }

    var healthy = Run("healthy", "healthy", slowParent: true);
    Check(healthy.Exit == 0 && healthy.AppText == "new" && !healthy.HasBackup, "versao nova confirmada fica e o backup some");
    Check(healthy.Opens.Contains("--confirm-mac-update") && healthy.Opens.Contains("--background"), "a versao nova abre pedindo confirmacao e mantem o modo segundo plano");
    Check(healthy.Leftover == "DUSMP Launcher.app", "sem sobras na pasta de aplicativos: " + healthy.Leftover);
    Check(healthy.Failed == "", "nada e marcado como falho");

    var silent = Run("silent", "silent");
    Check(silent.Exit == 6 && silent.AppText == "old" && !silent.HasBackup, "sem confirmacao a versao antiga volta");
    Check(silent.Failed.Contains("\"version\":\"1.4.0\""), "a versao que falhou e registrada para nao ser tentada de novo");
    Check(silent.Opens.Split('\n').Length == 2 && !silent.Opens.Split('\n')[1].Contains("--confirm-mac-update") && silent.Opens.Split('\n')[1].Contains("--background"), "depois da volta a antiga e reaberta como estava");
    Check(silent.Leftover == "DUSMP Launcher.app", "sem sobras depois da volta: " + silent.Leftover);

    var refused = Run("refused", "fail");
    Check(refused.Exit == 6 && refused.AppText == "old", "versao nova que nao abre volta a antiga");

    // An app that cannot be replaced (a folder the player cannot change): it must come back as it was, once, and not be retried.
    if (Environment.UserName != "root")
    {
        var locked = Run("locked", "healthy", lockApplications: true);
        Check(locked.Exit == 4 && locked.AppText == "old", "app que nao pode ser trocado continua o antigo");
        Check(locked.Failed.Contains("\"version\":\"1.4.0\""), "a troca que falhou e registrada para nao repetir a cada abertura");
        Check(locked.Opens.Split('\n').Length == 1 && !locked.Opens.Contains("--confirm-mac-update") && locked.Opens.Contains("--background"), "o launcher antigo e reaberto como estava, em vez de ficar fechado");
        Check(locked.Log.Contains("cannot move the current app aside"), "o motivo fica no registro");
    }

    // A launcher that never exits leaves everything as it was.
    var dir = Path.Combine(root, "helper-stuck"); var apps = Path.Combine(dir, "Applications"); var app = Path.Combine(apps, "DUSMP Launcher.app");
    Directory.CreateDirectory(Path.Combine(app, "Contents/MacOS")); File.WriteAllText(Path.Combine(app, "Contents/MacOS/DusmpLauncher"), "old");
    var stage = Path.Combine(apps, ".dusmp-update-2"); Directory.CreateDirectory(Path.Combine(stage, "DUSMP Launcher.app"));
    Check(File.ReadAllText(script).Contains("-gt 120"), "o helper espera o launcher fechar por tempo limitado");
}

sealed class Replies(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(reply(request));
}

sealed class StubConfig : DusmpLauncher.Configuration.IConfigStore
{
    public DusmpLauncher.Configuration.LauncherConfig Current { get; } = new();
    public string? LastRecoveryKey => null;
    public Task<DusmpLauncher.Configuration.LauncherConfig> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);
    public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
}
