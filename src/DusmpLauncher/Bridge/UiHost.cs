using DusmpLauncher.Core;
using DusmpLauncher.Localization;
using Photino.NET;
using System.Runtime.InteropServices;

namespace DusmpLauncher.Bridge;

/// <summary>
/// Owns the one window. Everything visual happens inside the WebView; this class
/// only creates it, wires the two message primitives Photino gives us, and keeps
/// the bridge alive for the process lifetime.
/// </summary>
public sealed class UiHost
{
    private readonly ILauncherCore _core;
    private readonly ILanguageManager _languages;
    private readonly EmbeddedAssets _assets = new();

    private PhotinoWindow? _window;
    private WebBridge? _bridge;
    private readonly Dictionary<string, PhotinoWindow> _childWindows = new(StringComparer.Ordinal);

    public UiHost(ILauncherCore core, ILanguageManager languages)
    {
        _core = core;
        _languages = languages;
    }

    public WebBridge Bridge =>
        _bridge ?? throw new InvalidOperationException("UiHost.Run has not been called yet.");

    public void Close() => _window?.Invoke(() => _window.Close());

    public void Focus() => _window?.Invoke(() => _window.SetMinimized(false).SetTopMost(true).SetTopMost(false));

    public void ShowSettings() => _bridge?.Push(BridgeProtocol.Events.OpenSettings, null);

    public event Action? UiInitialized;

    /// <summary>True when the window is the one the player is looking at.</summary>
    public event Action<bool>? FocusChanged;

    /// <summary>
    /// Blocks until the window closes. Photino must own the main thread, so the
    /// caller starts launcher work from <paramref name="onReady"/> instead of
    /// before this call.
    /// </summary>
    /// <summary>
    /// Filled in once the window exists, so anything needing the toolkit thread
    /// (the embedded sign-in window) can reach it.
    /// </summary>
    public Core.UiThreadInvoker UiThread { get; } = new();

