using System.Text;
using System.Text.Json;

namespace DusmpLauncher.Core;

/// <summary>Seconds played per edition and in all, as the launcher shows them.</summary>
public sealed record PlayTimeSnapshot(long Islands, long PreDusmp, long Other)
{
    public long Total => Islands + PreDusmp + Other;
}

/// <summary>
/// Play time kept in one small file beside the settings. Only the background agent writes it
/// (it is the one that sees a game run, whichever launcher started it); the window just reads.
/// A damaged file never stops anything: it is set aside and the count starts again from zero.
/// </summary>
public sealed class PlayTimeStore
{
    public const string Islands = "islands";
    public const string PreDusmp = "pre-dusmp";
    public const string Other = "other";

    /// <summary>The bucket for what <see cref="Background.PresenceTracker.EditionOf"/> recognised (1.21.1 / 1.21.11).</summary>
    public static string FromEdition(string? edition) => edition switch { "islands" => Islands, "public" => PreDusmp, _ => Other };

    private readonly string _path;
    private readonly object _gate = new();

    public PlayTimeStore(LauncherPaths paths) => _path = Path.Combine(paths.Root, "playtime.json");

    public PlayTimeSnapshot Read()
    {
        lock (_gate) return ToSnapshot(Load());
    }

    /// <summary>Adds time to one bucket and writes the file out; unknown names count as "other".</summary>
    public PlayTimeSnapshot Add(string key, double seconds)
    {
        lock (_gate)
        {
            var data = Load();
            key = key is Islands or PreDusmp ? key : Other;
            if (seconds > 0) data[key] = data.GetValueOrDefault(key) + (long)Math.Round(seconds);
            Save(data);
            return ToSnapshot(data);
        }
    }

    private static PlayTimeSnapshot ToSnapshot(Dictionary<string, long> data) =>
        new(data.GetValueOrDefault(Islands), data.GetValueOrDefault(PreDusmp), data.GetValueOrDefault(Other));

    private Dictionary<string, long> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new();
            var parsed = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllBytes(_path));
            return parsed?.Where(x => x.Value >= 0).ToDictionary(x => x.Key, x => x.Value) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Zero bytes or a half-written file: keep it for whoever wants it, then count again.
            try { File.Move(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"), overwrite: true); }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException) { }
            return new();
        }
    }

    private void Save(Dictionary<string, long> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Write(new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(data)));
                output.Flush(true);
            }
            File.Move(temp, _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"play time not saved: {ex.GetType().Name}");
        }
    }
}
