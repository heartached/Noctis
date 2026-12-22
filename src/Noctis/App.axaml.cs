using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Noctis.Controls;
using Noctis.Services;
using Noctis.Views;
using Noctis.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Noctis;

public partial class App : Application
{
    /// <summary>Global service provider, configured in Program.cs.</summary>
    public static IServiceProvider? Services { get; set; }

    /// <summary>Cached view locator for pre-warming heavy views.</summary>
    public static CachedViewLocator? CachedLocator { get; private set; }

    /// <summary>True when this process was launched by the OS autostart entry (its
    /// registered command carries a "--startup" arg), as opposed to a manual launch.</summary>
    public static bool LaunchedAtStartup { get; set; }

    /// <summary>Audio files passed on this launch's command line ("Open with
    /// Noctis"), or opened through macOS's open-documents event before startup
    /// finished, consumed by the main window once the player is ready.</summary>
    public static IReadOnlyList<string> PendingOpenFiles { get; set; } = Array.Empty<string>();

    /// <summary>True when the autostart entry additionally requested a minimized (tray)
    /// start ("--startup --minimized"). Read from args at process start so the decision
    /// needs no async settings load — the main window hides immediately if the tray is up.</summary>
    public static bool StartMinimizedAtLogin { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Interface Size (GitHub #145): every window gets its scale host from here on.
        Noctis.Helpers.UiScale.Install();

        // Cache heavy views so they aren't recreated on every navigation.
        // Views with complex templates (virtualized lists, context menus)
        // take ~1s to build from scratch. Caching eliminates this lag.
        var cachedLocator = new CachedViewLocator(new Dictionary<Type, Func<Avalonia.Controls.Control>>
        {
            [typeof(LibrarySongsViewModel)] = () => new LibrarySongsView(),
            [typeof(LibraryAlbumsViewModel)] = () => new LibraryAlbumsView(),
            [typeof(LibraryArtistsViewModel)] = () => new LibraryArtistsView(),
            [typeof(GenresViewModel)] = () => new GenresView(),
            [typeof(CoverFlowViewModel)] = () => new CoverFlowView(),
            [typeof(HomeViewModel)] = () => new HomeView(),
            [typeof(FavoritesViewModel)] = () => new FavoritesView(),
            [typeof(LibraryPlaylistsViewModel)] = () => new LibraryPlaylistsView(),
            [typeof(StatisticsViewModel)] = () => new StatisticsView(),
            [typeof(QueueViewModel)] = () => new QueueView(),
            [typeof(SettingsViewModel)] = () => new SettingsView(),
            [typeof(LyricsViewModel)] = () => new LyricsView(),
            [typeof(ServerViewModel)] = () => new ServerView(),
            [typeof(AudioCdViewModel)] = () => new AudioCdView(),
            [typeof(InboxViewModel)] = () => new InboxView(),
            // A root section like the others (one view model): kept by PageDeck between visits.
            [typeof(LibraryFoldersViewModel)] = () => new LibraryFoldersView(),
            [typeof(VisualizerViewModel)] = () => new VisualizerView(),
            [typeof(LyricsStudioPageViewModel)] = () => new LyricsStudioView(),
        });
        DataTemplates.Insert(0, cachedLocator);
        CachedLocator = cachedLocator;

        // AppDomain.UnhandledException and TaskScheduler.UnobservedTaskException are
        // registered once, in Program.Main — which writes both crash.log and DebugLog.
        // Registering them here too logged every fault twice, to two different sinks,
        // with no correlation between the entries.

        // Dispatcher faults, however, had NO handler anywhere: an exception from a
        // UI-thread async continuation went straight to AppDomain.UnhandledException and
        // terminated the process. Log and mark handled — a fault in one continuation
        // should not take the whole app down.
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            DebugLogger.Error(DebugLogger.Category.Error, "DispatcherUnhandledException",
                args.Exception.Message);
            Noctis.Services.DebugLog.Write("Dispatcher", args.Exception);
            args.Handled = true;
        };

        // Temporary diagnostic (no-op unless NOCTIS_MEMTRACE=1): localize the
        // reported runtime memory/CPU growth. Remove once diagnosed.
        MemoryTracer.StartIfEnabled();

        // Clicking anywhere outside a focused text box unfocuses it. Registered as
        // a class handler on TopLevel so it covers every window and dialog.
        Avalonia.Input.InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(
            static (top, e) =>
            {
                if (top.FocusManager?.GetFocusedElement() is TextBox focused
                    && e.Source is Avalonia.Visual source
                    && source != focused
                    && !Avalonia.VisualTree.VisualExtensions.IsVisualAncestorOf(focused, source))
                {
                    top.FocusManager.Focus(null); // 12: Focus(null) clears (ClearFocus removed)
                }
            },
            Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Every ComboBox drop-down eases open (fade + glide), matching the Settings folds.
        Noctis.Helpers.ComboBoxDropDownAnimator.Install();

        // A scrollbar's track stays shown while its thumb is dragged, even off the bar.
        Noctis.Helpers.ScrollBarThumbDrag.Install();

        // Icon-only buttons are named by their tooltip for screen readers / UI Automation.
        Noctis.Helpers.AccessibleNames.Install();

        // Submenus (Lyrics ▸, Tools ▸ …) open 100 ms after the pointer rests on their row
        // instead of Avalonia's 400 ms default, which read as lag; a short wait still keeps
        // them from flashing open while the pointer passes over.
        Avalonia.Controls.Platform.DefaultMenuInteractionHandler.MenuShowDelay = TimeSpan.FromMilliseconds(100);
    }

    /// <summary>
    /// For "scrolling is choppy" reports, which only reproduce on the reporter's machine.
    /// Scroll frames repaint the whole page, and on the software renderer that raster is
    /// the frame cost (a 5-column Albums page measured ~11 ms/frame on a fast core, far more
    /// with Liquid Glass on), so the session log (Developer Mode → Copy Logs) records which
    /// renderer this machine got. NOCTIS_RENDER_OVERLAY=1 draws Avalonia's own FPS, layout
    /// and render time graphs over the window to see the per-frame costs live.
    /// </summary>
    private static void AttachRenderDiagnostics(Window window)
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_RENDER_OVERLAY") == "1")
            window.RendererDiagnostics.DebugOverlays = Avalonia.Rendering.RendererDebugOverlays.Fps
                | Avalonia.Rendering.RendererDebugOverlays.LayoutTimeGraph
                | Avalonia.Rendering.RendererDebugOverlays.RenderTimeGraph;

        async void LogRenderer(object? sender, EventArgs e)
        {
            window.Opened -= LogRenderer;
            Helpers.FrameIntervalLog.StartIfAsked(window);
            Helpers.ScrollBench.StartIfAsked(window);
            try
            {
                // Which clock drives RequestAnimationFrame / transitions on this machine. Logged
                // before the GPU-interop probe, whose throw would otherwise take this line with it.
                DebugLog.Write("Startup", $"frame clock: {Helpers.RenderClockInfo.Describe()}");
                // GPU backends (ANGLE/D3D11, Vulkan) expose GPU interop; the software renderer does not.
                var compositor = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)?.Compositor;
                var interop = compositor == null ? null : await compositor.TryGetCompositionGpuInterop();
                DebugLog.Write("Startup", interop != null
                    ? $"renderer: GPU ({interop.GetType().Name})"
                    : "renderer: software (no GPU interop) — scroll frames are rasterized on the CPU");
            }
            catch (Exception ex)
            {
                DebugLog.Write("Startup", $"renderer: unknown ({ex.Message})");
            }
        }
        window.Opened += LogRenderer;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // The core rewrites cover files without knowing about the UI's bitmap cache.
        global::Noctis.Services.LibraryService.ArtworkFileReplaced += global::Noctis.Services.ArtworkCache.Invalidate;
        // A cover written back at a path a control found empty (Clear Artwork Cache, then the heal).
        global::Noctis.Services.PersistenceService.ArtworkSaved += global::Noctis.Services.ArtworkCache.FileWritten;
        // Covers go into the cache as JPEG where that loses nothing to see (CoverCacheJpeg).
        global::Noctis.Services.PersistenceService.CoverCacheEncoder = Noctis.Helpers.CoverCacheJpeg.Encode;
        // A scan or a cover rebuild stores each cover as it came and has it re-encoded right after,
        // in the background, instead of waiting for the encoder (12-14).
        global::Noctis.Services.PersistenceService.CoverCacheDeferral = global::Noctis.Services.CoverCacheConverter.Enqueue;
        // Downscaled cover decodes kept on disk: a 3000px cover is decoded at full size once.
        ArtworkThumbnailCache.Enable(System.IO.Path.Combine(Noctis.Helpers.AppPaths.DataRoot, "cache", "artwork_thumbs"));
        // A few cover decodes at a time, so a grid glide leaves cores to the UI and render threads.
        CachedImage.MaxConcurrentDecodes = CachedImage.DesktopDecodeLimit(Environment.ProcessorCount);
        // Test aid (no-op unless NOCTIS_NO_ACTIVATE=1): every window and dialog opens without
        // taking the keyboard focus, so a scripted check on a second monitor never pulls the
        // focus away from what the person at the computer is doing (a game, 12-06).
        if (NoActivate)
            Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.Is<Window>(x))
            {
                Setters = { new Avalonia.Styling.Setter(Window.ShowActivatedProperty, false) },
            });
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Noctis.Services.StartupTrace.Mark("avalonia-initialized");

            // The main window's view models need the audio player that Program.Main is still
            // building when libvlc rebuilds its plugins cache (first start after an update):
            // show a small starting window instead of nothing, and build the main window once
            // the player is ready. See AudioWarmupGate.
            if (Noctis.Helpers.AudioWarmupGate.ShouldShowStartingWindow(AudioWarmup, StartMinimizedAtLogin, Noctis.Helpers.AudioWarmupGate.Grace))
            {
                Noctis.Services.StartupTrace.Mark("starting-window-shown");
                var starting = new StartingWindow();
                if (NoActivate) starting.ShowActivated = false;
                starting.OpenOnSavedMonitor(Noctis.Helpers.AppPaths.DataRoot);
                desktop.MainWindow = starting;
                Noctis.Helpers.AudioWarmupGate.RunWhenWarm(AudioWarmup!,
                    action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
                    () =>
                    {
                        var main = BuildMainWindow(desktop);
                        main.Show();
                        starting.CloseForMainWindow();
                    },
                    ex =>
                    {
                        // Program.Main rethrows it after the lifetime ends: the same
                        // "failed to start" message as a resolve that throws right here.
                        StartupFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        starting.CloseForMainWindow();
                        desktop.Shutdown(1);
                    });
            }
            else
            {
                BuildMainWindow(desktop);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static bool NoActivate => Environment.GetEnvironmentVariable("NOCTIS_NO_ACTIVATE") == "1";

    /// <summary>The audio player warm-up Program.Main starts before Avalonia; null in tests.</summary>
    public static Task? AudioWarmup { get; set; }

    /// <summary>A main window build that failed after the starting window showed; Program.Main
    /// rethrows it once the lifetime has ended.</summary>
    public static System.Runtime.ExceptionServices.ExceptionDispatchInfo? StartupFailure { get; private set; }

    /// <summary>Builds the view-model graph and the main window and makes it the lifetime's
    /// main window. Blocks until the audio player exists (the graph needs it).</summary>
    private MainWindow BuildMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        {
            // This resolve builds the entire object graph, IAudioPlayer included — so it
            // blocks on the same singleton lock the Program.Main warm task is holding
            // while libvlc loads. The gap between the two marks is how much of that load
            // the warm task failed to hide.
            var mainVm = Services!.GetRequiredService<MainWindowViewModel>();
            Noctis.Services.StartupTrace.Mark("viewmodel-graph-resolved");

            // The view model rides the constructor so DataContext is set BEFORE
            // InitializeComponent. Assigning it afterwards (object initializer) let every
            // $parent[Window].DataContext.* chain in MainWindow.axaml evaluate once
            // against a null DataContext and log a binding warning at each startup.
            // Same total work between the surrounding marks — bindings now resolve in a
            // single pass instead of erroring first and re-resolving.
            // Every window that opens gets the icon chosen in Settings › Appearance › App Icon
            // (the settings load applies the stored one; until then the XAML classic shows).
            Noctis.Services.AppIconService.Attach();
            var mainWindow = new MainWindow(mainVm);
            if (NoActivate) mainWindow.ShowActivated = false;
            Noctis.Services.StartupTrace.Mark("main-window-constructed");

            // Decide "start minimized to tray" before the window is realized. Avalonia
            // shows MainWindow before Loaded fires, and the Hide() that honours this
            // setting used to be the last statement of that handler — after the settings
            // load, the whole library JSON, the index rebuild, playlists and the queue
            // restore. On a large library that was seconds of a fully painted window on
            // screen at every login, which is exactly what the setting exists to prevent.
            // Where the window was last closed, before it is shown: it used to open on the
            // main monitor at the default size and jump once the settings load landed.
            mainWindow.RestoreWindowPlacementAtLaunch(Noctis.Helpers.AppPaths.DataRoot);

            if (StartMinimizedAtLogin)
            {
                mainWindow.WindowState = Avalonia.Controls.WindowState.Minimized;
                mainWindow.ShowInTaskbar = false;
            }

            desktop.MainWindow = mainWindow;
            AttachRenderDiagnostics(mainWindow);
            // GitHub #286: what Skia's GPU cache no longer uses is given back while the app runs.
            GpuCacheTrim.Install(mainWindow);
            // Diagnostic (no-op unless NOCTIS_DRIVE names a folder): scripted navigation for memory runs.
            MemoryProbeDriver.StartIfAsked(mainWindow, mainVm, Services!.GetRequiredService<ILibraryService>());

            // Background BPM/key analysis: kick a backfill pass after each library
            // update (initial scan, incremental rescans, imports), plus one now to
            // cover tracks already present from persisted JSON. StartBackfill is a
            // no-op when disabled, ffmpeg is unavailable, or a pass is already running,
            // and all heavy work runs off the UI thread (out-of-process ffmpeg + DSP).
            var analysisCoordinator = Services!.GetRequiredService<Noctis.Services.AudioAnalysis.AudioAnalysisCoordinator>();
            var library = Services!.GetRequiredService<ILibraryService>();
            library.LibraryUpdated += (_, _) => analysisCoordinator.StartBackfill();
            // GitHub #312: a cover file that is there but cannot be decoded is written again from its song.
            global::Noctis.Services.ArtworkCache.Undecodable += path => _ = library.RepairCoverAsync(path);
            // Automatic ReplayGain for new files (GitHub #148); a no-op while the setting is off.
            var autoReplayGain = Services!.GetRequiredService<ReplayGainAutoScanService>();
            autoReplayGain.Attach();
            // Lyrics for new songs (GitHub #195); a no-op while the setting is off.
            var autoLyrics = Services!.GetRequiredService<Noctis.Services.Lyrics.LyricsAutoFindService>();
            autoLyrics.Attach();
            // Feeds the visualizer / beat-reactive backdrops whenever the output does not
            // tap the meters itself (LibVLC's own output: macOS, and Windows/Linux shared
            // mode without the gapless engine); stands aside while the engine or the
            // exclusive sink does.
            var sideFeed = Services!.GetRequiredService<Noctis.Services.AudioAnalysis.SideDecodeMeterFeed>();
            sideFeed.Start();

            // A tag save of the playing track (Windows refuses to replace an open file): the
            // player and the side decode let go of it for the rename and reopen it after.
            if (Services!.GetRequiredService<IAudioPlayer>() is IOpenFileHolder playerHolder)
                OpenFileHolders.Register(playerHolder);
            OpenFileHolders.Register(sideFeed);

            // Clear temp export directories orphaned by a previous crash/kill.
            _ = Task.Run(Helpers.PngExportHelper.SweepStaleTempDirs);

            // No eager StartBackfill here: this runs before MainWindow.Loaded has awaited
            // Settings.LoadAsync(), so _settings() was still a default AppSettings and the
            // first pass ignored the user's BpmKeyAnalysisEnabled choice. The
            // LibraryUpdated subscription above covers it once the library is loaded, by
            // which point settings are real.

            // Graceful shutdown: save state before exit. The handler must cancel the
            // request first — Avalonia proceeds with shutdown as soon as an async
            // handler hits its first await, which cut off the later saves (queue
            // snapshot, play-history flush, final scrobble). Cancel, finish the save,
            // then shut down for real; the flag makes the re-entrant call pass through.
            var shutdownSaveDone = false;
            desktop.ShutdownRequested += async (_, e) =>
            {
                if (shutdownSaveDone) return;
                shutdownSaveDone = true;
                e.Cancel = true;
                await RunShutdownSequenceAsync(
                    mainVm.SilencePlaybackForExit,
                    () => Task.WhenAll(
                        analysisCoordinator.StopAsync(TimeSpan.FromSeconds(3)),
                        autoReplayGain.StopAsync(TimeSpan.FromSeconds(3)),
                        autoLyrics.StopAsync(TimeSpan.FromSeconds(3))),
                    mainVm.ShutdownAsync,
                    ShutdownSaveDeadline);
                // The provider is never disposed: stop the feed thread and its ffmpeg child here.
                sideFeed.Dispose();
                desktop.Shutdown();
            };
            return mainWindow;
        }
    }

    /// <summary>How long the shutdown save may hold the exit before we quit regardless.</summary>
    private static readonly TimeSpan ShutdownSaveDeadline = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The exit steps, in order. GitHub #243: the music is silenced first (the pause with the
    /// user's fade), then the background work stops and the state is saved. The pause used to
    /// sit at the top of the save, after the background stops, which may each wait up to 3 s,
    /// so the song played on for seconds after the window had closed. Internal for tests.
    ///
    /// Await the backfill's unwind (<paramref name="stopBackgroundWork"/>): TryWriteTags is a
    /// synchronous TagLib rewrite of a whole audio file, and exiting mid-Save() truncates it.
    ///
    /// Every step is deadline-bounded. Avalonia's Win32 backend raises ShutdownRequested from
    /// WM_QUERYENDSESSION and reports a cancelled event back to Windows as a shutdown veto, and
    /// ShutdownRequestedEventArgs (11.3.18) exposes no way to tell an OS session-end from a
    /// normal quit. Unbounded, a slow save left the user staring at "This app is preventing you
    /// from shutting down", or Windows force-terminated us and cut off the very save the cancel
    /// exists to protect. Bounded, the veto lasts at most a few seconds and we always exit under
    /// our own power.
    /// </summary>
    internal static async Task RunShutdownSequenceAsync(
        Action silencePlayback, Func<Task> stopBackgroundWork, Func<Task> saveState, TimeSpan saveDeadline)
    {
        try { silencePlayback(); }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "ShutdownPause", ex.Message);
        }
        try { await stopBackgroundWork(); }
        catch { }
        try { await saveState().WaitAsync(saveDeadline); }
        catch (TimeoutException)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "ShutdownSave",
                $"did not finish within {saveDeadline.TotalSeconds:0}s — exiting anyway");
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "ShutdownSave", ex.Message);
        }
    }

    // Names used for persistence and for picking the runtime overlay.
    public const string ThemeGray = "Gray";
    public const string ThemeDark = "Dark";
    public const string ThemeLight = "Light";
    public const string ThemeMidnight = "Midnight";
    public const string ThemeInk = "Ink";
    public const string ThemeSmoke = "Smoke";

    /// <summary>Built-in themes that run on the Light variant; every other name runs on Dark.</summary>
    private static readonly HashSet<string> LightVariantThemes = new(StringComparer.Ordinal)
    {
        ThemeLight,
    };

    public static bool IsLightVariantTheme(string? themeName) =>
        themeName != null && LightVariantThemes.Contains(themeName);

    /// <summary>The application whose resources SetTheme / SetAccent change: this one, except
    /// in the headless theme-switch bench, which applies them to the test application its
    /// windows resolve against.</summary>
    internal Application ThemeHost
    {
        get => _themeHost ?? this;
        set => _themeHost = value;
    }
    private Application? _themeHost;

    private ResourceInclude? _activeThemeOverlay;
    private Avalonia.Controls.ResourceDictionary? _activeCustomOverlay;
    private string? _activeAccentHex;
    private readonly Dictionary<string, ResourceInclude> _themeOverlays = new(StringComparer.Ordinal);

    /// <summary>The built-in theme overlay in place, null on Gray / Light or a custom theme (tests).</summary>
    internal ResourceInclude? ActiveThemeOverlay => _activeThemeOverlay;

    // The theme overlay (built-in, custom or pack) and the accent overlay on top of it: one
    // merged entry of Application.Resources, so a switch swaps both with one notification.
    private const int ThemePart = 0, AccentPart = 1;
    private Noctis.Helpers.ResourceLayer? _themeLayer;

    private Noctis.Helpers.ResourceLayer ThemeLayer()
    {
        _themeLayer ??= new Noctis.Helpers.ResourceLayer(2);
        var merged = ThemeHost.Resources.MergedDictionaries;
        if (!merged.Contains(_themeLayer))
            merged.Add(_themeLayer);
        return _themeLayer;
    }

    /// <summary>
    /// Callback the SettingsViewModel registers so App can resolve a Custom:<id> theme name
    /// to a concrete definition without taking a hard dependency on the settings service.
    /// </summary>
    public Func<string, Noctis.Models.CustomThemeDefinition?>? CustomThemeResolver { get; set; }

    /// <summary>Theme names from content packs: "Pack:&lt;pack id&gt;/&lt;theme id&gt;".</summary>
    public const string PackThemePrefix = "Pack:";

    /// <summary>Resolves the part after <see cref="PackThemePrefix"/> to a content-pack theme
    /// (registered by SettingsViewModel over the plugin host's content catalog).</summary>
    public Func<string, Noctis.Services.Plugins.PackTheme?>? PackThemeResolver { get; set; }

    /// <summary>
    /// Switches the application theme at runtime. Light-variant themes (see
    /// <see cref="IsLightVariantTheme"/>) run on the Light dictionary, every other theme on
    /// Dark, with an optional overlay merged on top (Gray / Light use the base dictionary as-is).
    /// </summary>
    public void SetTheme(string themeName)
    {
        var mainWindow = (ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        RunWithTransitionsSuppressed(mainWindow, () => SetThemeCore(themeName));
    }

    /// <summary>Class the main window carries while a theme switch is in flight. Styles that
    /// animate a themed brush for hover (Home chart rows / rail cards) drop their transitions
    /// under it, so the DynamicResource swap lands in one frame instead of lerping through a
    /// lighter semi-opaque grey (HomeTileThemeSwitchTests).</summary>
    public const string ThemeSwitchingClass = "theme-switching";

    /// <summary>Runs <paramref name="body"/> with <see cref="ThemeSwitchingClass"/> on
    /// <paramref name="root"/>; the class comes off once the resource change has been
    /// rendered, so the next hover animates again.</summary>
    public static void RunWithTransitionsSuppressed(StyledElement? root, Action body)
    {
        if (root == null || root.Classes.Contains(ThemeSwitchingClass))
        {
            body();
            return;
        }
        root.Classes.Add(ThemeSwitchingClass);
        try
        {
            body();
        }
        finally
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => root.Classes.Remove(ThemeSwitchingClass),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void SetThemeCore(string themeName)
    {
        // One coalesced update (11-27): the parts change silently and the tree hears about it
        // once, at EndUpdate, instead of once per overlay removed or added (3-4 walks of every
        // control, each landing a half-switched state). The variant goes last, once the accent
        // overlay is built for it, so what reacts to it already reads the new resources.
        var layer = ThemeLayer();
        var accentApplied = false;
        layer.BeginUpdate();
        try
        {
            accentApplied = ApplyThemeParts(layer, themeName);
            if (layer.IsChangePending)
                ThemeResourcesApplying?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            layer.EndUpdate();
        }
        if (accentApplied)
            AccentApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised inside a theme switch's resource update, once the new theme, accent and
    /// variant are in place and before the tree is told: a window's overlay derived from them
    /// (Liquid Glass) follows silently and rides on the same notification.</summary>
    internal static event EventHandler? ThemeResourcesApplying;

    /// <summary>Lays the theme's overlay, the accent overlay built for it and the theme variant;
    /// true when the accent overlay was rebuilt.</summary>
    private bool ApplyThemeParts(Noctis.Helpers.ResourceLayer layer, string themeName)
    {
        // Custom themes
        if (themeName != null && themeName.StartsWith("Custom:", StringComparison.Ordinal))
        {
            var id = themeName.Substring("Custom:".Length);
            var def = CustomThemeResolver?.Invoke(id);
            if (def != null)
            {
                var derived = Noctis.Services.ThemeDerivation.Derive(def);

                var variant =
                    derived.TryGetValue("__BaseVariant", out var v) && (string)v == "Light"
                        ? Avalonia.Styling.ThemeVariant.Light
                        : Avalonia.Styling.ThemeVariant.Dark;

                var rd = new Avalonia.Controls.ResourceDictionary();
                foreach (var (key, value) in derived)
                {
                    if (key.StartsWith("__")) continue;
                    rd[key] = value;
                }

                // Custom themes drive their own accent — it goes through the same accent path
                // so the accent palette (Dark1/2/3, Light1/2/3, MenuFlyout hovers, etc.) is
                // generated and overlaid the same way as for built-in themes.
                return LayThemeParts(layer, rd, null, rd, variant, def.AccentHex);
            }
            // Unknown id falls through to default handling (Gray).
            themeName = ThemeGray;
        }

        // Content-pack themes: pure data (colours for whitelisted keys), expanded the same way
        // as custom themes. A pack that was switched off or removed falls back to Gray.
        if (themeName != null && themeName.StartsWith(PackThemePrefix, StringComparison.Ordinal))
        {
            var theme = PackThemeResolver?.Invoke(themeName.Substring(PackThemePrefix.Length));
            if (theme != null)
            {
                var resources = Noctis.Services.Plugins.PackThemeBuilder.Build(theme);
                // The variant is the page's, as for a custom theme (the derivation's sentinel): a
                // pack that flags Dark on a white page got Fluent's white text on it.
                var packLight = resources.TryGetValue("__BaseVariant", out var pv) && pv is string packVariant
                    ? packVariant == "Light"
                    : theme.IsLight;
                var variant = packLight ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                var rd = new Avalonia.Controls.ResourceDictionary();
                foreach (var (key, value) in resources)
                {
                    if (key.StartsWith("__")) continue;
                    rd[key] = value;
                }
                // The user's accent (seeded from the theme's accent when it was picked) wins.
                return LayThemeParts(layer, rd, null, rd, variant, _activeAccentHex ?? theme.AccentHex);
            }
            themeName = ThemeGray;
        }

        var builtInVariant = IsLightVariantTheme(themeName)
            ? Avalonia.Styling.ThemeVariant.Light
            : Avalonia.Styling.ThemeVariant.Dark;

        var overlayUri = themeName switch
        {
            ThemeDark => "avares://Noctis.UI/Assets/Themes/Dark.axaml",
            ThemeMidnight => "avares://Noctis.UI/Assets/Themes/Midnight.axaml",
            ThemeInk => "avares://Noctis.UI/Assets/Themes/Ink.axaml",
            ThemeSmoke => "avares://Noctis.UI/Assets/Themes/Smoke.axaml",
            _ => null
        };

        // One instance per overlay, kept: switching back to a theme re-uses it (no reload), and
        // re-applying the theme on screen changes nothing at all.
        ResourceInclude? include = null;
        if (overlayUri != null && !_themeOverlays.TryGetValue(overlayUri, out include))
            _themeOverlays[overlayUri] = include = new ResourceInclude((Uri?)null) { Source = new Uri(overlayUri) };

        // Theme overlays redefine AccentColorBrush et al. — re-apply the user's accent
        // last so it always wins, regardless of theme.
        return LayThemeParts(layer, include, include, null, builtInVariant, _activeAccentHex);
    }

    private bool LayThemeParts(Noctis.Helpers.ResourceLayer layer, IResourceProvider? overlay,
        ResourceInclude? builtIn, Avalonia.Controls.ResourceDictionary? custom,
        Avalonia.Styling.ThemeVariant variant, string? accentHex)
    {
        layer[ThemePart] = overlay;
        _activeThemeOverlay = builtIn;
        _activeCustomOverlay = custom;

        var accentApplied = false;
        if (accentHex != null)
        {
            _activeAccentHex = accentHex;
            accentApplied = ApplyAccentOverlay(ParseAccent(accentHex), variant == Avalonia.Styling.ThemeVariant.Light, variant);
        }

        ThemeHost.RequestedThemeVariant = variant;
        return accentApplied;
    }

    // ── Accent palette ────────────────────────────────────────────

    public sealed record AccentPreset(string Name, string Hex);

    /// <summary>
    /// Curated accent presets. Order is meaningful — this is the order shown in Settings.
    /// </summary>
    public static readonly IReadOnlyList<AccentPreset> AccentPresets = new[]
    {
        // Row 1 — reds, pinks, purples
        new AccentPreset("Crimson",    "#E74856"),
        new AccentPreset("Scarlet",    "#FF3B30"),
        new AccentPreset("Coral",      "#FF6F61"),
        new AccentPreset("Salmon",     "#FF8FA3"),
        new AccentPreset("Bubblegum",  "#FF7BAC"),
        new AccentPreset("Rose",       "#E754B5"),
        new AccentPreset("Magenta",    "#C724B1"),
        new AccentPreset("Orchid",     "#C45CE0"),
        new AccentPreset("Lilac",      "#B39DDB"),
        new AccentPreset("Violet",     "#874CF2"),
        new AccentPreset("Indigo",     "#4338CA"),
        new AccentPreset("Navy",       "#1F2A7A"),
        // Row 2 — blues, teals, greens
        new AccentPreset("Cobalt",     "#0D56B3"),
        new AccentPreset("Cerulean",   "#2A7FCF"),
        new AccentPreset("Sky",        "#39B5F0"),
        new AccentPreset("Arctic",     "#8ED6F8"),
        new AccentPreset("Teal",       "#0FA3B1"),
        new AccentPreset("Turquoise",  "#2DD4BF"),
        new AccentPreset("Jade",       "#00C49A"),
        new AccentPreset("Emerald",    "#12C76F"),
        new AccentPreset("Lime",       "#7ED957"),
        new AccentPreset("Olive",      "#8A9A2B"),
        new AccentPreset("Moss",       "#5C7A3A"),
        new AccentPreset("Lemon",      "#FFE45C"),
        // Row 3 — golds, oranges, earth tones, neutrals
        new AccentPreset("Gold",       "#F4D24B"),
        new AccentPreset("Amber",      "#FDB84D"),
        new AccentPreset("Tangerine",  "#FF8547"),
        new AccentPreset("Rust",       "#E2613B"),
        new AccentPreset("Terracotta", "#C8643E"),
        new AccentPreset("Brick",      "#B7412E"),
        new AccentPreset("Wine",       "#8E1B3A"),
        new AccentPreset("Rose Gold",  "#B76E79"),
        new AccentPreset("Mocha",      "#8B5E3C"),
        new AccentPreset("Sand",       "#D8B384"),
        new AccentPreset("Slate",      "#5B6C8F"),
        new AccentPreset("Silver",     "#B8BCC4"),
        // Row 4 — pastels, deep tones and a neutral; the custom picker completes the row
        new AccentPreset("Peach",      "#FFB59A"),
        new AccentPreset("Mauve",      "#9C6B98"),
        new AccentPreset("Plum",       "#6E2C68"),
        new AccentPreset("Periwinkle", "#7C8CF8"),
        new AccentPreset("Ocean",      "#136F8C"),
        new AccentPreset("Mint",       "#8FE3C4"),
        new AccentPreset("Sage",       "#95AB86"),
        new AccentPreset("Forest",     "#22714A"),
        new AccentPreset("Chartreuse", "#C5DC3B"),
        new AccentPreset("Bronze",     "#A8743F"),
        new AccentPreset("Ash",        "#8E9196"),
    };

    private ResourceDictionary? _activeAccentOverlay;
    private (Color Color, bool IsLight, Avalonia.Styling.ThemeVariant? Variant, bool Tint, string Borders, IResourceProvider? Theme)? _accentOverlayInputs;

    /// <summary>The accent overlay in place (tests).</summary>
    internal IResourceDictionary? ActiveAccentOverlay => _activeAccentOverlay;

    /// <summary>
    /// Raised after the accent overlay is swapped, so .cs-driven controls that captured
    /// the previous accent brush (e.g. LottieToggle) can re-resolve and update in place.
    /// </summary>
    public static event EventHandler? AccentApplied;

    /// <summary>
    /// Applies an accent colour at runtime by merging an override dictionary on top of
    /// Application.Resources. Replaces SystemAccentColor (+ Dark1-3 / Light1-3 shades) and
    /// every brush that fans out from it (toggle on-states, island accent, accent brushes).
    /// </summary>
    public void SetAccent(string hex)
    {
        var color = ParseAccent(hex);
        _activeAccentHex = hex;

        var isLight = ThemeHost.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        var variant = ThemeHost.ActualThemeVariant;
        // The overlay in place already is this accent on this theme ("Accent follows album
        // art" and a theme switch re-apply the accent on screen): nothing to swap or re-read.
        if (AccentOverlayIsFor(color, isLight, variant))
            return;

        // With the window tint on an accent change recolours the backgrounds too: land it in
        // one frame, like a theme switch, instead of hover transitions lerping through it.
        var applied = false;
        if (TintWindowWithAccent)
            RunWithTransitionsSuppressed(MainWindowOrNull(), () => applied = ApplyAccentOverlay(color, isLight, variant));
        else
            applied = ApplyAccentOverlay(color, isLight, variant);

        if (applied)
            AccentApplied?.Invoke(this, EventArgs.Empty);
    }

    private static Color ParseAccent(string? hex) =>
        TryParseHex(hex, out var color) ? color : Color.Parse("#E74856");

    private bool AccentOverlayIsFor(Color color, bool isLight, Avalonia.Styling.ThemeVariant? variant) =>
        _activeAccentOverlay != null && _themeLayer != null
        && _accentOverlayInputs == (color, isLight, variant, TintWindowWithAccent, Borders, _themeLayer[ThemePart]);

    /// <summary>Builds the accent overlay and lays it in the theme layer (one notification, or
    /// none inside a theme switch, which notifies once for both); false when the overlay in place
    /// was built from the same inputs.</summary>
    private bool ApplyAccentOverlay(Color color, bool isLight, Avalonia.Styling.ThemeVariant? variant)
    {
        if (AccentOverlayIsFor(color, isLight, variant))
            return false;

        var layer = ThemeLayer();
        layer.BeginUpdate();
        try
        {
            // Out first: the window tint reads the theme's own surfaces.
            layer[AccentPart] = null;
            var rd = Helpers.AccentPalette.Build(color, isLight);
            // A custom / pack theme's page is not the page the palette assumes.
            if (_activeCustomOverlay != null)
                Noctis.Services.ThemeDerivation.FitAccentToPage(rd, _activeCustomOverlay, isLight);
            if (TintWindowWithAccent)
                Noctis.Services.AccentWindowTint.AddTo(rd, ThemeHost, variant, color, isLight);
            Noctis.Services.BorderStrength.AddTo(rd, ThemeHost, variant, isLight, Borders);

            layer[AccentPart] = rd;
            _activeAccentOverlay = rd;
            _accentOverlayInputs = (color, isLight, variant, TintWindowWithAccent, Borders, layer[ThemePart]);
        }
        finally
        {
            layer.EndUpdate();
        }
        return true;
    }

    private Avalonia.Controls.Window? MainWindowOrNull() =>
        (ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>GitHub #240: Settings › Appearance › "Tint window with accent colour" (off by
    /// default). Set through <see cref="SetTintWindowWithAccent"/>.</summary>
    public bool TintWindowWithAccent { get; private set; }

    /// <summary>Turns the accent window tint on or off and re-applies the current accent so the
    /// backgrounds follow at once. A no-op when nothing changes.</summary>
    public void SetTintWindowWithAccent(bool on)
    {
        if (TintWindowWithAccent == on) return;
        TintWindowWithAccent = on;
        if (_activeAccentHex != null)
            RunWithTransitionsSuppressed(MainWindowOrNull(), () => SetAccent(_activeAccentHex));
    }

    /// <summary>Discord 12-15 (Halil): Settings › Appearance › Borders (None, Subtle, Normal,
    /// Strong; Normal by default). Set through <see cref="SetBorders"/>.</summary>
    public string Borders { get; private set; } = Noctis.Services.BorderStrength.Normal;

    /// <summary>Sets the outline strength and re-applies the current accent so every outline
    /// follows at once. A no-op when nothing changes.</summary>
    public void SetBorders(string? level)
    {
        level = Noctis.Services.BorderStrength.Normalize(level);
        if (Borders == level) return;
        Borders = level;
        if (_activeAccentHex != null)
            RunWithTransitionsSuppressed(MainWindowOrNull(), () => SetAccent(_activeAccentHex));
    }

    private static bool TryParseHex(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try { color = Color.Parse(hex.Trim()); return true; }
        catch { return false; }
    }
}
