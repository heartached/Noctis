using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>Music folders that went away and came back in one confirmed step.</summary>
public sealed record FolderAvailabilityChange(IReadOnlyList<string> Lost, IReadOnlyList<string> Returned);

/// <summary>
/// Notices a music folder going away (an SD card or USB drive pulled out, a share gone) and
/// coming back (Discord, jfoifs). Off the UI thread, and cheap:
/// <list type="bullet">
/// <item>A folder that is there is looked at only when something says its drive changed: a
/// volume arriving or leaving (<see cref="Nudge"/>: Windows' WM_DEVICECHANGE, a watcher
/// error, a scan that could not reach it) or the mounted-volume table changing (read every few
/// seconds; no disk is touched by that). So a sleeping external disk is never woken by this.</item>
/// <item>A folder that is there on a removable drive (SD card, USB stick: nothing that spins down)
/// is also looked at once a minute, the net under the device messages.</item>
/// <item>A folder that is away is looked for again after 5 s, then less and less often (up to
/// 30 s), and at once on a nudge. A missing drive answers at once; an offline share is given
/// up after <see cref="Options.ProbeTimeout"/>, and not asked again while that check still hangs.</item>
/// <item>A change counts only when a second look <see cref="Options.ConfirmDelay"/> later sees
/// the same, so a drive that blinks for a second or two changes nothing.</item>
/// <item>Coming back needs the same folder (<see cref="FolderPresence.Check"/>): another card in
/// the same slot, or an empty mount point, stays away.</item>
/// </list>
/// </summary>
public sealed class FolderAvailabilityMonitor : IDisposable
{
    public sealed record Options
    {
        /// <summary>How often the mounted-volume table is compared (and due checks run).</summary>
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
        /// <summary>The second look before a change counts.</summary>
        public TimeSpan ConfirmDelay { get; init; } = TimeSpan.FromSeconds(3);
        /// <summary>A check with no answer by then means "not there".</summary>
        public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);
        /// <summary>A folder that is away is looked for again after this, doubling up to <see cref="OfflineRetryMax"/>.</summary>
        public TimeSpan OfflineRetryFirst { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan OfflineRetryMax { get; init; } = TimeSpan.FromSeconds(30);
        /// <summary>The slow net: a folder that is there, on a removable drive (nothing that spins
        /// down), is looked at this often even with no device message.</summary>
        public TimeSpan RemovableCheckInterval { get; init; } = TimeSpan.FromSeconds(60);
        /// <summary>Nudges arriving within this are one (a card raises several device messages).</summary>
        public TimeSpan NudgeDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    }

    private sealed class Root
    {
        public required string Path;
        public bool Present = true;
        /// <summary>The other state, seen once and waiting for the second look at <see cref="ConfirmAt"/>.</summary>
        public bool? Candidate;
        public long ConfirmAt;
        public long NextRetry;
        public long RetryStepMs;
        public bool Removable;
        public long NextNetCheck;
        /// <summary>The last check; while it has not answered (a hung share) no new one starts.</summary>
        public Task<FolderPresence.State>? Running;
    }

    private readonly IFolderAvailabilityProbe _probe;
    private readonly Func<string, IReadOnlyList<string>> _knownFiles;
    private readonly Options _o;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private Dictionary<string, Root> _roots = new(PathComparison.Comparer);
    private bool _nudgedAll;
    private readonly HashSet<string> _nudgedVolumes = new(PathComparison.Comparer);
    private HashSet<string>? _lastVolumes;
    private CancellationTokenSource? _cts;

    private readonly FolderVolumes? _volumes;

    /// <param name="knownFiles">The library's songs under a folder (for the same-folder check).</param>
    /// <param name="volumes">The volume each folder was last seen on (the same-folder check).</param>
    public FolderAvailabilityMonitor(IFolderAvailabilityProbe probe, Func<string, IReadOnlyList<string>> knownFiles, Options? options = null,
        FolderVolumes? volumes = null)
    {
        _volumes = volumes;
        _probe = probe;
        _knownFiles = knownFiles;
        _o = options ?? new Options();
    }

    /// <summary>Raised on the monitor's thread after a confirmed change.</summary>
    public event EventHandler<FolderAvailabilityChange>? Changed;

