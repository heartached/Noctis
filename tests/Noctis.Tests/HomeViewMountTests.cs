using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Headless mount of the Home page (owner 12-18, Home design E): pins that the XAML resolves
/// its resources/bindings at runtime and that the Highlights cards, the Last Played covers and
/// the Most Played rows realize.
/// </summary>
public class HomeViewMountTests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml")
        });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml")
        });
    }

    private static readonly Guid AlbumId = Guid.NewGuid();

    private static Track T(string title, string artist, int plays) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist, Album = "Un Verano Sin Ti",
        AlbumId = AlbumId, Duration = TimeSpan.FromSeconds(176), PlayCount = plays,
    };

    [AvaloniaFact]
    public async Task HomePage_MountsHighlightsAndShelves()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var a = T("Un Ratito", "Bad Bunny", 56);
        var b = T("ANGELS", "Chase Atlantic", 55);
        var c = T("INTRO", "Chase Atlantic", 54);
        lib.TrackList.AddRange(new[] { a, b, c });
        ((List<Album>)lib.Albums).Add(new Album
        {
            Id = AlbumId, Name = "Un Verano Sin Ti", Artist = "Bad Bunny", Tracks = new List<Track> { a, b, c },
        });
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        player.History.Add(a);
        player.History.Add(b);
        var vm = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib));
        await vm.RefreshAsync();

        var view = new HomeView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();

        // Hero: the newest history entry, its kicker, the album after the artist (no year
        // tagged here), and the Resume button (nothing is playing).
        Assert.Same(a, vm.ContinueTrack);
        Assert.Equal(" · Un Verano Sin Ti", vm.ContinueDetail);
        Assert.False(vm.IsContinuePlaying);
        var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("Highlights", texts);
        Assert.Contains("Continue listening", texts);
        Assert.Contains("Resume", texts);
        Assert.Contains("Most Played", texts);
        Assert.Contains("Last Played", texts);
        Assert.Contains("Top Artists", texts);
        // Home design E without Albums, More from and New in Library (owner 12-18).
        Assert.DoesNotContain("Albums", texts);
        Assert.DoesNotContain("New in Library", texts);
        Assert.Empty(view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("album-tile")));
        var card = view.FindControl<Panel>("ContinueCard")!;
        Assert.True(card.IsEffectivelyVisible);
        // A tall card: 3 : 4, never narrower than 300.
        Assert.True(card.Bounds.Width >= 300);
        Assert.Equal(card.Bounds.Width * 4 / 3, card.Bounds.Height, 1.0);
        // The caption, title, line and buttons sit at the card's bottom.
        var text = view.FindControl<StackPanel>("ContinueText")!;
        var bottom = text.TranslatePoint(new Avalonia.Point(0, text.Bounds.Height), card)!.Value.Y;
        Assert.InRange(card.Bounds.Height - bottom, 20, 32);

        // Last Played: one square cover per song; Most Played: the numbered rows (no dots).
        var covers = view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("home-lp-tile")).ToList();
        Assert.Equal(2, covers.Count);
        Assert.All(covers, c => Assert.Equal(vm.Shelf.SquareTile, c.Bounds.Width, 1.0));
        var rows = view.GetVisualDescendants().OfType<Button>().Where(r => r.Classes.Contains("home-chart-row")).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(0, rows.Sum(r => r.GetVisualDescendants().OfType<Button>().Count(x => x.Classes.Contains("chart-dots"))));
    }

    // -- The playing chart row is filled in the accent colour with contrasting text, as on
    //    the artist page (user ask 09-14). It used to be accent TEXT on the card fill; the
    //    heart keeps its own red unless told otherwise, which on a red accent would be
    //    invisible against the new fill. --
    [AvaloniaFact]
    public async Task HomePage_PlayingChartRow_IsAccentFilledWithContrastingTextAndHeart()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var a = T("Un Ratito", "Bad Bunny", 56);
        var b = T("ANGELS", "Chase Atlantic", 55);
        a.IsNowPlaying = true;
        a.IsFavorite = true;
        b.IsFavorite = true;
        lib.TrackList.AddRange(new[] { a, b });
        ((List<Album>)lib.Albums).Add(new Album
        {
            Id = AlbumId, Name = "Un Verano Sin Ti", Artist = "Bad Bunny", Tracks = new List<Track> { a, b },
        });
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib));
        await vm.RefreshAsync();

        var view = new HomeView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        win.Show();
        Dispatcher.UIThread.RunJobs();

        var accentFill = view.FindResource(Avalonia.Styling.ThemeVariant.Dark, "AccentButtonBackground");
        var rowForeground = view.FindResource(Avalonia.Styling.ThemeVariant.Dark, "AccentForegroundBrush");
        var bodies = view.GetVisualDescendants().OfType<Border>()
            .Where(x => x.Classes.Contains("chart-body")).ToList();
        Assert.NotEmpty(bodies);
        var playing = bodies.Where(x => x.Classes.Contains("playing")).ToList();
        Assert.NotEmpty(playing);

        foreach (var body in playing)
        {
            Assert.Same(accentFill, body.Background);
            Assert.Equal(new Avalonia.CornerRadius(8), body.CornerRadius);
            var title = body.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("chart-title"));
            Assert.Same(rowForeground, title.Foreground);
            var heart = body.GetVisualDescendants().OfType<HeartIcon>().Single();
            Assert.Same(rowForeground, heart.OnBrush);
            Assert.Same(rowForeground, heart.OffBrush);
            Assert.NotSame(body.Background, heart.OnBrush); // the reported red-on-red heart
        }

        // A row that is not playing keeps the card fill and its own heart red.
        var other = bodies.First(x => !x.Classes.Contains("playing"));
        Assert.Null(other.Background);
        Assert.NotSame(rowForeground, other.GetVisualDescendants().OfType<HeartIcon>().Single().OnBrush);
    }

}
