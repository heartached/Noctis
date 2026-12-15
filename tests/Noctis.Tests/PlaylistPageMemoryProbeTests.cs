using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 memory of the playlist page: a page that was scrolled and then left (its view taken out
/// of the window, as navigation does) must be collectable, and how much managed memory one
/// scrolled 3,000-song page holds while shown.
/// </summary>
public class PlaylistPageMemoryProbeTests
{
    private readonly ITestOutputHelper _o;
    public PlaylistPageMemoryProbeTests(ITestOutputHelper o) => _o = o;

    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    private static long Settled()
    {
        for (var i = 0; i < 3; i++) { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); }
        return GC.GetTotalMemory(true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference View, Window Win, long Shown)> ShowScrollAndLeave(long before)
    {
        var (win, view, _, sv) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(3000));
        for (var i = 0; i < 120; i++)
        {
            sv.Offset = new Vector(0, sv.Offset.Y + 120);
            win.UpdateLayout();
            Pump(1);
        }
        var shown = Settled() - before;
        win.Content = null; // navigation replaces the page
        Pump();
        return (new WeakReference(view), win, shown);
    }

    [AvaloniaFact]
    public async Task LeftPlaylistPage_IsCollected()
    {
        // On demand only (NOCTIS_PLAYLIST_MEMPROBE=1): in a mixed run a phone-app test's
        // ScrollBarFade timer (Noctis.Mobile, its styles reach every ScrollViewer in this shared
        // test app) roots the page's list (gcroot, 12-01), which the desktop app never loads.
        if (Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_MEMPROBE") != "1") return;
        var before = Settled();
        var (view, win, shown) = await ShowScrollAndLeave(before);
        // Off the stack of the awaited mount (its continuation runs inside its SetResult, which
        // keeps the mount's locals, the view among them, rooted: a test artefact, seen by gcroot).
        await Task.Delay(50);
        await Task.Yield();
        Pump(20);
        var after = Settled();
        var aliveWithWindow = view.IsAlive;
        win.Close();
        Pump(20);
        Settled();
        if (Environment.GetEnvironmentVariable("NOCTIS_PROBE_PAUSE") is { Length: > 0 } marker)
        {
            System.IO.File.WriteAllText(marker, Environment.ProcessId.ToString());
            System.Threading.Thread.Sleep(90000); // a dump is taken meanwhile
        }
        _o.WriteLine($"alive while the window is open: {aliveWithWindow}; after the window closed: {view.IsAlive}");
        _o.WriteLine($"managed while shown (3,000 songs, scrolled): {shown / 1048576.0:0.0} MB; after leaving: {(after - before) / 1048576.0:0.0} MB; view collected: {!view.IsAlive}");
        Assert.False(view.IsAlive, "the left playlist page is still referenced");
    }
}
