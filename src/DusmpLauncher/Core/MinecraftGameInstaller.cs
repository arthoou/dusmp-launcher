using System.IO.Compression;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Installers;

namespace DusmpLauncher.Core;

internal sealed class MinecraftGameInstaller(
    int maxChecker, int maxDownloader, int boundedCapacity, HttpClient httpClient)
    : ParallelGameInstaller(maxChecker, maxDownloader, boundedCapacity, httpClient)
{
    protected override async Task Download(
        GameFile file, IProgress<ByteProgress>? progress, CancellationToken ct)
    {
        if (file.Path is not { } path || file.Url is not { } installerUrl ||
            !installerUrl.EndsWith("-installer.jar", StringComparison.Ordinal) ||
            installerUrl != $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{file.Name}/neoforge-{file.Name}-installer.jar")
        {
            await base.Download(file, progress, ct).ConfigureAwait(false);
            return;
        }

        // The installer package leaves Size at zero. Without Content-Length,
        // CmlLib uses that zero as the read buffer size and saves an empty JAR.
        // Its downloader uses a normal buffer when the size is unknown (-1).
        if (file.Size == 0)
            file = file with { Size = -1 };

        for (var attempt = 1; ; attempt++)
        {
            await base.Download(file, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var length = new FileInfo(path).Length;
            try
            {
                using var archive = ZipFile.OpenRead(path);
                if (archive.GetEntry("install_profile.json") is not { Length: > 0 } ||
                    archive.GetEntry("version.json") is not { Length: > 0 })
                {
                    throw new InvalidDataException("Missing or empty install_profile.json or version.json.");
                }

                return;
            }
            catch (InvalidDataException ex)
            {
                if (attempt == 2)
                    throw new InvalidDataException(
                        $"NeoForge installer download is invalid after two attempts ({length} bytes from {installerUrl}): {ex.Message}", ex);

                // The next download truncates the file before writing the new response.
            }
        }
    }
}
