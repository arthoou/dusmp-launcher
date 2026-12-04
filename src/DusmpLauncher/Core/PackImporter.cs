using System.IO.Compression;
using DusmpLauncher.Updates;

namespace DusmpLauncher.Core;

public enum PackKind { Shaders, ResourcePack }

public static class PackImporter
{
    public static async Task ImportAsync(string profileDirectory, PackKind kind, string source, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var shaders = kind == PackKind.Shaders;
        var fileName = Path.GetFileName(source);
        if (!string.Equals(Path.GetExtension(fileName), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new LauncherException("error.pack.invalid", fileName);

        var directory = Path.Combine(profileDirectory, shaders ? "shaderpacks" : "resourcepacks");
        var target = Path.Combine(directory, Path.ChangeExtension(fileName, ".zip"));
        var temporary = Path.Combine(directory, ".dusmp-pack-" + Guid.NewGuid().ToString("N") + ".tmp");
        var ownsTemporary = false;
        try
        {
            if (shaders && !new InstalledModManager(Path.Combine(profileDirectory, "mods")).HasEnabledMod("iris", ct))
                throw new LauncherException("error.pack.irisRequired");

            UpdateProcessLock.RejectLinks(target);
            if (Path.Exists(target)) throw new LauncherException("error.pack.exists", fileName);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
            {
                var valid = shaders
                    ? archive.Entries.Any(entry => entry.FullName.StartsWith("shaders/", StringComparison.Ordinal)
                        || entry.FullName.Contains("/shaders/", StringComparison.Ordinal))
                    : archive.GetEntry("pack.mcmeta") is not null;
                if (!valid) throw new LauncherException("error.pack.invalid", fileName);
            }
            input.Position = 0;
            Directory.CreateDirectory(directory);
            UpdateProcessLock.RejectLinks(directory);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                ownsTemporary = true;
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            UpdateProcessLock.RejectLinks(target);
            try { File.Move(temporary, target, overwrite: false); }
            catch (IOException ex) when (Path.Exists(target))
            {
                throw new LauncherException("error.pack.exists", fileName, ex);
            }
            ownsTemporary = false;
        }
        catch (InvalidDataException ex) { throw new LauncherException("error.pack.invalid", fileName, ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LauncherException("error.pack.failed", ex.Message, ex);
        }
        finally
        {
            if (ownsTemporary) File.Delete(temporary);
        }
    }
}
