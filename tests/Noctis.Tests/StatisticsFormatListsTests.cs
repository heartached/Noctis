using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #281: the Statistics page's Formats rows and its Lossy songs row open the songs they
/// count (<see cref="FormatSongsViewModel"/>, the Songs list narrowed to one format or to the
/// lossy songs). A row and its list use the same test, so the counts and the lists agree.
/// </summary>
public class StatisticsFormatListsTests
{
    private readonly ITestOutputHelper _output;
    public StatisticsFormatListsTests(ITestOutputHelper output) => _output = output;

    private static Track Song(string file, string? codec = null, int bitrate = 0, string title = "Song") => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Artist = "Artist",
        FilePath = file,
        Codec = codec ?? string.Empty,
        Bitrate = bitrate,
        Duration = TimeSpan.FromMinutes(3),
    };

    /// <summary>Every kind of label the breakdown makes: codec names, a codec string only the
    /// fallback reads ("MPEG Audio"), an extension only, and nothing at all ("Unknown").</summary>
    private static List<Track> MixedLibrary() =>
    [
        Song("C:/m/a.flac", "FLAC"), Song("C:/m/b.flac"), Song("C:/m/c.flac", "FLAC"),
        Song("C:/m/d.m4a", "Apple Lossless"), Song("C:/m/e.m4a", "AAC LC", 256), Song("C:/m/f.m4a", bitrate: 128),
        Song("C:/m/g.mp3", bitrate: 320), Song("C:/m/h.mp3", "MPEG-1 Layer 3", 192), Song("C:/m/i.xyz", "MPEG Audio", 96),
        Song("C:/m/j.opus", bitrate: 160), Song("C:/m/k.ogg", "Vorbis", 112), Song("C:/m/l.wav", "PCM"),
        Song("C:/m/m.dat"), Song("C:/m/noextension"), Song("C:/m/n.wma", bitrate: 64), Song("C:/m/o.dsf"),
    ];

    private static StatisticsViewModel.StatisticsResult Compute(IReadOnlyList<Track> tracks) =>
        StatisticsViewModel.Compute(tracks, Array.Empty<Album>(), Array.Empty<Artist>(), Array.Empty<PlayHistoryEvent>(),
            ListeningPeriod.AllTime, DateTime.Now, null);

    [Fact]
    public void EachSong_IsInExactlyTheListOfTheRowThatCountsIt()
    {
        var tracks = MixedLibrary();
        var rows = Compute(tracks).FormatBreakdown;
        Assert.Contains(rows, r => r.Label == "Unknown");
        Assert.Contains(rows, r => r.Label == "DAT");
        Assert.Equal(tracks.Count, rows.Sum(r => r.Count));

        foreach (var row in rows)
        {
            var scope = FormatSongsScope.ForFormat(row.Label);
            Assert.Equal(row.Count, tracks.Count(scope.Contains));
        }
        foreach (var track in tracks)
            Assert.Single(rows, r => FormatSongsScope.ForFormat(r.Label).Contains(track));
    }

    [Fact]
    public void LossyList_IsExactlyTheSongsThatAreNotLossless_AndMatchesTheQualityCount()
    {
        var tracks = MixedLibrary();
        var result = Compute(tracks);
        var lossy = tracks.Where(FormatSongsScope.Lossy.Contains).ToList();
        Assert.Equal(tracks.Where(t => !t.IsLossless), lossy);
        Assert.Equal(result.Library.Quality.Lossy, lossy.Count);
        Assert.True(lossy.Count is > 0 and < 16, $"{lossy.Count} lossy of {tracks.Count}");
    }

    [Fact]
    public void RowCommands_AskForTheirList_WithTheRowsCount()
    {
        var library = new FakeLibraryService();
        library.TrackList.AddRange(MixedLibrary());
        var vm = new StatisticsViewModel(library, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var asked = new List<(FormatSongsScope Scope, int Count)>();
        vm.SongListOpened += (_, e) => asked.Add(e);

        vm.OpenFormatCommand.Execute(new StatsFormatRow { Label = "MP3", Count = 3 });
        vm.OpenLossySongsCommand.Execute(null);

        Assert.Equal(FormatSongsScope.ForFormat("MP3"), asked[0].Scope);
        Assert.Equal(3, asked[0].Count);
        Assert.True(asked[1].Scope.IsLossy);
    }

    private static FormatSongsViewModel ListVm(FakeLibraryService lib, FormatSongsScope scope, int expected = -1)
    {
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        return new FormatSongsViewModel(scope, lib, player, new SidebarViewModel(persistence, lib), persistence, expected);
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 10000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task FormatList_ShowsTheRowsSongs_AndFollowsTheLibraryWhileShown()
    {
        var lib = new FakeLibraryService();
        var tracks = MixedLibrary();
        lib.TrackList.AddRange(tracks);
        var mp3Row = Compute(tracks).FormatBreakdown.Single(r => r.Label == "MP3");
        var vm = ListVm(lib, FormatSongsScope.ForFormat("MP3"), mp3Row.Count);
        Assert.Equal("MP3 · 3 songs", vm.HeaderText); // before the list has loaded: the row's count

        vm.IsActive = true;
        await PumpUntil(() => vm.FilteredTracks.Count == mp3Row.Count);
        Assert.Equal(tracks.Where(t => StatisticsViewModel.FormatLabel(t) == "MP3").ToHashSet(), vm.FilteredTracks.ToHashSet());
        Assert.Equal(mp3Row.Count, vm.FilteredTracks.Count);

        // Live, as the Songs page: a song added while the list is shown joins it.
        lib.TrackList.Add(Song("C:/m/new.mp3", bitrate: 128, title: "Brand new"));
        lib.TrackList.Add(Song("C:/m/new.flac", "FLAC"));
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => vm.FilteredTracks.Count == mp3Row.Count + 1);
        Assert.Equal(mp3Row.Count + 1, vm.FilteredTracks.Count);
        Assert.Equal("MP3 · 4 songs", vm.HeaderText);

        // A search narrows the rows, not the title's count.
        vm.ApplyFilter("new");
        await PumpUntil(() => vm.FilteredTracks.Count == 1);
        Assert.Single(vm.FilteredTracks);
        Assert.Equal("MP3 · 4 songs", vm.HeaderText);
        vm.Dispose();
    }

    [AvaloniaFact]
    public async Task LossyList_ListsLowestBitrateFirst_AndSortsByFormat()
    {
        var lib = new FakeLibraryService();
        var tracks = MixedLibrary();
        lib.TrackList.AddRange(tracks);
        var vm = ListVm(lib, FormatSongsScope.Lossy);
        vm.IsActive = true;
        var expected = tracks.Count(t => !t.IsLossless);
        await PumpUntil(() => vm.FilteredTracks.Count == expected);

        Assert.Equal(expected, vm.FilteredTracks.Count);
        Assert.All(vm.FilteredTracks, t => Assert.False(t.IsLossless));
        Assert.Equal("Bitrate", vm.SortColumn);
        Assert.True(vm.SortAscending);
        var rates = vm.FilteredTracks.Select(t => t.Bitrate).ToList();
        Assert.Equal(rates.OrderBy(r => r), rates);
        Assert.StartsWith("Lossy songs · ", vm.HeaderText);

        // The Format header sorts too (the codec names, grouped).
        vm.SortCommand.Execute("Format");
        static bool Sorted(IEnumerable<string> c) => c.SequenceEqual(c.OrderBy(x => x, StringComparer.Ordinal));
        await PumpUntil(() => Sorted(vm.FilteredTracks.Select(t => t.CodecShortName).ToList()));
        var codecs = vm.FilteredTracks.Select(t => t.CodecShortName).ToList();
        Assert.Equal(codecs.OrderBy(c => c, StringComparer.Ordinal), codecs);
        vm.Dispose();
    }

    private static MainWindowViewModel BuildShell()
    {
        var services = new ServiceCollection();
        var program = typeof(App).Assembly.GetType("Noctis.Program")!;
        program.GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        var provider = services.BuildServiceProvider();
        App.Services = provider;
        return provider.GetRequiredService<MainWindowViewModel>();
    }

    /// <summary>Statistics → a Formats row opens its list with Back, the title and Play/Shuffle;
    /// Back returns to Statistics on the same tab; the list is let go.</summary>
    [AvaloniaFact]
    public void Shell_OpensTheList_AndBackReturnsToStatistics()
    {
        var shell = BuildShell();
        try
        {
            shell.NavigateCommand.Execute("statistics");
            Dispatcher.UIThread.RunJobs();
            var stats = Assert.IsType<StatisticsViewModel>(shell.CurrentView);
            stats.SelectedTab = StatisticsViewModel.TabOverview;

            stats.OpenFormatCommand.Execute(new StatsFormatRow { Label = "MP3", Count = 0 });
            Dispatcher.UIThread.RunJobs();
            var list = Assert.IsType<FormatSongsViewModel>(shell.CurrentView);
            Assert.True(shell.TopBar.IsBackButtonVisible);
            Assert.Equal("MP3 · 0 songs", shell.TopBar.BackContextTitle);
            Assert.True(shell.TopBar.HasArtistActions);
            Assert.Equal("Search in MP3", shell.TopBar.SearchWatermark);

            shell.GoBackInHistoryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(stats, shell.CurrentView);
            Assert.Equal(StatisticsViewModel.TabOverview, stats.SelectedTab);
            Assert.False(shell.TopBar.HasArtistActions);
            Assert.False(list.IsActive);

            stats.OpenLossySongsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var lossy = Assert.IsType<FormatSongsViewModel>(shell.CurrentView);
            Assert.True(lossy.ScopeInfo.IsLossy);
            Assert.StartsWith("Lossy songs", shell.TopBar.BackContextTitle);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    internal static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int frames = 6)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The Formats rows are buttons (hand, hover, Tab/Enter) that open their list; the
    /// Lossy songs row shows only when there are lossy songs.</summary>
    [AvaloniaFact]
    public void StatisticsView_FormatRowsAndLossyRow_AreButtonsThatOpenTheirList()
    {
        EnsureAppStyles();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(MixedLibrary());
        var vm = new StatisticsViewModel(library, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var asked = new List<FormatSongsScope>();
        vm.SongListOpened += (_, e) => asked.Add(e.Scope);
        var view = new StatisticsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 2400, Content = view };
        window.Show();
        StatisticsNumbersTests.Refresh(vm);
        Pump();

        var rows = view.FindControl<ItemsControl>("FormatRows")!.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("stats-format")).ToList();
        Assert.Equal(vm.FormatBreakdown.Count, rows.Count);
        Assert.All(rows, b => Assert.True(b.Focusable && b.IsEffectivelyVisible));
        var mp3 = rows.Single(b => b.DataContext is StatsFormatRow { Label: "MP3" });
        mp3.Command!.Execute(mp3.CommandParameter);
        Assert.Equal(FormatSongsScope.ForFormat("MP3"), asked.Single());

        var lossyRow = view.FindControl<Button>("LossySongsRow")!;
        Assert.True(lossyRow.IsEffectivelyVisible);
        lossyRow.Command!.Execute(null);
        Assert.True(asked[1].IsLossy);
        window.Close();

        // An all-lossless library has no lossy list to open.
        var flacOnly = new FakeLibraryService();
        flacOnly.TrackList.Add(Song("C:/m/x.flac", "FLAC"));
        var vm2 = new StatisticsViewModel(flacOnly, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var view2 = new StatisticsView { DataContext = vm2 };
        var window2 = new Window { Width = 1400, Height = 2400, Content = view2 };
        window2.Show();
        StatisticsNumbersTests.Refresh(vm2);
        Pump();
        Assert.False(view2.FindControl<Button>("LossySongsRow")!.IsEffectivelyVisible);
        window2.Close();
    }

    /// <summary>D: a 50,000-song list opens without a freeze: the list is built off the UI
    /// thread and the rows are virtualized (only the rows on screen are made). The view shows
    /// Format and Bitrate without touching the Songs page's column settings.</summary>
    [AvaloniaFact]
    public async Task FiftyThousandSongs_OpenVirtualized_WithFormatAndBitrateColumns()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        for (var i = 0; i < 50_000; i++)
            lib.TrackList.Add(Song(i % 2 == 0 ? $"C:/m/{i}.mp3" : $"C:/m/{i}.m4a", bitrate: 96 + i % 224, title: $"Song {i}"));
        var vm = ListVm(lib, FormatSongsScope.Lossy, 50_000);

        var view = new LibrarySongsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        var sw = Stopwatch.StartNew();
        window.Show();
        vm.IsActive = true;
        var uiMax = 0L;
        var deadline = Environment.TickCount64 + 20000;
        while (vm.FilteredTracks.Count < 50_000 && Environment.TickCount64 < deadline)
        {
            var job = Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            uiMax = Math.Max(uiMax, job.ElapsedMilliseconds);
            await Task.Delay(5);
        }
        var job2 = Stopwatch.StartNew();
        Pump();
        uiMax = Math.Max(uiMax, job2.ElapsedMilliseconds);
        _output.WriteLine($"50,000 lossy songs: list in {sw.ElapsedMilliseconds} ms, longest UI-thread pass {uiMax} ms");

        Assert.Equal(50_000, vm.FilteredTracks.Count);
        Assert.Equal("Lossy songs · 50,000 songs", vm.HeaderText);
        var realized = view.GetVisualDescendants().OfType<ListBoxItem>().Count();
        _output.WriteLine($"rows made: {realized}");
        Assert.InRange(realized, 1, 200);
        Assert.True(uiMax < 1500, $"longest UI-thread pass {uiMax} ms");
        Assert.True(view.Columns.IsVisible("Format"));
        Assert.True(view.Columns.IsVisible("Bitrate"));
        window.Close();
        vm.Dispose();
    }

    /// <summary>
    /// 12-06 audit, known bug 2: Statistics opened from Settings (View All Stats) has a Back
    /// that returns to Settings. Opening a format list (or an artist / album from the Last.fm
    /// rows) and coming back lost it: the Back was set once, on the way in, and every later
    /// top-bar refresh hid it. Now Statistics keeps it until the user leaves for a section.
    /// </summary>
    [AvaloniaFact]
    public void StatisticsFromSettings_KeepsBackToSettings_AfterAFormatList()
    {
        var shell = BuildShell();
        try
        {
            shell.NavigateCommand.Execute("albums");
            Dispatcher.UIThread.RunJobs();
            shell.Settings.OpenStatisticsPageCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var stats = Assert.IsType<StatisticsViewModel>(shell.CurrentView);
            Assert.True(shell.TopBar.IsBackButtonVisible);
            Assert.Same(stats.GoBackCommand, shell.TopBar.BackCommand);

            stats.OpenFormatCommand.Execute(new StatsFormatRow { Label = "MP3", Count = 0 });
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<FormatSongsViewModel>(shell.CurrentView);
            shell.GoBackInHistoryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(stats, shell.CurrentView);
            Assert.True(shell.TopBar.IsBackButtonVisible);
            Assert.Same(stats.GoBackCommand, shell.TopBar.BackCommand);

            // Statistics opened from the sidebar has no Back to Settings.
            shell.NavigateCommand.Execute("songs");
            Dispatcher.UIThread.RunJobs();
            shell.NavigateCommand.Execute("statistics");
            Dispatcher.UIThread.RunJobs();
            Assert.Same(stats, shell.CurrentView);
            Assert.NotSame(stats.GoBackCommand, shell.TopBar.BackCommand);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    /// <summary>
    /// 12-06 audit, known bug 1: in a format list the column menu's Format and Bitrate ticks
    /// did nothing. The list shows both on its own, while the menu wrote the Songs page's
    /// Show…Column setting: off already, so no change came back; on, it hid the column on the
    /// Songs page too. These two belong to the list: the menu shows / hides them here only,
    /// the list keeps the choice when it is shown again, and the Songs page is not touched.
    /// </summary>
    [AvaloniaFact]
    public void FormatList_ColumnMenu_HidesFormatAndBitrate_HereOnly()
    {
        EnsureAppStyles();
        var shell = BuildShell();
        try
        {
            shell.Settings.ShowBitrateColumn = true; // the Songs page shows Bitrate
            Assert.False(shell.Settings.ShowFormatColumn);
            var lib = new FakeLibraryService();
            lib.TrackList.AddRange(MixedLibrary());
            var vm = ListVm(lib, FormatSongsScope.ForFormat("MP3"));
            var view = new LibrarySongsView { DataContext = vm };
            var window = new Window { Width = 1400, Height = 900, DataContext = shell, Content = view };
            window.Show();
            Pump();
            Assert.True(view.Columns.IsVisible("Format"));
            Assert.True(view.Columns.IsVisible("Bitrate"));

            // What the header menu's ticks do (ColumnHeaderPanel).
            view.Columns.RequestVisibility("Format", false);
            view.Columns.RequestVisibility("Bitrate", false);
            Assert.False(view.Columns.IsVisible("Format"));
            Assert.False(view.Columns.IsVisible("Bitrate"));
            Assert.True(shell.Settings.ShowBitrateColumn); // the Songs page keeps its Bitrate column
            Assert.False(shell.Settings.ShowFormatColumn);

            // Left (an album opened from the list) and shown again: still hidden.
            window.Content = null;
            Pump();
            window.Content = view;
            Pump();
            Assert.False(view.Columns.IsVisible("Format"));
            Assert.False(view.Columns.IsVisible("Bitrate"));

            // A Settings change for the Songs page does not reach the list's own two columns.
            shell.Settings.ShowFormatColumn = true;
            Assert.False(view.Columns.IsVisible("Format"));
            shell.Settings.ShowFormatColumn = false;

            view.Columns.RequestVisibility("Format", true);
            Assert.True(view.Columns.IsVisible("Format"));
            Assert.False(shell.Settings.ShowFormatColumn);

            // Any other column is the Songs page's, as before (one set of columns).
            view.Columns.RequestVisibility("Genre", false);
            Assert.False(shell.Settings.ShowGenreColumn);
            Assert.False(view.Columns.IsVisible("Genre"));
            shell.Settings.ShowGenreColumn = true;
            window.Close();
            vm.Dispose();
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    /// <summary>Back from a list shows Statistics where it was: the page's view is a kept
    /// section (PageDeck), so its scroll position stays.</summary>
    [AvaloniaFact]
    public void BackToStatistics_KeepsTheScrollPosition()
    {
        EnsureAppStyles();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(MixedLibrary());
        var stats = new StatisticsViewModel(library, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var deck = new Noctis.Controls.PageDeck();
        deck.DataTemplates.Add(new Noctis.Controls.CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(StatisticsViewModel)] = () => new StatisticsView(),
        }));
        deck.DataTemplates.Add(new Avalonia.Controls.Templates.FuncDataTemplate<FormatSongsViewModel>((_, _) => new LibrarySongsView()));
        var window = new Window { Width = 1400, Height = 420, Content = deck };
        window.Show();
        deck.Page = stats;
        StatisticsNumbersTests.Refresh(stats);
        Pump();
        var statsView = Assert.IsType<StatisticsView>(deck.ShownView);
        var scroller = statsView.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.IsEffectivelyVisible);
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 150, $"extent {scroller.Extent.Height}, viewport {scroller.Viewport.Height}");
        scroller.Offset = new Vector(0, 150);
        Pump();

        var list = ListVm(library, FormatSongsScope.ForFormat("MP3"));
        deck.Page = list;
        Pump();
        Assert.IsType<LibrarySongsView>(deck.ShownView);
        deck.Page = stats;
        Pump();

        Assert.Same(statsView, deck.ShownView);
        Assert.Equal(150, scroller.Offset.Y);
        window.Close();
        list.Dispose();
    }
}
