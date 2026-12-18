using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Explicit only: real Skia renders of Home design E (owner 12-18) with a seeded library, to
/// compare with the mockup. Runs when NOCTIS_TEST_SKIA=1, NOCTIS_HOME_SHOTS_DIR names the
/// output folder and NOCTIS_HOME_SHOTS_ART the mockup's img folder (its covers and portraits).
/// </summary>
public class HomeDesignEShotsTests
{
    private readonly ITestOutputHelper _o;
    public HomeDesignEShotsTests(ITestOutputHelper o) => _o = o;

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Shots_HomeDesignE()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_DIR");
        var art = Environment.GetEnvironmentVariable("NOCTIS_HOME_SHOTS_ART");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(art)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        string Img(string name) => Path.Combine(art, name);

        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        try
        {
            app.SetAccent("#E5484D");
            app.SetTheme(Noctis.App.ThemeGray);

            var lib = new FakeLibraryService();
            var log = new FakeHistoryLog();
            var now = DateTime.UtcNow;
            Track Add(string title, string artist, string album, string cover, int plays, bool e = false, int seconds = 200, double addedDaysAgo = 60)
            {
                var existing = lib.Albums.FirstOrDefault(a => a.Name == album);
                var albumId = existing?.Id ?? Guid.NewGuid();
                var t = new Track
                {
                    Id = Guid.NewGuid(), Title = title, Artist = artist, AlbumArtist = artist.Split(',')[0].Trim(), Album = album,
                    AlbumId = albumId, Duration = TimeSpan.FromSeconds(seconds), PlayCount = plays, IsExplicit = e,
                    AlbumArtworkPath = Img(cover), FilePath = $"C:/m/{album}/{title}.mp3", DateAdded = now.AddDays(-addedDaysAgo),
                    TrackNumber = (existing?.Tracks.Count ?? 0) + 1, Year = 2020,
                };
                if (existing == null)
                {
                    existing = new Album { Id = albumId, Name = album, Artist = t.AlbumArtist, Year = 2020, ArtworkPath = Img(cover) };
                    ((List<Album>)lib.Albums).Add(existing);
                }
                existing.Tracks.Add(t);
                lib.TrackList.Add(t);
                return t;
            }

            var respuesta = Add("Respuesta", "6ix9ine, Lenier", "Respuesta - Single", "cv_respuesta.jpg", 1, true, 220);
            var tattle = new[]
            {
                Add("GOOBA", "6ix9ine", "TattleTales", "tattletales.jpg", 11, true, 132),
                Add("TROLLZ", "6ix9ine, Nicki Minaj", "TattleTales", "tattletales.jpg", 8, true, 202),
                Add("YAYA", "6ix9ine", "TattleTales", "tattletales.jpg", 6, true, 149),
            };
            var others = new List<Track>
            {
                Add("It's 4AM", "Juice Thekidd", "It's 4AM - Single", "s_its4am.png", 41, false, 217),
                Add("Skate", "Silk Sonic, Bruno Mars, Anderson .Paak", "An Evening With Silk Sonic", "ar_silksonic.jpg", 35, false, 203),
                Add("Janice STFU", "Drake", "ICEMAN", "cv_iceman.jpg", 23, true, 237, addedDaysAgo: 0.1),
                Add("Put On A Smile", "Silk Sonic, Bruno Mars, Anderson .Paak", "An Evening With Silk Sonic", "ar_silksonic.jpg", 12, false, 255),
                Add("Actually Romantic", "Taylor Swift", "The Life of a Showgirl", "s_romantic.png", 10, false, 42),
                Add("Lucid Dreams", "Juice WRLD", "Goodbye & Good Riddance", "c10.jpg", 9, true, 239),
                Add("Robbery", "Juice WRLD", "Death Race for Love", "c12.jpg", 8, true, 240),
                Add("Bandit", "Juice WRLD, YoungBoy Never Broke Again", "Bandit - Single", "c15.jpg", 7, true, 189),
                Add("Thriller", "Michael Jackson", "Thriller", "cv_thriller.jpg", 6, false, 357),
                Add("Bori", "6ix9ine, Lenier", "Bori - Single", "cv_bori.jpg", 3, true, 171),
                Add("Tutu (Sped Up)", "10X, 6ix9ine", "Tutu (Sped Up) - Single", "cv_tutu.jpg", 2, true, 120),
                Add("Mean It", "Gracie Abrams", "Mean It - Single", "cv_meanit.jpg", 5, false, 204),
                Add("SHAKA LAKA (feat. Kodak Black)", "6ix9ine, Yailin la Mas Viral", "SHAKA LAKA - Single", "cv_shakalaka.jpg", 2, true, 190),
                Add("La Baby", "6ix9ine, La Perversa", "La Baby - Single", "cv_lababy.jpg", 2, true, 180),
                Add("HOY COBRÉ", "Bad Bunny", "DeBÍ TiRAR MáS FOToS", "s_hoycobre.png", 4, true, 162),
                Add("Sunflower", "Post Malone, Swae Lee", "Spider-Man: Into the Spider-Verse", "c11.jpg", 4, false, 158),
            };
            foreach (var (name, pic) in new[] { ("6ix9ine", "face.jpg"), ("Bad Bunny", "ar_badbunny.jpg"), ("Juice WRLD", "a_juice.jpg"),
                         ("Taylor Swift", "ar_taylor.jpg"), ("Silk Sonic", "ar_silksonic.jpg"), ("Drake", "a_drake.jpg"), ("Juice Thekidd", "") })
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, ImagePath = pic.Length > 0 ? Img(pic) : null });

            // This week: TattleTales most. The log is oldest first; Last Played reads it backwards.
            var week = new List<(Track, DateTime)>();
            for (var i = 0; i < 18; i++) week.Add((tattle[i % 3], now.AddHours(-(i * 7 + 30))));
            var order = new[] { "Sunflower", "Bandit", "La Baby", "Thriller", "SHAKA LAKA (feat. Kodak Black)", "Mean It", "Tutu (Sped Up)", "Bori", "Lucid Dreams", "Janice STFU" };
            for (var i = 0; i < order.Length; i++) week.Add((others.First(t => t.Title == order[i]), now.AddHours(-(order.Length - i) - 1)));
            week.Add((respuesta, now.AddMinutes(-20)));
            foreach (var (t, at) in week.OrderBy(x => x.Item2)) log.Seed(t, at);

            foreach (var (t, days) in new[] { (others[11], 0.5), (others[5], 2.0), (others[8], 3.0), (others[9], 4.0), (others[10], 5.0), (others[12], 6.0) })
            {
                t.IsFavorite = true;
                t.FavoritedAt = now.AddDays(-days);
            }

            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            // The song left off on, loaded at 1:52 of 3:40.
            player.Duration = respuesta.Duration;
            player.Position = TimeSpan.FromSeconds(112);
            player.PositionFraction = 112.0 / 220;
            player.PositionText = "1:52";
            player.DurationText = "3:40";
            player.CurrentTrack = respuesta;

            foreach (var (w, h, tag, variant) in new[]
                     {
                         (1920.0, 1080.0, "1920", Noctis.App.ThemeGray),
                         (1920.0, 2600.0, "1920tall", Noctis.App.ThemeGray),
                         (2560.0, 2600.0, "2560tall", Noctis.App.ThemeGray),
                         (1280.0, 2700.0, "1280tall", Noctis.App.ThemeGray),
                         (1920.0, 1400.0, "1920light", Noctis.App.ThemeLight),
                     })
            {
                app.SetTheme(variant);
                var home = new HomeViewModel(player, lib, new SidebarViewModel(persistence, lib), playHistory: log);
                Wait(home.RefreshAsync());
                var view = new HomeView { DataContext = home };
                var surface = new Border { Child = view };
                surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
                var window = new Window
                {
                    Width = w, Height = h, Content = surface,
                    RequestedThemeVariant = variant == Noctis.App.ThemeLight ? ThemeVariant.Light : ThemeVariant.Dark,
                };
                window.Show();
                Pump(600);
                // The colour pass decodes covers off the UI thread.
                Pump(900);
                var path = Path.Combine(dir, $"home-e-{tag}.png");
                window.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
                window.Close();
                home.Dispose();
            }
        }
        finally
        {
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
    }
}
