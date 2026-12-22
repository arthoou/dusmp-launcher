using DusmpLauncher.Core;
using DusmpLauncher.Modpack;
using DusmpLauncher.Models;

// What updates leave behind is removed; what belongs to the player, or ships with the pack, stays.
var failures = 0;
void Require(bool condition, string message) { if (!condition) { failures++; Console.Error.WriteLine("FAIL: " + message); } }
var root = Path.Combine(Path.GetTempPath(), "dusmp-cleanup-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("DUSMP_LAUNCHER_HOME", root);
try
{
    var paths = LauncherPaths.Resolve().ForEdition("islands");
    paths.EnsureCreated();
    string Write(string relative, string text)
    {
        var path = Path.Combine(paths.Instance, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }
    bool Exists(string relative) => File.Exists(Path.Combine(paths.Instance, relative)) || Directory.Exists(Path.Combine(paths.Instance, relative));

    // ---- modpack update ----
    var sha = new string('0', 64);
    var ledger = new ManagedFileIndex { ModpackVersion = "1.0.0" };
    foreach (var (relative, optional) in new[] { ("mods/opt-old.jar", "x"), ("mods/opt-dropped.jar", "gone"), ("mods/required-old.jar", (string?)null),
                 ("shaderpacks/pack.zip", null), ("resourcepacks/textura.zip", null) })
    {
        var path = Write(relative, relative);
        ledger.Set(new ManagedFileEntry { Path = relative, Sha256 = sha, Size = new FileInfo(path).Length,
            LastWriteTicksUtc = File.GetLastWriteTimeUtc(path).Ticks, OptionalId = optional });
    }
    Write("mods/meu-mod-externo.jar", "player");
    Write("shaderpacks/MeuShader.zip", "player");
    Write("shaderpacks/pack.zip.txt", "shader settings");
    await ledger.SaveAsync(paths.ManagedIndexFile);
    var manifest = new ModpackManifest
    {
        Version = "2.0.0", Minecraft = "1.21.1", Loader = "neoforge", LoaderVersion = "21.1.248",
        Files = new[]
        {
            new ModFile { Path = "mods/opt-new.jar", Size = 3, Sha256 = sha, Url = "https://example.invalid/a", OptionalId = "x" },
            new ModFile { Path = "mods/keep.jar", Size = 3, Sha256 = sha, Url = "https://example.invalid/b" },
        },
    };
    var manager = new ModpackManager(paths);
    await manager.ApplyDeletionsAsync(await manager.BuildPlanAsync(manifest, new Dictionary<string, bool> { ["x"] = true }, false, null));
    Require(!Exists("mods/opt-old.jar"), "the previous file of an updated optional mod must go, or both load");
    Require(!Exists("mods/required-old.jar"), "a mod the update removed must go");
    Require(Exists("mods/opt-dropped.jar"), "an optional mod the player had must stay when the pack drops it");
    Require(Exists("mods/meu-mod-externo.jar"), "a mod the player downloaded must stay");
    Require(Exists("shaderpacks/pack.zip") && Exists("resourcepacks/textura.zip"), "the pack's own shader and texture must stay");
    Require(Exists("shaderpacks/MeuShader.zip") && Exists("shaderpacks/pack.zip.txt"), "the player's shader and its settings must stay");

    // ---- old loader builds, unused Java, half downloads ----
    Write("versions/1.21.1/1.21.1.json", """{"id":"1.21.1","javaVersion":{"component":"java-runtime-delta","majorVersion":21}}""");
    Write("versions/neoforge-21.1.248/neoforge-21.1.248.json", """{"id":"neoforge-21.1.248","inheritsFrom":"1.21.1"}""");
    Write("versions/neoforge-21.1.200/neoforge-21.1.200.json", """{"id":"neoforge-21.1.200","inheritsFrom":"1.21.1"}""");
    Write("versions/1.20.1/1.20.1.json", "{}");
    Write("versions/MeuPerfil-OptiFine/MeuPerfil-OptiFine.json", "{}");
    Write("runtime/linux/java-runtime-delta/bin/java", "java 21");
    Write("runtime/linux/jre-legacy/bin/java", "java 8");
    Write("mods/old.jar.part", "partial");
    Write("mods/old.jar.part.sha256", sha);
    Write("mods/meu-arquivo.part", "player");
    using (var game = new GameLauncher(paths))
        Require(game.PruneUnusedFiles("neoforge-21.1.248") > 0, "the prune must report what it freed");
    Require(Exists("versions/neoforge-21.1.248") && Exists("versions/1.21.1"), "the installed loader and its Minecraft must stay");
    Require(!Exists("versions/neoforge-21.1.200") && !Exists("versions/1.20.1"), "versions left by earlier updates must go");
    Require(Exists("versions/MeuPerfil-OptiFine"), "a version the player added must stay");
    Require(Exists("runtime/linux/java-runtime-delta") && !Exists("runtime/linux/jre-legacy"), "only the Java the version uses must stay");
    Require(!Exists("mods/old.jar.part") && !Exists("mods/old.jar.part.sha256"), "an unfinished download must go");
    Require(Exists("mods/meu-arquivo.part") && Exists("mods/meu-mod-externo.jar"), "files without the launcher's download signature must stay");

    // A version chain that cannot be read means nothing is guessed.
    using (var game = new GameLauncher(paths))
        Require(game.PruneUnusedFiles("neoforge-99.0.0") == 0 && Exists("versions/neoforge-21.1.248"), "an unknown version must prune nothing");
}
finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }

if (failures > 0) Environment.Exit(1);
Console.WriteLine("PASS: limpeza de updates (mods e versões antigas, Java sem uso, downloads pela metade) sem tocar em mods, shaders, texturas e versões do jogador nem nos shaders e texturas do pack.");
