using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Music folders on drives that come and go (Discord, jfoifs). Follows them with a
/// <see cref="FolderAvailabilityMonitor"/> while Hide songs when their drive is disconnected or
/// Watch Folders is on, and on a confirmed change:
/// <list type="bullet">
/// <item>Switch on: the library leaves the folders that are away out of every list
/// (<see cref="ILibraryService.SetOfflineFoldersAsync"/>, nothing deleted or saved) and the
/// queue marks their songs missing.</item>
/// <item>A folder back (either switch): watched again (Watch Folders) and scanned on its own
/// (<see cref="ILibraryService.RescanFolderAsync"/>), so songs added meanwhile appear without a
/// restart. A folder missing at start counts as away from the start.</item>
/// </list>
/// Both off: nothing is followed and the library shows every song, as before.
/// </summary>
public sealed class OfflineFoldersCoordinator : IDisposable
{
    private readonly ILibraryService _library;
    private readonly Func<AppSettings> _settings;
    private readonly Action _refreshWatcher;
    private readonly Action<IReadOnlyList<string>, IReadOnlyList<string>>? _markQueue;
    private readonly FolderAvailabilityMonitor _monitor;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _started;
    private List<string> _roots = new();
    private bool _disposed;

    /// <param name="settings">The live settings (MusicFolders, the two switches).</param>
    /// <param name="refreshWatcher">Rebuilds the folder watchers (ILibraryWatcherService.Refresh).</param>
    /// <param name="markQueue">Songs under the folders lost / returned: the queue's missing marks.</param>
    public OfflineFoldersCoordinator(ILibraryService library, Func<AppSettings> settings, Action refreshWatcher,
        Action<IReadOnlyList<string>, IReadOnlyList<string>>? markQueue = null, FolderAvailabilityMonitor? monitor = null)
    {
        _library = library;
        _settings = settings;
        _refreshWatcher = refreshWatcher;
        _markQueue = markQueue;
        _monitor = monitor ?? new FolderAvailabilityMonitor(LocalFolderAvailabilityProbe.Instance, library.KnownFilesUnder,
            volumes: library.FolderVolumes);
        _monitor.Changed += OnChanged;
        _library.ScanAborted += OnScanAborted;
    }

    public FolderAvailabilityMonitor Monitor => _monitor;

    /// <summary>After the library has loaded (with the switch on it already left out the folders
    /// that were away; otherwise they are looked at once now).</summary>
    public Task StartAsync() => ApplySettingsAsync();

    /// <summary>A switch or the music folders changed.</summary>
    public Task SettingsChangedAsync() => ApplySettingsAsync();

    /// <summary>A drive arrived or left (Windows' WM_DEVICECHANGE: its drive roots), or a watcher
    /// lost its folder (no volume named: every folder is looked at).</summary>
    public void Nudge(IReadOnlyCollection<string>? volumes = null)
    {
        if (_monitor.IsRunning) _monitor.Nudge(volumes);
    }

    private static List<string> Roots(AppSettings s) =>
        LibraryService.BuildIncludeRoots(s.MusicFolders ?? new List<string>(), s)
            .Where(r => !LibraryService.IsUriRoot(r))
            .ToList();

    private async Task ApplySettingsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            var s = _settings();
            var hide = s.HideSongsOnDisconnectedDrives;
            if (!hide && !s.WatchFoldersEnabled)
            {
                _monitor.Stop();
                _started = false;
                await ShowEverythingAsync().ConfigureAwait(false);
                return;
            }

            var roots = Roots(s);
            if (!_started)
            {
                _started = true;
                if (hide && _library.OfflineFolders.Count > 0)
                {
                    // LoadAsync looked already: no second look at the drives.
                    _monitor.SetRoots(roots, _library.OfflineFolders.Where(o => roots.Any(r => FolderPathMatch.IsSame(r, o))));
                }
                else
                {
                    _monitor.SetRoots(roots);
                    await _monitor.CheckAllNowAsync().ConfigureAwait(false);
                }
                _monitor.Start();
            }
            else
            {
                var added = roots.Where(r => !_roots.Any(o => FolderPathMatch.IsSame(o, r))).ToList();
                _monitor.SetRoots(roots);
                // A folder just added is taken as there; one look tells (the others are left alone).
                if (added.Count > 0) _monitor.Nudge(added);
            }
            _roots = roots;

            if (hide) await _library.SetOfflineFoldersAsync(_monitor.Offline).ConfigureAwait(false);
            else await ShowEverythingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Drives", $"applying the drive settings failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ShowEverythingAsync()
    {
        if (_library.OfflineFolders.Count > 0)
            await _library.SetOfflineFoldersAsync(Array.Empty<string>()).ConfigureAwait(false);
    }

    private void OnScanAborted(object? sender, string[] roots)
    {
        // A scan could not reach these: look at them now (a share gone has no device message).
        if (roots.Length > 0) Nudge(roots);
    }

    private void OnChanged(object? sender, FolderAvailabilityChange change) => _ = ApplyChangeAsync(change);

    /// <summary>Internal for tests: what a confirmed change does.</summary>
    internal async Task ApplyChangeAsync(FolderAvailabilityChange change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            var s = _settings();
            var hide = s.HideSongsOnDisconnectedDrives;
            if (hide)
            {
                await _library.SetOfflineFoldersAsync(_monitor.Offline).ConfigureAwait(false);
                try { _markQueue?.Invoke(change.Lost, change.Returned); }
                catch (Exception ex) { DebugLog.Write("Drives", $"queue marks failed: {ex.Message}"); }
            }
            // A watcher on a drive that left is dead; one on a drive back must be made.
            if (s.WatchFoldersEnabled && change.Lost.Count + change.Returned.Count > 0)
                _refreshWatcher();
            foreach (var folder in change.Returned)
            {
                if (_disposed) return;
                // The folder alone (the others stay asleep): new, changed and deleted files apply.
                await _library.RescanFolderAsync(s.MusicFolders, folder).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Drives", $"applying a drive change failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _monitor.Changed -= OnChanged;
        _library.ScanAborted -= OnScanAborted;
        _monitor.Dispose();
    }
}
