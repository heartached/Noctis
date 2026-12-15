using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in bench (12-14): the UI-thread cost of opening a playlist page whose songs are already
/// loaded (view built, attached, laid out and settled), in rounds, with the median. Runs only
/// with NOCTIS_PLAYLIST_OPEN_BENCH set to an output file; NOCTIS_PLAYLIST_OPEN_ROUNDS sets the
/// rounds (default 40) and NOCTIS_PLAYLIST_OPEN_SONGS the playlist size (default 2,000).
/// Besides wall time it records the UI thread's own CPU cycles (Windows) and its allocations,
/// which other processes busy on the same PC do not move as much (still compare builds run
/// back to back, interleaved). NOCTIS_PLAYLIST_STYLE_DIAG=1 adds what one row and the page are
/// made of and the styles attached to them; NOCTIS_PLAYLIST_PRUNE_FOREIGN=1 (an experiment, not
/// the app) drops the app-level styles that need a class this page never carries, to price them.
/// </summary>
public class PlaylistOpenStyleBench
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    private static double Mcycles()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        QueryThreadCycleTime(GetCurrentThread(), out var c);
        return c / 1e6;
    }

    private static double Median(List<double> v)
    {
        var s = v.OrderBy(x => x).ToList();
        return s[s.Count / 2];
    }

    /// <summary>The styles attached to each visual (its value store's frames), counted per style,
    /// read by reflection: what styling had to build for these visuals.</summary>
    private static IEnumerable<string> StyleFrames(IEnumerable<Avalonia.Visual> visuals, string label)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var getStore = typeof(Avalonia.AvaloniaObject).GetMethod("GetValueStore", F);
        if (getStore == null) { yield return "no GetValueStore"; yield break; }
        var counts = new Dictionary<string, int>();
        var byType = new Dictionary<string, int>();
        var byOwner = new Dictionary<string, int>();
        var owner = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        void Walk(IEnumerable<Avalonia.Styling.IStyle> styles, string name)
        {
            foreach (var st in styles)
            {
                owner.TryAdd(st, name);
                if (st is Avalonia.Markup.Xaml.Styling.StyleInclude inc && inc.Loaded is { } loaded) Walk(new[] { loaded }, name);
                else if (st is Avalonia.Styling.Styles ss) Walk(ss, name);
                else if (st is Avalonia.Styling.StyleBase sb) Walk(sb.Children, name);
            }
        }
        Walk(Avalonia.Application.Current!.Styles, "app");
        int visualsN = 0, frames = 0;
        foreach (var v in visuals)
        {
            visualsN++;
            var store = getStore.Invoke(v, null)!;
            var framesObj = store.GetType().GetProperty("Frames", F)?.GetValue(store)
                            ?? store.GetType().GetField("_frames", F)?.GetValue(store);
            if (framesObj is not System.Collections.IEnumerable list) { yield return "no frames member on " + store.GetType(); yield break; }
            foreach (var frame in list)
            {
                frames++;
                var src = frame.GetType().GetProperty("Source", F)?.GetValue(frame);
                var key = src switch
                {
                    Avalonia.Styling.Style st => $"{v.GetType().Name} <- Style '{st.Selector}'",
                    Avalonia.Styling.ControlTheme ct => $"{v.GetType().Name} <- ControlTheme {ct.TargetType?.Name}",
                    null => $"{v.GetType().Name} <- {frame.GetType().Name}",
                    _ => $"{v.GetType().Name} <- {src.GetType().Name}",
                };
                counts[key] = counts.GetValueOrDefault(key) + 1;
                byType[v.GetType().Name] = byType.GetValueOrDefault(v.GetType().Name) + 1;
                var own = src == null ? "local" : owner.GetValueOrDefault(src) ?? (src is Avalonia.Styling.ControlTheme ? "theme" : "view/other");
                byOwner[own] = byOwner.GetValueOrDefault(own) + 1;
            }
        }
        yield return $"── style frames, {label}: {visualsN} visuals, {frames} frames ──";
        yield return "  by visual type: " + string.Join(", ", byType.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}"));
        yield return "  by owner: " + string.Join(", ", byOwner.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}"));
        foreach (var kv in counts.OrderByDescending(k => k.Value).Take(label == "one row" ? 200 : 60))
            yield return $"  {kv.Value,5}  {kv.Key}";
    }

    /// <summary>Experiment only: drops every app-level style whose selector needs a class no
    /// control of the open page carries (styles of other pages), to price what they cost here.</summary>
    private static string PruneForeignAppStyles(Control page)
    {
        var classes = new HashSet<string>(page.GetVisualDescendants().OfType<Avalonia.StyledElement>()
            .Concat(Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(page).OfType<Avalonia.StyledElement>())
            .SelectMany(e => e.Classes).Where(c => !c.StartsWith(':')));
        foreach (var extra in new[] { "now-playing", "even", "reorderable", "repeat-dim", "ctrl-selected", "check-mode", "check-cursor", "sel-instant", "plain-track-links", "theme-switching" })
            classes.Add(extra);
        var removed = 0; var kept = 0;
        void Prune(Avalonia.Styling.Styles styles)
        {
            for (var i = styles.Count - 1; i >= 0; i--)
            {
                switch (styles[i])
                {
                    case Avalonia.Markup.Xaml.Styling.StyleInclude { Loaded: Avalonia.Styling.Styles inner }: Prune(inner); break;
                    case Avalonia.Styling.Styles inner: Prune(inner); break;
                    case Avalonia.Styling.Style st when st.Selector != null:
                        var alternatives = st.Selector.ToString()!.Split(',');
                        var possible = alternatives.Any(a => System.Text.RegularExpressions.Regex.Matches(a, @"\.([A-Za-z][\w-]*)")
                            .All(m => classes.Contains(m.Groups[1].Value)));
                        if (possible) kept++; else { styles.RemoveAt(i); removed++; }
                        break;
                }
            }
        }
        foreach (var st in Avalonia.Application.Current!.Styles.OfType<Avalonia.Markup.Xaml.Styling.StyleInclude>())
            if (st.Loaded is Avalonia.Styling.Styles loaded) Prune(loaded);
        return $"pruned {removed} app styles that need a class this page never carries ({kept} kept); classes seen: {classes.Count}";
    }

    [AvaloniaFact]
    public async Task Bench()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_OPEN_BENCH");
        if (string.IsNullOrEmpty(outFile)) return;
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_OPEN_ROUNDS"), out var r) ? r : 40;
        var songs = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_OPEN_SONGS"), out var s) ? s : 2000;
        PlaylistScrollLayoutCycleTests.EnsureAppStyles();
        var tracks = PlaylistScrollLayoutCycleTests.AlbumRunTracks(songs);
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "Big", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(pl);
        var win = new Window { Width = 1600, Height = 1000 };
        win.Show();
        List<double> times = new(), cycles = new(), mbs = new();
        var report = new List<string> { $"── playlist page open, {songs} songs loaded first, {rounds} rounds ──" };
        for (var round = 1; round <= rounds; round++)
        {
            var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
            var deadline = Environment.TickCount64 + 10000;
            while (vm.Tracks.Count < songs && Environment.TickCount64 < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            Dispatcher.UIThread.RunJobs();
            var alloc = GC.GetAllocatedBytesForCurrentThread();
            var c0 = Mcycles();
            var sw = Stopwatch.StartNew();
            var view = new PlaylistView { DataContext = vm };
            win.Content = view;
            win.UpdateLayout();
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            var ms = sw.Elapsed.TotalMilliseconds;
            var mc = Mcycles() - c0;
            var mb = (GC.GetAllocatedBytesForCurrentThread() - alloc) / 1048576.0;
            // Warm rounds only: the first rounds run code the JIT has not optimised yet.
            if (round > rounds / 2) { times.Add(ms); cycles.Add(mc); mbs.Add(mb); }
            var list = view.FindControl<ListBox>("TrackList")!;
            var rows = list.GetRealizedContainers().ToList();
            var rowVisuals = rows.Sum(c => c.GetVisualDescendants().Count() + 1);
            report.Add($"round {round}: {ms:F1} ms, {mc:F0} Mcycles, {mb:F1} MB; rows {rows.Count} of {list.ItemCount}, " +
                       $"{view.GetVisualDescendants().Count()} visuals ({rowVisuals} in rows)");
            if (round == rounds && rows.Count > 1)
            {
                report.Add("one row's visuals by type: " + string.Join(", ", rows[1].GetVisualDescendants().Prepend(rows[1])
                    .GroupBy(v => v.GetType().Name).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
                var rowSet = new HashSet<Avalonia.Visual>(rows.SelectMany(c => c.GetVisualDescendants().Prepend(c)));
                report.Add("page visuals outside rows by type: " + string.Join(", ", view.GetVisualDescendants().Where(v => !rowSet.Contains(v))
                    .GroupBy(v => v.GetType().Name).OrderByDescending(g => g.Count()).Take(25).Select(g => $"{g.Key} {g.Count()}")));
                if (Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_STYLE_DIAG") == "1")
                {
                    // Hidden parts of the page: the outermost hidden visual and how many visuals it holds.
                    var hiddenRoots = view.GetVisualDescendants().OfType<Control>()
                        .Where(c => !c.IsVisible && (c.GetVisualParent() as Control)?.IsEffectivelyVisible != false);
                    report.Add("hidden parts (visuals inside): " + string.Join(", ", hiddenRoots
                        .Select(c => (Name: $"{c.GetType().Name}{(c.Name is { } n ? "#" + n : "")}{(c.Classes.Count > 0 ? "." + string.Join(".", c.Classes) : "")}{(rowSet.Contains(c) ? "(row)" : "")}", N: c.GetVisualDescendants().Count() + 1))
                        .GroupBy(x => x.Name).Select(g => $"{g.Key} x{g.Count()}={g.Sum(x => x.N)}")));
                    report.Add("all controls in the page's logical tree (built, styled): " +
                               Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(view).Count());
                    report.AddRange(StyleFrames(rows[1].GetVisualDescendants().Prepend(rows[1]), "one row")
                        .Concat(StyleFrames(view.GetVisualDescendants().Prepend(view), "whole page")));
                }
            }
            if (round == 1 && Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_PRUNE_FOREIGN") == "1")
                report.Add(PruneForeignAppStyles(view));
            win.Content = null;
            Dispatcher.UIThread.RunJobs();
        }
        win.Close();
        report.Add($"median of rounds {rounds / 2 + 1}-{rounds}: {Median(times):F1} ms (min {times.Min():F1}), {Median(cycles):F0} Mcycles (min {cycles.Min():F0}), {Median(mbs):F2} MB");
        File.AppendAllLines(outFile, report);
    }
}
