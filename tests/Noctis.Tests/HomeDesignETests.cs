using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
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
/// Home design E (owner 12-18): Highlights cards (Continue listening, Most played this week,
/// Recently added, Your top artist, Favorites), Last Played / Most Played / Top Artists shelves,
/// each section's ⌄ menu (Move up, Move down, Hide), and no Albums or New in Library rows.
/// </summary>
public class HomeDesignETests
{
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

    private sealed record Rig(HomeViewModel Home, SettingsViewModel Settings, FakeLibraryService Lib, FakeHistoryLog Log, PlayerViewModel Player);

    private static Rig Build()
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var settings = new SettingsViewModel(persistence, lib, new FakeHistoryLog());
        var log = new FakeHistoryLog();
        var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log, settings: settings);
        return new Rig(home, settings, lib, log, player);
    }

    // ── Section order and hidden list (pure) ──

    [Fact]
    public void SectionOrder_DropsUnknownKeys_AndPutsMissingOnesBackInPlace()
    {
        // A saved order naming sections Home no longer has (the old album rows) and missing two.
        var order = HomeSections.NormalizeOrder(new[] { "TopArtists", "Albums", "NewInLibrary", "MostPlayed", "TopArtists", "zz", "LastFm" });
        Assert.Equal(HomeSections.DefaultOrder.Count, order.Count);
        Assert.DoesNotContain("Albums", order);
        Assert.DoesNotContain("NewInLibrary", order);
        Assert.Equal(new[] { "Highlights", "LastPlayed", "TopArtists" }, order.Take(3));
        Assert.True(order.IndexOf("TopArtists") < order.IndexOf("MostPlayed"));
        Assert.True(order.IndexOf("MostPlayed") < order.IndexOf("LastFm"));
        Assert.Equal(HomeSections.DefaultOrder, HomeSections.NormalizeOrder(null));
        Assert.Equal(HomeSections.DefaultOrder, HomeSections.NormalizeOrder(Array.Empty<string>()));

        Assert.Equal(new[] { "MostPlayed", "LastFm" }, HomeSections.NormalizeHidden(new[] { "LastFm", "NewInLibrary", "MostPlayed", "MostPlayed" }));
    }

    [Fact]
    public void Move_StepsOverSectionsThePageDoesNotShow()
    {
        var order = HomeSections.DefaultOrder.ToList();
        var shown = new HashSet<string> { "Highlights", "MostPlayed", "TopArtists" }; // Last Played hidden or empty
        bool Shown(string k) => shown.Contains(k);

        var up = HomeSections.Move(order, "MostPlayed", -1, Shown);
        Assert.Equal(new[] { "MostPlayed", "Highlights", "LastPlayed" }, up.Take(3));
        Assert.False(HomeSections.CanMove(up, "MostPlayed", -1, Shown));
        Assert.True(HomeSections.CanMove(up, "MostPlayed", 1, Shown));
        Assert.False(HomeSections.CanMove(order, "TopArtists", 1, Shown)); // nothing shown below
        Assert.Equal(order, HomeSections.Move(order, "TopArtists", 1, Shown));
    }

    // ── Settings: the old Home options load cleanly; the new ones round-trip ──

    [AvaloniaFact]
    public async Task OldSettingsFile_WithTheRemovedHomeOptions_LoadsWithoutAGhost()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // What 1.8.0 wrote, plus a hand-edited order and hidden list that name the old rows.
            File.WriteAllText(Path.Combine(dir, "settings.json"), """
                {
                  "homeRecentAlbumsCount": 50,
                  "homeNewAlbumsCount": 20,
                  "homeNewAlbumsFirst": true,
                  "homeNewAlbumsExpanded": false,
                  "homeRecentlyPlayedExpanded": false,
                  "homeTopSongsExpanded": false,
                  "homeLastFmExpanded": false,
                  "homeSectionOrder": [ "NewInLibrary", "MostPlayed", "Albums" ],
                  "homeHiddenSections": [ "Albums", "NewInLibrary", "Rediscovered" ],
                  "homeMostPlayedCount": 13,
                  "homeShowHeavyRotation": false
                }
                """);
            var persistence = new PersistenceService(dir);
            var settings = new SettingsViewModel(persistence, new FakeLibraryService(), new FakeHistoryLog());
            await settings.LoadAsync();

            Assert.Equal(HomeSections.DefaultOrder.Count, settings.HomeSectionOrder.Count);
            Assert.Equal(HomeSections.NormalizeOrder(new[] { "MostPlayed" }), settings.HomeSectionOrder);
            Assert.DoesNotContain("Albums", settings.HomeSectionOrder);
            Assert.DoesNotContain("NewInLibrary", settings.HomeSectionOrder);
            Assert.Equal(new[] { "Rediscovered" }, settings.HomeHiddenSections);
            Assert.Equal(12, settings.HomeMostPlayedCount); // 13 snaps to 12
            Assert.False(settings.HomeShowHeavyRotation);

            // The Home page built on it shows no ghost entry, and every section has its menu.
            var lib = new FakeLibraryService();
            var persistence2 = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence2, new FakeAnimatedCoverService());
            var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence2, lib), settings: settings);
            Assert.Equal(settings.HomeSectionOrder, home.SectionOrder);
            Assert.All(home.SectionOrder, k => Assert.NotNull(home.Section(k)));
            Assert.True(home.RediscoveredSection.IsHidden);

            // The removed options themselves ride along untouched (GitHub #230: an older Noctis
            // sharing the data folder keeps its values); the lists this build writes name no
            // section Home no longer has.
            await settings.SaveAsync();
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "settings.json")));
            var root = saved.RootElement;
            string[] Strings(string name) => root.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.All(Strings("homeSectionOrder"), k => Assert.True(HomeSections.IsKnown(k), k)); // the default order saves as []
            Assert.Equal(settings.HomeSectionOrder, HomeSections.NormalizeOrder(Strings("homeSectionOrder")));
            Assert.Equal(new[] { "Rediscovered" }, Strings("homeHiddenSections"));
            Assert.Equal(12, root.GetProperty("homeMostPlayedCount").GetInt32());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ── Highlights cards ──

    /// <summary>Owner 12-18: the card shows no time line ("1:37 of 4:02") and no progress line;
    /// Resume still carries on from the saved place (the player bar's own toggle, no restart).</summary>
    [AvaloniaFact]
    public async Task ContinueCard_HasNoTimeline_AndResumeCarriesOnFromTheSavedPlace()
    {
        TestStyles.Ensure();
        var audio = new FakeAudioPlayer();
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(audio, lib, persistence, new FakeAnimatedCoverService());
        var log = new FakeHistoryLog();
        var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log);
        var album = AddAlbum(lib, "Respuesta - Single", DateTime.UtcNow);
        var song = album.Tracks[0];
        song.Duration = TimeSpan.FromSeconds(220);
        log.RecordPlay(song);
        await home.RefreshAsync();

        // Loaded and paused 1:52 in, as after a restart.
        player.Duration = TimeSpan.FromSeconds(220);
        player.Position = TimeSpan.FromSeconds(112);
        player.PositionFraction = 112.0 / 220;
        player.PositionText = "1:52";
        player.DurationText = "3:40";
        player.CurrentTrack = song;
        player.State = PlaybackState.Paused;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(song, home.ContinueTrack);

        var view = new HomeView { DataContext = home };
        var win = new Window { Width = 1600, Height = 1000, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var card = view.FindControl<Panel>("ContinueCard")!;
            Assert.True(card.IsEffectivelyVisible);
            Assert.Null(view.FindControl<Panel>("ContinueLine"));
            var texts = card.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
            Assert.DoesNotContain(texts, t => t.Contains("1:52") || t.Contains("3:40"));
            var resume = card.GetVisualDescendants().OfType<Button>().Single(b => b.Command == home.ResumeContinueCommand);
            Assert.Null(ToolTip.GetTip(resume));

            home.ResumeContinueCommand.Execute(null);
            Assert.Equal(PlaybackState.Playing, audio.State); // resumed where it was ...
            Assert.Empty(audio.PlayedPaths);                  // ... not reloaded from the start
            Assert.Empty(audio.Seeks);
            Assert.True(home.IsContinuePlaying);
        }
        finally
        {
            win.Close();
            home.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task MostPlayedCard_IsThisWeeksAlbum_ElseAllTime_ElseLeftOut()
    {
        var r = Build();
        var tattle = AddAlbum(r.Lib, "TattleTales", DateTime.UtcNow, 2, artist: "6ix9ine");
        var other = AddAlbum(r.Lib, "Other", DateTime.UtcNow);
        await r.Home.RefreshAsync();
        Assert.Null(r.Home.WeekAlbum); // nothing ever played: the card is left out
        Assert.False(r.Home.HasHighlights && r.Home.WeekAlbum != null);

        var now = DateTime.UtcNow;
        r.Log.Seed(tattle.Tracks[0], now.AddHours(-1));
        r.Log.Seed(tattle.Tracks[1], now.AddDays(-2));
        r.Log.Seed(tattle.Tracks[0], now.AddDays(-3));
        r.Log.EventList.Add(new PlayHistoryEvent { TrackId = other.Tracks[0].Id, PlayedAtUtc = now.AddDays(-1), Skipped = true }); // a skip is no play
        r.Log.Seed(other.Tracks[0], now.AddDays(-1));
        r.Log.Seed(other.Tracks[0], now.AddDays(-20)); // last month: not this week
        r.Log.Seed(other.Tracks[0], now.AddDays(-21));
        r.Log.EventList.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc)); // the log is oldest first
        await r.Home.RefreshHighlightsAsync();

        Assert.Same(tattle, r.Home.WeekAlbum);
        Assert.Equal("Most played this week", r.Home.WeekCaption);
        Assert.Equal("6ix9ine · 3 plays this week", r.Home.WeekLine);

        // A week without plays: the all-time most played album, and the caption says so.
        r.Log.EventList.Clear();
        r.Log.Seed(other.Tracks[0], now.AddDays(-30));
        other.Tracks[0].PlayCount = 9;
        tattle.Tracks[0].PlayCount = 2;
        await r.Home.RefreshHighlightsAsync();
        Assert.Same(other, r.Home.WeekAlbum);
        Assert.Equal("Your most played", r.Home.WeekCaption);
        Assert.Equal("A · 9 plays", r.Home.WeekLine);
    }

    [Fact]
    public void NewestAlbum_ByDateAdded_PlayedOrNot_StableOnTies()
    {
        var lib = new FakeLibraryService();
        var now = DateTime.UtcNow;
        Assert.Null(HomeRowsBuilder.NewestAlbum(lib.Albums));
        var old = AddAlbum(lib, "Old", now.AddDays(-30));
        old.Tracks[0].PlayCount = 50; // played or not makes no difference
        AddAlbum(lib, "Mid", now.AddDays(-3));
        ((List<Album>)lib.Albums).Add(new Album { Id = Guid.NewGuid(), Name = "Empty" });
        Assert.Equal("Mid", HomeRowsBuilder.NewestAlbum(lib.Albums)!.Value.Album.Name);

        // One new song on an old album makes the album new (the Albums page's Date Added sort).
        var refreshed = AddAlbum(lib, "Refreshed", now.AddDays(-90), tracks: 2);
        refreshed.Tracks[1].DateAdded = now.AddDays(-1);
        Assert.Equal("Refreshed", HomeRowsBuilder.NewestAlbum(lib.Albums)!.Value.Album.Name);

        // Same instant (one folder scan): name order.
        AddAlbum(lib, "B tie", now);
        AddAlbum(lib, "a tie", now);
        var newest = HomeRowsBuilder.NewestAlbum(lib.Albums)!.Value;
        Assert.Equal("a tie", newest.Album.Name);
        Assert.Equal(now, newest.Added);
    }

    [Fact]
    public void AddedText_TodayYesterdayDaysThenTheDate()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Local);
        string At(DateTime local) => HomeViewModel.AddedText(local.ToUniversalTime(), now);
        Assert.Equal("added today", At(now.AddHours(-3)));
        Assert.Equal("added yesterday", At(now.AddDays(-1)));
        Assert.Equal("added 3 days ago", At(now.AddDays(-3)));
        Assert.Equal("added Dec 2", At(new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Local)));
        Assert.StartsWith("added ", At(new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Local)));
        Assert.Contains("2025", At(new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Local)));
        Assert.Equal(string.Empty, HomeViewModel.AddedText(default, now));
    }

    [AvaloniaFact]
    public async Task RecentlyAddedCard_TheNewestAlbum_AndItsLine()
    {
        var r = Build();
        AddAlbum(r.Lib, "Older", DateTime.UtcNow.AddDays(-40));
        var iceman = AddAlbum(r.Lib, "ICEMAN", DateTime.UtcNow.AddMinutes(-5), artist: "Drake");
        await r.Home.RefreshAsync();

        Assert.Same(iceman, r.Home.NewestAlbum);
        Assert.Equal("Drake · 2020 · added today", r.Home.NewestLine);
        Album? opened = null;
        r.Home.AlbumOpened += (_, a) => opened = a;
        r.Home.OpenNewestAlbumCommand.Execute(null);
        Assert.Same(iceman, opened);
    }

    [AvaloniaFact]
    public async Task TopArtistCard_FirstThreeArtists_PlaysAndSongs()
    {
        var r = Build();
        var a = AddAlbum(r.Lib, "A1", DateTime.UtcNow, 3, artist: "6ix9ine");
        a.Tracks[0].PlayCount = 400; a.Tracks[1].PlayCount = 12; // the third song never played still counts as a song
        AddAlbum(r.Lib, "B1", DateTime.UtcNow, artist: "Bad Bunny").Tracks[0].PlayCount = 287;
        AddAlbum(r.Lib, "C1", DateTime.UtcNow, artist: "Juice WRLD").Tracks[0].PlayCount = 251;
        AddAlbum(r.Lib, "D1", DateTime.UtcNow, artist: "Unplayed");
        await r.Home.RefreshAsync();

        Assert.Equal("6ix9ine", r.Home.TopArtist!.Name);
        Assert.Equal("Bad Bunny", r.Home.TopArtistSecond!.Name);
        Assert.Equal("Juice WRLD", r.Home.TopArtistThird!.Name);
        Assert.Equal("412 plays · 3 songs", r.Home.TopArtistLine);
        Assert.Equal(new[] { "6ix9ine", "Bad Bunny", "Juice WRLD" }, r.Home.TopArtists.Select(x => x.Name));
        Assert.Equal(412, r.Home.TopArtistStats["6ix9ine"].Plays);
    }

    [AvaloniaFact]
    public async Task FavoritesCard_LeftOutWithoutFavorites_ElseCountNewestAndMosaic()
    {
        var r = Build();
        var album = AddAlbum(r.Lib, "Mean It - Single", DateTime.UtcNow, 3);
        await r.Home.RefreshAsync();
        Assert.False(r.Home.HasFavorites);

        album.Tracks[0].IsFavorite = true;
        album.Tracks[0].FavoritedAt = DateTime.UtcNow.AddDays(-2);
        album.Tracks[2].IsFavorite = true;
        album.Tracks[2].FavoritedAt = DateTime.UtcNow;
        album.Tracks[2].AlbumArtworkPath = "C:/art/a.jpg";
        album.Tracks[0].AlbumArtworkPath = "C:/art/b.jpg";
        await r.Home.RefreshHighlightsAsync();

        Assert.True(r.Home.HasFavorites);
        Assert.Equal("2 songs · newest is Mean It - Single 3", r.Home.FavoritesLine);
        // Two covers, newest favourite's first, taking turns to fill the six cells.
        Assert.Equal(new[] { "C:/art/a.jpg", "C:/art/b.jpg", "C:/art/a.jpg", "C:/art/b.jpg", "C:/art/a.jpg", "C:/art/b.jpg" }, r.Home.FavoriteCovers);
        var opened = 0;
        r.Home.FavoritesOpened += (_, _) => opened++;
        r.Home.OpenFavoritesCommand.Execute(null);
        Assert.Equal(1, opened);

        Assert.Equal(new string?[] { null, null, null, null, null, null }, HomeViewModel.MosaicCovers(new[] { new Track() }));
    }

    [AvaloniaFact]
    public async Task Highlights_StayOffTheNothingPlayedPage()
    {
        var r = Build();
        AddAlbum(r.Lib, "Unplayed", DateTime.UtcNow);
        await r.Home.RefreshAsync();

        Assert.True(r.Home.ShowNothingPlayed);
        Assert.NotNull(r.Home.NewestAlbum); // the card has its album ...
        Assert.False(r.Home.HighlightsSection.IsShown); // ... but the prompt owns the page
    }

    // ── Section menu ──

    [AvaloniaFact]
    public async Task Hide_LeavesHome_UntilSettingsShowsItAgain_AndResetBringsItBack()
    {
        var r = Build();
        var album = AddAlbum(r.Lib, "P", DateTime.UtcNow, 2);
        album.Tracks[0].PlayCount = 3;
        r.Log.RecordPlay(album.Tracks[0]);
        await r.Home.RefreshAsync();
        Assert.True(r.Home.MostPlayedSection.IsShown);

        r.Home.MostPlayedSection.HideCommand.Execute(null);
        Assert.False(r.Home.MostPlayedSection.IsShown);
        Assert.Equal(new[] { "MostPlayed" }, r.Settings.HomeHiddenSections);
        Assert.True(r.Settings.HasHiddenHomeSections);
        Assert.Equal("Hide Most Played", r.Home.MostPlayedSection.HideLabel);
        Assert.Equal("Most Played options", r.Home.MostPlayedSection.OptionsName);

        r.Settings.ShowHiddenHomeSectionsCommand.Execute(null);
        Assert.True(r.Home.MostPlayedSection.IsShown);
        Assert.False(r.Settings.HasHiddenHomeSections);

        r.Home.MostPlayedSection.HideCommand.Execute(null);
        r.Settings.ResetSettingsToDefaults(new AppSettings());
        Assert.True(r.Home.MostPlayedSection.IsShown);
        Assert.Equal(HomeSections.DefaultOrder, r.Home.SectionOrder);
    }

    [AvaloniaFact]
    public async Task MoveUpAndDown_ReorderThePage_AndAreOffAtTheEnds()
    {
        TestStyles.Ensure();
        var r = Build();
        var album = AddAlbum(r.Lib, "P", DateTime.UtcNow, 2);
        album.Tracks[0].PlayCount = 3;
        r.Log.RecordPlay(album.Tracks[0]);
        await r.Home.RefreshAsync();
        var view = new HomeView { DataContext = r.Home };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var page = view.FindControl<StackPanel>("SectionsPanel")!;
            string[] Shown() => page.Children.Where(c => c.IsVisible).Select(c => (string)c.Tag!).ToArray();
            Assert.Equal(new[] { "Highlights", "LastPlayed", "MostPlayed", "TopArtists" }, Shown());
            Assert.False(r.Home.HighlightsSection.CanMoveUp);
            Assert.True(r.Home.HighlightsSection.CanMoveDown);
            Assert.False(r.Home.TopArtistsSection.CanMoveDown);

            r.Home.TopArtistsSection.MoveUpCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "Highlights", "LastPlayed", "TopArtists", "MostPlayed" }, Shown());
            Assert.Equal("TopArtists", r.Settings.HomeSectionOrder[2]);

            r.Home.HighlightsSection.MoveDownCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "LastPlayed", "Highlights", "TopArtists", "MostPlayed" }, Shown());

            // Each heading's ⌄ button carries the three items, bound to its own section.
            var menus = view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("home-section-menu")).ToList();
            Assert.Equal(HomeSections.DefaultOrder.Count, menus.Count);
            var mostPlayedMenu = menus.Single(b => b.DataContext == r.Home.MostPlayedSection);
            var flyout = (MenuFlyout)mostPlayedMenu.Flyout!;
            flyout.ShowAt(mostPlayedMenu);
            Dispatcher.UIThread.RunJobs();
            var items = flyout.Items.OfType<MenuItem>().ToList();
            Assert.Equal(3, items.Count);
            Assert.True(items[0].IsEnabled);
            Assert.False(items[1].IsEnabled); // last on the page
            Assert.Equal("Hide Most Played", items[2].Header);
            Assert.Same(r.Home.MostPlayedSection.HideCommand, items[2].Command);
            flyout.Hide();
        }
        finally { win.Close(); }
    }

    // ── Shelves: caps, sizes, arrows; Most Played paging and Show 12 / 24 ──

    [Theory]
    [InlineData(1280, 4, 20, 32)]
    [InlineData(1680, 5, 24, 32)]
    [InlineData(2560, 6, 24, 40)]
    public void ShelfMetrics_FollowTheMockup(double width, int columns, double gap, double pad)
    {
        var m = new HomeShelfMetrics(width);
        Assert.Equal(columns, m.Columns);
        Assert.Equal(gap, m.Gap);
        Assert.Equal(pad, m.Pad);
        // n covers and a third of the next fill the page between its margins.
        // (Whole pixels: each cover may lose under one to the floor.)
        Assert.InRange(columns * (m.SquareTile + gap) + 0.35 * m.SquareTile, m.Content - (columns + 1), m.Content + 0.5);
        Assert.InRange((columns + 1) * (m.ArtistTile + gap) + 0.35 * m.ArtistTile, m.Content - (columns + 2), m.Content + 0.5);
        Assert.True(m.CardWidth >= 300);
        Assert.Equal(Math.Round(m.CardWidth * 4 / 3), m.CardHeight);
        // Three Most Played columns to a view.
        Assert.InRange(3 * m.ChartColumn + 2 * gap, m.Content - 3, m.Content + 0.5);
        Assert.Equal(width >= 1700, m.ChartShowsAlbum);
        Assert.Equal(width >= 1500, m.ChartShowsLength);
    }

    [AvaloniaFact]
    public async Task Shelves_AreCapped()
    {
        var r = Build();
        for (var i = 0; i < 20; i++)
        {
            var a = AddAlbum(r.Lib, $"S{i:00}", DateTime.UtcNow, artist: $"Artist {i:00}");
            a.Tracks[0].PlayCount = 100 - i;
            r.Log.RecordPlay(a.Tracks[0]);
        }
        await r.Home.RefreshAsync();

        Assert.Equal(HomeViewModel.MaxLastPlayed, r.Home.LastPlayedRows.Count);
        Assert.Equal(12, HomeViewModel.MaxLastPlayed);
        Assert.Equal("S19 1", r.Home.LastPlayedRows[0].Track.Title); // newest first
        Assert.Equal(HomeViewModel.MaxTopArtists, r.Home.TopArtists.Count);
        Assert.Equal(12, r.Home.TopSongRows.Count); // Show 12 by default
    }

    [AvaloniaFact]
    public async Task MostPlayed_ShowPill_Sets12Or24_AndTheColumnsHoldFourRows()
    {
        TestStyles.Ensure();
        var r = Build();
        for (var i = 0; i < 30; i++)
        {
            var a = AddAlbum(r.Lib, $"M{i:00}", DateTime.UtcNow);
            a.Tracks[0].PlayCount = 100 - i;
        }
        r.Log.RecordPlay(r.Lib.TrackList[0]);
        await r.Home.RefreshAsync();
        var view = new HomeView { DataContext = r.Home };
        var win = new Window { Width = 1400, Height = 1200, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var pill = view.FindControl<Button>("MostPlayedCountPill")!;
            var menu = (MenuFlyout)pill.Flyout!;
            menu.ShowAt(pill);
            Dispatcher.UIThread.RunJobs();
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new object?[] { "12", "24" }, items.Select(i => i.CommandParameter));
            Assert.True(items[0].Classes.Contains("current"));
            items[1].Command!.Execute(items[1].CommandParameter);
            menu.Hide();
            Assert.Equal(24, r.Settings.HomeMostPlayedCount);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(24, r.Home.TopSongRows.Count);
            Assert.Equal(24, r.Home.MostPlayedCount);
            win.UpdateLayout();

            // Four rows to a column: rank 5 starts the second column, at the top.
            var list = view.FindControl<ItemsControl>("MostPlayedList")!;
            var rows = list.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("home-chart-row"))
                .ToDictionary(b => ((TopSongRow)b.DataContext!).Rank);
            Point At(int rank) => rows[rank].TranslatePoint(default, list)!.Value;
            Assert.Equal(At(1).X, At(4).X, 1.0);
            Assert.True(At(5).X > At(4).X + r.Home.Shelf.ChartColumn - 1);
            Assert.Equal(At(1).Y, At(5).Y, 1.0);
            Assert.Equal(r.Home.Shelf.ChartColumn, rows[1].Bounds.Width, 1.0);

            // Six columns, three in view: the arrows page by whole columns.
            var shelf = view.FindControl<ScrollViewer>("MostPlayedShelf")!;
            var back = view.FindControl<Button>("MostPlayedBack")!;
            var next = view.FindControl<Button>("MostPlayedNext")!;
            Assert.True(next.IsVisible && next.IsEnabled);
            Assert.False(back.IsEnabled);
            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await HomeFeedback1218Tests.Frames(() => false, 800); // the arrows glide (owner 12-18)
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var stride = r.Home.Shelf.ChartColumn + r.Home.Shelf.Gap;
            Assert.Equal(0, shelf.Offset.X % stride, 1.0);
            Assert.True(shelf.Offset.X >= stride);
            Assert.True(back.IsEnabled);

            r.Home.SetMostPlayedCountCommand.Execute("12");
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(12, r.Home.TopSongRows.Count);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task ShelfArrows_HiddenWhenTheShelfFits_ElseOffAtTheStart()
    {
        TestStyles.Ensure();
        var r = Build();
        for (var i = 0; i < 2; i++) r.Log.RecordPlay(AddAlbum(r.Lib, $"L{i}", DateTime.UtcNow).Tracks[0]);
        await r.Home.RefreshAsync();
        var view = new HomeView { DataContext = r.Home };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.False(view.FindControl<Button>("LastPlayedNext")!.IsVisible); // two covers fit

            for (var i = 2; i < 12; i++) r.Log.RecordPlay(AddAlbum(r.Lib, $"L{i}", DateTime.UtcNow).Tracks[0]);
            r.Home.MarkDirty();
            await r.Home.RefreshAsync();
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var back = view.FindControl<Button>("LastPlayedBack")!;
            var next = view.FindControl<Button>("LastPlayedNext")!;
            Assert.True(next.IsVisible);
            Assert.True(next.IsEnabled);
            Assert.False(back.IsEnabled);

            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await HomeFeedback1218Tests.Frames(() => false, 800); // the arrows glide (owner 12-18)
            win.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var shelf = view.FindControl<ScrollViewer>("LastPlayedShelf")!;
            var stride = r.Home.Shelf.SquareTile + r.Home.Shelf.Gap;
            Assert.True(shelf.Offset.X > 0);
            // Whole covers: lands on a cover's left edge, or the shelf's end.
            var max = shelf.Extent.Width - shelf.Viewport.Width;
            Assert.True(Math.Abs(shelf.Offset.X % stride) < 1 || Math.Abs(shelf.Offset.X - max) < 1, $"offset {shelf.Offset.X}");
            Assert.True(back.IsEnabled);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Page_HasNoAlbumRows_AndTheCardsAreNamed()
    {
        TestStyles.Ensure();
        var r = Build();
        var album = AddAlbum(r.Lib, "TattleTales", DateTime.UtcNow, 2);
        album.Tracks[0].PlayCount = 5;
        album.Tracks[0].IsFavorite = true;
        r.Log.RecordPlay(album.Tracks[0]);
        await r.Home.RefreshAsync();
        var view = new HomeView { DataContext = r.Home };
        var win = new Window { Width = 1920, Height = 1200, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            foreach (var gone in new[] { "RecentAlbumsSection", "NewInLibrarySection", "AlbumsRow", "NewInLibraryRow", "AlbumsMasonry" })
                Assert.Null(view.FindControl<Control>(gone));
            var keys = view.FindControl<StackPanel>("SectionsPanel")!.Children.Select(c => (string)c.Tag!).ToList();
            Assert.Equal(HomeSections.DefaultOrder, keys);

            foreach (var (card, name) in new[] { ("WeekCardButton", "TattleTales"), ("NewestCardButton", "TattleTales"), ("FavoritesCardButton", Loc.T("Nav.Favorites")) })
            {
                var button = view.FindControl<Button>(card)!;
                Assert.True(button.IsEffectivelyVisible, card);
                Assert.Equal(name, Avalonia.Automation.AutomationProperties.GetName(button));
            }
        }
        finally { win.Close(); }
    }
}

/// <summary>The app's icons and styles on the headless application, once.</summary>
internal static class TestStyles
{
    public static void Ensure()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml")
        });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml")
        });
    }
}
