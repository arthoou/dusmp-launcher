using System.Text.RegularExpressions;
using DusmpLauncher.Core;

namespace DusmpLauncher.Background;

/// <summary>
/// Decides what the Discord profile says: the game when a DUSMP Minecraft is
/// running (with its edition), the launcher while its window is open, and
/// otherwise that the launcher is waiting in the background. The clock always
/// starts at the moment that state began, so it reads as time spent in it.
/// </summary>
public sealed class PresenceTracker
{
    /// <summary>
    /// Discord application id of the DUSMP profile entry. The asset keys below
    /// ("dusmp", "islands", "public") must exist under Rich Presence → Art Assets there.
    /// </summary>
    public const string DefaultApplicationId = "1577073221214146610";

    private static readonly Regex PublicVersion = new(@"(?<![\d.])1\.21\.11(?!\d)", RegexOptions.Compiled);
    private static readonly Regex IslandsVersion = new(@"(?<![\d.])1\.21\.1(?!\d|\.\d)", RegexOptions.Compiled);

    private readonly string _root;
    private readonly Func<bool> _windowOpen;
    private readonly Func<bool> _windowFocused;
    private DateTimeOffset _windowSince;
    private bool _windowWasOpen;

    public PresenceTracker(string launcherRoot, Func<bool> windowOpen, Func<bool> windowFocused)
    {
        _root = launcherRoot;
        _windowOpen = windowOpen;
        _windowFocused = windowFocused;
    }

    public static string? ApplicationId()
    {
        var id = Environment.GetEnvironmentVariable("DUSMP_DISCORD_APP_ID");
        if (string.IsNullOrWhiteSpace(id)) id = DefaultApplicationId;
        id = id.Trim();
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    /// <summary>
    /// What the profile should say right now, or null for nothing at all: the launcher
    /// sitting in the tray or behind other windows is not something to announce.
    /// </summary>
    public PresenceActivity? Current(string? language)
    {
        var pt = language?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;

        var game = MinecraftProcesses.FindClient(IsOurs);
        if (game is { } running)
        {
            var edition = EditionOf(running.Arguments);
            return edition switch
            {
                "public" => new PresenceActivity(pt ? "Jogando no DUSMP Público" : "Playing DUSMP Public", "Minecraft 1.21.11", running.Started, "public", "DUSMP Public — 1.21.11", "dusmp", "DUSMP"),
                "islands" => new PresenceActivity(pt ? "Jogando no DUSMP Islands" : "Playing DUSMP Islands", "Minecraft 1.21.1", running.Started, "islands", "DUSMP Islands — 1.21.1", "dusmp", "DUSMP"),
                _ => new PresenceActivity(pt ? "Jogando no DUSMP" : "Playing DUSMP", "Minecraft", running.Started, "dusmp", "DUSMP"),
            };
        }

        var open = _windowOpen();
        if (open && !_windowWasOpen) _windowSince = DateTimeOffset.UtcNow;
        _windowWasOpen = open;
        // Idling is only for a launcher the player is actually looking at.
        return open && _windowFocused()
            ? new PresenceActivity(pt ? "No DUSMP" : "In DUSMP", pt ? "Parado no launcher" : "Idling", _windowSince, "dusmp", "DUSMP")
            : null;
    }

    internal bool IsOurs(string arguments) => IsOurs(arguments, _root);

    internal static bool IsOurs(string arguments, string root) =>
        arguments.Contains(root, StringComparison.OrdinalIgnoreCase)
        || arguments.Contains("dusmp", StringComparison.OrdinalIgnoreCase);

    internal static string? EditionOf(string arguments)
    {
        if (PublicVersion.IsMatch(arguments)) return "public";
        if (IslandsVersion.IsMatch(arguments)) return "islands";
        return null;
    }
}

/// <summary>Who gets the background agent's tray icon.</summary>
public static class TrayPolicy
{
    public static bool ShouldShow(Configuration.LauncherConfig config) => (config.TrayIcon ?? "auto").ToLowerInvariant() switch
    {
        "always" => true,
        "never" => false,
        // The DUSMP launcher has its own window; the icon is for those who play elsewhere.
        _ => string.Equals(config.PlayMode, "external", StringComparison.Ordinal),
    };

    public static bool IsValid(string? mode) => mode is "auto" or "always" or "never";
}
