using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Noctis.Plugins.YouTubeImport;

/// <summary>
/// "Add from YouTube": search or paste a link, pick a format, download the audio into the
/// library folder, tagged and with cover art. Deliberately not a YouTube browser — results
/// exist only to be added to the user's own library. Moved from the app's
/// YouTubeDownloadViewModel (10-29) with three additions: the format choice, a download folder
/// that can be changed here, and the recent downloads. 1.0.5: a playlist link lists its songs,
/// with "Download all".
/// </summary>
public partial class YouTubeImportViewModel : ObservableObject
{
    private readonly IYouTubeImporter _service;
    private readonly HttpClient _http;
    private readonly ImportState _state;
    private readonly CancellationToken _lifetime;
    private readonly Func<string, bool>? _showAlbum;
    private readonly Func<string, bool>? _showTrack;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _batchCts;
    private bool _attached;
    /// <summary>Thumbnails load a few at a time: a playlist has hundreds of rows.</summary>
    private readonly SemaphoreSlim _thumbnailGate = new(6, 6);

    /// <summary>Rows of a search get their picture at once; a longer list (a playlist) loads each
    /// row's picture when the row comes on screen (<see cref="ResultRow.EnsureThumbnail"/>).</summary>
    internal const int EagerThumbnails = 30;
    /// <summary>"Download all" downloads this many songs at a time.</summary>
    internal const int BatchConcurrency = 2;
    /// <summary>"Download all" gives up after this many songs in a row failed (YouTube refusing every one).</summary>
    internal const int BatchMaxFailuresInARow = 3;

