using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Track = Noctis.Models.Track;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Home after the owner's first run of design E (12-18): the Show pill does not zoom, the top
/// artist card's portraits never touch, the shelf arrows glide instead of jumping, and a
/// heading stays whole at the minimum window in every language.
/// </summary>
[Collection("Localization")] // switches Loc.Instance's language
public class HomeFeedback1218Tests : IDisposable
{
    public HomeFeedback1218Tests() => Loc.Instance.SetCulture("en");
    public void Dispose() => Loc.Instance.SetCulture("en");

    private static Album AddAlbum(FakeLibraryService lib, string name, int plays, string artist)
    {
        var album = new Album { Id = Guid.NewGuid(), Name = name, Artist = artist, Year = 2020 };
        var t = new Track
        {
            Id = Guid.NewGuid(), Title = name + " 1", Artist = artist, AlbumArtist = artist, Album = name,
            AlbumId = album.Id, TrackNumber = 1, Duration = TimeSpan.FromSeconds(180),
            FilePath = $"C:/m/{name}/1.mp3", DateAdded = DateTime.UtcNow, PlayCount = plays,
        };
        album.Tracks.Add(t);
        lib.TrackList.Add(t);
        ((List<Album>)lib.Albums).Add(album);
        return album;
    }

    /// <summary>A Home page with <paramref name="artists"/> played artists and
    /// <paramref name="songs"/> songs in Last Played.</summary>
    private static async Task<HomeViewModel> HomeWith(int artists, int songs = 12)
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var settings = new SettingsViewModel(persistence, lib, new FakeHistoryLog());
        var log = new FakeHistoryLog();
        var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log, settings: settings);
        for (var i = 0; i < songs; i++)
        {
            var a = AddAlbum(lib, $"Album {i:00}", 100 - i, $"Artist {i % Math.Max(1, artists):00}");
            log.RecordPlay(a.Tracks[0]);
        }
        await home.RefreshAsync();
        return home;
    }

    private static (Window Win, HomeView View) Show(HomeViewModel home, double width, double height = 1600)
    {
        TestStyles.Ensure();
        var view = new HomeView { DataContext = home };
        var win = new Window { Width = width, Height = height, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (win, view);
    }

    // ── 1. Show pill, arrows and section menu: no zoom under the pointer or on a press ──

    [AvaloniaFact]
    public async Task ShowPill_ArrowsAndMenu_DoNotZoom_OnHoverOrPress()
    {
        var home = await HomeWith(3, 30);
        var (win, view) = Show(home, 1600);
        try
        {
            // The style's value, not a transition's frame in between.
            static Matrix Scale(Button b) => b.GetBaseValue(Visual.RenderTransformProperty).GetValueOrDefault()?.Value ?? Matrix.Identity;

            // The app-wide rule these opt out of is loaded (a plain button does grow).
            var plain = new Button { Content = "x" };
            var other = new Window { Width = 200, Height = 100, Content = plain };
            other.Show();
            Dispatcher.UIThread.RunJobs();
            ((IPseudoClasses)plain.Classes).Set(":pointerover", true);
            Assert.True(Scale(plain).M11 > 1.01, "Button:pointerover should zoom a plain button");
            other.Close();

            var buttons = new List<Button> { view.FindControl<Button>("MostPlayedCountPill")! };
            buttons.AddRange(view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("home-shelf-arrow") || b.Classes.Contains("home-section-menu")));
            Assert.True(buttons.Count >= 1 + 8 + 4);
            foreach (var b in buttons)
            {
                var pseudo = (IPseudoClasses)b.Classes;
                foreach (var (hover, press) in new[] { (true, false), (true, true), (false, true) })
                {
                    pseudo.Set(":pointerover", hover);
                    pseudo.Set(":pressed", press);
                    var m = Scale(b);
                    Assert.True(Math.Abs(m.M11 - 1) < 1e-6 && Math.Abs(m.M22 - 1) < 1e-6,
                        $"{b.Name ?? string.Join('.', b.Classes)} hover={hover} press={press}: scale {m.M11}");
                }
                pseudo.Set(":pointerover", false);
                pseudo.Set(":pressed", false);
            }
        }
        finally { win.Close(); home.Dispose(); }
    }

    // ── 2. Your top artist: the three portraits never touch ──

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TopArtistCard_PortraitsKeepAClearGap_AtEveryCardSize(int artists)
    {
        var home = await HomeWith(artists, songs: 6);
        // Page widths: the minimum window with the widest sidebar (404), as a rail (704), and the
        // page beside the default sidebar in 1280, 1920 and 2560 wide windows; plus the owner's
        // 448 wide card (12-18 screenshot).
        foreach (var page in new[] { 404.0, 704, 1044, 1684, 2324, 2420 })
        {
            var (win, view) = Show(home, page, 1400);
            try
            {
                var card = view.FindControl<Panel>("TopArtistCard")!;
                Assert.True(card.IsEffectivelyVisible);
                Assert.Equal(home.Shelf.CardWidth, card.Bounds.Width, 1.0);
                var circles = new[] { "TopArtistPortrait", "TopArtistSecondPortrait", "TopArtistThirdPortrait" }
                    .Select(n => view.FindControl<Border>(n)!)
                    .Where(b => b.IsEffectivelyVisible)
                    .Select(b =>
                    {
                        var tl = b.TranslatePoint(default, card)!.Value;
                        var br = b.TranslatePoint(new Point(b.Bounds.Width, b.Bounds.Height), card)!.Value;
                        Assert.Equal(br.X - tl.X, br.Y - tl.Y, 0.5); // round
                        return (Name: b.Name!, X: (tl.X + br.X) / 2, Y: (tl.Y + br.Y) / 2, R: (br.X - tl.X) / 2);
                    })
                    .ToList();
                Assert.Equal(artists, circles.Count);

                // A clear gap between each pair: at least 2.5 % of the card's width (8 px on the
                // narrowest card, 12 px on the owner's 448).
                var minGap = card.Bounds.Width * 0.025;
                for (var i = 0; i < circles.Count; i++)
                for (var j = i + 1; j < circles.Count; j++)
                {
                    var (a, b) = (circles[i], circles[j]);
                    var gap = Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) - a.R - b.R;
                    Assert.True(gap >= minGap, $"page {page}, card {card.Bounds.Width}: {a.Name} and {b.Name} {gap:0.0} apart (want {minGap:0.0})");
                }

                // Inside the card, and clear of the caption, name and line at its foot.
                var text = view.FindControl<Panel>("TopArtistCard")!.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.Classes.Contains("hl-cap") && t.IsEffectivelyVisible)
                    .Select(t => t.TranslatePoint(default, card)!.Value.Y).Min();
                foreach (var c in circles)
                {
                    Assert.True(c.X - c.R >= 0 && c.X + c.R <= card.Bounds.Width, $"{c.Name} leaves the card sideways");
                    Assert.True(c.Y + c.R <= text - 8, $"page {page}: {c.Name} reaches {c.Y + c.R:0} over the caption at {text:0}");
                }
            }
            finally { win.Close(); }
        }
        home.Dispose();
    }

    // ── 3. Shelf arrows: a smooth glide, quick clicks add up, a scroll by hand wins ──

    /// <summary>Frames until <paramref name="done"/> or the timeout (the shelf glide steps on the
    /// frame clock).</summary>
    internal static async Task Frames(Func<bool> done, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(8);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task ShelfArrow_GlidesToTheNextPage_InsteadOfJumping()
    {
        var home = await HomeWith(12);
        var (win, view) = Show(home, 1400);
        try
        {
            var shelf = view.FindControl<ScrollViewer>("LastPlayedShelf")!;
            var back = view.FindControl<Button>("LastPlayedBack")!;
            var next = view.FindControl<Button>("LastPlayedNext")!;
            var stride = home.Shelf.SquareTile + home.Shelf.Gap;
            var max = shelf.Extent.Width - shelf.Viewport.Width;
            Assert.True(max > 2 * stride, $"max {max}");
            var page = Math.Floor((shelf.Viewport.Width + 1) / stride) * stride;
            var target = Math.Min(page, max);

            Click(next);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, shelf.Offset.X, 0.5); // no jump on the click itself

            // Part-way after a few frames, moving forward only, landed on the page's first cover.
            var seen = new List<double>();
            var sw = Stopwatch.StartNew();
            await Frames(() =>
            {
                seen.Add(shelf.Offset.X);
                return Math.Abs(shelf.Offset.X - target) < 0.01;
            });
            var landedMs = sw.ElapsedMilliseconds;
            Assert.Equal(target, shelf.Offset.X, 0.01);
            Assert.Contains(seen, x => x > 1 && x < target - 1);
            for (var i = 1; i < seen.Count; i++) Assert.True(seen[i] >= seen[i - 1] - 0.01, "the glide went backwards");
            Assert.True(landedMs < 1200, $"landed after {landedMs} ms");
            Assert.True(back.IsEnabled);

            // Two quick clicks: one glide two pages on (clamped to the end), no fight.
            Click(next);
            await Frames(() => shelf.Offset.X > target + 5);
            Click(next);
            var end = Math.Min(target + 2 * page, max);
            seen.Clear();
            await Frames(() =>
            {
                seen.Add(shelf.Offset.X);
                return Math.Abs(shelf.Offset.X - end) < 0.01;
            });
            Assert.Equal(end, shelf.Offset.X, 0.01);
            for (var i = 1; i < seen.Count; i++) Assert.True(seen[i] >= seen[i - 1] - 0.01, "quick clicks fought each other");
            await Frames(() => false, 120);
            Assert.Equal(end, shelf.Offset.X, 0.01);
            // The arrows are right at the end.
            Assert.Equal(end < max - 2, next.IsEnabled);
            Assert.True(back.IsEnabled);

            // All the way back.
            for (var i = 0; i < 10 && back.IsEnabled; i++)
            {
                Click(back);
                await Frames(() => false, 800);
            }
            Assert.Equal(0, shelf.Offset.X, 0.01);
            Assert.False(back.IsEnabled);
            Assert.True(next.IsEnabled);
        }
        finally { win.Close(); home.Dispose(); }
    }

    [AvaloniaFact]
    public async Task ShelfArrow_GlideGivesWay_ToAScrollByHand()
    {
        var home = await HomeWith(12);
        var (win, view) = Show(home, 1400);
        try
        {
            var shelf = view.FindControl<ScrollViewer>("LastPlayedShelf")!;
            var next = view.FindControl<Button>("LastPlayedNext")!;
            Click(next);
            await Frames(() => shelf.Offset.X > 20);
            Assert.True(shelf.Offset.X > 20);

            // A touchpad swipe (or Shift+wheel) moves the shelf mid-glide: it stays where the
            // hand put it, the glide does not pull it on.
            shelf.Offset = new Vector(7, 0);
            await Frames(() => false, 500);
            Assert.Equal(7, shelf.Offset.X, 0.01);

            // The next click glides on from there.
            Click(next);
            await Frames(() => shelf.Offset.X > 20 && Math.Abs(shelf.Offset.X % (home.Shelf.SquareTile + home.Shelf.Gap)) < 0.01);
            Assert.True(shelf.Offset.X > 20);
        }
        finally { win.Close(); home.Dispose(); }
    }

    [AvaloniaFact]
    public async Task ShelfArrow_RightToLeft_PagesTheSameWay()
    {
        var home = await HomeWith(12);
        var (win, view) = Show(home, 1400);
        win.FlowDirection = FlowDirection.RightToLeft;
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var shelf = view.FindControl<ScrollViewer>("TopArtistsShelf")!;
            var back = view.FindControl<Button>("TopArtistsBack")!;
            var next = view.FindControl<Button>("TopArtistsNext")!;
            Assert.True(next.IsVisible && next.IsEnabled);
            Click(next);
            Assert.Equal(0, shelf.Offset.X, 0.5); // no jump
            await Frames(() => false, 800);
            var stride = home.Shelf.ArtistTile + home.Shelf.Gap;
            var max = shelf.Extent.Width - shelf.Viewport.Width;
            Assert.True(shelf.Offset.X > 0);
            Assert.True(Math.Abs(shelf.Offset.X % stride) < 0.01 || Math.Abs(shelf.Offset.X - max) < 0.01, $"offset {shelf.Offset.X}");
            Assert.True(back.IsEnabled);
        }
        finally { win.Close(); home.Dispose(); }
    }

    // ── 4. Headings stay whole at the minimum window ──

    [AvaloniaFact]
    public void HeadingRow_DropsTheMiddle_ThenTheStrip_ToKeepTheTitleWhole()
    {
        Border Box(double w) => new() { Width = w, Height = 30 };
        (HeadingRow Row, Border Title, Border Pill, Border Strip) Lay(double title, double width)
        {
            var t = Box(title);
            var p = Box(100);
            var s = Box(108);
            var row = new HeadingRow { Children = { t, p, s } };
            row.Measure(new Size(width, double.PositiveInfinity));
            row.Arrange(new Rect(0, 0, width, row.DesiredSize.Height));
            return (row, t, p, s);
        }

        // 100 + 8 + 100 + 8 + 108 = 324: one line, the pill just before the strip, at the end.
        var (row, title, pill, strip) = Lay(100, 340);
        Assert.Equal(0, row.Drop);
        Assert.Equal(new Rect(232, 0, 108, 30), strip.Bounds);
        Assert.Equal(new Rect(124, 0, 100, 30), pill.Bounds);
        Assert.Equal(30, row.DesiredSize.Height);

        // 150 does not fit beside both: the pill goes under the title, at the start.
        (row, title, pill, strip) = Lay(150, 340);
        Assert.Equal(1, row.Drop);
        Assert.Equal(150, title.Bounds.Width);
        Assert.Equal(new Rect(232, 0, 108, 30), strip.Bounds);
        Assert.Equal(new Rect(0, 38, 100, 30), pill.Bounds);
        Assert.Equal(68, row.DesiredSize.Height);

        // 250 does not fit beside the strip either: both go under it, the strip at the end.
        (row, title, pill, strip) = Lay(250, 340);
        Assert.Equal(2, row.Drop);
        Assert.Equal(new Rect(0, 0, 250, 30), title.Bounds);
        Assert.Equal(new Rect(0, 38, 100, 30), pill.Bounds);
        Assert.Equal(new Rect(232, 38, 108, 30), strip.Bounds);

        // No middle child: the strip drops as soon as the title needs the room.
        var t2 = Box(250);
        var s2 = Box(108);
        var row2 = new HeadingRow { Children = { t2, s2 } };
        row2.Measure(new Size(340, double.PositiveInfinity));
        row2.Arrange(new Rect(0, 0, 340, row2.DesiredSize.Height));
        Assert.Equal(2, row2.Drop);
        Assert.Equal(new Rect(232, 38, 108, 30), s2.Bounds);
    }

    public static IEnumerable<object[]> Cultures() =>
        new[] { "en", "de", "es", "fr", "nl", "ru", "tr", "fa", "ar", "ja", "ko", "zh-Hans", "zh-Hant" }.Select(c => new object[] { c });

    [AvaloniaTheory]
    [MemberData(nameof(Cultures))]
    public async Task MinimumWindow_WidestSidebar_ShelfHeadingsStayWhole_InEveryLanguage(string culture)
    {
        Loc.Instance.SetCulture(culture);
        var home = await HomeWith(12, 30);
        // The page at the minimum window (780) beside the sidebar at its widest (360).
        var (win, view) = Show(home, 404, 2600);
        try
        {
            foreach (var row in view.GetVisualDescendants().OfType<HeadingRow>())
            {
                if (!row.IsEffectivelyVisible) continue;
                var title = (TextBlock)row.Children[0];
                var probe = new TextBlock
                {
                    Text = title.Text, FontSize = title.FontSize, FontWeight = title.FontWeight, FontFamily = title.FontFamily,
                };
                probe.Measure(Size.Infinity);
                var natural = probe.DesiredSize.Width;
                // Whole whenever a line can hold it (the headless font's glyphs are wider than
                // Inter's, so a very long title may still need the whole line here).
                if (natural <= row.Bounds.Width)
                    Assert.True(title.Bounds.Width >= natural - 0.5, $"{culture}: \"{title.Text}\" {title.Bounds.Width:0} of {natural:0} (drop {row.Drop})");
                else
                    Assert.Equal(2, row.Drop);

                // Nothing overlaps the title, and every control stays on the page.
                var titleRect = new Rect(title.TranslatePoint(default, view)!.Value, title.Bounds.Size);
                foreach (var b in row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    var r = new Rect(b.TranslatePoint(default, view)!.Value, b.Bounds.Size);
                    Assert.False(r.Intersects(titleRect), $"{culture}: {b.Name} over \"{title.Text}\"");
                    Assert.True(r.Right <= 404 + 0.5 && r.X >= -0.5, $"{culture}: {b.Name} at {r}");
                }
            }
        }
        finally { win.Close(); home.Dispose(); }
    }
}
