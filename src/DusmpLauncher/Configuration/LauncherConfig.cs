using System.Text.Json.Serialization;

namespace DusmpLauncher.Configuration;

/// <summary>
/// Everything the launcher remembers between runs, minus secrets. This is the
/// file described in the spec; tokens live in <c>Authentication.SecureTokenStore</c>
/// instead, never here.
/// </summary>
public sealed class LauncherConfig
{
    [JsonPropertyName("firstLaunch")] public bool FirstLaunch { get; set; } = true;

    /// <summary>BCP-47 tag, e.g. <c>pt-BR</c>. Null until the player chooses.</summary>
    [JsonPropertyName("language")] public string? Language { get; set; }

    /// <summary>ISO 3166-1 alpha-2, e.g. <c>BR</c>. Null until the player chooses.</summary>
    [JsonPropertyName("country")] public string? Country { get; set; }

    [JsonPropertyName("accountType")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Models.AccountType AccountType { get; set; } = Models.AccountType.None;

    /// <summary>
    /// Which pack is installed and played. Null until the player has chosen, and
    /// null is also what an install from before editions carries — both mean
    /// "nothing has been downloaded for an edition yet".
    /// </summary>
    [JsonPropertyName("edition")] public string? Edition { get; set; }

    [JsonPropertyName("playMode")] public string PlayMode { get; set; } = "dusmp";
    [JsonPropertyName("externalLauncherId")] public string? ExternalLauncherId { get; set; }
    [JsonPropertyName("externalInstancePath")] public string? ExternalInstancePath { get; set; }

    /// <summary>
    /// How each edition is played, by edition id. The three fields above always
    /// hold the current edition's choice; this keeps the others while they are away.
    /// </summary>
    [JsonPropertyName("editionLaunchers")] public Dictionary<string, EditionLauncherChoice> EditionLaunchers { get; set; } = new();

    /// <summary>Last offline username, so the field comes pre-filled.</summary>
    [JsonPropertyName("offlineUsername")] public string? OfflineUsername { get; set; }

    /// <summary>Opaque id of the saved Microsoft account in the account store.</summary>
    [JsonPropertyName("microsoftAccountId")] public string? MicrosoftAccountId { get; set; }

    /// <summary>Player choices per optional mod id. Absent id means "never asked".</summary>
    [JsonPropertyName("optionalMods")] public Dictionary<string, bool> OptionalMods { get; set; } = new();

    /// <summary>Optional mod ids the player has already been shown, so new ones can be flagged.</summary>
    [JsonPropertyName("seenOptionalMods")] public List<string> SeenOptionalMods { get; set; } = new();

    /// <summary>Region the selector settled on last time; re-validated each start.</summary>
    [JsonPropertyName("preferredRegionId")] public string? PreferredRegionId { get; set; }

    /// <summary>Modpack version currently installed on disk, or null for a fresh install.</summary>
    [JsonPropertyName("installedModpackVersion")] public string? InstalledModpackVersion { get; set; }

    [JsonPropertyName("performanceProfileRevision")] public int PerformanceProfileRevision { get; set; }

    [JsonPropertyName("performanceProfileGeneration")] public int PerformanceProfileGeneration { get; set; }
    [JsonPropertyName("performanceProfileApplied")] public Dictionary<string, int> PerformanceProfileApplied { get; set; } = new();

    [JsonPropertyName("game")] public GameSettings Game { get; set; } = new();

    /// <summary>Which one-time corrections to preset heap sizes have been applied.</summary>
    [JsonPropertyName("presetHeapRevision")] public int PresetHeapRevision { get; set; }

    /// <summary>Bumped when a launcher version adds a one-time sweep of files earlier versions left behind.</summary>
    [JsonPropertyName("cleanupRevision")] public int CleanupRevision { get; set; }

    /// <summary>Start the background agent when the user signs in.</summary>
    [JsonPropertyName("startWithSystem")] public bool StartWithSystem { get; set; }

    /// <summary>Leave the agent and its tray icon running after the window closes.</summary>
    // Older versions saved keepInBackground=true by default. Only the new setting records consent.
    [JsonPropertyName("backgroundUpdatesEnabled")] public bool KeepInBackground { get; set; }

    /// <summary>
    /// When the background agent shows its tray icon: "auto" only for players using an
    /// external launcher (the DUSMP launcher itself needs no icon), "always" or "never".
    /// </summary>
    [JsonPropertyName("trayIcon")] public string TrayIcon { get; set; } = "auto";

    /// <summary>Show what the player is doing on their Discord profile, from the background agent.</summary>
    [JsonPropertyName("discordPresence")] public bool DiscordPresence { get; set; } = true;

    /// <summary>Config schema version, so future migrations have something to branch on.</summary>
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
}

public sealed class EditionLauncherChoice
{
    [JsonPropertyName("playMode")] public string PlayMode { get; set; } = "dusmp";
    [JsonPropertyName("externalLauncherId")] public string? ExternalLauncherId { get; set; }
    [JsonPropertyName("externalInstancePath")] public string? ExternalInstancePath { get; set; }
}

public sealed class GameSettings
{
    /// <summary>Selected device preset. Null preserves pre-preset custom JVM settings.</summary>
    [JsonPropertyName("jvmPreset")] public string? JvmPreset { get; set; }

    /// <summary>Maximum heap in MiB, or the latest calculated value in automatic mode.</summary>
    [JsonPropertyName("maxRamMb")] public int MaxRamMb { get; set; }

    [JsonPropertyName("automaticRam")] public bool AutomaticRam { get; set; }

    [JsonPropertyName("minRamMb")] public int MinRamMb { get; set; } = 512;

    /// <summary>Extra JVM args, split on spaces. Empty by default.</summary>
    [JsonPropertyName("extraJvmArgs")] public string ExtraJvmArgs { get; set; } = "";

    /// <summary>Absolute path to a java binary, or null to use the managed runtime.</summary>
    [JsonPropertyName("javaPath")] public string? JavaPath { get; set; }

    [JsonPropertyName("fullscreen")] public bool Fullscreen { get; set; }
    [JsonPropertyName("windowWidth")] public int WindowWidth { get; set; } = 854;
    [JsonPropertyName("windowHeight")] public int WindowHeight { get; set; } = 480;

    /// <summary>Close the launcher once the game window appears.</summary>
    [JsonPropertyName("closeOnLaunch")] public bool CloseOnLaunch { get; set; }

    /// <summary>Join the pack's server straight from the Play button.</summary>

    /// <summary>Set after this computer crashed with a full code cache; see <see cref="JvmPresets"/>.</summary>
    [JsonPropertyName("codeCacheRelief")] public bool CodeCacheRelief { get; set; }

    /// <summary>Parallel download slots. Clamped to 1..16 on load.</summary>
    [JsonPropertyName("downloadConcurrency")] public int DownloadConcurrency { get; set; } = 6;
}
