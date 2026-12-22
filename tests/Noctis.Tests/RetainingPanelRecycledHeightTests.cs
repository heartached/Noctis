using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 perf: a playlist of album runs scrolled at 17-80 frames a second with 0.25-1.2 s frames
/// and ended in "Infinite layout loop detected". A parked row handed a song of another height (the
/// album-run header shown or hidden in ContainerPrepared) kept a valid measure on itself and its
/// template, so the panel read back the last song's height, the next pass found the real one,
/// re-estimated where the rows start and recycled them all again, over and over. The panel must
/// measure a reused row at its new song's height in the pass that reuses it.
/// </summary>
public class RetainingPanelRecycledHeightTests
{
    private const double BodyHeight = 44;
    private const double HeaderHeight = 30;

    /// <summary>The panel, checking after every measure that each shown row's size is what a fresh
    /// measure of that row gives.</summary>
    private sealed class ProbePanel : RetainingVirtualizingStackPanel
    {
        public int StaleRows;
        public int CheckedRows;

        protected override Size MeasureOverride(Size availableSize)
        {
            var result = base.MeasureOverride(availableSize);
            foreach (var child in Children)
            {
                if (!child.IsVisible) continue;
                var reported = child.DesiredSize.Height;
                child.InvalidateMeasure();
                foreach (var d in child.GetVisualDescendants().OfType<Layoutable>()) d.InvalidateMeasure();
                child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                CheckedRows++;
                if (Math.Abs(child.DesiredSize.Height - reported) > 0.5) StaleRows++;
            }
            return result;
        }
    }

    private static bool IsRunStart(int index) => index % 4 == 0;

    private static void Pump(int n = 2)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void ReusedRow_IsMeasuredAtItsNewItemsHeight()
    {
        ProbePanel? panel = null;
        var list = new ListBox
        {
            ItemsSource = Enumerable.Range(0, 400).ToList(),
            ItemsPanel = new FuncTemplate<Panel?>(() => panel = new ProbePanel()),
            // As the playlist row: a header (hidden unless the row opens an album run) above a
            // fixed body; the header is shown or hidden when the container is prepared.
            ItemTemplate = new FuncDataTemplate<int>((_, _) => new StackPanel
            {
                Children =
                {
                    new Border { Classes = { "run-header" }, Height = HeaderHeight, IsVisible = false },
                    new Border { Height = BodyHeight },
                },
            }, supportsRecycling: true),
        };
        list.ContainerPrepared += (_, e) =>
        {
            if (e.Container is not ListBoxItem item) return;
            item.ApplyTemplate();
            item.Presenter?.UpdateChild();
            var header = item.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("run-header"));
            if (header is not null) header.IsVisible = IsRunStart(e.Index);
        };
        var win = new Window { Width = 600, Height = 700, Content = list };
        win.Show();
        Pump();
        var sv = list.FindDescendantOfType<ScrollViewer>()!;

        // Small steps, as a wheel glide writes them, down and back up.
        var y = 0.0;
        foreach (var step in Enumerable.Repeat(13.0, 120).Concat(Enumerable.Repeat(-17.0, 60)))
        {
            y = Math.Max(0, y + step);
            sv.Offset = new Vector(0, y);
            Pump(1);
        }

        Assert.NotNull(panel);
        Assert.True(panel!.CheckedRows > 0);
        Assert.Equal(0, panel.StaleRows);
        win.Close();
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>The same on the playlist page itself (its rows, styles and header stamp).</summary>
    [AvaloniaFact]
    public void PlaylistPage_ReusedRow_IsMeasuredAtItsNewSongsHeight()
    {
        Noctis.Models.ArtistCredit.ResetToDefaults();
        EnsureAppStyles();
        var tracks = new List<Noctis.Models.Track>();
        var album = 0; var left = 0;
        for (var i = 0; i < 500; i++)
        {
            if (left == 0) { album++; left = album % 3 == 0 ? 1 + album % 9 : 1; }
            left--;
            tracks.Add(new Noctis.Models.Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i:0000}", Artist = $"Artist {album % 23}", AlbumArtist = $"Artist {album % 23}",
                Album = $"Album {album:000}", AlbumId = Guid.NewGuid(), Duration = TimeSpan.FromMinutes(3),
                FilePath = TestPaths.Primary("pl", $"{i:0000}.mp3"),
            });
        }
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new Noctis.ViewModels.PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new Noctis.ViewModels.SidebarViewModel(persistence, lib);
        var pl = new Noctis.Models.Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(pl);
        var vm = new Noctis.ViewModels.PlaylistViewModel(pl, player, lib, persistence, sidebar);
        var view = new Noctis.Views.PlaylistView { DataContext = vm };
        var list = view.FindControl<ListBox>("TrackList")!;
        ProbePanel? panel = null;
        list.ItemsPanel = new FuncTemplate<Panel?>(() => panel = new ProbePanel());
        var win = new Window { Width = 1600, Height = 1000, Content = view };
        win.Show();
        for (var i = 0; i < 40 && list.GetRealizedContainers().Count() < 5; i++) Pump(1);
        // 12-17e: the page scrolls as one (the list has no scroll viewer of its own).
        var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
        var y = 0.0;
        foreach (var step in new[] { 3.0, 5, 13, 41, 14, 14, 15, 14, 23, 49, 31 }.Concat(Enumerable.Repeat(13.0, 150)).Concat(Enumerable.Repeat(-17.0, 80)))
        {
            y = Math.Max(0, y + step);
            sv.Offset = new Vector(0, y);
            Pump(1);
        }
        Assert.NotNull(panel);
        Assert.True(panel!.CheckedRows > 0);
        Assert.Equal(0, panel.StaleRows);
        win.Close();
    }
}