    public void Run(Action<WebBridge> onReady)
    {
        _window = new PhotinoWindow()
            .SetTitle(_languages.Translate("app.windowTitle"))
            .SetUseOsDefaultSize(false)
            .SetSize(1280, 800)
            .SetMinSize(640, 480)
            .SetResizable(true)
            .SetChromeless(false)
            .SetContextMenuEnabled(false)
            .SetDevToolsEnabled(IsDevToolsWanted())
            .SetGrantBrowserPermissions(false)
            .SetMediaAutoplayEnabled(false)
            .Center();

        var iconPath = TryExtractWindowIcon();
        if (iconPath is not null)
            _window.SetIconFile(iconPath);
        Core.MinecraftIcon.EnsureFile(asset =>
            _assets.Resolve(this, EmbeddedAssets.Scheme, new Uri(EmbeddedAssets.EntryPoint, "assets/" + asset).AbsoluteUri, out _));
        Installation.LinuxDesktopIdentity.EnsureEntries(asset =>
            _assets.Resolve(this, EmbeddedAssets.Scheme, new Uri(EmbeddedAssets.EntryPoint, "assets/" + asset).AbsoluteUri, out _));

        // Must be registered before the first navigation, or the entry point 404s.
        _window.RegisterCustomSchemeHandler(EmbeddedAssets.Scheme, _assets.Resolve);

        _bridge = new WebBridge(
            _core,
            _languages,
            send: message => _window!.SendWebMessage(message),
            minimize: () => _window!.Invoke(() => _window!.SetMinimized(true)),
            close: () => _window!.Invoke(() => _window!.Close()),
            chooseFolder: async () =>
            {
                var folders = await _window!.ShowOpenFolderAsync(_languages.Translate("app.chooseDataFolder"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true).ConfigureAwait(false);
                return folders?.FirstOrDefault();
            },
            chooseExternalProfile: async id =>
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                // On a Mac, ApplicationData is ~/.config; the apps keep theirs in Application Support.
                var appData = OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Application Support") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var start = id == "modrinth"
                    ? Path.Combine(appData, "ModrinthApp", "profiles")
                    : Path.Combine(home, "curseforge", "minecraft", "Instances");
                if (!Directory.Exists(start)) start = home;
                var folders = await _window!.ShowOpenFolderAsync("Choose an existing DUSMP profile", start, true).ConfigureAwait(false);
                return folders?.FirstOrDefault();
            },
            choosePng: async () =>
            {
                // Filtered to PNG because a skin is always one, and the API's
                // refusal of anything else is not worth putting in front of a
                // player who only picked the wrong file.
                var files = await _window!.ShowOpenFileAsync(
                    _languages.Translate("profile.choose"),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    multiSelect: false,
                    new[] { ("PNG", new[] { "*.png" }) }).ConfigureAwait(false);
                return files?.FirstOrDefault();
            },
            openSkinWindow: () => OpenChildWindow("profile.html", "profile.title", 1160, 780),
            openLogsWindow: () => OpenChildWindow("logs.html", "logs.title", 900, 560),
            openModsWindow: tab => OpenChildWindow("mods.html", "installedMods.title", 1000, 700, tab),
            chooseMods: () => _window!.ShowOpenFileAsync(
                _languages.Translate("installedMods.upload"), GetDownloadsDirectory(),
                multiSelect: true, new[] { ("Minecraft mods (.jar)", new[] { "*.jar" }) }),
            choosePack: async kind =>
            {
                var title = _languages.Translate(kind == PackKind.Shaders ? "main.importShaders" : "main.importResourcePack");
                var files = await _window!.ShowOpenFileAsync(title, GetDownloadsDirectory(),
                    multiSelect: false, new[] { ("ZIP (.zip)", new[] { "*.zip" }) }).ConfigureAwait(false);
                return files?.FirstOrDefault();
            });

        _window.RegisterWebMessageReceivedHandler((_, message) => _bridge!.HandleMessage(message));

        // Every child window runs a message loop nested inside this one's, and closing
        // a window only ends the innermost loop. Closing this window while a child is
        // open would end the child's loop and leave the process alive with no window,
        // so the launcher could never be opened again. The children go first, and the
        // main window closes once their loops have unwound.
        _window.RegisterWindowClosingHandler((_, _) =>
        {
            var open = _childWindows.Values.ToList();
            if (open.Count == 0) return false;
            foreach (var child in open)
            {
                try { child.Close(); } catch (Exception) { /* already gone */ }
            }
            _childWindows.Clear();
            _ = Task.Run(async () =>
            {
                await Task.Delay(400).ConfigureAwait(false);
                Close();
            });
            return true;
        });
        _bridge.UiInitialized += () => UiInitialized?.Invoke();

        // Fires once the WebView exists, which is the earliest point at which
        // SendWebMessage will not be dropped.
        _window.RegisterWindowCreatedHandler((_, _) => onReady(_bridge!));
        _window.WindowFocusIn += (_, _) => FocusChanged?.Invoke(true);
        _window.WindowFocusOut += (_, _) => FocusChanged?.Invoke(false);

        // Photino owns the GTK/Win32 loop; this is how other code gets onto it.
        UiThread.Bind(action => _window!.Invoke(action));

        _window.Load(EmbeddedAssets.EntryPoint);
        _window.WaitForClose();
    }

