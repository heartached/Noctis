using System.Collections.Generic;
using Noctis.Localization;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 follow-up: the "Layout: …" tooltips of the Albums, Artists and Cover Flow layout buttons
/// kept the old language after a live language switch (the labels were computed only when the
/// layout changed, and Cover Flow's was a stored string). They follow the language like the rest
/// of the top bar: <see cref="TopBarViewModel.RefreshLocalizedTitles"/>, which the main window
/// runs on <see cref="Loc.CultureChanged"/>.
/// </summary>
[Collection("UI language switch")] // runs alone: other classes switch the language outside any collection
public class TopBarLayoutLabelsLanguageTests
{
    // On the UI thread: a language switch re-raises every bound {loc:T} string, and controls
    // other tests left alive must be updated from their own thread.
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void LayoutLabels_FollowALiveLanguageSwitch()
    {
        Loc.Instance.SetCulture("en");
        try
        {
            var vm = new TopBarViewModel { IsAlbumCarouselView = true, IsArtistListView = true, CoverFlowLayoutName = "Carousel" };
            Assert.Equal(("Carousel", "List", "Classic"), (vm.AlbumLayoutLabel, vm.ArtistLayoutLabel, vm.CoverFlowLayoutLabel));
            var raised = new List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            Loc.Instance.SetCulture("de");
            vm.RefreshLocalizedTitles();

            Assert.Contains(nameof(TopBarViewModel.AlbumLayoutLabel), raised);
            Assert.Contains(nameof(TopBarViewModel.ArtistLayoutLabel), raised);
            Assert.Contains(nameof(TopBarViewModel.CoverFlowLayoutLabel), raised);
            Assert.Equal(Loc.T("Main.AlbumCarousel"), vm.AlbumLayoutLabel);
            Assert.Equal(Loc.T("Main.ViewList"), vm.ArtistLayoutLabel);
            Assert.Equal(Loc.T("Main.Carousel"), vm.CoverFlowLayoutLabel);
            Assert.Equal("Klassisch", vm.CoverFlowLayoutLabel);

            // The layout itself still drives the Cover Flow label.
            vm.CoverFlowLayoutName = "Cascade";
            Assert.Equal(Loc.T("Main.Cascade"), vm.CoverFlowLayoutLabel);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    [Fact]
    public void MainWindow_RefreshesTheTopBar_OnALanguageSwitch()
    {
        // The CultureChanged hook the other top-bar texts already use.
        var src = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "src", "Noctis", "ViewModels", "MainWindowViewModel.cs"));
        var hook = src.IndexOf("Loc.Instance.CultureChanged += (_, _) =>", System.StringComparison.Ordinal);
        Assert.True(hook > 0);
        Assert.Contains("TopBar.RefreshLocalizedTitles();", src.Substring(hook, 600)); // the hook posts to the UI thread first
    }

    private static string RepoRoot()
    {
        var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "Noctis.sln")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
