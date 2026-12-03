using DusmpLauncher.Background;
using DusmpLauncher.Core;

// Play time: counted per edition, summed, kept across runs, and never stopped by a damaged file.
void Expect(bool ok, string what) { if (!ok) throw new Exception("FALHOU: " + what); }

var home = Path.Combine(Path.GetTempPath(), "dusmp-playtime-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(home);
Environment.SetEnvironmentVariable("DUSMP_LAUNCHER_HOME", home);
try
{
    var paths = LauncherPaths.Resolve();
    var store = new PlayTimeStore(paths);
    Expect(store.Read() is { Total: 0 }, "comeca zerado");

    store.Add(PlayTimeStore.Islands, 3600 * 14);
    store.Add(PlayTimeStore.PreDusmp, 3600 * 11);
    var after = store.Add("1.19.2", 1800);   // a version that is neither edition
    Expect(after.Islands == 50400 && after.PreDusmp == 39600 && after.Other == 1800, "cada edicao no seu balde");
    Expect(after.Total == 50400 + 39600 + 1800, "total soma tudo");
    Expect(new PlayTimeStore(paths).Read() == after, "outro processo (a janela) le o mesmo valor do arquivo");
    store.Add(PlayTimeStore.Islands, -50); store.Add(PlayTimeStore.Islands, 0);
    Expect(store.Read().Islands == 50400, "tempo negativo ou zero nao muda nada");

    // The versions in a command line decide the edition.
    Expect(PlayTimeStore.FromEdition(PresenceTracker.EditionOf("--version 1.21.11")) == PlayTimeStore.PreDusmp && PlayTimeStore.FromEdition(PresenceTracker.EditionOf("--fml.mcVersion 1.21.1")) == PlayTimeStore.Islands && PlayTimeStore.FromEdition(PresenceTracker.EditionOf("1.19.2")) == PlayTimeStore.Other, "versao -> edicao");
    Expect(PresenceTracker.IsOurs("java -Dminecraft.launcher.brand=x --gameDir " + home + "/instances/islands", home) && !PresenceTracker.IsOurs("java -jar other.jar", home), "so conta o jogo do DUSMP");

    // A file left as NULs or empty by a crash is set aside and counting restarts.
    foreach (var damaged in new[] { new byte[32], Array.Empty<byte>() })
    {
        File.WriteAllBytes(Path.Combine(home, "playtime.json"), damaged);
        Expect(store.Read() is { Total: 0 }, "arquivo estragado volta zerado sem erro");
        Expect(Directory.GetFiles(home, "playtime.json.corrupt-*").Length >= 1, "guarda o estragado ao lado");
        store.Add(PlayTimeStore.PreDusmp, 60);
        Expect(store.Read().PreDusmp == 60, "volta a contar depois");
    }
    Console.WriteLine("PASS: tempo de jogo (soma por edicao e total, mesmo valor lido pela janela, ignora tempo invalido, edicao pela versao, so jogo do DUSMP, arquivo corrompido nao trava e recomeça)");
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
finally { try { Directory.Delete(home, true); } catch (IOException) { } }
