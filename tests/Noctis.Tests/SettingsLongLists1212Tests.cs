using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: Settings › Library's media folders, snoozed tracks and removed tracks each grew
/// a row per entry, so hundreds of removed songs flooded the page and built every row. Each list
/// now shows about six rows and scrolls inside its card (as the logs box does), and only the
/// rows on screen are built.
/// </summary>
[Collection("AutoUpdate mode")]
public class SettingsLongLists1212Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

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

    [AvaloniaFact]
    public async Task LongLists_ShowAboutSixRows_ScrollInside_AndBuildOnlyWhatShows()
    {
        EnsureAppStyles();
        var library = new FakeLibraryService();
        for (var i = 0; i < 40; i++)
            library.TrackList.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Juice WRLD", FilePath = $"/music/{i}.flac",
                SnoozedUntil = DateTime.UtcNow.AddDays(10),
            });
        var vm = new SettingsViewModel(new PersistenceService(_root), library, new FakePlayHistory());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabLibrary;

        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 900, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        try
        {
            Pump(400);
            if (HeadlessTestApp.RealRendering && Environment.GetEnvironmentVariable("SHOT_DIR") is { Length: > 0 } shots)
            {
                window.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(shots, "settings_library.png"));
                vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
                Pump(500);
                window.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(shots, "settings_general.png"));
                vm.SelectedSettingsTab = SettingsViewModel.TabLibrary;
                Pump(500);
            }
            // After the Library page's own refresh (which re-reads removed tracks from disk).
            for (var i = 0; i < 40; i++) vm.RemovedTracks.Add(new RemovedTrackEntry($"A:/music/Taylor Swift/1989/1-{i:00}. Song.flac"));
            vm.HasRemovedTracks = true;
            for (var i = 0; i < 20; i++) vm.MusicFolders.Add($"A:/music/folder {i}");
            Assert.Equal(40, vm.SnoozedTracks.Count);
            Pump(200);
            // Layout B (12-19): the two track lists are on Library › Hidden, the folders on Library › Folders.
            foreach (var (name, items, max, sub) in new[]
                     {
                         ("RemovedTracksScroller", 40, 330.0, SettingsViewModel.SubLibraryHidden),
                         ("SnoozedTracksScroller", 40, 330.0, SettingsViewModel.SubLibraryHidden),
                         ("MusicFoldersScroller", 20, 244.0, SettingsViewModel.SubLibraryFolders),
                     })
            {
                vm.SelectSubTab(SettingsViewModel.TabLibrary, sub);
                Pump(400);
                var scroller = view.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == name);
                // Brought into view, only the rows that show are built.
                scroller.BringIntoView();
                Pump(200);
                Assert.True(scroller.IsEffectivelyVisible, name);
                Assert.True(scroller.Bounds.Height <= max + 0.5, $"{name} is {scroller.Bounds.Height:0} px tall");
                Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 1, $"{name} does not scroll");
                var list = scroller.GetVisualDescendants().OfType<ItemsControl>().First();
                var built = list.ItemsPanelRoot!.Children.Count(c => c.IsVisible);
                var chain = string.Join(" < ", scroller.GetVisualAncestors().OfType<Control>().Take(8).Select(c => $"{c.GetType().Name}{(string.IsNullOrEmpty(c.Name) ? "" : "#" + c.Name)}({c.Bounds.Height:0})"));
                var content = (scroller.Content as ItemsControl)?.ItemCount;
                var at = scroller.TranslatePoint(default, window);
                var panelT = list.ItemsPanelRoot?.GetType().Name;
                var vis = list.ItemsPanelRoot?.Children.Count;
                Assert.True(built >= 5 && built <= items / 2, $"{name}: built {built} (children {vis}, panel {panelT}) at {at} viewport {scroller.Viewport} extent {scroller.Extent} items {list.ItemCount} content {content} bounds {scroller.Bounds} chain {chain}");
            }
        }
        finally { window.Close(); }
    }

    private sealed class FakePlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
