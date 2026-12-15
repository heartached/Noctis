using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08 (major D ark): "a lyrics sidebar on the right side at all times which can be
/// dragged left and right from the edge to make it wider / narrower, and an option for the
/// background not to do all the blur and effects so the GPU does not choke while browsing".
/// Settings › Lyrics › Keep the Lyrics Panel Open (docked, the page makes room, restored at the
/// next start), the panel's dragged width, and Settings › Lyrics background › Plain Lyrics Panel
/// Background. These drive the real MainWindow and its view model headless.
/// </summary>
public class LyricsPanelDockTests
{
    /// <summary>settings.json in memory, so a second boot reads what the first one saved.</summary>
    internal sealed class MemorySettingsPersistence : TestPersistenceService, IPersistenceService
    {
        public string? Json;
        /// <summary>The queue the last session left ("Restore last played track", on by default).</summary>
        public QueueState? Queue;
        Task<QueueState?> IPersistenceService.LoadQueueStateAsync() => Task.FromResult(Queue);
        public override Task<AppSettings> LoadSettingsAsync() =>
            Task.FromResult(Json == null ? new AppSettings() : JsonSerializer.Deserialize<AppSettings>(Json)!);
        public override Task SaveSettingsAsync(AppSettings settings)
        {
            Json = JsonSerializer.Serialize(settings);
            return Task.CompletedTask;
        }
        public AppSettings Saved => JsonSerializer.Deserialize<AppSettings>(Json ?? "{}")!;
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    /// <summary><see cref="ArtistAboutSheetTests.Start"/> with a persistence the test keeps.</summary>
    /// <param name="musicDir">Real files for the shots: the songs' sidecar .lrc and cover.png are
    /// read from it (the songs themselves need not exist).</param>
    internal static ArtistAboutSheetTests.Boot Start(IPersistenceService persistence, int width = 1366, int height = 768,
        ThemeVariant? theme = null, string? musicDir = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var album = new Album { Id = Guid.NewGuid(), Name = "Short n' Sweet", Artist = "Sabrina Carpenter", Year = 2024 };
        for (var t = 0; t < 8; t++)
        {
            var track = new Track
            {
                Id = SongId(t), Title = $"Song {t + 1}", Artist = album.Artist, AlbumArtist = album.Artist,
                Album = album.Name, AlbumId = album.Id, TrackNumber = t + 1, Duration = TimeSpan.FromMinutes(3),
                Genre = "Pop", FilePath = musicDir != null ? Path.Combine(musicDir, $"song{t}.mp3") : TestPaths.Primary("dock", $"song{t}.mp3"),
                AlbumArtworkPath = musicDir != null ? Path.Combine(musicDir, "cover.png") : null,
            };
            album.Tracks.Add(track);
            lib.TrackList.Add(track);
        }
        album.TrackCount = album.Tracks.Count;
        ((List<Album>)lib.Albums).Add(album);
        lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = album.Artist, AlbumCount = 1, TrackCount = 8 });

        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(lib);
        services.AddSingleton(persistence);
        services.AddSingleton(new HttpClient(new OfflineHandler()));
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = width, Height = height };
        if (theme != null) window.RequestedThemeVariant = theme;
        window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(HomeViewModel)] = () => new HomeView(),
            [typeof(LibraryAlbumsViewModel)] = () => new LibraryAlbumsView(),
            [typeof(LibraryArtistsViewModel)] = () => new LibraryArtistsView(),
            [typeof(LibrarySongsViewModel)] = () => new LibrarySongsView(),
            [typeof(LyricsViewModel)] = () => new LyricsView(),
        }));
        window.DataTemplates.Insert(1, new FuncDataTemplate<ArtistDetailViewModel>((_, _) => new ArtistDetailView(), supportsRecycling: false));
        window.DataTemplates.Insert(2, new FuncDataTemplate<AlbumDetailViewModel>((_, _) => new AlbumDetailView(), supportsRecycling: false));
        window.Show();
        ArtistAboutSheetTests.PumpUntil(() => vm.CurrentView != null);
        return new ArtistAboutSheetTests.Boot { Vm = vm, Window = window, Provider = provider, PreviousServices = previous };
    }

    /// <summary>The same id for song <paramref name="t"/> on every boot, so a saved queue finds it.</summary>
    internal static Guid SongId(int t) => new(0x12080000 + t, 0, 0, new byte[8]);

    private static void Navigate(MainWindowViewModel vm, string key) =>
        typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key]);

    private static void OpenArtistPage(MainWindowViewModel vm, string name) =>
        typeof(MainWindowViewModel).GetMethod("OpenArtistDiscography", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [name]);

    private static void Play(ArtistAboutSheetTests.Boot b)
    {
        var tracks = b.Provider.GetRequiredService<ILibraryService>().Tracks.ToList();
        b.Vm.Player.ReplaceQueueAndPlay(tracks, 0);
        ArtistAboutSheetTests.Pump();
    }

    private static ILibraryService Library(ArtistAboutSheetTests.Boot b) => b.Provider.GetRequiredService<ILibraryService>();

    // ── Setting off: today's floating panel, unchanged ──

    [AvaloniaFact]
    public void SettingOff_PanelFloats_AndClosesOnAlbumArtistGenrePages_AsBefore()
    {
        Assert.False(new AppSettings().LyricsPanelDocked);
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.False(b.Vm.IsLyricsPanelBesidePage);
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);

        // A section page keeps it (as before), an album page closes it.
        Navigate(b.Vm, "albums");
        Assert.True(b.Vm.IsLyricsPanelOpen);
        b.Vm.OpenAlbumDetail(Library(b).Albums.First());
        Assert.False(b.Vm.IsLyricsPanelOpen);

        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        b.Vm.OpenGenre("Pop");
        Assert.False(b.Vm.IsLyricsPanelOpen);

        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        OpenArtistPage(b.Vm, "Sabrina Carpenter");
        Assert.False(b.Vm.IsLyricsPanelOpen);

        // The queue drawer closes it; nothing loaded closes it.
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.Pump();
        Assert.False(b.Vm.IsLyricsPanelOpen);
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        Assert.False(b.Vm.Player.IsQueuePopupOpen);
        b.Vm.Player.StopAndClear();
        Assert.False(b.Vm.IsLyricsPanelOpen);
        // Nothing of it was saved.
        Assert.False(b.Vm.Settings.LyricsPanelOpen);
    }

    // ── Setting on: docked ──

    [AvaloniaFact]
    public void Docked_TurningItOn_OpensThePanel_AndThePageMakesRoom()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        Assert.False(b.Vm.IsLyricsPanelOpen);
        b.Vm.Settings.LyricsPanelDocked = true;
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.True(b.Vm.Settings.LyricsPanelOpen);
        Assert.True(b.Vm.IsLyricsPanelBesidePage);
        Assert.Equal(LyricsPanelMetrics.Default + LyricsPanelMetrics.Chrome, b.Vm.LyricsPanelPageInset);
    }

    [AvaloniaFact]
    public void Docked_StaysOpen_AcrossEveryKindOfPageChange()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;

        foreach (var step in new Action[]
                 {
                     () => Navigate(b.Vm, "albums"),
                     () => b.Vm.OpenAlbumDetail(Library(b).Albums.First()),
                     () => b.Vm.OpenGenre("Pop"),
                     () => OpenArtistPage(b.Vm, "Sabrina Carpenter"),
                     () => Navigate(b.Vm, "songs"),
                     () => b.Vm.GoBackInHistoryCommand.Execute(null),
                 })
        {
            step();
            ArtistAboutSheetTests.Pump();
            Assert.True(b.Vm.IsLyricsPanelOpen);
            Assert.True(b.Vm.IsLyricsPanelShown);
            Assert.True(b.Vm.IsLyricsPanelBesidePage);
        }
    }

    [AvaloniaFact]
    public void Docked_StepsAsideForTheLyricsPage_AndComesBack()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;

        b.Vm.ShowLyricsPage();
        ArtistAboutSheetTests.Pump();
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.False(b.Vm.IsLyricsPanelShown);
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);
        // The page's island hides the menu item; the command does nothing there either.
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        Assert.True(b.Vm.IsLyricsPanelOpen);

        b.Vm.ToggleLyricsCommand.Execute(null); // back from the lyrics page
        ArtistAboutSheetTests.Pump();
        Assert.False(b.Vm.IsLyricsViewActive);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.True(b.Vm.IsLyricsPanelBesidePage);
    }

    [AvaloniaFact]
    public void Docked_QueueDrawerTakesItsPlace_KeepsTheRoom_AndItComesBack()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;
        var inset = b.Vm.LyricsPanelPageInset;

        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.Pump();
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.False(b.Vm.IsLyricsPanelShown);
        Assert.Equal(inset, b.Vm.LyricsPanelPageInset); // no reflow for a look at the queue

        b.Vm.Player.IsQueuePopupOpen = false;
        ArtistAboutSheetTests.Pump();
        Assert.True(b.Vm.IsLyricsPanelShown);

        // The island's Lyrics Panel item while the queue covers it: shows it (not a hidden close).
        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.Pump();
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        ArtistAboutSheetTests.Pump();
        Assert.False(b.Vm.Player.IsQueuePopupOpen);
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.True(b.Vm.IsLyricsPanelShown);
    }

    [AvaloniaFact]
    public void Docked_NothingLoaded_HidesIt_AndTheNextSongBringsItBack()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;

        b.Vm.Player.StopAndClear();
        ArtistAboutSheetTests.Pump();
        Assert.True(b.Vm.IsLyricsPanelOpen);
        Assert.False(b.Vm.IsLyricsPanelShown);
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);

        Play(b);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.True(b.Vm.IsLyricsPanelBesidePage);
    }

    [AvaloniaFact]
    public void Docked_NarrowWindow_FloatsOverThePage_WideAgain_MakesRoomAgain()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;
        Assert.True(b.Vm.IsLyricsPanelBesidePage);

        // 780 is the window's minimum: 704 of content less the panel's 364 leaves under 480.
        b.Window.Width = 780;
        ArtistAboutSheetTests.PumpFor(100);
        Assert.True(b.Vm.LyricsPanelHostWidth < LyricsPanelMetrics.MinPageWidth + LyricsPanelMetrics.Outer(340));
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.False(b.Vm.IsLyricsPanelBesidePage);
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);

        b.Window.Width = 1366;
        ArtistAboutSheetTests.PumpFor(100);
        Assert.True(b.Vm.IsLyricsPanelBesidePage);
    }

    [AvaloniaFact]
    public void Docked_CloseIsRemembered_AndTheItemOpensItAgain()
    {
        var store = new MemorySettingsPersistence();
        using var b = Start(store);
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;

        b.Vm.ToggleLyricsPanelCommand.Execute(null); // the island's item reads Hide Lyrics Panel now
        Assert.False(b.Vm.IsLyricsPanelOpen);
        Assert.False(b.Vm.Settings.LyricsPanelOpen);
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);
        Navigate(b.Vm, "albums");
        Assert.False(b.Vm.IsLyricsPanelOpen); // closed stays closed: nothing reopens it on its own

        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.True(b.Vm.Settings.LyricsPanelOpen);
    }

    [AvaloniaFact]
    public void Docked_TurnedOff_FloatsAgain_AndTheFloatingRulesApply()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.Settings.LyricsPanelDocked = true;
        b.Vm.Settings.LyricsPanelDocked = false;
        Assert.True(b.Vm.IsLyricsPanelOpen); // left open, now over the page
        Assert.Equal(0, b.Vm.LyricsPanelPageInset);
        b.Vm.OpenAlbumDetail(Library(b).Albums.First());
        Assert.False(b.Vm.IsLyricsPanelOpen);

        // Off while the queue covers it: the floating panel is never open under the queue.
        b.Vm.Settings.LyricsPanelDocked = true;
        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.Pump();
        b.Vm.Settings.LyricsPanelDocked = false;
        Assert.False(b.Vm.IsLyricsPanelOpen);
    }

    [AvaloniaFact]
    public async Task Docked_OpenPanel_IsOpenAgainAfterARestart_AClosedOneIsNot()
    {
        var store = new MemorySettingsPersistence();
        using (var b = Start(store))
        {
            Play(b);
            b.Vm.Settings.LyricsPanelDocked = true;
            b.Vm.CommitLyricsPanelWidth(452);
            await b.Vm.Settings.SaveAsync();
        }
        Assert.True(store.Saved.LyricsPanelDocked);
        Assert.True(store.Saved.LyricsPanelOpen);
        Assert.Equal(452, store.Saved.LyricsPanelWidth);

        using (var b = Start(store))
        {
            Assert.True(b.Vm.Settings.LyricsPanelDocked);
            Assert.True(b.Vm.IsLyricsPanelOpen);
            Assert.Equal(452, b.Vm.LyricsPanelWidth);
            // Hidden until a song is loaded, then there at once.
            Assert.False(b.Vm.IsLyricsPanelShown);
            Play(b);
            Assert.True(b.Vm.IsLyricsPanelShown);
            Assert.Equal(452 + LyricsPanelMetrics.Chrome, b.Vm.LyricsPanelPageInset);
            b.Vm.ToggleLyricsPanelCommand.Execute(null);
            await b.Vm.Settings.SaveAsync();
        }
        Assert.False(store.Saved.LyricsPanelOpen);

        using (var b = Start(store))
        {
            Play(b);
            Assert.False(b.Vm.IsLyricsPanelOpen);
        }
    }

    [AvaloniaFact]
    public void Docked_EscapeLeavesIt_SettingOff_EscapeClosesIt()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        b.Vm.ToggleLyricsPanelCommand.Execute(null);
        b.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        ArtistAboutSheetTests.Pump();
        Assert.False(b.Vm.IsLyricsPanelOpen);

        b.Vm.Settings.LyricsPanelDocked = true;
        Assert.True(b.Vm.IsLyricsPanelOpen);
        b.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        ArtistAboutSheetTests.Pump();
        Assert.True(b.Vm.IsLyricsPanelOpen);
    }

    // ── Lead 12-08 (live): a kept-open panel restored at start beside a paused restored song ──

    /// <summary>Real sidecar lyrics for the songs Start makes in <paramref name="dir"/>.</summary>
    private static string MusicWithLyrics()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var lrc = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"[00:{i * 3:00}.00]Line {i} of the restored song"));
        for (var t = 0; t < 8; t++) File.WriteAllText(Path.Combine(dir, $"song{t}.lrc"), lrc);
        return dir;
    }

    private static MemorySettingsPersistence RestoredSession(bool docked) => new()
    {
        Json = JsonSerializer.Serialize(new AppSettings { LyricsPanelDocked = docked, LyricsPanelOpen = docked }),
        Queue = new QueueState { CurrentTrackId = SongId(2), PositionSeconds = 20, UpNextIds = { SongId(3), SongId(4) } },
    };

    private static void AssertPanelShowsLyrics(ArtistAboutSheetTests.Boot b)
    {
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.Lyrics.LyricLines.Count > 0, 3000);
        ArtistAboutSheetTests.PumpFor(300);
        Assert.True(b.Vm.IsLyricsPanelShown);
        Assert.Equal("Song 3", b.Vm.Player.CurrentTrack?.Title);
        Assert.NotEqual(PlaybackState.Playing, b.Vm.Player.State); // restored paused: no TrackStarted
        Assert.Equal(20, b.Vm.Lyrics.LyricLines.Count);
        var view = b.Window.GetVisualDescendants().OfType<LyricsPanelView>().Single();
        Assert.Contains(view.GetVisualDescendants().OfType<LyricTextBlock>(),
            t => t.IsEffectivelyVisible && t.Text?.StartsWith("Line ") == true);
    }

    [AvaloniaFact]
    public void Docked_RestartWithAPausedRestoredSong_ThePanelShowsItsLyrics()
    {
        using var b = Start(RestoredSession(docked: true), musicDir: MusicWithLyrics());
        Assert.True(b.Vm.IsLyricsPanelOpen);
        AssertPanelShowsLyrics(b);
    }

    [AvaloniaFact]
    public void Docked_TurnedOnBesideAPausedRestoredSong_ThePanelShowsItsLyrics()
    {
        using var b = Start(RestoredSession(docked: false), musicDir: MusicWithLyrics());
        ArtistAboutSheetTests.PumpFor(300);
        Assert.Equal("Song 3", b.Vm.Player.CurrentTrack?.Title);
        b.Vm.Settings.LyricsPanelDocked = true;
        AssertPanelShowsLyrics(b);
    }

    [AvaloniaFact]
    public void Docked_BackFromTheQueueBesideAPausedRestoredSong_ThePanelShowsItsLyrics()
    {
        using var b = Start(RestoredSession(docked: false), musicDir: MusicWithLyrics());
        ArtistAboutSheetTests.PumpFor(300);
        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.Pump();
        b.Vm.Settings.LyricsPanelDocked = true; // opens it, under the queue
        Assert.False(b.Vm.IsLyricsPanelShown);
        b.Vm.Player.IsQueuePopupOpen = false;
        AssertPanelShowsLyrics(b);
    }

    /// <summary>Cheap: a song started beside a kept-open panel loads its lyrics once (TrackStarted's
    /// load; the panel's catch-up then only re-syncs the line), as many times as with the panel off.</summary>
    [AvaloniaFact]
    public void Docked_ASongStartedBesideThePanel_LoadsItsLyricsOnce()
    {
        int Loads(bool docked)
        {
            var store = new MemorySettingsPersistence
            {
                Json = JsonSerializer.Serialize(new AppSettings { LyricsPanelDocked = docked, LyricsPanelOpen = docked }),
            };
            using var b = Start(store, musicDir: MusicWithLyrics());
            var loads = 0;
            b.Vm.Lyrics.LyricLines.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) loads++;
            };
            Play(b);
            ArtistAboutSheetTests.PumpUntil(() => b.Vm.Lyrics.LyricLines.Count > 0, 3000);
            ArtistAboutSheetTests.PumpFor(500);
            Assert.Equal(20, b.Vm.Lyrics.LyricLines.Count);
            Assert.Equal(docked, b.Vm.IsLyricsPanelShown);
            return loads;
        }
        var off = Loads(docked: false);
        Assert.True(off >= 1, "the load was not seen: the count proves nothing");
        Assert.Equal(off, Loads(docked: true));
    }

    // ── The window: room, width, grip ──

    private static Rect BoundsIn(Visual v, Visual root) =>
        new(v.TranslatePoint(default, root)!.Value, v.Bounds.Size);

    [AvaloniaFact]
    public void Docked_PageAndIslandMakeRoom_TheyNeverSitUnderThePanel()
    {
        using var b = Start(new MemorySettingsPersistence());
        Play(b);
        Navigate(b.Vm, "albums");
        b.Vm.Settings.LyricsPanelDocked = true;
        ArtistAboutSheetTests.PumpFor(400);

        var page = b.Window.FindControl<ContentControl>("PageHost")!;
        var wrapper = b.Window.FindControl<Border>("LyricsPanelWrapper")!;
        var body = b.Window.FindControl<Grid>("LyricsPanelBody")!;
        var island = b.Window.FindControl<Control>("PlaybackIsland")!;
        Assert.True(wrapper.IsVisible);
        Assert.Equal(LyricsPanelMetrics.Default, body.Bounds.Width);
        var panel = BoundsIn(body, b.Window);
        var pageRect = BoundsIn(page, b.Window);
        Assert.True(pageRect.Right <= panel.Left - 7.5, $"page {pageRect} runs under the panel {panel}");
        Assert.True(panel.Right <= b.Window.Bounds.Width - 15.5, $"panel {panel}");
        var islandRect = BoundsIn(island, b.Window);
        Assert.True(islandRect.Right <= panel.Left, $"island {islandRect} under the panel {panel}");

        // Setting off: the panel floats over the page again, which takes the full width.
        b.Vm.Settings.LyricsPanelDocked = false;
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Equal(0, page.Margin.Right);
        Assert.Equal(new Thickness(0, 0, 0, 16), island.Margin);
    }

    /// <summary>A real drag of the panel's left edge (headless pointer): wider to the left, held at
    /// the max and at the window's room, saved on release; a double-click puts 340 back.</summary>
    [AvaloniaFact]
    public void Grip_DragResizes_WithinMinMax_SavesOnRelease_DoubleClickResets()
    {
        using var b = Start(new MemorySettingsPersistence(), 1920, 1080);
        Play(b);
        b.Vm.ToggleLyricsPanelCommand.Execute(null); // works with the setting off too
        ArtistAboutSheetTests.PumpFor(400);
        var grip = b.Window.FindControl<Border>("LyricsPanelResizeGrip")!;
        var body = b.Window.FindControl<Grid>("LyricsPanelBody")!;
        Assert.Equal(Cursor.Parse("SizeWestEast").ToString(), grip.Cursor?.ToString());
        var at = BoundsIn(grip, b.Window).Center;

        b.Window.MouseDown(at, MouseButton.Left);
        b.Window.MouseMove(at + new Vector(-100, 0), RawInputModifiers.LeftMouseButton);
        ArtistAboutSheetTests.Pump();
        Assert.Equal(440, b.Vm.LyricsPanelWidth);
        Assert.Equal(440, body.Bounds.Width);
        Assert.Equal(LyricsPanelMetrics.Default, b.Vm.Settings.LyricsPanelWidth); // not saved mid-drag
        b.Window.MouseMove(at + new Vector(-900, 0), RawInputModifiers.LeftMouseButton);
        ArtistAboutSheetTests.Pump();
        Assert.Equal(LyricsPanelMetrics.Max, b.Vm.LyricsPanelWidth);
        b.Window.MouseMove(at + new Vector(400, 0), RawInputModifiers.LeftMouseButton);
        ArtistAboutSheetTests.Pump();
        Assert.Equal(LyricsPanelMetrics.Min, b.Vm.LyricsPanelWidth);
        b.Window.MouseMove(at + new Vector(-4, 0), RawInputModifiers.LeftMouseButton); // near 340: held there
        ArtistAboutSheetTests.Pump();
        Assert.Equal(LyricsPanelMetrics.Default, b.Vm.LyricsPanelWidth);
        b.Window.MouseMove(at + new Vector(-60, 0), RawInputModifiers.LeftMouseButton);
        b.Window.MouseUp(at + new Vector(-60, 0), MouseButton.Left);
        ArtistAboutSheetTests.Pump();
        Assert.Equal(400, b.Vm.LyricsPanelWidth);
        Assert.Equal(400, b.Vm.Settings.LyricsPanelWidth);

        // Double-click the edge: the stock width, saved.
        var edge = BoundsIn(grip, b.Window).Center;
        b.Window.MouseMove(new Point(1, 1));
        ArtistAboutSheetTests.PumpFor(600); // past the double-click time of the drag's press
        b.Window.MouseDown(edge, MouseButton.Left);
        b.Window.MouseUp(edge, MouseButton.Left);
        b.Window.MouseDown(edge, MouseButton.Left);
        b.Window.MouseUp(edge, MouseButton.Left);
        ArtistAboutSheetTests.Pump();
        Assert.Equal(LyricsPanelMetrics.Default, b.Vm.LyricsPanelWidth);
        Assert.Equal(LyricsPanelMetrics.Default, b.Vm.Settings.LyricsPanelWidth);
    }

    [Fact]
    public void Metrics_ClampFitAndHostMax()
    {
        Assert.Equal(LyricsPanelMetrics.Default, LyricsPanelMetrics.Clamp(double.NaN));
        Assert.Equal(LyricsPanelMetrics.Min, LyricsPanelMetrics.Clamp(10));
        Assert.Equal(LyricsPanelMetrics.Max, LyricsPanelMetrics.Clamp(5000));
        Assert.Equal(401, LyricsPanelMetrics.Clamp(400.6));
        Assert.True(LyricsPanelMetrics.FitsBesidePage(0, 340)); // not laid out yet
        Assert.True(LyricsPanelMetrics.FitsBesidePage(1290, 340)); // 1366 window, rail sidebar
        Assert.False(LyricsPanelMetrics.FitsBesidePage(704, 340)); // 780 window
        Assert.Equal(LyricsPanelMetrics.Max, LyricsPanelMetrics.MaxForHost(1844));
        Assert.Equal(1000 - 24 - 480, LyricsPanelMetrics.MaxForHost(1000));
        Assert.Equal(LyricsPanelMetrics.Min, LyricsPanelMetrics.MaxForHost(500));
        Assert.Equal(LyricsPanelMetrics.Default, LyricsPanelResizeGrip.Resized(345, 600));
        Assert.Equal(360, LyricsPanelResizeGrip.Resized(360, 600));
        Assert.Equal(300, LyricsPanelResizeGrip.Resized(500, 300));
        var stored = new AppSettings { LyricsPanelWidth = 9999 };
        stored.ClampToValidRanges(); // a hand-edited settings.json
        Assert.Equal(LyricsPanelMetrics.Max, stored.LyricsPanelWidth);
    }
}
