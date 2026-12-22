using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-16 on the lyrics page: the save status line ("Couldn't save the lyrics", "Kept the
/// old file") pushed the page up when it showed; and UI Automation failed for the whole window
/// while word-synced lines showed (E_FAIL from FindAll on Windows). The peer walks here ask every
/// peer what the Windows bridge asks; they find nothing wrong headlessly (cause not found yet).
/// </summary>
[Collection("MetadataServiceStatics")]
public class LyricsPage1216Tests
{
    private readonly ITestOutputHelper _o;
    public LyricsPage1216Tests(ITestOutputHelper o) => _o = o;

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    private sealed class StubMetadata : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }

    private const string WordSynced =
        "[00:01.00]<00:01.00>Hello <00:01.50>world<00:02.00>\n" +
        "[00:03.00]<00:03.00>Second <00:03.40>line <00:03.80>here<00:04.20>\n" +
        "[00:05.00]<00:05.00>Third <00:05.40>one<00:06.00>\n";

    private static (Window Win, LyricsView View, LyricsViewModel Vm) Mount()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var library = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), library);
        vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(WordSynced));
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1280, Height = 800, Content = view };
        win.Show();
        PumpFor(150);
        return (win, view, vm);
    }

    private static void PumpFor(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(4);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void SaveStatusLine_MovesNothing_AndShowsUnderThePlayer()
    {
        var (win, view, vm) = Mount();
        try
        {
            var bar = view.FindControl<PlaybackBarView>("LyricsPlaybackBar")!;
            var line = view.FindControl<TextBlock>("SaveStatusLine")!;
            var stack = view.FindControl<StackPanel>("LeftContentStack")!;
            var before = bar.TranslatePoint(default, view)!.Value;
            var stackBefore = stack.Bounds;
            Assert.False(line.IsVisible);

            vm.SaveStatusText = "Couldn't save the lyrics.";
            PumpFor(60);

            Assert.True(line.IsVisible);
            Assert.Equal(before, bar.TranslatePoint(default, view)!.Value);
            Assert.Equal(stackBefore, stack.Bounds);
            // Under the player, on screen, its whole height drawn.
            var top = line.TranslatePoint(default, view)!.Value;
            Assert.True(top.Y > before.Y + bar.Bounds.Height, $"status at {top.Y}, player ends at {before.Y + bar.Bounds.Height}");
            Assert.True(top.Y + line.Bounds.Height <= view.Bounds.Height);
            Assert.True(line.Bounds.Height >= 14);
            Assert.True(line.Bounds.Width > 50);

            vm.SaveStatusText = string.Empty;
            PumpFor(30);
            Assert.Equal(before, bar.TranslatePoint(default, view)!.Value);
        }
        finally { win.Close(); }
    }

    /// <summary>Every automation peer under <paramref name="root"/>, asked what a screen reader
    /// asks (children, parent, name, bounds, type, patterns); each failure as "type: exception".</summary>
    private static object? Hidden(AutomationPeer peer, string method, params object[] args)
    {
        try { return typeof(AutomationPeer).GetMethod(method)!.Invoke(peer, args); }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    internal static List<string> WalkPeers(Control root, ITestOutputHelper? log = null, bool lastFirst = false,
        HashSet<AutomationPeer>? seenOut = null)
    {
        var failures = new List<string>();
        var seen = seenOut ?? new HashSet<AutomationPeer>();
        var count = 0;
        void Visit(AutomationPeer peer, int depth)
        {
            if (!seen.Add(peer) || depth > 200) return;
            count++;
            var who = peer is ControlAutomationPeer cp ? $"{cp.Owner.GetType().Name}#{cp.Owner.Name}" : peer.GetType().Name;
            void Ask(string what, Action a)
            {
                try { a(); }
                catch (Exception ex) { failures.Add($"{who} {what}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); }
            }
            Ask("name", () => peer.GetName());
            Ask("bounds", () =>
            {
                var r = peer.GetBoundingRectangle();
                if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Width) || !double.IsFinite(r.Height))
                    throw new InvalidOperationException($"bounds not finite: {r}");
            });
            Ask("type", () => peer.GetAutomationControlType());
            Ask("class", () => peer.GetClassName());
            Ask("id", () => peer.GetAutomationId());
            Ask("offscreen", () => peer.IsOffscreen());
            Ask("enabled", () => peer.IsEnabled());
            Ask("focus", () => peer.HasKeyboardFocus());
            Ask("content", () => peer.IsContentElement());
            Ask("control", () => peer.IsControlElement());
            Ask("help", () => peer.GetHelpText());
            Ask("live", () => peer.GetLiveSetting());
            Ask("labeledby", () => peer.GetLabeledBy());
            Ask("parent", () => peer.GetParent());
            // Not in the reference assembly (Avalonia's private API), but what the Windows bridge calls.
            Ask("visual root", () => Hidden(peer, "GetVisualRoot"));
            Ask("automation root", () => { if (Hidden(peer, "GetAutomationRoot") is null) throw new InvalidOperationException("no automation root"); });
            Ask("to screen", () =>
            {
                if (Hidden(peer, "ToScreen", peer.GetBoundingRectangle()) is Rect r
                    && (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Width) || !double.IsFinite(r.Height)))
                    throw new InvalidOperationException($"screen bounds not finite: {r}");
            });
            Ask("placeholder", () => peer.GetPlaceholderText());
            Ask("landmark", () => peer.GetLandmarkType());
            Ask("heading", () => peer.GetHeadingLevel());
            Ask("item type", () => peer.GetItemType());
            Ask("item status", () => peer.GetItemStatus());
            Ask("accelerator", () => peer.GetAcceleratorKey());
            Ask("access key", () => peer.GetAccessKey());
            Ask("localized type", () => peer.GetLocalizedControlType());
            Ask("focusable", () => peer.IsKeyboardFocusable());
            Ask("scroll", () => { if (peer.GetProvider<IScrollProvider>() is { } p) { _ = p.HorizontalScrollPercent; _ = p.VerticalScrollPercent; _ = p.VerticalViewSize; _ = p.VerticallyScrollable; } });
            Ask("value", () => { if (peer.GetProvider<IValueProvider>() is { } p) _ = p.Value; });
            Ask("range", () => { if (peer.GetProvider<IRangeValueProvider>() is { } p) { _ = p.Value; _ = p.Minimum; _ = p.Maximum; } });
            Ask("toggle", () => { if (peer.GetProvider<IToggleProvider>() is { } p) _ = p.ToggleState; });
            Ask("selection", () => { if (peer.GetProvider<ISelectionProvider>() is { } p) _ = p.GetSelection(); });
            Ask("selitem", () => { if (peer.GetProvider<ISelectionItemProvider>() is { } p) { _ = p.IsSelected; _ = p.SelectionContainer; } });
            Ask("expand", () => { if (peer.GetProvider<IExpandCollapseProvider>() is { } p) _ = p.ExpandCollapseState; });
            IReadOnlyList<AutomationPeer> children = Array.Empty<AutomationPeer>();
            Ask("children", () => children = peer.GetChildren());
            foreach (var child in lastFirst ? children.Reverse() : children)
            {
                if (seen.Contains(child))
                {
                    failures.Add($"{who}: lists {(child as ControlAutomationPeer)?.Owner.GetType().Name}#{(child as ControlAutomationPeer)?.Owner.Name} a second time in the tree (a cycle or two parents)");
                    continue;
                }
                Ask("child parent", () =>
                {
                    if (!ReferenceEquals(child.GetParent(), peer))
                        throw new InvalidOperationException($"child {child.GetType().Name} names another parent");
                });
                Visit(child, depth + 1);
            }
        }
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(root);
        Visit(rootPeer, 0);
        // What a UIA client checks while it walks (Navigate parent / siblings, FragmentRoot): each
        // peer's parent lists it among its children, and the parents lead up to the window.
        foreach (var peer in seen)
        {
            if (ReferenceEquals(peer, rootPeer)) continue;
            var who = peer is ControlAutomationPeer cp ? $"{cp.Owner.GetType().Name}#{cp.Owner.Name}" : peer.GetType().Name;
            try
            {
                var parent = peer.GetParent();
                if (parent is null) { failures.Add($"{who}: no parent"); continue; }
                if (!parent.GetChildren().Contains(peer))
                    failures.Add($"{who}: not among its parent's ({(parent as ControlAutomationPeer)?.Owner.GetType().Name}) children");
                var up = peer;
                for (var i = 0; i < 500 && up is not null && !ReferenceEquals(up, rootPeer); i++) up = up.GetParent();
                if (!ReferenceEquals(up, rootPeer)) failures.Add($"{who}: its parents never reach the window");
            }
            catch (Exception ex) { failures.Add($"{who} consistency: {ex.GetType().Name}: {ex.Message}"); }
        }
        log?.WriteLine($"{count} peers: " + string.Join(", ", seen.OfType<ControlAutomationPeer>().GroupBy(p => p.Owner.GetType().Name).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
        return failures;
    }

    [AvaloniaFact]
    public void LyricsPage_WordSyncedLines_EveryAutomationPeerAnswers()
    {
        var (win, view, vm) = Mount();
        try
        {
            vm.IsSynced = true;
            vm.HasSyncedLyricsAvailable = true;
            PumpFor(100);
            var failures = WalkPeers(win, _o);
            Assert.True(failures.Count == 0, string.Join("\n\n", failures.Take(5)));
        }
        finally { win.Close(); }
    }


    /// <summary>
    /// Lead 12-16: with word-synced lyrics on the page, UI Automation failed for the whole window
    /// (FindAll(Descendants): E_FAIL every time, playing or paused). Long word-timed lyrics move
    /// their word cells from line to line (RecycledCellTemplate); a screen reader that had seen a
    /// cell under its old line kept it there, and once that line listed its children again the
    /// cell's peer was left with no parent although it stands in the new line: a break in the
    /// tree a UIA client cannot walk past.
    /// </summary>
    [AvaloniaFact]
    public void LyricsPage_WordCellsMovedBetweenLines_KeepAWalkableTree()
    {
        var (lines, _) = TtmlParser.Parse(LyricsWordLayerGarbageTests.SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var template = (Noctis.Helpers.RecycledCellTemplate)view.Resources["WordCellTemplate"]!;
        var win = new Window { Width = 1100, Height = 800, Content = view };
        win.Show();
        try
        {
            vm.LyricLines.ReplaceAll(lines!);
            typeof(LyricsViewModel).GetField("_hasSyncedLyrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, true);
            PumpFor(60);
            ((DispatcherTimer)typeof(LyricsViewModel).GetField("_lyricsSyncTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(vm)!).Stop();

            var all = vm.LyricLines;
            for (var i = 3; i < 20; i++)
            {
                // A screen reader looks at the page, then the song moves on a line. Every other
                // look goes from the last line up (reading backwards), so a line that took cells
                // lists them before the line that let them go lists its own again (lead 12-16:
                // the probe ended at a sung line's word list).
                Assert.Empty(WalkPeers(win, lastFirst: i % 2 == 0));
                LongLyricsWindowTests.PlayAt(vm, all[i].Timestamp!.Value + TimeSpan.FromMilliseconds(300));
                PumpFor(20);
            }
            Assert.True(template.Reused > 10, $"reused {template.Reused}");
            var failures = WalkPeers(win, _o);
            Assert.True(failures.Count == 0, string.Join("\n", failures.Take(8)));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void LyricsPage_InTheMainWindow_EveryAutomationPeerAnswers()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (lines, _) = TtmlParser.Parse(LyricsWordLayerGarbageTests.SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var main = new MainWindow { Width = 1200, Height = 800 };
        main.Show();
        try
        {
            var host = main.FindControl<ContentControl>("PageHost")!;
            host.Content = new LyricsView { DataContext = vm };
            vm.LyricLines.ReplaceAll(lines!);
            typeof(LyricsViewModel).GetField("_hasSyncedLyrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, true);
            vm.IsSynced = true;
            vm.HasSyncedLyricsAvailable = true;
            PumpFor(80);
            for (var i = 3; i < 8; i++)
            {
                LongLyricsWindowTests.PlayAt(vm, vm.LyricLines[i].Timestamp!.Value + TimeSpan.FromMilliseconds(300));
                PumpFor(20);
            }
            var failures = WalkPeers(main, _o);
            Assert.True(failures.Count == 0, string.Join("\n", failures.Take(8)));
        }
        finally { main.Close(); }
    }

    /// <summary>
    /// Lead 12-16 (probe on the live page after ~45 s of word-synced playback, then paused): the
    /// window's FindAll failed for good at a sung line's word list. A UI Automation client holds
    /// the elements it has seen; when the song moves on, word cells move from one line's word list
    /// to another's (RecycledCellTemplate), the new list names them first, and when a held old
    /// list is asked for its children again Avalonia sets the moved cells' parent to none, though
    /// they stand in the new list. That break in the tree stays until the new list changes.
    /// </summary>
    [AvaloniaFact]
    public void LyricsPage_HeldPeersOfMovedWordCells_LeaveNoBreakInTheTree()
    {
        var (lines, _) = TtmlParser.Parse(LyricsWordLayerGarbageTests.SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var template = (Noctis.Helpers.RecycledCellTemplate)view.Resources["WordCellTemplate"]!;
        var win = new Window { Width = 1100, Height = 800, Content = view };
        win.Show();
        try
        {
            vm.LyricLines.ReplaceAll(lines!);
            typeof(LyricsViewModel).GetField("_hasSyncedLyrics", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, true);
            PumpFor(60);
            ((DispatcherTimer)typeof(LyricsViewModel).GetField("_lyricsSyncTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(vm)!).Stop();

            var held = new HashSet<AutomationPeer>();
            var all = vm.LyricLines;
            var failures = new List<string>();
            for (var i = 3; i < 20 && failures.Count == 0; i++)
            {
                WalkPeers(win, seenOut: held);                 // the client sees the page
                LongLyricsWindowTests.PlayAt(vm, all[i].Timestamp!.Value + TimeSpan.FromMilliseconds(300));
                PumpFor(20);
                WalkPeers(win, seenOut: held);                 // the lists the cells moved to name them
                foreach (var peer in held.ToList()) peer.GetChildren();   // the held old lists asked again
                failures = WalkPeers(win);
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures.Take(8)));
            Assert.True(template.Reused > 10, $"reused {template.Reused}");
            // The word cells are not in the tree at all: the line's button reads the line.
            Assert.DoesNotContain(held.OfType<ControlAutomationPeer>(), p => p.Owner.FindAncestorOfType<Noctis.Controls.LyricWordLayer>() is not null);
            Assert.Contains(held.OfType<ControlAutomationPeer>(), p => p.Owner is Noctis.Controls.LyricWordLayer);
        }
        finally { win.Close(); }
    }
}
