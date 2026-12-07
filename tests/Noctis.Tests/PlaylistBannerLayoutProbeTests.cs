using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 09-14 playlist page banner layout (design "1 Banner · rail right"): a hero band on top
/// (332px with Apple Music's 270px cover since 12-07, smaller on a short page) carrying
/// name, stats and the Play/Shuffle/star/options pills; the track list
/// below with the 292px Featured Artists / Suggested rail on its right; the star pill
/// toggles the sidebar pin.
/// </summary>
public class PlaylistBannerLayoutProbeTests
{
    private readonly ITestOutputHelper _o;
    public PlaylistBannerLayoutProbeTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    private static Track T(string title, string artist, string album) => new()
    { Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist, Album = album, AlbumId = Guid.NewGuid(), Duration = TimeSpan.FromSeconds(200), FilePath = "C:/m/" + title + ".mp3" };

    [AvaloniaFact]
    public void Banner_Hero_List_And_Rail_Geometry_NoStar()
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var a = T("Cruel Summer", "Taylor Swift", "Lover");
        var b = T("Bad Blood (Taylor's Version)", "Taylor Swift", "1989 (Taylor's Version)");
        var c = T("Volví", "Aventura", "Volví - Single");
        var extra = T("Lucid Dreams", "Juice WRLD", "Goodbye & Good Riddance"); // library-only: suggestion material
        lib.TrackList.AddRange(new[] { a, b, c, extra });
        var persistence = new TestPersistenceService();
        var audio = new FakeAudioPlayer();
        var player = new PlayerViewModel(audio, lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var playlist = new Playlist { Id = Guid.NewGuid(), Name = "sddss", TrackIds = new() { a.Id, b.Id, c.Id } };
        sidebar.Playlists.Add(playlist);
        var vm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show(); Pump(6);

        // Hero: first row of the outer grid, 332px on this 900px page, full width.
        var nameText = view.GetVisualDescendants().OfType<TextBlock>().First(t => t.FontSize == 40 && t.Text == "sddss");
        var hero = nameText.GetVisualAncestors().OfType<Grid>().First(g => g.Name == "HeroBand");
        var hp = hero.TranslatePoint(new Point(0, 0), win)!.Value;
        var np = nameText.TranslatePoint(new Point(0, 0), win)!.Value;
        _o.WriteLine($"hero at ({hp.X:0.#},{hp.Y:0.#}) {hero.Bounds.Width:0.#}x{hero.Bounds.Height:0.#} | name at ({np.X:0.#},{np.Y:0.#}) {nameText.Bounds.Width:0.#}x{nameText.Bounds.Height:0.#}");
        Assert.Equal(332, hero.Bounds.Height, 1);
        Assert.Equal(win.Width, hero.Bounds.Width, 1);
        Assert.InRange(np.Y + nameText.Bounds.Height, 0, 332); // name sits inside the band

        // Controls live in the hero: Play, Shuffle, star, options.
        var play = view.GetVisualDescendants().OfType<Button>().First(x => x.Command == vm.PlayAllCommand);
        var shuffle = view.GetVisualDescendants().OfType<Button>().First(x => x.Command == vm.ShuffleAllCommand);
        var stars = view.GetVisualDescendants().OfType<Button>().Where(x => x.Command == vm.TogglePinCommand).ToList();
        var pp = play.TranslatePoint(new Point(0, 0), win)!.Value;
        var sp = shuffle.TranslatePoint(new Point(0, 0), win)!.Value;
        _o.WriteLine($"play at ({pp.X:0.#},{pp.Y:0.#}) {play.Bounds.Width:0.#}x{play.Bounds.Height:0.#} | shuffle at ({sp.X:0.#},{sp.Y:0.#}) | star buttons={stars.Count} visible={stars.Count(s => s.IsVisible)}");
        Assert.True(hero.IsVisualAncestorOf(play) && hero.IsVisualAncestorOf(shuffle));
        Assert.InRange(pp.Y + play.Bounds.Height, 0, 332);
        // 09-14: the playlist's cover sits in the hero beside the text, and the sort pill
        // joined the control row (no row of its own above the column headers).
        var cover = hero.GetVisualDescendants().OfType<Border>().First(b => b.Name == "HeroCover");
        var cp = cover.TranslatePoint(new Point(0, 0), win)!.Value;
        var sort = view.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("glass-pill") && b.Flyout is MenuFlyout mf && mf.Items.Count == 11);
        var sp2 = sort.TranslatePoint(new Point(0, 0), win)!.Value;
        _o.WriteLine($"cover at ({cp.X:0.#},{cp.Y:0.#}) | sort pill at ({sp2.X:0.#},{sp2.Y:0.#}) inHero={hero.IsVisualAncestorOf(sort)} | name x={np.X:0.#}");
        Assert.Equal(270, cover.Bounds.Width, 1);
        Assert.Equal(270, cover.Bounds.Height, 1);
        Assert.Equal(44, cp.Y, 1); // 44 above the cover, 18 below
        Assert.True(np.X > cp.X + 270, "name block starts right of the cover");
        // The cover's foot and the control row's foot share a line, as on Apple Music
        // (the Play pill is centred in the row beside the 34px glass pills).
        Assert.InRange(Math.Abs(cp.Y + 270 - (pp.Y + play.Bounds.Height)), 0, 2);
        Assert.True(hero.IsVisualAncestorOf(sort));
        Assert.InRange(Math.Abs(sp2.Y - pp.Y), 0, 6); // same row as Play
        // 09-15: the Sort pill sat higher (and taller) than the star/options pills: its
        // "12,6" padding around 12px text measured a different height from their "0,8"
        // around a 14px icon, and Fluent centres each button in the row. All the glass
        // pills now share one explicit height, so their tops and bottoms line up.
        var pills = view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("glass-pill") && b.IsVisible).ToList();
        foreach (var p in pills)
        {
            var pt = p.TranslatePoint(new Point(0, 0), win)!.Value;
            _o.WriteLine($"glass pill top={pt.Y:0.##} height={p.Bounds.Height:0.##} width={p.Bounds.Width:0.##}");
        }
        Assert.Equal(2, pills.Count); // Sort + options
        Assert.Single(pills.Select(p => Math.Round(p.Bounds.Height, 1)).Distinct());
        Assert.Single(pills.Select(p => Math.Round(p.TranslatePoint(new Point(0, 0), win)!.Value.Y, 1)).Distinct());
        // Owner 10-09: no star in the hero; starring is in the Edit Playlist pop-up.
        Assert.Empty(stars);

        // Body: list column then the 292px rail on the right, holding Featured Artists + Suggested.
        var list = view.FindControl<ListBox>("TrackList")!;
        var rail = view.GetVisualDescendants().OfType<Border>().First(x => x.Width == 292);
        var lp = list.TranslatePoint(new Point(0, 0), win)!.Value;
        var rp = rail.TranslatePoint(new Point(0, 0), win)!.Value;
        var featured = rail.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault(i => ReferenceEquals(i.ItemsSource, vm.TopFeaturedArtists) || i.ItemsSource == (object?)vm.TopFeaturedArtists);
        var itemsInRail = rail.GetVisualDescendants().OfType<ItemsControl>().Count();
        _o.WriteLine($"list at ({lp.X:0.#},{lp.Y:0.#}) {list.Bounds.Width:0.#}x{list.Bounds.Height:0.#} rows={list.ItemCount} | rail at ({rp.X:0.#},{rp.Y:0.#}) {rail.Bounds.Width:0.#}x{rail.Bounds.Height:0.#} itemsControls={itemsInRail} | featured={vm.HasFeaturedArtists} ({vm.TopFeaturedArtists.Count()}) suggestions={vm.HasSuggestions} ({vm.SuggestedTracks.Count})");
        Assert.Equal(3, list.ItemCount);
        Assert.True(rp.Y >= 332 - 0.5, "rail starts below the hero");
        Assert.Equal(win.Width, rp.X + rail.Bounds.Width, 1); // flush right
        Assert.True(lp.X + list.Bounds.Width <= rp.X + 0.5, "list ends before the rail");
        Assert.Equal(2, itemsInRail); // Featured Artists + Suggested

        // 12-07: the band does not scroll, so a short page takes the cover back down
        // (to the 156px it had before) and the list keeps its room.
        win.Height = 620; Pump(6);
        Assert.Equal(220, cover.Bounds.Width, 1);
        Assert.Equal(220, cover.Bounds.Height, 1);
        Assert.Equal(282, hero.Bounds.Height, 1);
        win.Height = 500; Pump(6);
        Assert.Equal(156, cover.Bounds.Width, 1);
        Assert.Equal(218, hero.Bounds.Height, 1);
        var glyph = view.FindControl<PathIcon>("HeroCoverGlyph")!;
        Assert.Equal(56, glyph.Width, 1);
        Assert.True(list.Bounds.Height > 150, $"list keeps room on a 500px page: {list.Bounds.Height:0.#}");
        win.Height = 900; Pump(6);
        Assert.Equal(270, cover.Bounds.Width, 1);
        Assert.Equal(97, glyph.Width, 1);
        win.Close();
    }

    [Theory]
    [InlineData(1050, 270)]
    [InlineData(670, 270)]
    [InlineData(669.6, 269)]
    [InlineData(600, 200)]
    [InlineData(556, 156)]
    [InlineData(300, 156)]
    [InlineData(0, 156)]
    public void HeroCover_IsAppleMusicsSize_AndShrinksOnlyOnAShortPage(double pageHeight, double cover)
        => Assert.Equal(cover, PlaylistView.HeroCoverSizeFor(pageHeight));
}
