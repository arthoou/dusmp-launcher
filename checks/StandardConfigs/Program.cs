using DusmpLauncher.Configuration;

// The standard Distant Horizons config: given to every profile once, taken again when the player
// switches the optional mod on, with a copy of whatever the player had kept aside.

void Expect(bool ok, string what) { if (!ok) throw new Exception("FALHOU: " + what); }

var work = Path.Combine(Path.GetTempPath(), "dusmp-stdcfg-" + Guid.NewGuid().ToString("N")[..8]);
try
{
    Expect(StandardConfigs.IsDistantHorizonsMod("distanthorizons-3-3-2-1-21-1-fabric-neoforge"), "id real do mod opcional");
    Expect(!StandardConfigs.IsDistantHorizonsMod("sodium-0-6") && !StandardConfigs.IsDistantHorizonsMod(null), "outros mods nao");
    Expect(StandardConfigs.Owns("config\\DistantHorizons.toml") && !StandardConfigs.Owns("config/sodium-options.json"), "arquivos do launcher");

    string Profile(string name, bool jar = true, string jarName = "DistantHorizons-3.3.2-1.21.1-fabric-neoforge.jar")
    {
        var root = Path.Combine(work, name); Directory.CreateDirectory(Path.Combine(root, "mods"));
        if (jar) File.WriteAllText(Path.Combine(root, "mods", jarName), "x");
        return root;
    }
    var applied = new Dictionary<string, int>();
    void Defaults(string root, bool backups = true) => StandardConfigs.ApplyDefaults(root,
        r => !applied.TryGetValue(StandardConfigs.Key(root, r), out var v) || v != StandardConfigs.Revision,
        r => applied[StandardConfigs.Key(root, r)] = StandardConfigs.Revision, backups);

    // 1) A profile with the mod gets the standard, whatever preset it uses (the preset is not an input here).
    var a = Profile("a"); Defaults(a);
    var path = Path.Combine(a, "config", "DistantHorizons.toml");
    var text = File.ReadAllText(path);
    Expect(File.Exists(path) && text.Contains("lodChunkRenderDistanceRadius = 256") && text.Contains("showGenerationProgress = \"DISABLED\"") && text.Contains("generationRequestRateLimit = 40"), "padrao escrito com os valores do arquivo enviado");
    Expect(text.Contains("_version = 4") && text.Contains("[server]"), "arquivo inteiro, sem corte");

    // 2) The player's own edits afterwards stay: it is once per revision.
    File.WriteAllText(path, text.Replace("enableSsao = true", "enableSsao = false"));
    Defaults(a);
    Expect(File.ReadAllText(path).Contains("enableSsao = false"), "nao reescreve em toda abertura");

    // 3) Profiles without the jar, or with it switched off, are left alone.
    var none = Profile("none", jar: false); Defaults(none);
    Expect(!File.Exists(Path.Combine(none, "config", "DistantHorizons.toml")), "sem o mod nao escreve");
    var off = Profile("off", jar: false); File.WriteAllText(Path.Combine(off, "mods", "DistantHorizons-3.3.2.jar.disabled"), "x"); Defaults(off);
    Expect(!File.Exists(Path.Combine(off, "config", "DistantHorizons.toml")), "mod desligado nao escreve");

    // 4) A modpack that ships its own copy is replaced once, and the pack's copy is kept in the backups.
    var b = Profile("b"); Directory.CreateDirectory(Path.Combine(b, "config"));
    File.WriteAllText(Path.Combine(b, "config", "DistantHorizons.toml"), "# do modpack\ngenerationRequestRateLimit = 20\n");
    Defaults(b);
    Expect(File.ReadAllText(Path.Combine(b, "config", "DistantHorizons.toml")).Contains("generationRequestRateLimit = 40"), "substitui a do modpack");
    var backups = Directory.GetFiles(Path.Combine(b, ".dusmp-profile-backups"), "DistantHorizons.toml", SearchOption.AllDirectories);
    Expect(backups.Length == 1 && File.ReadAllText(backups[0]).Contains("# do modpack"), "guarda copia do que havia");

    // 5) Ticking the optional mod overwrites even edits made after the first time.
    File.WriteAllText(path, "# editado pelo jogador\n");
    StandardConfigs.Overwrite(a, "config/DistantHorizons.toml");
    Expect(File.ReadAllText(path).Contains("lodChunkRenderDistanceRadius = 256"), "marcar o mod sobrescreve");
    Expect(Directory.GetFiles(Path.Combine(a, ".dusmp-profile-backups"), "DistantHorizons.toml", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("editado pelo jogador")), "copia do que o jogador tinha");

    // 6) Overwriting with the same text changes nothing and makes no backup; no backups for hosts that forbid them.
    var before = Directory.GetFiles(Path.Combine(a, ".dusmp-profile-backups"), "*", SearchOption.AllDirectories).Length;
    StandardConfigs.Overwrite(a, "config/DistantHorizons.toml");
    Expect(Directory.GetFiles(Path.Combine(a, ".dusmp-profile-backups"), "*", SearchOption.AllDirectories).Length == before, "igual nao gera copia");
    var c = Profile("c"); Directory.CreateDirectory(Path.Combine(c, "config")); File.WriteAllText(Path.Combine(c, "config", "DistantHorizons.toml"), "x");
    StandardConfigs.Overwrite(c, "config/DistantHorizons.toml", createBackup: false);
    Expect(!Directory.Exists(Path.Combine(c, ".dusmp-profile-backups")), "sem copias quando o host nao permite");
    Expect(!File.Exists(Path.Combine(c, "config", "DistantHorizons.toml.dusmp-profile.tmp")), "sem arquivo temporario");

    // 7) A modpack update that rewrites the file clears the marker, so the standard comes back.
    applied.Remove(StandardConfigs.Key(a, "config/DistantHorizons.toml"));
    File.WriteAllText(path, "# o modpack trocou\n"); Defaults(a);
    Expect(File.ReadAllText(path).Contains("lodChunkRenderDistanceRadius = 256"), "depois de atualizar o modpack volta ao padrao");

    Console.WriteLine("PASS: config padrao do Distant Horizons (escrita uma vez por perfil com o mod ligado, em qualquer preset; ignora perfil sem o mod ou com ele desligado; substitui a do modpack guardando copia; marcar o mod opcional sobrescreve; volta depois de atualizar o modpack)");
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
finally { try { Directory.Delete(work, true); } catch (IOException) { } }
