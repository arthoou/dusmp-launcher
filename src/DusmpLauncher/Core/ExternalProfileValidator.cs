using System.Text.Json;
using Microsoft.Data.Sqlite;
using DusmpLauncher.Models;

namespace DusmpLauncher.Core;

internal static class ExternalProfileValidator
{
    internal static void Validate(string launcher, string profilePath, ModpackManifest manifest)
    {
        var full = Path.GetFullPath(profilePath);
        if (!Directory.Exists(full) || !string.Equals(manifest.Loader, "neoforge", StringComparison.OrdinalIgnoreCase))
            throw new LauncherException("error.external.profileMismatch", "Select an existing NeoForge profile.");
        string? game = null, loader = null, version = null;
        if (launcher == "curseforge")
        {
            var metadata = Path.Combine(full, "minecraftinstance.json");
            if (!File.Exists(metadata)) throw new LauncherException("error.external.profileMismatch", "Select a CurseForge profile folder containing minecraftinstance.json.");
            using var doc = ReadCurseForgeInstance(metadata);
            var root = doc.RootElement;
            game = root.TryGetProperty("gameVersion", out var gameVersion) && gameVersion.ValueKind == JsonValueKind.String
                ? gameVersion.GetString() : null;
            var name = root.TryGetProperty("baseModLoader", out var modLoader) && modLoader.ValueKind == JsonValueKind.Object
                && modLoader.TryGetProperty("name", out var loaderName) && loaderName.ValueKind == JsonValueKind.String
                ? loaderName.GetString() : null;
            if (name?.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase) == true)
            { loader = "neoforge"; version = name[9..]; }
        }
        else if (launcher == "modrinth")
        {
            var profiles = Directory.GetParent(full);
            if (profiles is null || !profiles.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase))
                throw new LauncherException("error.external.profileMismatch", "Select a folder directly inside ModrinthApp/profiles.");
            var db = Path.Combine(profiles.Parent!.FullName, "app.db");
            if (!File.Exists(db)) throw new LauncherException("error.external.profileMismatch", "Modrinth profile database not found.");
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT s.game_version, s.loader, s.loader_version FROM instances i JOIN instance_content_sets s ON s.id=i.applied_content_set_id WHERE i.path=$path";
            command.Parameters.AddWithValue("$path", Path.GetFileName(full));
            using var reader = command.ExecuteReader();
            if (reader.Read()) { game = reader.GetString(0); loader = reader.GetString(1); version = reader.IsDBNull(2) ? null : reader.GetString(2); }
        }
        else throw new LauncherException("error.external.profileMismatch", "Unsupported profile type.");
        if (!string.Equals(loader, "neoforge", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(game, manifest.Minecraft, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(version, manifest.LoaderVersion, StringComparison.OrdinalIgnoreCase))
            throw new LauncherException("error.external.profileMismatch", $"Expected Minecraft {manifest.Minecraft} and NeoForge {manifest.LoaderVersion}; selected profile has Minecraft {game ?? "unknown"} and {loader ?? "unknown"} {version ?? "unknown"}.");
    }

    /// <summary>
    /// The CurseForge app rewrites minecraftinstance.json while it runs (on launch, on every
    /// mod change), so the launcher can catch it half written or locked. That read used to throw
    /// a raw JSON error on every background check; now it waits for the file to settle, accepts
    /// the comments and trailing commas some versions leave, and reports a clear error if the
    /// file really is damaged.
    /// </summary>
    private static JsonDocument ReadCurseForgeInstance(string metadata)
    {
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(250 * attempt);
            try
            {
                using var stream = new FileStream(metadata, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(text)) { last = new InvalidDataException("minecraftinstance.json is empty."); continue; }
                return JsonDocument.Parse(text, options);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { last = ex; }
        }
        throw new LauncherException("error.external.profileUnreadable",
            "CurseForge's minecraftinstance.json could not be read. Close CurseForge, or repair the profile in it, and try again.", last);
    }
}