    /// <summary>The folders away right now.</summary>
    public IReadOnlyList<string> Offline
    {
        get { lock (_gate) return _roots.Values.Where(r => !r.Present).Select(r => r.Path).ToArray(); }
    }

    public bool IsRunning { get { lock (_gate) return _cts != null; } }

    private static long Now => Environment.TickCount64;

    /// <summary>The music folders to follow. A folder already followed keeps its state; a new one
    /// starts as there, or as away when it is in <paramref name="offline"/>.</summary>
    public void SetRoots(IEnumerable<string> roots, IEnumerable<string>? offline = null)
    {
        var away = new HashSet<string>(offline ?? Array.Empty<string>(), PathComparison.Comparer);
        lock (_gate)
        {
            var next = new Dictionary<string, Root>(PathComparison.Comparer);
            foreach (var path in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                if (next.ContainsKey(path)) continue;
                if (_roots.TryGetValue(path, out var known)) { next[path] = known; continue; }
                var root = new Root { Path = path, NextNetCheck = Now + (long)_o.RemovableCheckInterval.TotalMilliseconds };
                try { root.Removable = _probe.IsOnRemovableDrive(path); } catch { }
                if (away.Contains(path)) MarkAway(root, Now);
                next[path] = root;
            }
            _roots = next;
        }
        Wake();
    }

    /// <summary>Looks at every folder once, now, and takes what it finds as the state (no second
    /// look, no <see cref="Changed"/>): the start of the app.</summary>
    public async Task CheckAllNowAsync()
    {
        Root[] roots;
        lock (_gate) roots = _roots.Values.ToArray();
        var results = await Task.WhenAll(roots.Select(async r => (Root: r, State: await CheckAsync(r).ConfigureAwait(false))))
            .ConfigureAwait(false);
        var now = Now;
        lock (_gate)
        {
            foreach (var (r, state) in results)
            {
                r.Candidate = null;
                if (state == FolderPresence.State.Present) r.Present = true;
                else MarkAway(r, now);
            }
        }
    }

