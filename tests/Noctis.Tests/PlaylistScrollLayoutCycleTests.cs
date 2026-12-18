using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 (owner: "fix that scrolling lag inside playlists"): a playlist whose songs come in
/// album runs (whole albums added, or sorted by album) shows an album header above the first
/// song of each run, so its rows have two heights. Scrolling such a list made Avalonia's layout
/// loop run its full ten rounds again and again ("Layout cycle detected", 8,416 warnings in one
/// 10 s scroll of a 3,000-song album-ordered playlist, measured live), where the Songs page and
/// a playlist without runs logged none. These tests scroll the real playlist page and count
/// those warnings.
/// </summary>
public class PlaylistScrollLayoutCycleTests
{
    private readonly ITestOutputHelper _output;
    public PlaylistScrollLayoutCycleTests(ITestOutputHelper output) => _output = output;

    internal static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    /// <summary>Counts Avalonia's layout warnings while a test runs.</summary>
    private sealed class LayoutSink : ILogSink, IDisposable
    {
        private readonly ILogSink? _previous = Logger.Sink;
        public List<string> Messages { get; } = new();
        public LayoutSink() => Logger.Sink = this;
        public void Dispose() => Logger.Sink = _previous;
        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning && area == LogArea.Layout;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Messages.Add(messageTemplate);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
            => Messages.Add(messageTemplate + " " + string.Join(",", propertyValues));
    }

    /// <summary>Songs in album runs of uneven length (1 to 12), as a playlist built from whole albums.</summary>
    internal static List<Track> AlbumRunTracks(int count)
    {
        var lengths = new[] { 1, 3, 12, 2, 7, 1, 1, 5, 9, 4, 1, 11, 2, 6, 1, 8 };
        var tracks = new List<Track>(count);
        var album = 0;
        while (tracks.Count < count)
        {
            var run = lengths[album % lengths.Length];
            var albumId = Guid.NewGuid();
            for (var i = 0; i < run && tracks.Count < count; i++)
                tracks.Add(new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {tracks.Count}", Artist = $"Artist {album % 37}",
                    AlbumArtist = $"Artist {album % 37}", Album = $"Album {album}", AlbumId = albumId,
                    TrackNumber = i + 1, Duration = TimeSpan.FromSeconds(180 + i), FilePath = $"C:/m/{tracks.Count}.flac",
                    DateAdded = new DateTime(2025, 1, 1),
                });
            album++;
        }
        return tracks;
    }

    internal static async Task<(Window Win, PlaylistView View, ListBox List, ScrollViewer Sv)> Mount(List<Track> tracks)
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "Runs", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(pl);
        var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window { Width = 1600, Height = 1000, Content = view };
        win.Show();
        var list = view.FindControl<ListBox>("TrackList")!;
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline && !list.GetRealizedContainers().Any())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
        // 12-17e (design D): the page scrolls as one; the list has no scroll viewer of its own.
        var sv = view.FindControl<ScrollViewer>("PageScrollViewer")!;
        return (win, view, list, sv);
    }

    /// <summary>Scrolls down and back up in wheel-glide sized steps, one layout pass per step
    /// (a frame), and returns the layout cycle warnings logged.</summary>
    private static List<string> ScrollAndCount(Window win, ScrollViewer sv, double step, int steps)
    {
        using var sink = new LayoutSink();
        for (var dir = 1; dir >= -1; dir -= 2)
            for (var i = 0; i < steps; i++)
            {
                sv.Offset = new Vector(0, Math.Max(0, sv.Offset.Y + dir * step));
                win.UpdateLayout();
                Pump(1);
            }
        return sink.Messages.Where(m => m.Contains("Layout cycle", StringComparison.Ordinal)).ToList();
    }

    [AvaloniaFact]
    public async Task AlbumRunPlaylist_ScrollsWithoutLayoutCycles()
    {
        var (win, _, _, sv) = await Mount(AlbumRunTracks(800));
        // A page of 50 rows under the header since 12-17e (the rest are on later pages).
        Assert.True(sv.Extent.Height > sv.Viewport.Height * 2, "the page must be long enough to scroll");

        var cycles = ScrollAndCount(win, sv, step: 37, steps: 160);

        _output.WriteLine($"layout cycle warnings: {cycles.Count}");
        foreach (var g in cycles.GroupBy(c => c).OrderByDescending(g => g.Count()).Take(5))
            _output.WriteLine($"{g.Count(),5}  {g.Key}");
        Assert.Empty(cycles);
        win.Close();
    }

    /// <summary>Removing songs near the top re-stamps the rows on screen (run starts move, so
    /// headers show or hide on rows that are not recycled): that must not loop the layout either.</summary>
    [AvaloniaFact]
    public async Task RemovingSongs_RestampsWithoutLayoutCycles()
    {
        var (win, view, _, sv) = await Mount(AlbumRunTracks(300));
        var vm = (PlaylistViewModel)view.DataContext!;
        sv.Offset = new Vector(0, 600);
        win.UpdateLayout();
        Pump();
        using var sink = new LayoutSink();
        for (var i = 0; i < 12; i++)
        {
            var song = vm.Tracks[8 + i % 5];
            await vm.RemoveTrackCommand.ExecuteAsync(song);
            Pump(3);
            win.UpdateLayout();
        }
        var cycles = sink.Messages.Where(m => m.Contains("Layout cycle", StringComparison.Ordinal)).ToList();
        _output.WriteLine($"layout cycle warnings: {cycles.Count}");
        Assert.Empty(cycles);
        win.Close();
    }
}
