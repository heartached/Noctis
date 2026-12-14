using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings memory (12-01): every page a visit or the warm-up built stays in the tree for the
/// rest of the session, about 90 MB managed once all thirteen were built (style instances,
/// templates, composition visuals), and taking the pages out of the tree frees only half of it:
/// a control keeps its template and composition visuals while it lives. So a while after the
/// sheet closes the window lets this view go and builds the next one ahead, as at start-up (the
/// shell, the other pages waiting for their first visit): the sheet then opens as on the first
/// open of a session, on the same page (the selected page lives in the view model).
/// Not while the sheet shows, not while a search is typed, not while Settings has work running
/// (a download, an install, a scan, an import), a plugin's page or view is open, or a window of
/// its own is open, and not when no page beyond the one showing was ever built.
/// </summary>
public partial class SettingsView
{
    /// <summary>How long the sheet stays closed before this view is replaced.
    /// GitHub #286 (12-14): 30 s, was 3 min: the pages' ~115 MB sat there long after the sheet closed
    /// (measured: 200 MB idle, 399 MB a minute after closing), which reads as memory never given back.</summary>
    internal static TimeSpan ReleaseAfterClosed = TimeSpan.FromSeconds(30);

    /// <summary>How often a held-back release looks again (work running, or no quiet moment).</summary>
    internal static TimeSpan ReleaseRetry = TimeSpan.FromSeconds(30);

    /// <summary>How long a release waits for a quiet moment before it goes ahead without one
    /// (GitHub #286). With a song playing and the lyrics page, Cover Flow or the visualizer on
    /// screen no moment is ever quiet, so the closed sheet's pages stayed for the whole session.
    /// The release is a page a step (<see cref="ReleaseStepGap"/>), so each block is short; work
    /// running in Settings, a typed search or the sheet showing still hold it back for good.</summary>
    internal static TimeSpan ReleaseQuietWaitMax = TimeSpan.FromMinutes(2);

    // When the release first found no quiet moment (Environment.TickCount64; 0: not waiting).
    private long _quietWaitSince;

    /// <summary>
    /// The gap between the release's steps (12-13): letting the whole view go at once blocked the UI
    /// thread for one long stretch (headless Debug probe, every page visited: 489-774 ms, a gen-1
    /// collection inside it; the owner saw ~120 ms on an idle page with a song playing). The built
    /// pages leave the tree first, one per step (2-55 ms each in that probe), back to their
    /// start-up state (deferred, as if never visited); then the window lets the rest go.
    /// </summary>
    internal static TimeSpan ReleaseStepGap = TimeSpan.FromMilliseconds(50);

    /// <summary>The release has started taking pages out: it goes on to the end even though the
    /// view no longer looks built (an open in between puts the pages back as the warm-up does).</summary>
    private bool _releaseUnderway;

    private DispatcherTimer? _releaseTimer;

    /// <summary>The window's say on whether now is a moment the release cannot be seen
    /// (<see cref="QuietMoment"/>); null lets it run as soon as this view allows.</summary>
    public Func<bool>? IsQuietMoment { get; set; }

    /// <summary>Raised (UI thread) when this view should be let go; the window does it
    /// (<see cref="MainWindow.ReleaseSettingsView"/>).</summary>
    public event EventHandler? ReleaseRequested;

    /// <summary>MainWindow: the Settings sheet closed.</summary>
    public void OnSheetClosed()
    {
        _releaseTimer ??= CreateReleaseTimer();
        _releaseTimer.Stop();
        _releaseTimer.Interval = ReleaseAfterClosed;
        _quietWaitSince = 0;
        _releaseTimer.Start();
    }

    private DispatcherTimer CreateReleaseTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background);
        timer.Tick += (_, _) =>
        {
            var outcome = CanRelease();
            if (outcome == ReleaseOutcome.Nothing && _releaseUnderway) outcome = ReleaseOutcome.Release;
            // Busy, shown, or not a moment nobody can see a short block: look again shortly.
            if (outcome == ReleaseOutcome.Wait || (outcome == ReleaseOutcome.Release && !QuietEnough()))
            {
                timer.Interval = ReleaseRetry;
                return;
            }
            // One built page out of the tree per step, then the rest at once.
            if (outcome == ReleaseOutcome.Release && DeferOneBuiltPage())
            {
                _releaseUnderway = true;
                timer.Interval = ReleaseStepGap;
                return;
            }
            timer.Stop();
            _releaseUnderway = false;
            if (outcome == ReleaseOutcome.Release) ReleaseRequested?.Invoke(this, EventArgs.Empty);
        };
        return timer;
    }

    /// <summary>A quiet moment, or the wait for one has lasted <see cref="ReleaseQuietWaitMax"/>.</summary>
    private bool QuietEnough()
    {
        if (IsQuietMoment?.Invoke() != false) return true;
        var now = Environment.TickCount64;
        if (_quietWaitSince == 0) _quietWaitSince = now;
        return now - _quietWaitSince >= ReleaseQuietWaitMax.TotalMilliseconds;
    }

    /// <summary>Takes one visited page out of the tree, back among the pages waiting for their
    /// first visit (the next open warms it up again, as at start-up). Not the page that shows when
    /// the sheet opens, nor one the warm-up is part way through. False when none is left.</summary>
    private bool DeferOneBuiltPage()
    {
        if (_tabHost is null) return false;
        foreach (var (tab, name) in TabPanels)
        {
            if (tab == _shownTab || _partialPages.ContainsKey(tab) || _deferredTabPages.ContainsKey(tab)) continue;
            if (this.FindControl<Control>(name) is not { } page || !ReferenceEquals(page.Parent, _tabHost)) continue;
            _tabHost.Children.Remove(page);
            _deferredTabPages[tab] = page;
            return true;
        }
        return false;
    }

    /// <summary>No release pending (the sheet opened, or the window let this view go: a running
    /// timer would hold the view until it fires).</summary>
    internal void StopReleaseTimer() => _releaseTimer?.Stop();

    internal enum ReleaseOutcome { Release, Nothing, Wait }

    /// <summary>Whether this view may be replaced now (see the class remarks).</summary>
    internal ReleaseOutcome CanRelease()
    {
        if (IsEffectivelyVisible) return ReleaseOutcome.Wait;
        if (!string.IsNullOrWhiteSpace(SettingsSearchBox.Text)) return ReleaseOutcome.Wait;
        if (DataContext is SettingsViewModel vm)
        {
            if (HasWorkRunning(vm)) return ReleaseOutcome.Wait;
            if (vm.IsPluginDetailOpen || vm.IsPluginViewOpen) return ReleaseOutcome.Wait;
        }
        if (TopLevel.GetTopLevel(this) is Window { OwnedWindows.Count: > 0 }) return ReleaseOutcome.Wait;
        // Only the shell and the page showing were ever built: a new view would hold the same.
        var built = TabPanels.Length - _deferredTabPages.Count;
        return built > 1 || _partialPages.Count > 0 ? ReleaseOutcome.Release : ReleaseOutcome.Nothing;
    }

    /// <summary>Work started from Settings whose progress its pages show.</summary>
    internal static bool HasWorkRunning(SettingsViewModel vm) =>
        vm.IsDownloadingUpdate || vm.IsCheckingForUpdate || vm.IsDevDownloading || vm.IsInstallingMusicVideoTool
        || vm.IsMediaServerBusy || vm.IsComputerLinkBusy || vm.IsScanning || vm.IsTidalBusy
        || vm.IsPlayCountImportRunning || vm.OfficialPlugins.Any(p => p.IsBusy);
}
