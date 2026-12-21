using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using Path = System.IO.Path;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16, Settings › Advanced › Disk Usage: the sizes said "0 MB" / "0 B" while they were
/// being counted and looked frozen. Now each row shows the loading circle until its size is
/// known, a real zero still says "0 B", a size that cannot be read says so, the count runs off
/// the UI thread and stops when the tab or Settings is left, and a second look shows the last
/// numbers at once.
/// </summary>
[Collection("Localization")]
public class StorageSizesLoadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "storage1216-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private SettingsViewModel CreateViewModel(string? dataDir = null) => new(
        new PersistenceService(dataDir ?? _root), new FakeLibraryService(), new NoPlays());

    private void Seed()
    {
        Directory.CreateDirectory(Path.Combine(_root, "artwork"));
        foreach (var name in new[] { "library.json", "queue.json", "playlists.json", "settings.json" })
            File.WriteAllText(Path.Combine(_root, name), new string('x', 2048));
        for (var i = 0; i < 20; i++)
            File.WriteAllText(Path.Combine(_root, "artwork", $"c{i}.jpg"), new string('y', 4096));
    }

    private static bool AnyPending(SettingsViewModel vm) =>
        vm.IsStorageLibrarySizePending || vm.IsStorageLibraryDataPending || vm.IsStorageArtworkPending
        || vm.IsStoragePlaylistsPending || vm.IsStorageSettingsPending || vm.IsStorageTotalPending;

    private static bool AllPending(SettingsViewModel vm) =>
        vm.IsStorageLibrarySizePending && vm.IsStorageLibraryDataPending && vm.IsStorageArtworkPending
        && vm.IsStoragePlaylistsPending && vm.IsStorageSettingsPending && vm.IsStorageTotalPending;

    [AvaloniaFact]
    public async Task FirstCount_CirclesUntilKnown_ThenNumbers()
    {
        Seed();
        var vm = CreateViewModel();
        // Nothing counted, nothing counting: no number made up, no circle turning.
        Assert.Null(vm.StorageArtwork);
        Assert.False(AnyPending(vm));

        var count = vm.RefreshStorageInfoAsync();
        Assert.True(vm.IsStorageCounting);
        Assert.True(AllPending(vm));

        await count;
        Assert.False(vm.IsStorageCounting);
        Assert.False(AnyPending(vm));
        Assert.NotNull(vm.StorageLibrarySize);
        Assert.Equal("4.0 KB", vm.StorageLibraryData);
        Assert.Equal("2.0 KB", vm.StoragePlaylists);
        Assert.NotEqual("0 B", vm.StorageArtwork);
        Assert.NotNull(vm.StorageTotal);
    }

    [AvaloniaFact]
    public async Task ARealZero_StillSaysZero()
    {
        Directory.CreateDirectory(_root);
        var vm = CreateViewModel();
        await vm.RefreshStorageInfoAsync();
        Assert.Equal("0 B", vm.StorageLibraryData);
        Assert.Equal("0 B", vm.StorageArtwork);
        Assert.Equal("0 B", vm.StorageTotal);

        var missing = CreateViewModel(Path.Combine(_root, "not-there"));
        await missing.RefreshStorageInfoAsync();
        Assert.Equal("0 B", missing.StorageTotal);
        Assert.False(AnyPending(missing));
    }

    [AvaloniaFact]
    public async Task SecondLook_ShowsTheLastNumbersAtOnce()
    {
        Seed();
        var vm = CreateViewModel();
        await vm.RefreshStorageInfoAsync();
        var total = vm.StorageTotal;

        var again = vm.RefreshStorageInfoAsync();
        Assert.True(vm.IsStorageCounting);
        Assert.False(AnyPending(vm));
        Assert.Equal(total, vm.StorageTotal);
        await again;
    }

    [AvaloniaFact]
    public async Task LeavingTheTabOrSettings_StopsTheCount_NoCircleLeft()
    {
        Seed();
        var vm = CreateViewModel();
        var count = vm.RefreshStorageInfoAsync();
        Assert.True(AllPending(vm));
        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        Assert.False(vm.IsStorageCounting);
        Assert.False(AnyPending(vm));
        await count;
        Assert.False(AnyPending(vm));

        var second = vm.RefreshStorageInfoAsync();
        vm.OnSettingsLeft();
        Assert.False(vm.IsStorageCounting);
        await second;
        Assert.False(vm.IsStorageCounting);
    }

    [AvaloniaFact]
    public void AnUnreadableSize_SaysSo_AndAStoppedWalkIsNotAZero()
    {
        Loc.Instance.SetCulture("en");
        Assert.Equal("Couldn't read", SettingsViewModel.FormatSize(null));
        Assert.Equal("0 B", SettingsViewModel.FormatSize(0));

        Seed();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            SettingsViewModel.GetDirectorySize(Path.Combine(_root, "artwork"), forceRefresh: true, cts.Token));
    }

    /// <summary>The circle sits where the number goes (right edge), the row is as tall either way,
    /// and once the sizes are known every circle in the card is hidden, so none keeps turning.</summary>
    [AvaloniaFact]
    public async Task View_CircleInPlaceOfTheNumber_NoJump_NoneLeftAfter()
    {
        Seed();
        ArtistOverviewShotsTests.EnsureAppStyles();
        var vm = CreateViewModel();
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 1200, Content = view };
        window.Show();
        try
        {
            vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
            ArtistOverviewShotsTests.Pump(300);
            for (var i = 0; i < 50 && vm.IsStorageCounting; i++) { await Task.Delay(20); ArtistOverviewShotsTests.Pump(20); }

            var spinners = StorageSpinners(view);
            Assert.Equal(6, spinners.Count);
            Assert.All(spinners, s => Assert.False(s.IsVisible));
            var known = spinners.Select(s => ((Visual)s.GetVisualParent()!.GetVisualParent()!).Bounds.Height).ToList();
            var numberRight = spinners.Select(s => RightEdge(NumberOf(s))).ToList();

            // As a first count shows it.
            vm.StorageLibrarySize = vm.StorageLibraryData = vm.StorageArtwork = vm.StoragePlaylists = vm.StorageSettings = vm.StorageTotal = null;
            vm.IsStorageCounting = true;
            ArtistOverviewShotsTests.Pump(200);
            Assert.All(spinners, s => Assert.True(s.IsEffectivelyVisible));
            Assert.Equal(known, spinners.Select(s => ((Visual)s.GetVisualParent()!.GetVisualParent()!).Bounds.Height).ToList());
            for (var i = 0; i < spinners.Count; i++)
                Assert.Equal(numberRight[i], RightEdge(spinners[i]), 1);
        }
        finally
        {
            vm.IsStorageCounting = false;
            window.Close();
        }
    }

    /// <summary>Library Size said "0 MB" until the Statistics tab had been opened once (it showed
    /// the Statistics pass's TotalFileSize). The Advanced tab counts the music files' size itself,
    /// off the UI thread: the row shows it with Statistics never opened.</summary>
    [AvaloniaFact]
    public async Task LibrarySize_IsCountedByTheAdvancedTab_WithStatisticsNeverOpened()
    {
        Seed();
        ArtistOverviewShotsTests.EnsureAppStyles();
        var library = new FakeLibraryService();
        for (var i = 0; i < 3; i++)
            library.TrackList.Add(new Track { Title = $"Song {i}", FilePath = $"C:/Music/{i}.flac", FileSize = 1L << 20 });
        var vm = new SettingsViewModel(new PersistenceService(_root), library, new NoPlays());
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 1200, Content = view };
        window.Show();
        try
        {
            vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
            ArtistOverviewShotsTests.Pump(100);
            for (var i = 0; i < 100 && (vm.IsStorageCounting || vm.StorageLibrarySize == null); i++)
            { await Task.Delay(20); ArtistOverviewShotsTests.Pump(20); }

            Assert.Equal("3 MB", vm.StorageLibrarySize);
            Assert.Equal("3 MB", NumberOf(StorageSpinners(view)[0]).Text);
            Assert.Equal("0 MB", vm.TotalFileSize); // the Statistics pass never ran
        }
        finally
        {
            window.Close();
        }
    }

    internal static List<Ellipse> StorageSpinners(SettingsView view)
    {
        var advanced = view.GetVisualDescendants().OfType<StackPanel>().First(p => p.Name == "AdvancedTabPanel");
        var card = advanced.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("sub-card"));
        return card.GetVisualDescendants().OfType<Ellipse>().Where(e => e.Classes.Contains("loading-spinner")).ToList();
    }

    /// <summary>The control's right edge in its row (its layout box: the circle turns).</summary>
    private static double RightEdge(Control c)
    {
        var panel = (Visual)c.GetVisualParent()!;
        return panel.TranslatePoint(new Point(c.Bounds.Right, 0), (Visual)panel.GetVisualParent()!)!.Value.X;
    }

    private static TextBlock NumberOf(Ellipse spinner)
        => ((Panel)spinner.GetVisualParent()!).Children.OfType<TextBlock>().First();

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
