using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-18 (owner): a row's "..." takes the row's text colour on every page, not the accent (it read
/// as red on the Songs page and the Artists list). Styles.axaml's shared PathIcon.row-dots-icon rule;
/// the playing row keeps its own foreground on the accent fill.
/// </summary>
public class RowDotsTextColour1218Tests
{
    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    private static Color Res(Control c, string key)
    {
        Assert.True(c.TryFindResource(key, c.ActualThemeVariant, out var r));
        return r is ISolidColorBrush b ? b.Color : (Color)r!;
    }

    private static Color Fg(PathIcon i) => ((ISolidColorBrush)i.Foreground!).Color;

    private static Track T(string title, string artist) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist, Album = "25",
        AlbumId = Guid.NewGuid(), Duration = TimeSpan.FromSeconds(200), FilePath = TestPaths.Primary("m", title + ".flac"),
    };

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongsPage_RowDots_TakeTheRowTextColour_AndThePlayingRowsForeground(bool light)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var track = T("Hello", "Adele");
        lib.TrackList.Add(track);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new LibrarySongsViewModel(lib, player, new SidebarViewModel(persistence, lib), persistence);
        var view = new LibrarySongsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        win.Show();
        try
        {
            vm.IsActive = true;
            await PumpUntil(() => view.TrackList.GetRealizedContainers().Any(c => c.DataContext == track));
            var row = view.TrackList.GetRealizedContainers().OfType<ListBoxItem>().First(c => c.DataContext == track);
            var dots = row.GetVisualDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains("row-dots-icon"));
            var text = Res(view, "SystemControlForegroundBaseHighBrush");
            Assert.Equal(text, Fg(dots));
            Assert.NotEqual(Res(view, "AccentTextExactBrush"), Fg(dots));

            // Selected (plain click) keeps the normal text colour: the row has no fill.
            row.IsSelected = true;
            Pump(2);
            Assert.Equal(text, Fg(dots));

            track.IsNowPlaying = true;
            Pump(2);
            Assert.Equal(Res(view, "NowPlayingRowForegroundBrush"), Fg(dots));
            track.IsNowPlaying = false;
            Pump(2);
            Assert.Equal(text, Fg(dots));
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtistsList_RowDots_TakeTheRowTextColour(bool light)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(new[] { T("A", "Adele"), T("B", "Drake") });
        lib.ArtistList.AddRange(new[]
        {
            new Artist { Id = Guid.NewGuid(), Name = "Adele", TrackCount = 1, AlbumCount = 1 },
            new Artist { Id = Guid.NewGuid(), Name = "Drake", TrackCount = 1, AlbumCount = 1 },
        });
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LibraryArtistsViewModel(lib, player) { ViewMode = "list" };
        var view = new LibraryArtistsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        win.Show();
        try
        {
            vm.IsActive = true;
            await PumpUntil(() => view.GetVisualDescendants().OfType<PathIcon>().Count(i => i.Classes.Contains("row-dots-icon") && i.IsEffectivelyVisible) >= 2);
            var dots = view.GetVisualDescendants().OfType<PathIcon>().Where(i => i.Classes.Contains("row-dots-icon") && i.IsEffectivelyVisible).ToList();
            Assert.True(dots.Count >= 2);
            var text = Res(view, "SystemControlForegroundBaseHighBrush");
            Assert.All(dots, d => Assert.Equal(text, Fg(d)));
            Assert.All(dots, d => Assert.NotEqual(Res(view, "AccentTextExactBrush"), Fg(d)));
        }
        finally { win.Close(); }
    }
}
