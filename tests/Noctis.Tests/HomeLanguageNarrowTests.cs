using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Home design E follow-ups (12-18): a live language switch re-words every Home text without a
/// rebuild, and the Most Played list holds at the app's minimum window width.
/// </summary>
[Collection("Localization")] // Loc.Instance is process-wide
public class HomeLanguageNarrowTests : IDisposable
{
    public HomeLanguageNarrowTests() => Loc.Instance.SetCulture("en");
    public void Dispose() => Loc.Instance.SetCulture("en");

    private static Album AddAlbum(FakeLibraryService lib, string name, DateTime added, int tracks = 1, string artist = "A")
    {
        var album = new Album { Id = Guid.NewGuid(), Name = name, Artist = artist, Year = 2020 };
        for (var i = 0; i < tracks; i++)
        {
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = $"{name} {i + 1}", Artist = artist, AlbumArtist = artist, Album = name,
                AlbumId = album.Id, TrackNumber = i + 1, Duration = TimeSpan.FromSeconds(180),
                FilePath = $"C:/m/{name}/{i + 1}.mp3", DateAdded = added,
            };
            album.Tracks.Add(t);
            lib.TrackList.Add(t);
        }
        ((List<Album>)lib.Albums).Add(album);
        return album;
    }

    private static (HomeViewModel Home, FakeLibraryService Lib, FakeHistoryLog Log) Build()
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var settings = new SettingsViewModel(persistence, lib, new FakeHistoryLog());
        var log = new FakeHistoryLog();
        var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log, settings: settings);
        return (home, lib, log);
    }

    private static string Text(TextBlock t) =>
        t.Text ?? string.Concat(t.Inlines?.OfType<Run>().Select(r => r.Text) ?? Array.Empty<string>());

    [AvaloniaFact]
    public async Task LiveLanguageSwitch_RewordsCardsShelvesAndMenus_WithoutARebuild()
    {
        TestStyles.Ensure();
        var (home, lib, log) = Build();
        for (var i = 0; i < 6; i++)
        {
            var a = AddAlbum(lib, $"Album {i}", DateTime.UtcNow.AddDays(-i * 10), 2, artist: $"Artist {i}");
            a.Tracks[0].PlayCount = 40 - i;
            a.Tracks[0].IsFavorite = i < 2;
            a.Tracks[0].FavoritedAt = DateTime.UtcNow.AddDays(-i);
            log.RecordPlay(a.Tracks[0]);
            log.RecordPlay(a.Tracks[0]);
        }
        await home.RefreshAsync();

        var view = new HomeView { DataContext = home };
        var win = new Window { Width = 1920, Height = 1600, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            // Every bound text on the page that a language switch has to change.
            string[] Snapshot()
            {
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var pill = view.FindControl<Button>("MostPlayedCountPill")!;
                var plays = view.FindControl<ItemsControl>("MostPlayedList")!.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.Classes.Contains("chart-plays") && t.IsEffectivelyVisible)
                    .Select(Text).First();
                var artistLine = view.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("home-artist-tile"))
                    .GetVisualDescendants().OfType<TextBlock>().Last();
                var menuName = view.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("home-section-menu") && b.DataContext == home.MostPlayedSection);
                return new[]
                {
                    home.WeekCaption, home.WeekLine, home.NewestLine, home.TopArtistLine, home.FavoritesLine,
                    home.MostPlayedSection.HideLabel, Avalonia.Automation.AutomationProperties.GetName(menuName) ?? "",
                    home.TimeRotationSection.Title, home.TimeRotationTitle,
                    Text(pill.GetVisualDescendants().OfType<TextBlock>().First()), plays, Text(artistLine),
                };
            }

            var english = Snapshot();
            Assert.Equal("Most Played This Week", english[0], ignoreCase: true);
            Assert.EndsWith("plays this week", english[1]);
            Assert.Contains("added", english[2]);
            Assert.EndsWith("plays", english[10]);
            Assert.EndsWith("plays", english[11]);
            Assert.EndsWith("rotation", english[8]);

            // No rebuild: the shelves' rows and the cards' albums stay as they are.
            var events = 0;
            NotifyCollectionChangedEventHandler count = (_, _) => events++;
            home.TopSongRows.CollectionChanged += count;
            home.LastPlayedRows.CollectionChanged += count;
            home.TopArtists.CollectionChanged += count;
            var week = home.WeekAlbum;
            var newest = home.NewestAlbum;

            Loc.Instance.SetCulture("de");
            var german = Snapshot();

            Assert.Equal(0, events);
            Assert.Same(week, home.WeekAlbum);
            Assert.Same(newest, home.NewestAlbum);
            for (var i = 0; i < english.Length; i++)
                Assert.True(english[i] != german[i], $"text {i} kept its English: \"{german[i]}\"");
            Assert.Equal(Loc.T("Home.MostPlayedThisWeek"), german[0]);
            Assert.Contains(Loc.Plural("Home.PlaysThisWeek", 2), german[1]);
            Assert.Equal(string.Format(Loc.Instance.Culture, Loc.T("Home.HideSection"), Loc.T("Home.MostPlayed")), german[5]);
            Assert.Equal(german[5], home.MostPlayedSection.HideLabel);
            Assert.StartsWith(Loc.T("Home.ShowCount"), german[9]);
            Assert.Equal(Loc.T(HomeRowsBuilder.DaypartKey(DateTime.Now.Hour)), german[8]);
        }
        finally
        {
            win.Close();
            home.Dispose();
        }
    }

    [AvaloniaFact]
    public void LiveLanguageSwitch_RewordsTheLastFmDiscoverReasons()
    {
        var (home, _, _) = Build();
        try
        {
            var item = new LastFmDiscoverItem("Bandit", null, LastFmDiscoverReason.SimilarTo, new[] { "Juice WRLD" }, "https://www.last.fm/music/x");
            home.LastFmDiscover.ReplaceAll(new[] { new LastFmDiscoverRow(item) });
            var english = home.LastFmDiscover[0].Detail;

            Loc.Instance.SetCulture("de");

            Assert.Same(item, home.LastFmDiscover[0].Item);
            Assert.Equal(Loc.T("Home.LastFm.SimilarTo", "Juice WRLD"), home.LastFmDiscover[0].Detail);
            Assert.NotEqual(english, home.LastFmDiscover[0].Detail);
        }
        finally { home.Dispose(); }
    }

    // ── The minimum window (MainWindow MinWidth 780): the page is 780 less the sidebar, 76 for
    // the rail, 236 for the sidebar open at its default 220, 376 at its widest (360). ──

    [Theory]
    [InlineData(704, 1, true)]
    [InlineData(544, 1, true)]
    [InlineData(404, 1, true)]
    [InlineData(300, 1, false)]
    [InlineData(1100, 2, true)]
    [InlineData(1280, 3, true)]
    [InlineData(1920, 3, true)]
    public void MostPlayed_TakesFewerColumns_ThenDropsThePlays_OnANarrowPage(double width, int columns, bool plays)
    {
        var m = new HomeShelfMetrics(width);
        Assert.Equal(columns, m.ChartColumnsInView);
        Assert.Equal(plays, m.ChartShowsPlays);
        // The columns in view fill the page between its margins.
        Assert.InRange(columns * m.ChartColumn + (columns - 1) * m.Gap, m.Content - columns, m.Content + 0.5);
        // The title keeps its room whatever steps out (album, then length, then plays).
        var cells = HomeShelfMetrics.ChartFixedCells + (m.ChartShowsPlays ? HomeShelfMetrics.ChartPlaysCell : 0)
                    + (m.ChartShowsLength ? 56 : 0) + (m.ChartShowsAlbum ? 12 + m.ChartAlbumWidth : 0);
        Assert.True(m.ChartColumn - cells >= Math.Min(HomeShelfMetrics.ChartTitleMin, m.ChartColumn - HomeShelfMetrics.ChartFixedCells),
            $"{width}: title {m.ChartColumn - cells}");
        // Album steps out first, then the length, then the plays.
        if (m.ChartShowsAlbum) Assert.True(m.ChartShowsLength);
        if (m.ChartShowsLength) Assert.True(m.ChartShowsPlays);
        Assert.Equal(width is 704 or 544 or 1100 or 1920, m.ChartShowsLength);
        Assert.Equal(width is 704 or 1920, m.ChartShowsAlbum);
    }

    [AvaloniaTheory]
    [InlineData(704)]
    [InlineData(544)]
    [InlineData(404)]
    public async Task MinimumWindow_MostPlayedKeepsTitleAndArtist_AndThePageHolds(double width)
    {
        TestStyles.Ensure();
        var (home, lib, log) = Build();
        for (var i = 0; i < 30; i++)
        {
            var a = AddAlbum(lib, $"A rather long album title number {i:00}", DateTime.UtcNow.AddDays(-i), artist: $"Somebody With A Long Name {i:00}");
            a.Tracks[0].PlayCount = 1000 - i;
            a.Tracks[0].IsFavorite = i < 3;
            log.RecordPlay(a.Tracks[0]);
        }
        await home.RefreshAsync();
        var view = new HomeView { DataContext = home };
        var win = new Window { Width = width, Height = 2600, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(width, home.Shelf.PageWidth, 20.0);
            var list = view.FindControl<ItemsControl>("MostPlayedList")!;
            var rows = list.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("home-chart-row")).ToList();
            Assert.NotEmpty(rows);
            foreach (var row in rows.Take(4))
            {
                Assert.Equal(home.Shelf.ChartColumn, row.Bounds.Width, 1.0);
                var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("chart-title"));
                var artist = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("chart-artist"));
                // The title's cell (the title, and the heart beside it on a favourite): the rest of
                // the row beside the count, which is never cut (12-18). With Inter (NOCTIS_TEST_SKIA=1)
                // that keeps 100; the headless stub font is about twice as wide, so less there.
                var titleCell = title.GetVisualParent<Grid>()!;
                var (cellMin, textMin) = HeadlessTestApp.RealRendering ? (100, 60) : (60, 40);
                Assert.True(titleCell.Bounds.Width >= cellMin, $"{width}: title {titleCell.Bounds.Width}");
                Assert.True(title.Bounds.Width >= textMin, $"{width}: title text {title.Bounds.Width}");
                Assert.True(artist.Bounds.Width >= cellMin, $"{width}: artist {artist.Bounds.Width}");
                // The title and artist end inside their column (trimmed, not cut off by the
                // next column). The fixed cells' own text depends on the font: the headless
                // stub's glyphs are wider than Inter's, so they are left to the Skia renders.
                foreach (var t in new[] { title, artist })
                {
                    var right = t.TranslatePoint(new Point(t.Bounds.Width, 0), row)!.Value.X;
                    Assert.True(right <= row.Bounds.Width + 0.5, $"{width}: \"{t.Text}\" ends at {right} of {row.Bounds.Width}");
                }
                var plays = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("chart-plays"));
                Assert.Equal(home.Shelf.ChartShowsPlays, plays.Any(t => t.IsEffectivelyVisible));
                Assert.DoesNotContain(plays, t => t.IsEffectivelyVisible && t.TextLayout.TextLines.Any(l => l.HasCollapsed));
            }

            // The heading's Show pill, arrows and menu stay on the page, and the arrows page by whole columns.
            var pill = view.FindControl<Button>("MostPlayedCountPill")!;
            var next = view.FindControl<Button>("MostPlayedNext")!;
            var back = view.FindControl<Button>("MostPlayedBack")!;
            foreach (var b in new[] { pill, next, back })
            {
                Assert.True(b.IsEffectivelyVisible);
                var right = b.TranslatePoint(new Point(b.Bounds.Width, 0), view)!.Value.X;
                Assert.True(right <= width, $"{b.Name} ends at {right}");
            }
            var heading = view.FindControl<StackPanel>("MostPlayedPanel")!.Children.OfType<Noctis.Controls.HeadingRow>().First()
                .Children.OfType<TextBlock>().First();
            Assert.True(heading.Bounds.Width >= 60, $"{width}: heading {heading.Bounds.Width}");
            Assert.True(next.IsEnabled);
            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await HomeFeedback1218Tests.Frames(() => false, 800); // the arrows glide (owner 12-18)
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var shelf = view.FindControl<ScrollViewer>("MostPlayedShelf")!;
            var stride = home.Shelf.ChartColumn + home.Shelf.Gap;
            Assert.Equal(home.Shelf.ChartColumnsInView * stride, shelf.Offset.X, 1.0);
            Assert.True(back.IsEnabled);

            // The Highlights cards keep their text inside the card.
            foreach (var cardName in new[] { "ContinueCard", "WeekCard", "NewestCard", "TopArtistCard", "FavoritesCard" })
            {
                var card = view.FindControl<Panel>(cardName)!;
                Assert.True(card.IsVisible, cardName);
                foreach (var t in card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && (t.Classes.Contains("hl-line") || t.Classes.Contains("hl-title"))))
                {
                    var right = t.TranslatePoint(new Point(t.Bounds.Width, 0), card)!.Value.X;
                    Assert.True(right <= card.Bounds.Width, $"{cardName}: \"{t.Text}\" ends at {right} of {card.Bounds.Width}");
                }
            }
        }
        finally
        {
            win.Close();
            home.Dispose();
        }
    }

    /// <summary>
    /// 12-18: Russian at the minimum window cut "41 прослушиваний" with "…" in Most Played (its cell
    /// was capped so the title kept 110) and under the Top Artists portraits (one line on a 110 px
    /// tile). In every language, at the narrowest page and wider, no play count is cut: the Most
    /// Played cell is as wide as its longest text and the title shortens instead; the portraits'
    /// line takes a second line. (Under the headless stub font, wider than Inter, as a margin; the
    /// Skia renders show the real font.)
    /// </summary>
    [AvaloniaTheory]
    [InlineData(404.0)]
    [InlineData(544.0)]
    [InlineData(1280.0)]
    public async Task EveryLanguage_NoPlayCountIsCut(double width)
    {
        TestStyles.Ensure();
        var (home, lib, log) = Build();
        for (var i = 0; i < 12; i++)
        {
            var a = AddAlbum(lib, $"A rather long album title number {i:00}", DateTime.UtcNow.AddDays(-i), artist: $"Somebody With A Long Name {i:00}");
            a.Tracks[0].PlayCount = i == 0 ? 41 : 1000 - i;
            log.RecordPlay(a.Tracks[0]);
        }
        await home.RefreshAsync();
        var view = new HomeView { DataContext = home };
        var win = new Window { Width = width, Height = 2600, Content = view };
        win.Show();
        try
        {
            foreach (var culture in Loc.KnownCultures)
            {
                Loc.Instance.SetCulture(culture);
                Dispatcher.UIThread.RunJobs();
                win.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var counts = view.FindControl<ItemsControl>("MostPlayedList")!.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.Classes.Contains("chart-plays") && t.IsEffectivelyVisible).ToList();
                Assert.Equal(home.Shelf.ChartShowsPlays, counts.Count > 0);
                var portraits = view.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.Classes.Contains("artist-plays") && t.IsEffectivelyVisible).ToList();
                Assert.NotEmpty(portraits);
                // The portraits' 110 px and the title's room are about the real font: under the
                // headless stub (glyphs about twice Inter's) only with NOCTIS_TEST_SKIA=1.
                foreach (var t in HeadlessTestApp.RealRendering ? counts.Concat(portraits) : counts)
                {
                    Assert.False(string.IsNullOrEmpty(t.Text), $"{culture} at {width}: an empty count");
                    Assert.False(t.TextLayout.TextLines.Any(l => l.HasCollapsed),
                        $"{culture} at {width}: \"{t.Text}\" cut to {t.Bounds.Width:0.#} px");
                }
                // Most Played keeps a title beside the count (it shortens with "…").
                if (HeadlessTestApp.RealRendering)
                    foreach (var row in view.FindControl<ItemsControl>("MostPlayedList")!.GetVisualDescendants().OfType<Button>()
                                 .Where(b => b.Classes.Contains("home-chart-row")).Take(4))
                    {
                        var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("chart-title"));
                        Assert.True(title.Bounds.Width >= 60, $"{culture} at {width}: title {title.Bounds.Width:0.#}");
                    }
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
            home.Dispose();
        }
    }

    [AvaloniaFact]
    public void Dispose_StopsFollowingTheLanguage()
    {
        var (home, _, _) = Build();
        var raised = 0;
        home.MostPlayedSection.PropertyChanged += (_, _) => raised++;
        home.Dispose();
        Loc.Instance.SetCulture("de");
        Assert.Equal(0, raised);
    }
}