    public void Start()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_cts != null) return;
            _cts = cts = new CancellationTokenSource();
        }
        _ = Task.Run(() => RunAsync(cts.Token));
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
        }
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Something says drives changed: the folders on <paramref name="volumes"/> (drive
    /// roots or mount points; a music folder itself counts too) are looked at, or every folder
    /// when none is named.</summary>
    public void Nudge(IReadOnlyCollection<string>? volumes = null)
    {
        lock (_gate)
        {
            if (volumes == null || volumes.Count == 0) _nudgedAll = true;
            else _nudgedVolumes.UnionWith(volumes.Where(v => !string.IsNullOrWhiteSpace(v)));
        }
        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        _lastVolumes = Volumes();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(NextDelay(), ct).ConfigureAwait(false);
                bool nudged;
                lock (_gate) nudged = _nudgedAll || _nudgedVolumes.Count > 0;
                if (nudged) await Task.Delay(_o.NudgeDelay, ct).ConfigureAwait(false);
                while (_wake.CurrentCount > 0) _wake.Wait(0);
                await PassAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                DebugLog.Write("Drives", $"folder check failed: {ex.Message}");
            }
        }
    }

    private TimeSpan NextDelay()
    {
        var now = Now;
        var next = now + (long)_o.PollInterval.TotalMilliseconds;
        lock (_gate)
        {
            foreach (var r in _roots.Values)
            {
                if (r.Candidate != null) next = Math.Min(next, r.ConfirmAt);
                if (!r.Present) next = Math.Min(next, r.NextRetry);
                if (r.Present && r.Removable) next = Math.Min(next, r.NextNetCheck);
            }
        }
        return TimeSpan.FromMilliseconds(Math.Max(10, next - now));
    }

    /// <summary>One round: which folders are due, their checks side by side, then the changes.</summary>
    internal async Task PassAsync()
    {
        var volumes = Volumes();
        var changedVolumes = new HashSet<string>(PathComparison.Comparer);
        if (_lastVolumes != null)
        {
            changedVolumes.UnionWith(volumes);
            changedVolumes.SymmetricExceptWith(_lastVolumes);
        }
        _lastVolumes = volumes;

        var now = Now;
        var due = new List<Root>();
        lock (_gate)
        {
            var all = _nudgedAll;
            changedVolumes.UnionWith(_nudgedVolumes);
            _nudgedAll = false;
            _nudgedVolumes.Clear();
            foreach (var r in _roots.Values)
            {
                var touched = all || OnAny(r.Path, changedVolumes);
                if (touched && !r.Present) r.RetryStepMs = (long)_o.OfflineRetryFirst.TotalMilliseconds;
                var net = r.Present && r.Removable && now >= r.NextNetCheck;
                if (net) r.NextNetCheck = now + (long)_o.RemovableCheckInterval.TotalMilliseconds;
                if (touched || net || (r.Candidate != null && now >= r.ConfirmAt) || (!r.Present && now >= r.NextRetry))
                    due.Add(r);
            }
        }
        if (due.Count == 0) return;

        var results = await Task.WhenAll(due.Select(async r => (Root: r, State: await CheckAsync(r).ConfigureAwait(false))))
            .ConfigureAwait(false);

        var lost = new List<string>();
        var returned = new List<string>();
        now = Now;
        lock (_gate)
        {
            foreach (var (r, state) in results)
            {
                if (!_roots.TryGetValue(r.Path, out var live) || !ReferenceEquals(live, r)) continue; // dropped meanwhile
                Observe(r, state == FolderPresence.State.Present, now, lost, returned);
            }
        }
        if (lost.Count + returned.Count == 0) return;
        DebugLog.Write("Drives", $"music folders away: {string.Join(", ", lost)}{(lost.Count > 0 && returned.Count > 0 ? "; " : "")}" +
                                 (returned.Count > 0 ? $"back: {string.Join(", ", returned)}" : ""));
        try { Changed?.Invoke(this, new FolderAvailabilityChange(lost, returned)); }
        catch (Exception ex) { DebugLog.Write("Drives", $"folder change handler failed: {ex.Message}"); }
    }

    private void Observe(Root r, bool present, long now, List<string> lost, List<string> returned)
    {
        if (present == r.Present)
        {
            r.Candidate = null;
            if (!r.Present) Backoff(r, now);
            return;
        }
        if (r.Candidate == present && now >= r.ConfirmAt)
        {
            r.Candidate = null;
            if (present)
            {
                r.Present = true;
                returned.Add(r.Path);
            }
            else
            {
                MarkAway(r, now);
                lost.Add(r.Path);
            }
            return;
        }
        if (r.Candidate != present)
        {
            r.Candidate = present;
            r.ConfirmAt = now + (long)_o.ConfirmDelay.TotalMilliseconds;
        }
    }

    private void MarkAway(Root r, long now)
    {
        r.Present = false;
        r.RetryStepMs = (long)_o.OfflineRetryFirst.TotalMilliseconds;
        r.NextRetry = now + r.RetryStepMs;
    }

    private void Backoff(Root r, long now)
    {
        r.RetryStepMs = Math.Min(Math.Max(1, r.RetryStepMs) * 2, (long)_o.OfflineRetryMax.TotalMilliseconds);
        r.NextRetry = now + r.RetryStepMs;
    }

    private async Task<FolderPresence.State> CheckAsync(Root r)
    {
        // Still hanging from last time (an offline share): no second thread on it; not there.
        if (r.Running is { IsCompleted: false }) return FolderPresence.State.Missing;
        IReadOnlyList<string> known;
        try { known = _knownFiles(r.Path); }
        catch { known = Array.Empty<string>(); }
        return await FolderPresence.CheckAsync(_probe, r.Path, known, _o.ProbeTimeout, t => r.Running = t, _volumes).ConfigureAwait(false);
    }

    /// <summary>The music folder is on (or is, or holds) one of <paramref name="volumes"/>.</summary>
    private static bool OnAny(string folder, HashSet<string> volumes)
    {
        foreach (var v in volumes)
            if (FolderPathMatch.IsSame(folder, v) || FolderPathMatch.IsInside(folder, v) || FolderPathMatch.IsInside(v, folder))
                return true;
        return false;
    }

    private HashSet<string> Volumes()
    {
        try { return new HashSet<string>(_probe.MountedVolumes(), PathComparison.Comparer); }
        catch { return new HashSet<string>(PathComparison.Comparer); }
    }

    public void Dispose() => Stop();
}
