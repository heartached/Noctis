using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A test run switched the language off the UI thread (a clean-up) while the main window was up,
/// and a language-changed handler of the shell touched what the window shows from that thread
/// ("The calling thread cannot access this object"). Every such handler goes to the UI thread
/// (StatisticsView's rule): the switch from another thread throws nothing and the window follows
/// it once the UI thread runs.
/// </summary>
[Collection("Localization")]
public class LanguageSwitchOffUiThreadTests
{
    [AvaloniaFact]
    public async Task LanguageSwitchedOffTheUiThread_WithTheMainWindowUp_ThrowsNothing_AndTheShellFollows()
    {
        Loc.Instance.SetCulture("en");
        using var b = ArtistAboutSheetTests.Start();
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        var english = b.Vm.TopBar.CurrentTabTitle;
        try
        {
            var error = await Record.ExceptionAsync(() => Task.Run(() => Loc.Instance.SetCulture("de")));
            Assert.Null(error);
            ArtistAboutSheetTests.Pump();
            Assert.NotEqual(english, b.Vm.TopBar.CurrentTabTitle);

            error = await Record.ExceptionAsync(() => Task.Run(() => Loc.Instance.SetCulture("en")));
            Assert.Null(error);
            ArtistAboutSheetTests.Pump();
            Assert.Equal(english, b.Vm.TopBar.CurrentTabTitle);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            ArtistAboutSheetTests.Pump();
        }
    }

    /// <summary>The Artists page re-filters its list (the counts line is in the language) on a switch.</summary>
    [AvaloniaFact]
    public async Task LanguageSwitchedOffTheUiThread_OnTheArtistsPage_ThrowsNothing()
    {
        Loc.Instance.SetCulture("en");
        using var b = ArtistAboutSheetTests.Start();
        ArtistAboutSheetTests.PumpUntilStartedUp(b.Window);
        typeof(Noctis.ViewModels.MainWindowViewModel).GetMethod("Navigate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(b.Vm, ["artists"]);
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is Noctis.ViewModels.LibraryArtistsViewModel);
        ArtistAboutSheetTests.Pump(10);
        try
        {
            var error = await Record.ExceptionAsync(() => Task.Run(() => Loc.Instance.SetCulture("de")));
            Assert.Null(error);
            ArtistAboutSheetTests.Pump();
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            ArtistAboutSheetTests.Pump();
        }
    }

    /// <summary>The Albums carousel writes its caption into its own text blocks on a switch.</summary>
    [AvaloniaFact]
    public async Task LanguageSwitchedOffTheUiThread_WithTheAlbumCarouselUp_ThrowsNothing_AndTheCaptionIsWrittenAgain()
    {
        Loc.Instance.SetCulture("en");
        AddToPlaylistDialogTests.EnsureAppStyles();
        var albums = Enumerable.Range(0, 5).Select(i => new Noctis.Models.Album
        {
            Id = Guid.NewGuid(), Name = $"Album {i}", Artist = "Band", Year = 2024, Tracks = new List<Noctis.Models.Track>(),
        }).ToList();
        var c = new Noctis.Controls.AlbumCarousel { Albums = albums };
        var w = new Avalonia.Controls.Window { Width = 1280, Height = 560, Content = c };
        w.Show();
        try
        {
            c.SnapTo(2);
            ArtistAboutSheetTests.Pump(10);
            var title = (Avalonia.Controls.TextBlock)typeof(Noctis.Controls.AlbumCarousel)
                .GetField("_title", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(c)!;
            Assert.Equal("Album 2", title.Text);
            title.Text = "stale";

            var error = await Record.ExceptionAsync(() => Task.Run(() => Loc.Instance.SetCulture("de")));
            Assert.Null(error);
            ArtistAboutSheetTests.Pump();
            Assert.Equal("Album 2", title.Text); // written again, on the UI thread
        }
        finally
        {
            w.Close();
            Loc.Instance.SetCulture("en");
            ArtistAboutSheetTests.Pump();
        }
    }
}
