using System.Globalization;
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
/// Owner 11-30 review: release dates and the BORN / FORMED date showed English month names
/// ("May 14, 2026", "September 7, 1999") in every language: both were formatted with the
/// invariant culture. They now follow the UI language (Loc.Instance.Culture), live.
/// </summary>
public class LocalizedDatesTests
{
    private static Album Released(string iso)
    {
        var album = new Album { Id = Guid.NewGuid(), Name = "Daughter from Hell", Artist = "Gracie Abrams", Year = 2026, Tracks = new List<Track>() };
        album.Tracks.Add(new Track { Id = Guid.NewGuid(), Title = "A", Artist = "Gracie Abrams", AlbumId = album.Id, ReleaseDate = iso, Duration = TimeSpan.FromMinutes(3) });
        album.TrackCount = 1;
        return album;
    }

    [Theory]
    [InlineData("en", "May 14, 2026", "May 14, 2026", "September 7, 1999", "September 1999")]
    [InlineData("de", "14. Mai 2026", "14. Mai 2026", "7. September 1999", "September 1999")]
    [InlineData("fr", "14 mai 2026", "14 mai 2026", "7 septembre 1999", "septembre 1999")]
    [InlineData("nl", "14 mei 2026", "14 mei 2026", "7 september 1999", "september 1999")]
    [InlineData("ja", "2026年5月14日", "2026年5月14日", "1999年9月7日", "1999年9月")]
    [InlineData("ar", "14 مايو 2026", "14 مايو 2026", "7 سبتمبر 1999", "سبتمبر 1999")]
    public void Dates_UseTheLanguagesOwnWordsAndOrder(string culture, string releaseLong, string releaseShort, string born, string bornMonth)
    {
        var c = CultureInfo.GetCultureInfo(culture);
        var album = Released("2026-05-14");
        Assert.Equal(releaseLong, album.FormatReleaseDate(c, shortMonth: false));
        Assert.Equal(releaseShort, album.FormatReleaseDate(c, shortMonth: true));
        Assert.Equal(born, ArtistInfo.FormatPartialDate("1999-09-07", c));
        Assert.Equal(bornMonth, ArtistInfo.FormatPartialDate("1999-09", c));
        Assert.Equal("1999", ArtistInfo.FormatPartialDate("1999", c));
    }

    [Fact]
    public void ShortMonth_Abbreviates_AndNoDateKeepsTheYear()
    {
        Assert.Equal("Feb 8, 2026", Released("2026-02-08").FormatReleaseDate(CultureInfo.GetCultureInfo("en"), shortMonth: true));
        Assert.Equal("8. Feb. 2026", Released("2026-02-08").FormatReleaseDate(CultureInfo.GetCultureInfo("de"), shortMonth: true));
        var undated = Released("");
        Assert.Equal("2026", undated.FormatReleaseDate(CultureInfo.GetCultureInfo("de"), shortMonth: false));
    }

    private static T Text<T>(Control view, Func<TextBlock, bool> pick) where T : class =>
        (view.GetVisualDescendants().OfType<TextBlock>().First(pick) as T)!;

    /// <summary>The artist page's Latest Release date and BORN value, and a live language switch.</summary>
    [AvaloniaFact]
    public void ArtistPage_DatesFollowALanguageSwitch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dates-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (view, win, _) = ArtistOverviewShotsTests.Mount(new ArtistOverviewShotsTests.Scene("d"), dir);
        try
        {
            string[] Texts() => view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
            Assert.Contains("May 14, 2026", Texts());
            Assert.Contains("September 7, 1999", Texts());
            Loc.Instance.SetCulture("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("14. Mai 2026", Texts());
            Assert.Contains("7. September 1999", Texts());
            // In library since: a month in the UI language too.
            var since = DateTime.Now;
            Assert.Contains(since.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("de")), Texts());
            Assert.DoesNotContain("May 14, 2026", Texts());
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
        }
    }

    /// <summary>The album page's header line and the date under the cover take the same path.</summary>
    [AvaloniaFact]
    public void AlbumPage_DatesFollowALanguageSwitch()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var album = Released("2026-05-14");
        ((List<Album>)lib.Albums).Add(album);
        lib.TrackList.AddRange(album.Tracks!);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var view = new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, null!) };
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            string[] Texts() => view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
            Assert.Contains(Texts(), t => t.Contains("May 14, 2026"));
            Loc.Instance.SetCulture("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(Texts(), t => t.Contains("14. Mai 2026"));
            Assert.DoesNotContain(Texts(), t => t.Contains("May 14, 2026"));
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
        }
    }
}
