using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Memory tickets #270 / #283: a detail page (artist, album) that has left the navigation history
/// and been disposed must be collectable. Driven through the real window: open the page, open
/// another on top, Back, then a section (the forward entry is dropped and disposed).
/// NOCTIS_LEAK_PAUSE_FILE: write the process id there and wait 90 s after the last GC, so a heap
/// dump can be taken of the retained page (dotnet-dump collect + gcroot).
/// </summary>
public class DetailPageRetentionTests
{
    private readonly ITestOutputHelper _o;
    public DetailPageRetentionTests(ITestOutputHelper o) => _o = o;

    private static void Invoke(MainWindowViewModel vm, string method, params object[] args) =>
        typeof(MainWindowViewModel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, args);

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            ArtistAboutSheetTests.PumpFor(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static void PauseForDump()
    {
        var file = Environment.GetEnvironmentVariable("NOCTIS_LEAK_PAUSE_FILE");
        if (string.IsNullOrEmpty(file)) return;
        File.WriteAllText(file, Environment.ProcessId.ToString());
        Thread.Sleep(TimeSpan.FromSeconds(90));
    }

    /// <summary>Artist A, then artist B over it, Back to A, then Albums: B is dropped from the
    /// forward history and disposed, A stays in the back history.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference LeaveArtistPage(ArtistAboutSheetTests.Boot b, string? tab = null)
    {
        Invoke(b.Vm, "OpenArtistDiscography", "Gracie Abrams");
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "OpenArtistDiscography", "Other Artist");
        ArtistAboutSheetTests.PumpUntil(() => b.Window.GetVisualDescendants().OfType<ArtistDetailView>()
            .Any(v => v.IsEffectivelyVisible && (v.DataContext as ArtistDetailViewModel)?.ArtistName == "Other Artist"));
        var page = (ArtistDetailViewModel)b.Vm.CurrentView!;
        if (tab != null)
        {
            page.SelectTabCommand.Execute(tab);
            ArtistAboutSheetTests.PumpFor(300);
        }
        b.Vm.GoBackInHistoryCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "Navigate", "albums");
        ArtistAboutSheetTests.PumpFor(300);
        return new WeakReference(page);
    }

    [AvaloniaFact]
    public void ALeftArtistPage_IsCollected()
    {
        using var b = ArtistAboutSheetTests.Start();
        var weak = LeaveArtistPage(b);
        Collect();
        PauseForDump();
        Assert.False(weak.IsAlive, "the artist page that left the history is still alive");
    }

    /// <summary>GitHub #277: the same walk with the Not in Library tab opened on the page that is
    /// left (its Deezer lookup, the Wishlist subscription, the cover downloads).</summary>
    [AvaloniaFact]
    public void ALeftArtistPage_WithNotInLibraryOpened_IsCollected()
    {
        using var b = ArtistAboutSheetTests.Start();
        Assert.NotNull(App.Services?.GetService(typeof(Noctis.Services.ArtistDiscographyService)));
        var weak = LeaveArtistPage(b, "missing");
        Collect();
        PauseForDump();
        Assert.False(weak.IsAlive, "the artist page that left the history is still alive");
    }

    /// <summary>The same walk with an album page: the album page over the artist page.</summary>
    [AvaloniaFact]
    public void ALeftAlbumPage_IsCollected()
    {
        using var b = ArtistAboutSheetTests.Start();
        b.Window.DataTemplates.Insert(0, new Avalonia.Controls.Templates.FuncDataTemplate<AlbumDetailViewModel>((_, _) => new AlbumDetailView(), supportsRecycling: false));
        var weak = LeaveAlbumPage(b);
        Collect();
        PauseForDump();
        Assert.False(weak.IsAlive, "the album page that left the history is still alive");
    }

    /// <summary>GitHub #281: a Statistics format list (Statistics → MP3 row → Back → Albums) is
    /// dropped from the forward history, disposed and collectable, its view with it.</summary>
    [AvaloniaFact]
    public void ALeftFormatList_IsCollected()
    {
        using var b = ArtistAboutSheetTests.Start();
        b.Window.DataTemplates.Insert(0, new Avalonia.Controls.Templates.FuncDataTemplate<StatisticsViewModel>((_, _) => new StatisticsView(), supportsRecycling: false));
        b.Window.DataTemplates.Insert(0, new Avalonia.Controls.Templates.FuncDataTemplate<FormatSongsViewModel>((_, _) => new LibrarySongsView(), supportsRecycling: false));
        var (page, view) = LeaveFormatList(b);
        Collect();
        PauseForDump();
        Assert.False(page.IsAlive, "the format list that left the history is still alive");
        Assert.False(view.IsAlive, "the format list's view is still alive");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Page, WeakReference View) LeaveFormatList(ArtistAboutSheetTests.Boot b)
    {
        Invoke(b.Vm, "Navigate", "statistics");
        ArtistAboutSheetTests.PumpFor(300);
        var stats = (StatisticsViewModel)b.Vm.CurrentView!;
        stats.OpenFormatCommand.Execute(new StatsFormatRow { Label = "MP3", Count = 12 });
        ArtistAboutSheetTests.PumpUntil(() => b.Window.GetVisualDescendants().OfType<LibrarySongsView>()
            .Any(v => v.IsEffectivelyVisible && v.DataContext is FormatSongsViewModel { FilteredTracks.Count: 12 }));
        var page = (FormatSongsViewModel)b.Vm.CurrentView!;
        var view = b.Window.GetVisualDescendants().OfType<LibrarySongsView>().First(v => v.DataContext == page);
        b.Vm.GoBackInHistoryCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "Navigate", "albums");
        ArtistAboutSheetTests.PumpFor(300);
        return (new WeakReference(page), new WeakReference(view));
    }

    // Not inlined: no reference to the page stays in the test's own frame (a Debug build keeps
    // every temporary of a method alive until it returns).
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference LeaveAlbumPage(ArtistAboutSheetTests.Boot b)
    {
        Invoke(b.Vm, "OpenArtistDiscography", "Gracie Abrams");
        ArtistAboutSheetTests.PumpFor(300);
        var artist = (ArtistDetailViewModel)b.Vm.CurrentView!;
        artist.OpenAlbumCommand.Execute(artist.Releases.First());
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.CurrentView is AlbumDetailViewModel);
        ArtistAboutSheetTests.PumpFor(300);
        var weak = new WeakReference(b.Vm.CurrentView);
        b.Vm.GoBackInHistoryCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "Navigate", "albums");
        ArtistAboutSheetTests.PumpFor(300);
        return weak;
    }

    /// <summary>GitHub #279: the Wishlist page holds the Wishlist service's Changed and the
    /// language event while shown; once it leaves the history it must be collectable.</summary>
    [AvaloniaFact]
    public void ALeftWishlistPage_IsCollected()
    {
        using var b = ArtistAboutSheetTests.Start();
        b.Window.DataTemplates.Insert(0, new Avalonia.Controls.Templates.FuncDataTemplate<WishlistViewModel>((_, _) => new WishlistView(), supportsRecycling: false));
        var weak = LeaveWishlistPage(b);
        Collect();
        PauseForDump();
        Assert.False(weak.IsAlive, "the Wishlist page that left the history is still alive");
    }

    /// <summary>Albums, then the Wishlist, Back (the Wishlist is the forward entry), then Songs:
    /// the forward entry is dropped and disposed.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference LeaveWishlistPage(ArtistAboutSheetTests.Boot b)
    {
        Invoke(b.Vm, "Navigate", "albums");
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "Navigate", "wishlist");
        ArtistAboutSheetTests.PumpUntil(() => b.Window.GetVisualDescendants().OfType<WishlistView>().Any(v => v.IsEffectivelyVisible));
        var weak = new WeakReference(Assert.IsType<WishlistViewModel>(b.Vm.CurrentView));
        b.Vm.GoBackInHistoryCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(300);
        Invoke(b.Vm, "Navigate", "songs");
        ArtistAboutSheetTests.PumpFor(300);
        return weak;
    }
}
