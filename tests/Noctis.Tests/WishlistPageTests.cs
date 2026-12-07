using System.Net;
using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using System.Windows.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #279: the Wishlist page (two groups, newest first, one-click Copy, Remove, Go to Artist,
/// covers kept on disk) and its sidebar entry, which shows only while the Wishlist holds a release.
/// </summary>
[Collection("Localization")] // CountText reads Loc, which is process-wide
public sealed class WishlistPageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-wishlist-page-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private WishlistService NewService() => new(Path.Combine(_dir, "wishlist.json"));

    private static WishlistItem Item(string artist, string title, string kind = "album", string date = "2021-03-05", string cover = "") =>
        new() { Artist = artist, Title = title, Kind = kind, ReleaseDate = date, CoverUrl = cover };

    private static void Pump(int ms = 0)
    {
        var until = Environment.TickCount64 + ms;
        do
        {
            Dispatcher.UIThread.RunJobs();
            if (ms > 0) Thread.Sleep(5);
        } while (Environment.TickCount64 < until);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntil(Func<bool> done, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (!done() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Rows_AreGroupedAlbumsThenSinglesAndEps_NewestFirst_WithTheCount()
    {
        var service = NewService();
        service.Add(Item("Lorde", "Pure Heroine"));
        service.Add(Item("Lorde", "Royals", "single", "2013-06-03"));
        service.Add(Item("Lorde", "The Love Club", "EP", ""));
        service.Add(Item("Various", "Hits", "compile"));
        service.Add(Item("Lorde", "Melodrama"));

        using var vm = new WishlistViewModel(service, new FakeLibraryService());

        Assert.Equal(new[] { "Melodrama", "Hits", "Pure Heroine" }, vm.Albums.Select(r => r.Title));
        Assert.Equal(new[] { "The Love Club", "Royals" }, vm.SinglesAndEps.Select(r => r.Title));
        Assert.True(vm.HasAlbums && vm.HasSinglesAndEps && !vm.IsEmpty);
        Assert.Equal("5 releases", vm.CountText);
        var royals = vm.SinglesAndEps[1];
        Assert.Equal(("Lorde", "2013", true, false), (royals.Artist, royals.Year, royals.IsSingle, royals.IsEp));
        Assert.True(vm.SinglesAndEps[0].IsEp);
        Assert.False(vm.SinglesAndEps[0].HasYear);
    }

    [AvaloniaFact]
    public void AGroupWithNothing_IsNotShown_AndAnEmptyWishlistShowsTheEmptyState()
    {
        var service = NewService();
        using var vm = new WishlistViewModel(service, new FakeLibraryService());
        Assert.True(vm.IsEmpty);
        Assert.False(vm.HasAlbums || vm.HasSinglesAndEps);

        service.Add(Item("Lorde", "Royals", "single"));

        Assert.False(vm.IsEmpty);
        Assert.False(vm.HasAlbums);
        Assert.True(vm.HasSinglesAndEps);
        Assert.Equal("1 release", vm.CountText);
    }

    [AvaloniaFact]
    public async Task Copy_PutsArtistDashTitleOnTheClipboard_AndTheRowConfirmsForAMoment()
    {
        var service = NewService();
        service.Add(Item(" Lorde ", "Melodrama "));
        using var vm = new WishlistViewModel(service, new FakeLibraryService()) { CopiedFor = TimeSpan.FromMilliseconds(150) };
        var copied = new List<string>();
        vm.SetClipboardText = text => { copied.Add(text); return Task.FromResult(true); };
        var row = vm.Albums[0];

        var copy = vm.CopyCommand.ExecuteAsync(row);

        Assert.Equal(new[] { "Lorde - Melodrama" }, copied);
        Assert.True(row.IsCopied);
        await PumpUntil(() => copy.IsCompleted);
        Assert.False(row.IsCopied);
    }

    [AvaloniaFact]
    public async Task Copy_OnTwoRows_RunsAtOnce_AndAFailedCopyConfirmsNothing()
    {
        var service = NewService();
        service.Add(Item("A", "One"));
        service.Add(Item("B", "Two"));
        using var vm = new WishlistViewModel(service, new FakeLibraryService()) { CopiedFor = TimeSpan.FromSeconds(5) };
        vm.SetClipboardText = _ => Task.FromResult(true);

        _ = vm.CopyCommand.ExecuteAsync(vm.Albums[0]);
        Assert.True(vm.CopyCommand.CanExecute(vm.Albums[1])); // the first row's tick does not lock the others
        _ = vm.CopyCommand.ExecuteAsync(vm.Albums[1]);
        Assert.True(vm.Albums[0].IsCopied && vm.Albums[1].IsCopied);

        vm.SetClipboardText = _ => Task.FromResult(false);
        vm.Albums[0].IsCopied = false;
        await vm.CopyCommand.ExecuteAsync(vm.Albums[0]);
        Assert.False(vm.Albums[0].IsCopied);
    }

    /// <summary>The app's clipboard path (AppClipboard, as the Settings copy buttons): the text a
    /// window's clipboard holds afterwards is exactly the row's.</summary>
    [AvaloniaFact]
    public async Task AppClipboard_PutsTheExactTextOnTheWindowsClipboard()
    {
        var window = new Window();
        window.Show();
        try
        {
            Assert.True(await AppClipboard.SetTextAsync(window.Clipboard, Item("Lorde", "Melodrama").CopyText));
            Assert.Equal("Lorde - Melodrama", await window.Clipboard!.TryGetTextAsync());
            Assert.False(await AppClipboard.SetTextAsync(null, "x"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Remove_TakesTheEntryOutOfTheStoreAndThePage_AndDeletesItsCover()
    {
        var service = NewService();
        var covers = new WishlistCoverCache(new HttpClient(new CountingHandler()), Path.Combine(_dir, "covers"));
        const string url = "https://cdn-images.dzcdn.net/cover/a.jpg";
        Directory.CreateDirectory(Path.Combine(_dir, "covers"));
        File.WriteAllBytes(covers.PathFor(url), CountingHandler.Png);
        service.Add(Item("Lorde", "Melodrama", cover: url));
        service.Add(Item("Lorde", "Solar Power"));
        using var vm = new WishlistViewModel(service, new FakeLibraryService(), covers);
        var row = vm.Albums.Single(r => r.Title == "Melodrama");
        Assert.Equal(covers.PathFor(url), row.CoverPath);

        vm.RemoveCommand.Execute(row);

        Assert.False(service.Contains("Lorde", "Melodrama"));
        Assert.Equal(new[] { "Solar Power" }, vm.Albums.Select(r => r.Title));
        Assert.False(File.Exists(covers.PathFor(url)));
    }

    [AvaloniaFact]
    public async Task ThePage_FollowsAddsFromAnyThread_KeepsRowsItStillShows_AndLetsGoWhenDisposed()
    {
        var service = NewService();
        service.Add(Item("A", "Old"));
        var vm = new WishlistViewModel(service, new FakeLibraryService());
        var oldRow = vm.Albums[0];
        oldRow.IsCopied = true;

        await Task.Run(() => service.Add(Item("B", "New"))); // an artist page adds on its own thread
        await PumpUntil(() => vm.Albums.Count == 2);

        Assert.Equal(new[] { "New", "Old" }, vm.Albums.Select(r => r.Title));
        Assert.Same(oldRow, vm.Albums[1]);
        Assert.True(vm.Albums[1].IsCopied);

        vm.Dispose();
        service.Add(Item("C", "After"));
        Pump();
        Assert.Equal(2, vm.Albums.Count);
    }

    [AvaloniaFact]
    public void GoToArtist_IsOfferedOnlyForAnArtistInTheLibrary_AndOpensTheirPage()
    {
        var library = new FakeLibraryService();
        library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Lorde" });
        var service = NewService();
        service.Add(Item("LORDE ", "Melodrama"));
        service.Add(Item("Not Here", "Elsewhere"));
        service.Add(Item("", "No Artist"));
        using var vm = new WishlistViewModel(service, library);
        var opened = new List<string>();
        vm.ArtistOpened += (_, name) => opened.Add(name);

        var lorde = vm.Albums.Single(r => r.Title == "Melodrama");
        Assert.True(lorde.CanGoToArtist);
        Assert.False(vm.Albums.Single(r => r.Title == "Elsewhere").CanGoToArtist);
        Assert.False(vm.Albums.Single(r => r.Title == "No Artist").CanGoToArtist);

        vm.GoToArtistCommand.Execute(vm.Albums.Single(r => r.Title == "Elsewhere"));
        vm.GoToArtistCommand.Execute(lorde);
        Assert.Equal(new[] { "Lorde" }, opened);
    }

    [AvaloniaFact]
    public async Task Covers_AreDownloadedOnceIntoTheirFolder_OnlyHttps_AndASecondVisitAsksForNothing()
    {
        var handler = new CountingHandler();
        var covers = new WishlistCoverCache(new HttpClient(handler), Path.Combine(_dir, "covers"));
        var service = NewService();
        service.Add(Item("A", "One", cover: "https://cdn-images.dzcdn.net/1.jpg"));
        service.Add(Item("B", "Two", cover: "http://cdn-images.dzcdn.net/2.jpg"));
        service.Add(Item("C", "Three", cover: "https://cdn-images.dzcdn.net/not-a-picture.jpg"));
        service.Add(Item("D", "Four"));
        service.Add(Item("E", "Five", cover: "https://elsewhere.example.org/5.jpg")); // not Deezer's picture servers

        using (var first = new WishlistViewModel(service, new FakeLibraryService(), covers))
        {
            await PumpUntil(() => handler.Requests.Count >= 2 && first.Albums.Single(r => r.Title == "One").HasCover);
            Pump(300);
            Assert.True(first.Albums.Single(r => r.Title == "One").HasCover);
            Assert.False(first.Albums.Single(r => r.Title == "Two").HasCover);
            Assert.False(first.Albums.Single(r => r.Title == "Three").HasCover);
            Assert.False(first.Albums.Single(r => r.Title == "Four").HasCover);
            Assert.False(first.Albums.Single(r => r.Title == "Five").HasCover);
        }
        Assert.Equal(new[] { "https://cdn-images.dzcdn.net/not-a-picture.jpg", "https://cdn-images.dzcdn.net/1.jpg" }.Order(), handler.Requests.Order());
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "covers")));

        handler.Requests.Clear();
        using var second = new WishlistViewModel(service, new FakeLibraryService(), covers);
        Assert.True(second.Albums.Single(r => r.Title == "One").HasCover); // straight from disk
        Pump(400);
        Assert.Equal(new[] { "https://cdn-images.dzcdn.net/not-a-picture.jpg" }, handler.Requests); // only the one that failed
    }

    [AvaloniaFact]
    public async Task LeavingThePage_StopsTheCoverDownloads()
    {
        var handler = new CountingHandler { Delay = TimeSpan.FromSeconds(10) };
        var covers = new WishlistCoverCache(new HttpClient(handler), Path.Combine(_dir, "covers"));
        var service = NewService();
        service.Add(Item("A", "One", cover: "https://cdn-images.dzcdn.net/1.jpg"));
        service.Add(Item("B", "Two", cover: "https://cdn-images.dzcdn.net/2.jpg"));
        var vm = new WishlistViewModel(service, new FakeLibraryService(), covers);
        await PumpUntil(() => handler.Requests.Count == 1);

        vm.Dispose();
        await PumpUntil(() => handler.Cancelled > 0, 2000);
        Pump(300);

        Assert.Equal(1, handler.Cancelled);
        Assert.Single(handler.Requests);
        Assert.False(Directory.Exists(Path.Combine(_dir, "covers")) && Directory.GetFiles(Path.Combine(_dir, "covers")).Length > 0);
    }

    /// <summary>The view's row buttons and row menu reach the page's commands (bindings through
    /// $parent[UserControl], as the other pages' menus), and Go to Artist shows only for an
    /// artist in the library.</summary>
    [AvaloniaFact]
    public void TheView_RowButtonsAndMenu_ReachThePageCommands()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var library = new FakeLibraryService();
        library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Lorde" });
        var service = NewService();
        service.Add(Item("Other", "Elsewhere"));
        service.Add(Item("Lorde", "Melodrama"));
        using var vm = new WishlistViewModel(service, library);
        var window = new Window { Width = 900, Height = 600, Content = new Noctis.Views.WishlistView { DataContext = vm } };
        window.Show();
        try
        {
            Pump(100);
            var rows = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row-body")).ToList();
            Assert.Equal(2, rows.Count);
            var lordeRow = rows.Single(b => b.DataContext == vm.Albums[0]);
            var copy = lordeRow.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("wishlist-copy"));
            var remove = lordeRow.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("row-icon"));
            Assert.Same(vm.CopyCommand, copy.Command);
            Assert.Same(vm.Albums[0], copy.CommandParameter);
            Assert.Same(vm.RemoveCommand, remove.Command);

            foreach (var (row, goToArtist) in new[] { (lordeRow, true), (rows.Single(b => b != lordeRow), false) })
            {
                row.ContextMenu!.Open(row);
                Pump(50);
                var items = row.ContextMenu.Items.OfType<MenuItem>().ToList();
                Assert.Equal(new ICommand?[] { vm.CopyCommand, vm.GoToArtistCommand, vm.RemoveCommand }, items.Select(i => i.Command));
                Assert.Equal(goToArtist, items[1].IsVisible);
                row.ContextMenu.Close();
                Pump(50);
            }
        }
        finally { window.Close(); }
    }

    // ── Sidebar ──

    [AvaloniaFact]
    public async Task SidebarEntry_ComesWithTheFirstRelease_AfterPlaylists_AndGoesWithTheLast()
    {
        var sidebar = new SidebarViewModel(new TestPersistenceService(), new FakeLibraryService());
        var available = new List<(string, bool)>();
        sidebar.PageAvailabilityChanged += (key, on) => available.Add((key, on));
        var service = NewService();
        sidebar.AttachWishlist(service);
        Assert.DoesNotContain(sidebar.NavItems, i => i.Key == "wishlist");
        Assert.False(sidebar.IsWishlistSectionVisible);

        service.Add(Item("Lorde", "Melodrama"));
        var keys = sidebar.NavItems.Select(i => i.Key).ToList();
        Assert.Equal(keys.IndexOf("playlists") + 1, keys.IndexOf("wishlist"));
        var entry = sidebar.NavItems.Single(i => i.Key == "wishlist");
        Assert.Equal(("Wishlist", "SidebarWishlistIcon"), (entry.Label, entry.IconGlyph));

        service.Add(Item("Lorde", "Solar Power"));
        service.Remove("Lorde", "Melodrama");
        Assert.Contains(sidebar.NavItems, i => i.Key == "wishlist");
        service.Remove("Lorde", "Solar Power");
        Assert.DoesNotContain(sidebar.NavItems, i => i.Key == "wishlist");

        await Task.Run(() => service.Add(Item("A", "From the artist page")));
        await PumpUntil(() => sidebar.IsWishlistSectionVisible);
        Assert.Contains(sidebar.NavItems, i => i.Key == "wishlist");
        service.Clear(); // Reset Everything
        Assert.False(sidebar.IsWishlistSectionVisible);

        Assert.Equal(new[] { ("wishlist", true), ("wishlist", false), ("wishlist", true), ("wishlist", false) }, available);
    }

    [AvaloniaFact]
    public void SidebarEntry_FollowsTheUsersHiddenPagesAndOrder()
    {
        var sidebar = new SidebarViewModel(new TestPersistenceService(), new FakeLibraryService());
        var service = NewService();
        service.Add(Item("Lorde", "Melodrama"));
        sidebar.AttachWishlist(service);

        sidebar.ApplyUserLayout(new[] { "wishlist", "home" }, new[] { "wishlist" });
        Assert.DoesNotContain(sidebar.NavItems, i => i.Key == "wishlist");
        Assert.True(sidebar.IsWishlistSectionVisible); // hidden, still a page

        sidebar.ApplyUserLayout(new[] { "wishlist", "home" }, null);
        Assert.Equal("wishlist", sidebar.NavItems[0].Key);
    }

    [AvaloniaFact]
    public void PageTitle_AndSidebarLabel_AreTranslated()
    {
        try
        {
            Loc.Instance.SetCulture("de");
            Assert.Equal("Wunschliste", Loc.T(TopBarViewModel.TabTitleKey("Wishlist")));
            Assert.Equal("Wunschliste", Loc.T(SidebarViewModel.LabelKey("wishlist")));
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    /// <summary>Serves a tiny PNG for any https address but "not-a-picture" (HTML), counting requests.</summary>
    internal sealed class CountingHandler : HttpMessageHandler
    {
        public static readonly byte[] Png =
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52,
            0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 0x1F, 0x15, 0xC4, 0x89, 0, 0, 0, 13, 0x49, 0x44, 0x41, 0x54,
            0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0xF0, 0x1F, 0, 5, 0, 1, 0xFF, 0x89, 0x99, 0x3D, 0x1D,
            0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
        };

        public List<string> Requests { get; } = new();
        public int Cancelled;
        public TimeSpan Delay { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!.ToString());
            try { if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken); }
            catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            var body = request.RequestUri!.ToString().Contains("not-a-picture") ? "<html></html>"u8.ToArray() : Png;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }
}