    /// <summary>
    /// Opens a page in a window of its own, the way Prism opens its account
    /// editor and its log console.
    ///
    /// Photino requires a child window to be created on the thread that owns the
    /// loop, and <c>WaitForClose</c> is what actually shows it, so both happen
    /// inside <c>Invoke</c>. The child gets its own bridge over the same core:
    /// every window has its own <c>window.external</c>, so one page cannot
    /// receive another's replies.
    /// </summary>
    private void OpenChildWindow(string page, string titleKey, int width, int height, string? tab = null)
    {
        if (_window is null) return;

        _window.Invoke(() =>
        {
            // Bringing the existing one forward beats stacking duplicates.
            if (_childWindows.TryGetValue(page, out var existing))
            {
                try
                {
                    existing.SetTopMost(true).SetTopMost(false);
                    // A window that is already open cannot be re-navigated, so it is told which tab was asked for.
                    if (tab is not null)
                        existing.SendWebMessage(System.Text.Json.JsonSerializer.Serialize(BridgeEvent.Create("modsTab", new { tab }), BridgeProtocol.Json));
                    return;
                }
                catch (Exception) { _childWindows.Remove(page); }
            }

            try
            {
                var child = new PhotinoWindow(_window)
                    .SetTitle(_languages.Translate(titleKey))
                    .SetUseOsDefaultSize(false)
                    .SetSize(width, height)
                    .SetResizable(true)
                    // Same rules as the main window: without these the child
                    // offers the WebView's own menu, with Inspect Element on it.
                    .SetContextMenuEnabled(false)
                    .SetDevToolsEnabled(IsDevToolsWanted())
                    // These two must match the main window exactly. On Windows they become
                    // WebView2 browser arguments, and every window of the process shares
                    // one browser environment: a window created with different arguments
                    // cannot create its WebView (error 0x8007139F) and stays solid black.
                    .SetGrantBrowserPermissions(false)
                    .SetMediaAutoplayEnabled(false)
                    .Center();

                var iconPath = TryExtractWindowIcon();
                if (iconPath is not null) child.SetIconFile(iconPath);

                // Without its own handler the child cannot resolve app:// at all.
                child.RegisterCustomSchemeHandler(EmbeddedAssets.Scheme, _assets.Resolve);

                using var childBridge = new WebBridge(
                    _core,
                    _languages,
                    send: message => child.SendWebMessage(message),
                    minimize: () => child.SetMinimized(true),
                    close: () => child.Close(),
                    choosePng: async () =>
                    {
                        var files = await child.ShowOpenFileAsync(
                            _languages.Translate("profile.choose"),
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            multiSelect: false,
                            new[] { ("PNG", new[] { "*.png" }) }).ConfigureAwait(false);
                        return files?.FirstOrDefault();
                    },
                    chooseMods: () => child.ShowOpenFileAsync(
                        _languages.Translate("installedMods.upload"), GetDownloadsDirectory(),
                        multiSelect: true, new[] { ("Minecraft mods (.jar)", new[] { "*.jar" }) }));

                child.RegisterWebMessageReceivedHandler((_, message) => childBridge.HandleMessage(message));
                child.RegisterWindowClosingHandler((_, _) => { childBridge.Dispose(); _childWindows.Remove(page); return false; });

                _childWindows[page] = child;
                // The tab travels as a message once the page is listening, not as a
                // query string: the page URL stays exactly the plain one that the
                // other windows load, which is the one WebView2 is known to serve.
                if (tab is not null)
                    childBridge.UiInitialized += () => child.SendWebMessage(
                        System.Text.Json.JsonSerializer.Serialize(BridgeEvent.Create("modsTab", new { tab }), BridgeProtocol.Json));
                child.Load(new Uri(EmbeddedAssets.EntryPoint, page));
                child.WaitForClose();
            }
            catch (Exception ex)
            {
                // A window that will not open must not take the launcher with it.
                _childWindows.Remove(page);
                Console.Error.WriteLine($"could not open {page}: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Photino wants an icon as a file path, but ours is an embedded resource, so
    /// it gets written to the cache directory once and reused.
    /// </summary>
    private string? TryExtractWindowIcon()
    {
        try
        {
            var paths = LauncherPaths.Resolve();
            Directory.CreateDirectory(paths.Cache);
            var asset = OperatingSystem.IsWindows() ? "app.ico" : "icon.png";
            var target = Path.Combine(paths.Cache, $"window-icon-{LauncherCore.LauncherVersion}-{asset}");

            if (!File.Exists(target))
            {
                using var source = _assets.Resolve(this, EmbeddedAssets.Scheme, new Uri(EmbeddedAssets.EntryPoint, "assets/" + asset).AbsoluteUri, out _);
                if (source is null)
                    return null;

                using var destination = File.Create(target);
                source.CopyTo(destination);
            }

            return target;
        }
        catch (IOException)
        {
            // A missing icon is cosmetic; never block startup over it.
            return null;
        }
    }

    private static bool IsDevToolsWanted() =>
        Environment.GetEnvironmentVariable("DUSMP_DEVTOOLS") is "1" or "true";

    private static string GetDownloadsDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var pointer) == 0)
            {
                try { if (Marshal.PtrToStringUni(pointer) is { Length: > 0 } path) return path; }
                finally { Marshal.FreeCoTaskMem(pointer); }
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