    [ObservableProperty] private string _query = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSkeleton), nameof(ShowResults), nameof(ShowEmpty), nameof(ShowPlaylistBar))]
    private bool _isSearching;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusMessage = string.Empty;

    [ObservableProperty] private bool _toolInstalled;
    [ObservableProperty] private bool _isInstallingTool;
    [ObservableProperty] private double _installProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolVersion))]
    private string _toolVersionText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestination))]
    private string _destinationFolder = string.Empty;
    public bool HasDestination => !string.IsNullOrWhiteSpace(DestinationFolder);

    /// <summary>The user picked a folder here (Reset goes back to the default next to the music folders).</summary>
    public bool HasCustomFolder => !string.IsNullOrWhiteSpace(_state.DownloadFolder);

    public ObservableCollection<ResultRow> Results { get; } = new();
    public bool HasResults => Results.Count > 0;

    // ── Playlist (1.0.5) ──

    /// <summary>"Name · 27 songs" above the rows while they are a playlist's; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaylist), nameof(ShowPlaylistBar), nameof(ShowDownloadAll), nameof(ShowRecent))]
    private string _playlistTitle = string.Empty;

    /// <summary>"27 songs", or "First 1,000 of 2,345 songs" for a list that was cut.</summary>
    [ObservableProperty] private string _playlistCountText = string.Empty;

    /// <summary>The rows are a playlist's songs.</summary>
    public bool IsPlaylist => PlaylistTitle.Length > 0;

    /// <summary>The pasted song link came from this playlist ("Show playlist" lists it); null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaylistOffer), nameof(ShowPlaylistBar))]
    private string? _playlistOfferUrl;
    public bool HasPlaylistOffer => !string.IsNullOrEmpty(PlaylistOfferUrl);

    /// <summary>"Download all" is running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadAll))]
    private bool _isDownloadingAll;

    /// <summary>"Downloading 3 of 27" while "Download all" runs.</summary>
    [ObservableProperty] private string _batchText = string.Empty;

    /// <summary>The strip above the rows: a playlist's name and "Download all", or the offer to show one.</summary>
    public bool ShowPlaylistBar => !ShowSetup && !IsSearching && HasResults && (IsPlaylist || HasPlaylistOffer);
    public bool ShowDownloadAll => IsPlaylist && !IsDownloadingAll;
    public bool ShowSetup => !ToolInstalled;

    // Body states (exactly one shows): setup, skeleton while searching, the result cards, or
    // the one-line empty hint.
    public bool ShowSkeleton => !ShowSetup && IsSearching;
    public bool ShowResults => !ShowSetup && !IsSearching && HasResults;
    public bool ShowEmpty => !ShowSetup && !IsSearching && !HasResults;
    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);
    public bool HasToolVersion => !ShowSetup && !string.IsNullOrEmpty(ToolVersionText);

    /// <summary>The formats on offer: M4A always, MP3 and Opus only with ffmpeg.</summary>
    public IReadOnlyList<AudioFormat> Formats { get; }
    [ObservableProperty] private AudioFormat _selectedFormat;

    public ObservableCollection<RecentDownload> Recent { get; } = new();
    public bool HasRecent => Recent.Count > 0;
    /// <summary>The recent list shows, except under a playlist: its rows say what was downloaded,
    /// and the list (it fills up as "Download all" runs) would take their room.</summary>
    public bool ShowRecent => HasRecent && !IsPlaylist;

    /// <summary>
    /// A newer yt-dlp exists than the copy in use. The plugin keeps its own copy current by itself,
    /// so this only stays true for a copy it may not replace (PATH, e.g. Chocolatey/winget, or a
    /// custom path): the footer then offers Update, which installs the plugin's own copy — it takes
    /// priority over PATH (YtDlpTool.Resolve). An old PATH copy can quietly return no results.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowToolUpdate))]
    private bool _toolUpdateAvailable;
    public bool ShowToolUpdate => ToolUpdateAvailable && ToolInstalled && !IsInstallingTool;
    partial void OnIsInstallingToolChanged(bool value) => OnPropertyChanged(nameof(ShowToolUpdate));

    /// <summary>Set by the view: opens a folder picker and returns the chosen folder, or null.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    /// <param name="lifetime">Cancelled when the plugin stops: downloads still running end then.</param>
    /// <param name="showAlbum">Shows a library album in Noctis (<see cref="IPluginHost.ShowAlbum"/>); null = no Show button.</param>
    /// <param name="showTrack">Shows a library song in Noctis, scrolled to (<see cref="IPluginHost.ShowTrack"/>, API 1.10).</param>
    public YouTubeImportViewModel(IYouTubeImporter service, HttpClient http, ImportState state, CancellationToken lifetime = default, string? initialQuery = null,
        Func<string, bool>? showAlbum = null, Func<string, bool>? showTrack = null)
    {
        _showAlbum = showAlbum;
        _showTrack = showTrack;
        _service = service;
        _http = http;
        _state = state;
        _lifetime = lifetime;
        Results.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(ShowResults));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(ShowPlaylistBar));
        };
        Recent.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRecent));
            OnPropertyChanged(nameof(ShowRecent));
        };
        Formats = service.HasFfmpeg ? AudioFormat.All : new[] { AudioFormat.M4a };
        _selectedFormat = Formats.FirstOrDefault(f => f.Key == _state.Format) ?? AudioFormat.Default;
        ToolInstalled = service.Tool.IsAvailable;
        DestinationFolder = service.ResolveDownloadFolder();
        StatusMessage = HasDestination ? string.Empty : NoFolderMessage;
        Attach();
        _ = CheckToolUpdateAsync();
        if (!string.IsNullOrWhiteSpace(initialQuery))
        {
            Query = initialQuery;
            _ = Search();
        }
    }

    internal const string NoFolderMessage = "Add a music folder in Settings → Library first, or choose a download folder.";

    partial void OnSelectedFormatChanged(AudioFormat value)
    {
        if (value is not null) _state.SetFormat(value.Key);
    }

    partial void OnToolInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSetup));
        OnPropertyChanged(nameof(ShowSkeleton));
        OnPropertyChanged(nameof(ShowResults));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasToolVersion));
        OnPropertyChanged(nameof(ShowToolUpdate));
        OnPropertyChanged(nameof(ShowPlaylistBar));
    }

    private void OnRecentChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) ReloadRecent();
        else Dispatcher.UIThread.Post(ReloadRecent);
    }

    private void ReloadRecent()
    {
        Recent.Clear();
        foreach (var r in _state.Recent) Recent.Add(r);
    }

    /// <summary>A view shows this model (again: the plugin hands a running "Download all" to the
    /// next window, see <see cref="YouTubeImportPlugin.CreateView"/>): follow the shared state.</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        // The last view's going cancelled this: pictures of rows that come on screen now need a live one.
        if (_searchCts is { IsCancellationRequested: true }) _searchCts = new CancellationTokenSource();
        ReloadRecent();
        _state.RecentChanged += OnRecentChanged;
    }

    /// <summary>The view went away: stop listening to the shared state, end a search. A running
    /// "Download all" goes on (the songs land in the library; the next window shows it again).</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _state.RecentChanged -= OnRecentChanged;
        _searchCts?.Cancel();
    }

    private async Task RefreshVersionAsync()
    {
        if (!ToolInstalled) { ToolVersionText = string.Empty; ToolUpdateAvailable = false; return; }
        var v = await _service.Tool.GetVersionAsync(CancellationToken.None);
        ToolVersionText = YtDlpParsing.VersionLabel(v, _service.Tool.LatestKnownVersion);
        ToolUpdateAvailable = !string.IsNullOrWhiteSpace(v) && YtDlpParsing.IsNewer(_service.Tool.LatestKnownVersion, v);
    }

    /// <summary>Opening the window: show the version, then the quiet once-per-session update check.</summary>
    private async Task CheckToolUpdateAsync()
    {
        try
        {
            await RefreshVersionAsync();
            if (!ToolInstalled) return;
            await _service.Tool.EnsureSessionUpdateCheckAsync();
            await RefreshVersionAsync();
        }
        catch { /* the version note is cosmetic */ }
    }

    [RelayCommand]
    private async Task InstallTool()
    {
        if (IsInstallingTool) return;
        IsInstallingTool = true;
        InstallProgress = 0;
        StatusMessage = "Downloading yt-dlp…";
        try
        {
            // Progress<T> made here already reports on the UI thread: no second Dispatcher hop.
            // A report still queued when the install returns must not overwrite "yt-dlp is ready."
            var downloading = true;
            var detail = new Progress<DownloadReport>(r =>
            {
                if (downloading) StatusMessage = $"Downloading yt-dlp · {DownloadFormat.Format(r.BytesPerSec, r.Eta)}";
            });
            try { await _service.Tool.InstallAsync(new Progress<double>(p => InstallProgress = p), _lifetime, detail); }
            finally { downloading = false; }
            ToolInstalled = true;
            StatusMessage = "yt-dlp is ready.";
            await RefreshVersionAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't install yt-dlp — {ex.Message}";
        }
        finally
        {
            IsInstallingTool = false;
        }
    }

    [RelayCommand]
    private async Task ChangeFolder()
    {
        if (PickFolder is null) return;
        string? picked;
        try { picked = await PickFolder(); }
        catch (Exception ex) { StatusMessage = "Couldn't open the folder picker — " + ex.Message; return; }
        if (string.IsNullOrWhiteSpace(picked)) return;
        _state.SetDownloadFolder(picked);
        RefreshDestination();
    }

    [RelayCommand]
    private void ResetFolder()
    {
        _state.SetDownloadFolder(null);
        RefreshDestination();
    }

    private void RefreshDestination()
    {
        DestinationFolder = _service.ResolveDownloadFolder();
        OnPropertyChanged(nameof(HasCustomFolder));
        if (HasDestination && StatusMessage == NoFolderMessage) StatusMessage = string.Empty;
        else if (!HasDestination) StatusMessage = NoFolderMessage;
    }

    [RelayCommand]
    private void ClearRecent() => _state.ClearRecent();

    [RelayCommand]
    private async Task Search()
    {
        var q = Query?.Trim() ?? string.Empty;
        if (q.Length == 0) return;
        if (!ToolInstalled) { StatusMessage = "Install yt-dlp first."; return; }

        if (IsDownloadingAll) { StatusMessage = BatchBusyMessage; return; }

        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        IsSearching = true;
        var isPlaylist = YtDlpParsing.LooksLikePlaylistUrl(q);
        StatusMessage = isPlaylist ? "Reading playlist…" : YtDlpParsing.LooksLikeYouTubeUrl(q) ? "Reading link…" : "Searching…";
        try
        {
            List<YouTubeTrackInfo> found;
            YouTubePlaylist? playlist = null;
            string? offer = null;
            if (isPlaylist)
            {
                playlist = await _service.ListPlaylistAsync(q, cts.Token);
                found = playlist?.Entries.ToList() ?? new List<YouTubeTrackInfo>();
            }
            else if (YtDlpParsing.LooksLikeYouTubeUrl(q))
            {
                var info = await _service.ResolveAsync(q, cts.Token);
                found = info is null ? new List<YouTubeTrackInfo>() : new List<YouTubeTrackInfo> { info };
                // A song opened from a playlist: the link gives that song, as before; the rest is one press away.
                if (info is not null && YtDlpParsing.PlaylistOfVideoLink(q) is { } listId) offer = YtDlpParsing.PlaylistUrl(listId);
            }
            else
            {
                found = await _service.SearchAsync(q, cts.Token);
            }
            if (cts.IsCancellationRequested) return;

            Results.Clear();
            foreach (var info in found)
            {
                var row = new ResultRow(info, this);
                // Downloaded before: say so instead of offering it again.
                if (_state.FindDownloaded(info.Id) is { } earlier) MarkAlreadyThere(row, earlier);
                Results.Add(row);
            }
            PlaylistTitle = playlist is null ? string.Empty : playlist.Title;
            PlaylistCountText = playlist is null ? string.Empty : PlaylistCount(playlist);
            PlaylistOfferUrl = offer;
            StatusMessage = found.Count == 0 ? (isPlaylist ? EmptyPlaylistMessage : "Nothing found.") : string.Empty;
            foreach (var row in Results.Take(EagerThumbnails).ToList())
                row.EnsureThumbnail();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusMessage = $"Search failed — {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts)) IsSearching = false;
        }
    }

    internal const string EmptyPlaylistMessage = "No songs found in this playlist. It may be private or empty.";
    internal const string BatchBusyMessage = "Wait for Download all to finish, or stop it first.";

    /// <summary>"27 songs"; "First 1,000 of 2,345 songs" for a list cut at the cap.</summary>
    internal static string PlaylistCount(YouTubePlaylist playlist)
    {
        var n = playlist.Entries.Count;
        if (playlist.IsCut)
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"First {n:N0} of {playlist.TotalCount:N0} songs");
        return n == 1 ? "1 song" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{n:N0} songs");
    }

    /// <summary>Lists the playlist the pasted song came from.</summary>
    [RelayCommand]
    private Task ShowPlaylist()
    {
        if (PlaylistOfferUrl is not { Length: > 0 } url) return Task.CompletedTask;
        Query = url;
        return Search();
    }

    /// <summary>
    /// Downloads every song of the playlist that is not in the library yet, <see cref="BatchConcurrency"/>
    /// at a time, in playlist order. A song that fails is passed over; <see cref="BatchMaxFailuresInARow"/>
    /// failures in a row end it (YouTube is refusing every one). Stop ends it and the songs in flight.
    /// </summary>
    [RelayCommand]
    private async Task DownloadAll()
    {
        if (IsDownloadingAll || !IsPlaylist) return;
        if (!HasDestination) { StatusMessage = NoFolderMessage; return; }
        var rows = Results.Where(r => !r.IsDone && !r.IsBusy).ToList();
        if (rows.Count == 0) { StatusMessage = "Every song here is already downloaded."; return; }

        var cts = _batchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        IsDownloadingAll = true;
        StatusMessage = string.Empty;
        int next = -1, started = 0, done = 0, failed = 0, failedInARow = 0;
        var gaveUp = false;
        void Show() => BatchText = $"Downloading {Math.Min(started, rows.Count)} of {rows.Count}";
        Show();
        async Task Worker()
        {
            while (!cts.IsCancellationRequested)
            {
                var i = Interlocked.Increment(ref next);
                if (i >= rows.Count) return;
                var row = rows[i];
                // Started meanwhile by its own button: that download is its own, not this run's
                // (counting it here made a song still downloading a "failed" one).
                if (row.IsBusy) continue;
                Interlocked.Increment(ref started);
                Show();
                if (!row.IsDone) await DownloadAsync(row, cts.Token);
                if (row.IsDone)
                {
                    Interlocked.Increment(ref done);
                    Interlocked.Exchange(ref failedInARow, 0);
                }
                else if (!cts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failed);
                    if (Interlocked.Increment(ref failedInARow) >= BatchMaxFailuresInARow)
                    {
                        gaveUp = true;
                        try { cts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                }
            }
        }
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Math.Min(BatchConcurrency, rows.Count)).Select(_ => Worker()));
        }
        finally
        {
            var stopped = cts.IsCancellationRequested && !gaveUp;
            if (ReferenceEquals(_batchCts, cts)) _batchCts = null;
            cts.Dispose();
            IsDownloadingAll = false;
            BatchText = string.Empty;
            StatusMessage = BatchSummary(done, failed, rows.Count, stopped, gaveUp);
        }
    }

    /// <summary>What "Download all" says when it ends.</summary>
    internal static string BatchSummary(int done, int failed, int total, bool stopped, bool gaveUp)
    {
        var songs = total == 1 ? "1 song" : $"{total} songs";
        if (gaveUp) return $"Stopped after {BatchMaxFailuresInARow} songs in a row failed. Downloaded {done} of {songs}.";
        if (stopped) return $"Stopped. Downloaded {done} of {songs}.";
        if (failed == 0 && done == total) return total == 1 ? "Downloaded 1 song." : $"Downloaded all {total} songs.";
        // Fewer than all with none failed: a song was started by its own button meanwhile.
        return failed == 0 ? $"Downloaded {done} of {songs}." : $"Downloaded {done} of {songs}. {failed} failed.";
    }

    /// <summary>Ends "Download all": the songs in flight stop, the ones already downloaded stay.</summary>
    [RelayCommand]
    private void StopAll()
    {
        try { _batchCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Loads the row's picture, at most a few rows at a time.</summary>
    internal async Task LoadThumbnailAsync(ResultRow row)
    {
        var ct = _searchCts?.Token ?? CancellationToken.None;
        try
        {
            await _thumbnailGate.WaitAsync(ct);
            try { await LoadThumbnailAsync(row, ct); }
            finally { _thumbnailGate.Release(); }
        }
        catch (OperationCanceledException) { row.ForgetThumbnailAsk(); }
    }

    private async Task LoadThumbnailAsync(ResultRow row, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(row.Info.ThumbnailUrl)) return;
        try
        {
            using var response = await _http.GetAsync(row.Info.ThumbnailUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return;
            var bytes = await HttpBounded.ReadBytesAsync(response.Content, HttpBounded.MaxImageBytes, ct);
            if (!HttpBounded.LooksLikeImage(bytes)) return;
            using var ms = new MemoryStream(bytes);
            var bitmap = Bitmap.DecodeToWidth(ms, 192);
            await Dispatcher.UIThread.InvokeAsync(() => row.Thumbnail = bitmap);
        }
        catch { /* a missing thumbnail is cosmetic */ }
    }

    private static void MarkAlreadyThere(ResultRow row, DownloadedVideo earlier)
    {
        row.IsDone = true;
        row.Failed = false;
        row.AlbumId = earlier.AlbumId;
        row.TrackId = earlier.TrackId;
        row.StatusText = earlier.InLibrary ? "Already in your library" : "Already downloaded";
    }

    internal const string NotInLibraryMessage = "Couldn't find it in your library. It may have been moved or removed.";

    /// <summary>
    /// Show: the song itself (API 1.10: its album page, scrolled to it), else its album (a record
    /// from 1.0.3 has no song id). Before 1.0.4 a false answer was dropped, so a Show that found
    /// nothing looked like a dead button: it now says so.
    /// </summary>
    internal bool ShowInLibrary(ResultRow row)
    {
        Exception? error = null;
        if (row.TrackId.Length > 0 && TryShow(_showTrack, row.TrackId, ref error)) return true;
        if (row.AlbumId.Length > 0 && TryShow(_showAlbum, row.AlbumId, ref error)) return true;
        StatusMessage = error is null ? NotInLibraryMessage : "Couldn't show it — " + error.Message;
        return false;
    }

    private static bool TryShow(Func<string, bool>? show, string id, ref Exception? error)
    {
        if (show is null) return false;
        // A host without the call (MissingMethodException when the lambda compiles) falls through to the album.
        try { return show(id); }
        catch (Exception ex) { error ??= ex; return false; }
    }

    internal bool CanShowInLibrary => _showAlbum is not null || _showTrack is not null;

    /// <param name="stop">"Download all"'s token (it also ends with the plugin); none = the plugin's own.</param>
    internal async Task DownloadAsync(ResultRow row, CancellationToken stop = default)
    {
        var token = stop.CanBeCanceled ? stop : _lifetime;
        if (row.IsBusy || row.IsDone) return;
        if (!HasDestination) { StatusMessage = NoFolderMessage; return; }
        var id = row.Info.Id ?? string.Empty;
        if (_state.FindDownloaded(id) is { } earlier)
        {
            MarkAlreadyThere(row, earlier);
            return;
        }
        // The same video downloading in this window or another one: never twice at once.
        if (id.Length > 0 && !_state.TryStartDownload(id))
        {
            StatusMessage = "This video is already downloading.";
            return;
        }
        var run = row.BeginRun();
        // Reports come from yt-dlp's reader thread: onto the UI thread, and only into this run
        // while it is still running. Before, each one took two hops (Progress<T> posted, then
        // Dispatcher.Post again), so the import's last "Done" could land after the card had
        // finished and overwrite "In your library".
        var progress = new InlineProgress<YouTubeImportProgress>(p =>
        {
            if (Dispatcher.UIThread.CheckAccess()) row.Report(run, p);
            else Dispatcher.UIThread.Post(() => row.Report(run, p));
        });
        try
        {
            var result = await _service.ImportAsync(row.Info, SelectedFormat ?? AudioFormat.Default, progress, token);
            row.IsDone = true;
            row.AlbumId = result.AlbumId;
            row.TrackId = result.TrackId;
            row.Title = result.Title;
            row.Subtitle = result.Artist;
            if (id.Length > 0) _state.AddDownloaded(new DownloadedVideo(id, result.FilePath, result.AlbumId, result.AddedToLibrary, result.TrackId));
            if (result.AlreadyDownloaded)
                row.StatusText = result.AddedToLibrary ? "Already in your library" : "Already downloaded";
            else
            {
                row.StatusText = result.AddedToLibrary ? "In your library" : "Saved to folder";
                _state.AddRecent(new RecentDownload(result.Title, result.Artist, result.FilePath, DateTimeOffset.Now, result.AddedToLibrary));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            row.Failed = true;
            row.StatusText = "Stopped.";
        }
        catch (Exception ex)
        {
            row.Failed = true;
            row.StatusText = ex.Message.Length > 90 ? ex.Message[..90] + "…" : ex.Message;
            // The row clips long messages; the full one (e.g. "YouTube blocked this download…") goes up top.
            if (ex.Message.Length > 90) StatusMessage = ex.Message;
        }
        finally
        {
            if (id.Length > 0) _state.EndDownload(id);
            row.IsBusy = false;
            _ = RefreshVersionAsync(); // a blocked download may have updated yt-dlp
        }
    }

    public sealed partial class ResultRow : ObservableObject
    {
        private readonly YouTubeImportViewModel _owner;

        public ResultRow(YouTubeTrackInfo info, YouTubeImportViewModel owner)
        {
            Info = info;
            _owner = owner;
            var (artist, title) = YtDlpParsing.InferTags(info);
            Title = title;
            var parts = new List<string> { artist };
            if (!string.IsNullOrWhiteSpace(info.Album) && !string.Equals(info.Album, title, StringComparison.OrdinalIgnoreCase)) parts.Add(info.Album!);
            if (info.DurationText.Length > 0) parts.Add(info.DurationText);
            Subtitle = string.Join(" · ", parts);
            DownloadCommand = new AsyncRelayCommand(() => _owner.DownloadAsync(this));
            ShowCommand = new RelayCommand(() => _owner.ShowInLibrary(this));
        }

        /// <summary>Shows the song in Noctis (its album page, scrolled to it).</summary>
        public IRelayCommand ShowCommand { get; }

        private int _thumbnailAsked;

        /// <summary>Loads the picture once: at once for a search's rows, when the row comes on
        /// screen for a playlist's (the view calls this).</summary>
        public void EnsureThumbnail()
        {
            if (Thumbnail is null && Interlocked.Exchange(ref _thumbnailAsked, 1) == 0) _ = _owner.LoadThumbnailAsync(this);
        }

        /// <summary>The load was cut short (the window closed): the next time on screen asks again.</summary>
        internal void ForgetThumbnailAsk() => Interlocked.Exchange(ref _thumbnailAsked, 0);

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanShow))]
        private string _albumId = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanShow))]
        private string _trackId = string.Empty;

        /// <summary>Done (or downloaded before) and the song or its album is known.</summary>
        public bool CanShow => IsDone && (TrackId.Length > 0 || AlbumId.Length > 0) && _owner.CanShowInLibrary;

        public YouTubeTrackInfo Info { get; }
        public IAsyncRelayCommand DownloadCommand { get; }

        [ObservableProperty] private string _title = string.Empty;
        [ObservableProperty] private string _subtitle = string.Empty;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasThumbnail))]
        private Bitmap? _thumbnail;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowDownload), nameof(IsIndeterminate), nameof(ShowPercent), nameof(HasStatusLine), nameof(BusyText))]
        private bool _isBusy;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowDownload), nameof(CanShow), nameof(DoneText))]
        private bool _isDone;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasStatusLine), nameof(FailedText))]
        private bool _failed;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ProgressText), nameof(IsIndeterminate), nameof(ShowPercent))]
        private double _progress;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DoneText), nameof(BusyText), nameof(FailedText))]
        private string _statusText = string.Empty;

        public bool ShowDownload => !IsBusy && !IsDone;
        public bool HasThumbnail => Thumbnail is not null;
        /// <summary>"42%" on the card while it downloads.</summary>
        public string ProgressText => $"{(int)Math.Round(Math.Clamp(Progress, 0, 1) * 100)}%";
        /// <summary>Busy with no number yet (reading details, yt-dlp starting): the bar sweeps.</summary>
        public bool IsIndeterminate => IsBusy && Progress <= 0;
        /// <summary>The percent beside the bar: only once there is a number.</summary>
        public bool ShowPercent => IsBusy && Progress > 0;
        /// <summary>The card's third line is in use: the bar and its stage, or the error.</summary>
        public bool HasStatusLine => IsBusy || Failed;
        /// <summary>"In your library" beside the check: only when done (the stage line never shows there).</summary>
        public string DoneText => IsDone ? StatusText : string.Empty;
        /// <summary>The stage under the bar: only while busy (the error and "In your library" have their own places).</summary>
        public string BusyText => IsBusy ? StatusText : string.Empty;
        /// <summary>The error on the third line: only when it failed.</summary>
        public string FailedText => Failed ? StatusText : string.Empty;

        private int _run;

        /// <summary>A download starts: busy, no number yet; reports of an earlier run are ignored from now.</summary>
        internal int BeginRun()
        {
            IsBusy = true;
            Failed = false;
            Progress = 0;
            StatusText = "Starting…";
            return ++_run;
        }

        /// <summary>
        /// One report of run <paramref name="run"/>: the stage line, and the bar only forward (a
        /// retry's download starting over at 0%, or a stage without a number, holds it where it is).
        /// Ignored once the run ended or another began.
        /// </summary>
        internal void Report(int run, YouTubeImportProgress p)
        {
            if (run != _run || !IsBusy || IsDone) return;
            if (!string.IsNullOrEmpty(p.Stage)) StatusText = p.Stage;
            var fraction = double.IsFinite(p.Fraction) ? Math.Clamp(p.Fraction, 0, 1) : 0;
            if (fraction > Progress) Progress = fraction;
        }
    }
}
