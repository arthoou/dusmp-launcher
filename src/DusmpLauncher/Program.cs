using DusmpLauncher.Authentication;
using DusmpLauncher.Background;
using DusmpLauncher.Bridge;
using DusmpLauncher.Configuration;
using DusmpLauncher.Core;
using DusmpLauncher.Diagnostics;
using DusmpLauncher.Downloads;
using DusmpLauncher.Localization;
using DusmpLauncher.Installation;
using DusmpLauncher.Modpack;
using DusmpLauncher.Network;
using DusmpLauncher.Updates;

namespace DusmpLauncher;

/// <summary>
/// Composition root. Built by hand rather than with a container: the graph is
/// small, fixed, and easier to follow written out than discovered at runtime.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Photino's WebView must own the real main thread, so nothing here may
        // block: all launcher work is kicked off from the window-created callback.
        var startupStage = "ResolvePaths";
        try
        {
            if (args.Length == 1 && args[0] == "--launcher-version")
            {
                Console.WriteLine(LauncherCore.LauncherVersion);
                return 0;
            }
            AppDomain.CurrentDomain.UnhandledException += (_, failure) =>
            {
                if (failure.ExceptionObject is Exception ex)
                    LauncherDiagnostics.Fatal("process", "UnhandledException", ex);
            };

            if (args.Length == 2 && args[0] == "--apply-launcher-update")
            {
                startupStage = "ApplyLauncherUpdate";
                return UpdateTransaction.ApplyAsync(args[1]).GetAwaiter().GetResult();
            }

            // Windows GUI applications have no console handle to configure.
            if (!OperatingSystem.IsWindows())
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            var paths = LauncherPaths.Resolve();
            LauncherDiagnostics.Initialize(paths.Root);
            startupStage = "PrepareDirectories";
            paths.EnsureCreated();

            var updateRoot = Path.Combine(paths.Root, "updates");
            Directory.CreateDirectory(updateRoot);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(updateRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LauncherUpdateService.EnsureNoLinks(updateRoot);
            startupStage = "RecoverLauncherUpdate";
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot identify the launcher executable.");
            if (UpdateTransaction.RecoverAsync(executable, updateRoot).GetAwaiter().GetResult()) return 0;
            // The macOS helper starts the new app with this and waits for the answer.
            var macConfirm = Array.IndexOf(args, MacBundleUpdate.ConfirmArgument) is var at and >= 0 && at + 1 < args.Length ? args[at + 1] : null;
            MacBundleUpdate.CleanupStale(executable);
            // Downloaded releases that are not newer than this launcher, on every platform
            // (it used to run only on macOS), and finished update journals with their rollback copy.
            MacBundleUpdate.CleanupStaging(updateRoot, LauncherCore.LauncherVersion);
            try
            {
                var freed = UpdateTransaction.CleanupFinished(executable, updateRoot, LauncherCore.LauncherVersion);
                if (freed > 0) Console.Error.WriteLine($"removed {freed / 1048576} MB left by earlier launcher updates");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Housekeeping: it must never be the reason the launcher does not open.
                Console.Error.WriteLine($"update cleanup skipped: {ex.GetType().Name}");
            }

            if (args.Contains("--background", StringComparer.Ordinal))
            {
                startupStage = "StartBackgroundAgent";
                LauncherDiagnostics.StartUpload();
                return BackgroundAgent.Run(paths, updateRoot, executable,
                    args.Length == 4 && args[0] == "--confirm-launcher-update" ? args[1] : null,
                    args.Length == 4 && args[0] == "--confirm-launcher-update" ? args[2] : null,
                    macConfirm);
            }

            startupStage = "AcquireWindow";
            // A window is already open: bring it forward instead of starting another.
            var opensSettings = args.Contains("--open-settings", StringComparer.Ordinal);
            if (LocalChannel.Send(LocalChannel.WindowName(paths), opensSettings ? "settings" : "focus", 500) is not null) return 0;

            using var instance = AcquireWindowLock(paths, updateRoot);
            if (instance is null)
            {
                Console.Error.WriteLine("DUSMP Launcher is already running.");
                return 2;
            }
            LauncherDiagnostics.StartUpload();
            startupStage = "InitializeServices";
            using var lifetime = new CancellationTokenSource();

            using var http = CreateHttpClient();

            var config = new ConfigStore(paths);
            using var updates = CanSelfUpdate(executable)
                ? new LauncherUpdateService(config, updateRoot, executable, LauncherCore.LauncherVersion) : null;
            var languages = new LanguageManager();

            var api = BuildApiClient(http);
            var mirrors = new MirrorManager();
            // Lets the download path prefer Modrinth/CurseForge for the mods that
            // are public anyway, so DUSMP only serves what is actually ours.
            var externalMirrors = new ExternalMirrorResolver(http);
            var downloads = new DownloadManager(http, config);
            var manifests = new ManifestManager(paths);
            var optionalMods = new OptionalModsManager(() => config.Current, () => config.SaveAsync());
            var modpack = new ModpackManager(paths);
            var ping = new PingTester(http);
            var regions = new RegionSelector(ping);
            var connectivity = new ConnectivityChecker(api);
            var newsTranslator = new NewsTranslator(http);
            var modMetadata = new ModrinthMetadataResolver(http, paths.ModIconCacheFile);
            var appearance = new MinecraftAppearance(http);
            var tokens = new SecureTokenStore(paths);
            // The sign-in window must be built on the toolkit thread, which only
            // exists once UiHost has a window — hence the deferred invoker.
            var uiThread = new UiThreadInvoker();
            var loginWindow = OperatingSystem.IsLinux()
                ? new LinuxWebKitLoginWindow(uiThread.Invoke)
                : (IEmbeddedLoginWindow)new UnsupportedLoginWindow();
            var microsoft = new MicrosoftAuth(http, tokens, paths, loginWindow);
            var offline = new OfflineAuth();
            var game = new GameLauncher(paths, http);

            var core = new LauncherCore(
                paths,
                config,
                api,
                languages,
                modpack,
                manifests,
                optionalMods,
                downloads,
                mirrors,
                regions,
                microsoft,
                offline,
                game,
                connectivity,
                externalMirrors,
                newsTranslator,
                modMetadata,
                appearance,
                // Each edition installs into its own folders, so the three
                // components that live inside an installation are rebuilt when
                // the player switches packs.
                editionPaths => (
                    new ModpackManager(editionPaths),
                    new ManifestManager(editionPaths),
                    new GameLauncher(editionPaths, http)),
                launcherUpdates: updates,
                ensureShortcuts: () => LauncherShortcuts.EnsureWindows(executable));

            var host = new UiHost(core, languages);
            var webViewReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.UiInitialized += () => webViewReady.TrySetResult();
            if (updates is not null) updates.ExitRequested += host.Close;

            var background = updates is null ? null : new BackgroundIntegration(paths, updateRoot, executable);
            if (updates is not null)
            {
                updates.HandoffStarting += background!.ReleaseExecutable;
                var status = new UpdateStatusStore(updateRoot);
                core.AttachUpdateManager(background, status, new UpdateCoordinator(updateRoot, connectivity, updates, status,
                    core.VerifyManagedInstallationsAsync, LauncherCore.LauncherVersion));
            }
            if (background is not null)
            {
                host.FocusChanged += background.WindowFocusChanged;
                host.UiInitialized += () => background.WindowFocusChanged(true);
            }
            using var windowChannel = LocalChannel.Serve(LocalChannel.WindowName(paths), command =>
            {
                switch (command)
                {
                    case "focus": host.Focus(); return "ok";
                    case "settings": host.Focus(); host.ShowSettings(); return "ok";
                    case "check": _ = Task.Run(() => core.CheckUpdatesNowAsync()); return "ok";
                    case "quit": host.Close(); return "ok";
                    default: return "unknown";
                }
            });
            if (opensSettings) host.UiInitialized += host.ShowSettings;
            var confirmed = 0;
            if (macConfirm is not null)
                host.UiInitialized += () =>
                {
                    if (Interlocked.Exchange(ref confirmed, 1) == 0)
                        _ = Task.Run(async () =>
                        {
                            try { await MacBundleUpdate.ConfirmAsync(macConfirm, updateRoot, LauncherCore.LauncherVersion).ConfigureAwait(false); }
                            catch (Exception ex) { LauncherDiagnostics.Record("update", "ConfirmMacUpdate", ex); }
                        });
                };
            if (args.Length == 3 && args[0] == "--confirm-launcher-update")
                host.UiInitialized += () =>
                {
                    if (Interlocked.Exchange(ref confirmed, 1) == 0)
                        _ = Task.Run(async () =>
                        {
                            try { await UpdateTransaction.ConfirmAsync(args[1], args[2]).ConfigureAwait(false); }
                            catch (Exception ex) { LauncherDiagnostics.Record("update", "ConfirmLauncherUpdate", ex); host.Close(); }
                        });
                };
            uiThread.Bind(action => host.UiThread.Invoke(action));
            startupStage = "OpenWebView";
            host.Run(windowBridge =>
            {
                _ = WatchWebViewAsync(webViewReady.Task, lifetime.Token);
                // Fire and forget by design: StartAsync reports its own failures
                // into the state machine, which the UI renders as the error screen.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await core.StartAsync(lifetime.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        LauncherDiagnostics.Record("startup", "RunLauncher", ex, "fatal");
                        return;
                    }
                    try { await core.RunPeriodicUpdateChecksAsync(lifetime.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                    catch (Exception ex) { LauncherDiagnostics.Record("update", "PeriodicUpdateCheck", ex); }
                });
            });
            lifetime.Cancel();
            background?.WindowClosed();

            return 0;
        }
        catch (Exception ex)
        {
            LauncherDiagnostics.Fatal("startup", startupStage, ex);
            return 1;
        }
    }

    private static async Task WatchWebViewAsync(Task ready, CancellationToken ct)
    {
        try { await ready.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (TimeoutException ex) { LauncherDiagnostics.Record("startup", "WebViewHandshake", ex, code: "error.bridge.timeout"); }
    }

    /// <summary>
    /// Development assemblies cannot be replaced by swapping just their apphost, so only an
    /// installed build updates itself: the single file on Windows and Linux, the app bundle on macOS.
    /// </summary>
    internal static bool CanSelfUpdate(string executable) =>
        !ApiEndpoints.UseFixtures() && (typeof(Program).Assembly.Location.Length == 0 || MacBundleUpdate.IsInstalledBundle(executable));

    /// <summary>
    /// The agent holds this lock while it updates, and gives it up when asked,
    /// because a player opening the launcher matters more than the update.
    /// </summary>
    private static UpdateProcessLock? AcquireWindowLock(LauncherPaths paths, string updateRoot)
    {
        var path = Path.Combine(updateRoot, "instance.lock");
        var instance = UpdateProcessLock.TryAcquire(path);
        if (instance is not null) return instance;
        if (LocalChannel.Send(LocalChannel.AgentName(paths), "yield") is null) return null;
        for (var attempt = 0; attempt < 60 && instance is null; attempt++)
        {
            Thread.Sleep(250);
            instance = UpdateProcessLock.TryAcquire(path);
        }
        return instance;
    }

    /// <summary>
    /// One HttpClient for the whole process. Downloads, API calls and latency
    /// probes share the connection pool, which is what makes the mirror fallback
    /// cheap instead of a fresh TLS handshake per retry.
    /// </summary>
    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };

        var client = new HttpClient(handler)
        {
            // Per-request timeouts are applied with CancellationTokens; a global
            // one here would kill long, healthy modpack downloads.
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = System.Net.HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"DusmpLauncher/{LauncherCore.LauncherVersion} (+https://dusmp.online)");

        return client;
    }

    /// <summary>
    /// Real API, or the bundled fixtures during the test phase. Selected by
    /// <c>DUSMP_API_MODE=fixtures</c> so a dev run never depends on the live host.
    /// </summary>
    private static IApiClient BuildApiClient(HttpClient http) =>
        ApiEndpoints.UseFixtures()
            ? new FixtureApiClient()
            : new ApiClient(http, ApiEndpoints.ResolveBaseUrl());
}
