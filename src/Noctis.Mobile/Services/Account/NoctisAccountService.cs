using System.Collections.Concurrent;
using System.Text.Json;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Sync;

namespace Noctis.Mobile.Services.Account;

/// <summary>
/// Hands the library's user-state saves to the account service. Create it first, pass it to
/// the <see cref="LibraryService"/> as its sync recorder, then to
/// <see cref="NoctisAccountService"/>, which attaches itself (the library is built before the
/// service that needs it, hence the indirection).
/// </summary>
public sealed class NoctisStateRecorder : ITrackStateRecorder
{
    private volatile ITrackStateRecorder? _target;

    internal void Attach(ITrackStateRecorder target) => _target = target;

    /// <summary>Whether <paramref name="target"/> is the service attached last (the live one).</summary>
    internal bool IsAttached(object target) => ReferenceEquals(_target, target);

    public void RecordTrackStates(IEnumerable<Track> tracks) => _target?.RecordTrackStates(tracks);
}

/// <summary>
/// The phone's account on a desktop Noctis Server: sign-in with a pinned certificate, the
/// desktop's songs as <see cref="SourceType.NoctisServer"/> tracks in the shared library,
/// covers, two-way favorites/ratings/playlists through the sync ledger, plays as scrobbles,
/// and offline downloads.
///
/// Threading: every public method may be called from the UI thread; network and file work
/// runs on the pool. Library tracks are only mutated through <c>marshal</c> (default: the
/// Avalonia UI thread), because their observable properties are bound. Events fire on any
/// thread. <see cref="SyncNowAsync"/> is single-flight: a call while a sync runs gets the
/// running sync's task.
///
/// State rules: a new desktop song takes the catalog's favorite/rating/play count; a known one
/// takes the catalog's favorite/rating unless the phone has an unpushed edit for it, and its
/// play count only grows. Ledger items then apply newest-wins against unpushed phone edits.
/// The phone pushes favorite/rating/dislike changes only (play count 0 and no last-played, so
/// the desktop's max-merge ignores them); plays travel as scrobbles.
/// </summary>
public sealed partial class NoctisAccountService : INoctisAccountService, ITrackStateRecorder
{
    private const int PushChunk = 2000;
    private const int ScrobbleBatch = 500;
    private const int MaxQueuedPlays = 10_000;
    private const int MaxPlaylistTracks = 10_000;
    private const int MaxPlaylistName = 200;
    private const int MaxPlaylistDescription = 2000;
    private const long MaxPushBytes = 3L * 1024 * 1024; // the server refuses bodies over 4 MB
    private const int CoverConcurrency = 4;
    private const int CoverFailureLimit = 8;
    private const int DownloadConcurrency = 2;
    private static readonly TimeSpan CoverMaxAge = TimeSpan.FromDays(30);
    /// <summary>The computer's clock is known to whole seconds (Date): a copy this close to its cover's
    /// change is downloaded again rather than adopted.</summary>
    private static readonly TimeSpan CoverClockSlack = TimeSpan.FromSeconds(2);
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.Ordinal)
    {
        "mp3", "flac", "m4a", "aac", "ogg", "oga", "opus", "wav", "aiff", "aif", "wma", "ape", "wv", "alac",
        "mp4", "m4b", "dsf", "dff",
    };

    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;
    private readonly NoctisHandlerFactory _handlerFactory;
    private readonly NoctisAccountStore _store;
    private readonly string _offlineDir;
    private readonly string _deviceId;
    private readonly Action<Action> _marshal;
    private readonly TimeProvider _time;

    // _gate guards _account, _client, _sync and _pending. Never held across an await.
    private readonly object _gate = new();
    private readonly object _saveGate = new();
    private volatile NoctisAccount? _account;
    private NoctisServerClient? _client;
    private NoctisSyncState _sync;
    private NoctisPendingState _pending;
    /// <summary>Phone track id → desktop song id, the reverse of <see cref="NoctisSyncState.Links"/> (under _gate).</summary>
    private Dictionary<Guid, Guid> _linkedByLocal = new();

    private Task<NoctisSyncResult>? _syncTask;
    private CancellationTokenSource? _syncCts;
    private volatile bool _isSyncing;

    /// <summary>A download on disk. Its size and date are read on first use: the start lists the
    /// names only (IndexDownloads), so thousands of downloads cost no file reads before the first
    /// frame, and a pool pass reads them afterwards (<see cref="ReadDownloadDetails"/>).</summary>
    private sealed class DownloadedFile
    {
        private long _size = -1;   // -1 = not read yet; written last, after _savedUtc
        private DateTime _savedUtc;

        public DownloadedFile(string path) => Path = path;

        public DownloadedFile(string path, long size, DateTime savedUtc)
        {
            Path = path;
            _savedUtc = savedUtc;
            _size = size;
        }

        public string Path { get; }
        public bool IsRead => Volatile.Read(ref _size) >= 0;
        public long Size { get { Read(); return _size; } }
        public DateTime SavedUtc { get { Read(); return _savedUtc; } }

        private void Read()
        {
            if (IsRead) return;
            try
            {
                var info = new FileInfo(Path);
                _savedUtc = info.LastWriteTimeUtc;
                Volatile.Write(ref _size, info.Exists ? info.Length : 0);
            }
            catch (Exception) { Volatile.Write(ref _size, 0); }
        }
    }
    private readonly ConcurrentDictionary<Guid, DownloadedFile> _downloaded = new();
    /// <summary>Songs downloading now, each with its own stop (Remove Download on it).</summary>
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _inFlight = new();
    /// <summary>Songs whose download was removed: a batch that still holds one skips it, and one
    /// that finishes it throws the file away. Cleared when the song is asked for again.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _withdrawn = new();
    /// <summary>Downloads whose song the computer no longer has (<see cref="IsNotOnComputer"/>), kept in offline.json.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _notOnComputer = new();
    /// <summary>A finished download joins <see cref="_downloaded"/> and a removal withdraws it under this,
    /// so a removal can never land between the check and the add.</summary>
    private readonly object _downloadCommit = new();
    private readonly SemaphoreSlim _downloadSlots = new(DownloadConcurrency, DownloadConcurrency);
    private readonly List<Task> _downloadRuns = new();
    private CancellationTokenSource _downloadCts = new();
    private int _dlPending, _dlCompleted, _dlFailed, _dlMissing;
    /// <summary>Songs download runs asked for and have not finished, each with how many running
    /// batches hold it (0: a paused run's, or one an ended process left, still wanted), kept in
    /// downloads.json so the next start resumes them (<see cref="UnfinishedDownloadsAsync"/>). Null
    /// until first used: read then, never on the cold start's path. Under <see cref="_unfinishedGate"/>.</summary>
    private Dictionary<Guid, int>? _unfinished;
    private readonly object _unfinishedGate = new();
    private long _unfinishedSavedAt = long.MinValue / 2;
    /// <summary>A landed song writes the file at most this often (a Download Everything lists
    /// thousands); a batch's start and end always write. A song that landed since is found
    /// downloaded at the next start.</summary>
    private const long UnfinishedSaveEveryMs = 2000;

    /// <summary>Song suffixes from this process's last catalog (download file extensions).</summary>
    private readonly ConcurrentDictionary<Guid, string> _suffixes = new();
    private readonly ConcurrentDictionary<Guid, long> _sizes = new();

    /// <summary>Space downloads and covers always leave free on the phone: "Download everything" on a
    /// desktop library can be far larger than the phone (the owner's is ~306 GB).</summary>
    internal const long StorageReserveBytes = 1536L * 1024 * 1024;

    /// <summary>Free bytes on the volume holding a path; tests substitute a full phone.</summary>
    internal Func<string, long> FreeSpace { get; init; } = DefaultFreeSpace;

    /// <summary>
    /// Completes once the phone's library has read library.json (AndroidApp: after
    /// LibraryService.LoadAsync). A sync waits for it: the Account page is reachable before the
    /// load ends, and importing into a library that has not loaded yet saves library.json with
    /// the desktop's songs only, dropping every local one.
    /// </summary>
    public Task LibraryReady { get; init; } = Task.CompletedTask;

    /// <summary>How long a download may receive nothing before it counts as failed (tests shorten it).</summary>
    internal TimeSpan DownloadStallTimeout { get; init; } = NoctisServerClient.DefaultStallTimeout;

    /// <summary>
    /// This phone has no ALAC decoder: desktop songs that may be ALAC (an MP4-family suffix) are
    /// streamed and downloaded with <c>format=flac</c>, and the desktop sends a lossless FLAC copy
    /// of the ALAC ones (AAC, or a desktop without ffmpeg, still sends the original). Downloads
    /// already on the phone are left as they are.
    /// </summary>
    public bool PreferFlacForAlac { get; init; }

    /// <summary>Reads a file's own tags (MetadataService.ReadTrackMetadata): a download the computer
    /// no longer has, with no row left in the library to tell what it is (one an older version left
    /// behind), is shown by them. Null = "Unknown Title".</summary>
    public Func<string, Track?>? ReadFileTags { get; init; }

    private static bool MayBeAlac(string suffix) => suffix is "m4a" or "mp4" or "m4b" or "alac";

    /// <summary>Whether to ask the desktop for FLAC instead of this song's original.</summary>
    private bool WantsFlac(Guid id)
    {
        if (!PreferFlacForAlac) return false;
        if (_suffixes.TryGetValue(id, out var suffix)) return MayBeAlac(suffix);
        // Before this run's first catalog (suffixes are per process): the codec that catalog mapped,
        // which is "ALAC" only for an MP4-family song at a lossless bitrate (CodecFor).
        return _library.GetTrackById(id) is { SourceType: SourceType.NoctisServer } t && t.Codec == "ALAC";
    }

    private static long DefaultFreeSpace(string path)
    {
        // statvfs on the path itself (Unix DriveInfo accepts any directory); unknown = no limit,
        // so a platform that cannot tell never blocks downloads.
        try { return new DriveInfo(path).AvailableFreeSpace; }
        catch (Exception) { return long.MaxValue; }
    }
    /// <summary>Albums the server had no cover for this process (not re-asked every sync), each with
    /// the cover version the album list named then ("" = none): a cover added on the computer since
    /// changes the version, and the next sync asks again instead of waiting for a restart.</summary>
    private readonly ConcurrentDictionary<Guid, string> _coverMisses = new();

    /// <param name="library">The shared library (desktop songs join it as NoctisServer tracks).</param>
    /// <param name="persistence">For covers (GetArtworkPath) and playlists.json.</param>
    /// <param name="handlerFactory">Builds the TLS handler; the service passes the pin check.</param>
    /// <param name="accountDir">No-backup directory for the account files (Android NoBackupFilesDir).</param>
    /// <param name="offlineDir">Where downloads go (Android FilesDir/offline).</param>
    /// <param name="deviceName">Shown in the desktop's device list (e.g. Build.Model); 1–64 printable chars.</param>
    /// <param name="stateRecorder">The recorder the LibraryService was built with, so phone favorite/rating
    /// edits of desktop songs are queued for the next sync. Null = those edits are not pushed.</param>
    /// <param name="marshal">Runs an action on the UI thread (default Avalonia's dispatcher).</param>
    /// <param name="time">Clock (tests).</param>
    public NoctisAccountService(ILibraryService library, IPersistenceService persistence, NoctisHandlerFactory handlerFactory,
        string accountDir, string offlineDir, string deviceName, NoctisStateRecorder? stateRecorder = null,
        Action<Action>? marshal = null, TimeProvider? time = null)
    {
        _library = library;
        _persistence = persistence;
        _handlerFactory = handlerFactory;
        _store = new NoctisAccountStore(accountDir);
        _offlineDir = Path.GetFullPath(offlineDir);
        DeviceName = SanitizeDeviceName(deviceName);
        _marshal = marshal ?? (a => Avalonia.Threading.Dispatcher.UIThread.Post(a));
        _time = time ?? TimeProvider.System;

        _deviceId = _store.LoadOrCreateDeviceId();
        _account = _store.LoadAccount();
        _sync = _store.LoadSyncState();
        RebuildLinkIndexLocked();
        _pending = _store.LoadPending();
        // A play the last run held for its verdict can no longer get one (the song's clock went
        // with that run): counted only, never sent on to Last.fm.
        for (var i = 0; i < _pending.Plays.Count; i++)
            if (_pending.Plays[i].Scrobble == PlayScrobbleWire.Pending)
                _pending.Plays[i] = _pending.Plays[i] with { Scrobble = PlayScrobbleWire.Of(PlayScrobble.No) };
        IndexDownloads();
        foreach (var hex in _store.LoadOffline().NotOnComputer)
            if (NoctisRemoteIds.TryParseSyncId(hex, out var id)) _notOnComputer[id] = 0;
        LoadCachedAvatar();
        stateRecorder?.Attach(this);
        _recorder = stateRecorder;
        _library.TracksAdded += OnLibraryTracksAdded;
        foreach (var (_, file) in _downloaded) if (file.IsRead) DownloadsReadAtStart++;
        _ = Task.Run(ReadDownloadDetails);
        // Every load, sync and removal can bring rows (new instances) or take the state away.
        _library.LibraryUpdated += (_, _) => RefreshNotOnComputerMarks();
    }

    /// <summary>Tests: downloads whose size and date the constructor read (the cold start's file reads).</summary>
    internal int DownloadsReadAtStart { get; private set; }

    /// <summary>After the start, off the UI thread: every download's size and date, so the Downloads
    /// page and the progress card do not read them on first show.</summary>
    private void ReadDownloadDetails()
    {
        foreach (var (_, file) in _downloaded) _ = file.Size;
    }

    private readonly NoctisStateRecorder? _recorder;

    /// <summary>Tests: unpushed favorite/rating edits and queued plays.</summary>
    internal int PendingTrackCount { get { lock (_gate) return _pending.Tracks.Count; } }
    public int PendingPlayCount { get { lock (_gate) return _pending.Plays.Count; } }

    public string DeviceId => _deviceId;
    public string DeviceName { get; }

    public NoctisAccount? Account => _account;
    public bool IsSignedIn => _account is not null;
    public bool IsSyncing => _isSyncing;

    public event EventHandler? StateChanged;
    public event EventHandler<NoctisSyncProgress>? SyncProgress;
    public event EventHandler<NoctisDownloadProgress>? DownloadProgress;
    public event EventHandler? PlaylistsChanged;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── Sign-in / sign-out ────────────────────────────────────────────────

    public async Task<string> ProbeFingerprintAsync(string serverUrl, CancellationToken ct = default)
        => (await ProbeAsync(serverUrl, ct).ConfigureAwait(false)).Fingerprint;

    public async Task<NoctisProbe> ProbeAsync(string serverUrl, CancellationToken ct = default)
    {
        var url = NoctisServerClient.NormalizeServerUrl(serverUrl);
        var probe = await Task.Run(() => NoctisServerClient.ProbeAsync(_handlerFactory, url, ct), ct).ConfigureAwait(false);
        // The platform's trust only means something for a public name: a certificate that
        // happens to validate at an IP or a home name is still compared by eye.
        return probe with { WebTrusted = probe.WebTrusted && IsPublicAddress(url) };
    }

    /// <summary>Whether <paramref name="url"/> (normalised) is a public https name
    /// (<see cref="Noctis.Services.Server.PublicServerAddress"/>).</summary>
    internal static bool IsPublicAddress(string url)
        => Noctis.Services.Server.PublicServerAddress.TryNormalize(url, out var normal)
           && string.Equals(normal, url, StringComparison.OrdinalIgnoreCase);

    public async Task SignInAtPublicAddressAsync(string serverUrl, string userName, string password, string seenFingerprint,
        CancellationToken ct = default)
    {
        var url = NoctisServerClient.NormalizeServerUrl(serverUrl);
        if (!IsPublicAddress(url))
            throw new NoctisServerException(NoctisErrorKind.InvalidAddress, "Not a public address.");
        var user = (userName ?? string.Empty).Trim();
        if (user.Length == 0 || string.IsNullOrEmpty(password))
            throw new NoctisServerException(NoctisErrorKind.BadCredentials, "Enter your user name and password.");
        var fingerprint = NoctisServerClient.NormalizeFingerprint(seenFingerprint);

        SignInResult result;
        // The password goes only to a certificate the platform trusts for this name (or the
        // one the probe saw): what a browser asks before it sends a password.
        using (var client = new NoctisServerClient(_handlerFactory, url, fingerprint, deviceKey: null, webTrust: true))
            result = await Task.Run(() => client.SignInAsync(user, password, _deviceId, DeviceName, ct), ct).ConfigureAwait(false);

        CompleteSignIn(url, fingerprint, result, user, publicUrl: url);
    }

    public async Task SignInAsync(string serverUrl, string userName, string password, string confirmedFingerprint,
        CancellationToken ct = default)
    {
        var url = NoctisServerClient.NormalizeServerUrl(serverUrl);
        var user = (userName ?? string.Empty).Trim();
        if (user.Length == 0 || string.IsNullOrEmpty(password))
            throw new NoctisServerException(NoctisErrorKind.BadCredentials, "Enter your user name and password.");
        var fingerprint = url.StartsWith("https://", StringComparison.Ordinal)
            ? NoctisServerClient.NormalizeFingerprint(confirmedFingerprint)
            : string.Empty;

        SignInResult result;
        // The pinned handler refuses any other certificate, so this only succeeds against the
        // certificate the user confirmed.
        using (var client = new NoctisServerClient(_handlerFactory, url, fingerprint, deviceKey: null))
            result = await Task.Run(() => client.SignInAsync(user, password, _deviceId, DeviceName, ct), ct).ConfigureAwait(false);

        CompleteSignIn(url, fingerprint, result, user);
    }

    public async Task SignInWithPairingAsync(Noctis.Services.Server.PairingPayload pairing, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        var fingerprint = NoctisServerClient.NormalizeFingerprint(pairing.Fingerprint);
        NoctisServerException? unreachable = null, otherCertificate = null;
        foreach (var url in pairing.ServerUrls)
        {
            try
            {
                SignInResult result;
                // Pinned to the code's fingerprint: a computer at this address with any other
                // certificate fails the TLS handshake, before the secret is written.
                using (var client = new NoctisServerClient(_handlerFactory, url, fingerprint, deviceKey: null))
                    result = await Task.Run(() => client.PairSignInAsync(pairing.Secret, _deviceId, DeviceName, ct), ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(result.User))
                    throw new NoctisServerException(NoctisErrorKind.Server, "The server did not say which account signed in.");
                // The public address joins the others, last: where the phone goes when it is not at home.
                var others = pairing.ServerUrls.Where(u => !string.Equals(u, url, StringComparison.OrdinalIgnoreCase)).ToList();
                if (pairing.PublicUrl is { } known) others.Add(known);
                CompleteSignIn(url, fingerprint, result, result.User!, others, pairing.PublicUrl);
                return;
            }
            // Nothing reached a server that holds the pin there: the next address may.
            catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.CertificateChanged)
            {
                otherCertificate = ex;
            }
            catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.Unreachable or NoctisErrorKind.NotNoctis or NoctisErrorKind.UnknownHost)
            {
                unreachable ??= ex;
            }
        }
        // None of the home addresses: the phone is somewhere else (a photo of the code, a code
        // on a shared screen). The public address, when the computer has one; the secret goes
        // only over a connection the platform trusts for that name, or one that shows the pin.
        if (pairing.PublicUrl is { } publicUrl)
        {
            try
            {
                SignInResult result;
                using (var client = new NoctisServerClient(_handlerFactory, publicUrl, fingerprint, deviceKey: null, webTrust: true))
                    result = await Task.Run(() => client.PairSignInAsync(pairing.Secret, _deviceId, DeviceName, ct), ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(result.User))
                    throw new NoctisServerException(NoctisErrorKind.Server, "The server did not say which account signed in.");
                CompleteSignIn(publicUrl, fingerprint, result, result.User!, pairing.ServerUrls.ToList(), publicUrl);
                return;
            }
            catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.CertificateChanged)
            {
                otherCertificate ??= ex;
            }
            catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.Unreachable or NoctisErrorKind.NotNoctis or NoctisErrorKind.UnknownHost)
            {
                unreachable ??= ex;
            }
        }
        // Something at the code's address that is not the computer which showed it says so;
        // else the computer could not be reached at any of its addresses.
        throw otherCertificate ?? unreachable
              ?? new NoctisServerException(NoctisErrorKind.Unreachable, "Can't reach the desktop.");
    }

    /// <summary>A sign-in the server accepted (password or QR): the account is stored, with its pin.</summary>
    private void CompleteSignIn(string url, string fingerprint, SignInResult result, string user,
        IReadOnlyList<string>? otherUrls = null, string? publicUrl = null)
    {
        var account = new NoctisAccount
        {
            ServerUrl = url,
            OtherServerUrls = otherUrls ?? Array.Empty<string>(),
            PublicUrl = publicUrl,
            UserName = string.IsNullOrWhiteSpace(result.User) ? user : result.User!,
            DeviceKey = result.ApiKey,
            Fingerprint = fingerprint,
            DeviceId = _deviceId,
            DeviceName = DeviceName,
            ServerName = result.Server ?? string.Empty,
            DisplayName = result.DisplayName,
        };
        lock (_gate)
        {
            // Another server or user: nothing from the old checkpoint or queue applies.
            if (!SameIdentity(_sync.ServerUrl, _sync.UserName, account) || !SameIdentity(_pending.ServerUrl, _pending.UserName, account))
            {
                _sync = new NoctisSyncState { ServerUrl = account.ServerUrl, UserName = account.UserName };
                RebuildLinkIndexLocked();
                _pending = new NoctisPendingState { ServerUrl = account.ServerUrl, UserName = account.UserName };
                _store.SaveSyncState(_sync);
                _store.SavePending(_pending);
            }
            _store.SaveAccount(account);
            _client?.Dispose();
            _client = null;
            _account = account;
            _signedOutByComputer = false;
        }
        DebugLog.Write("Account", $"signed in (sync {(result.SyncEnabled ? "on" : "off")} on the desktop)");
        RaiseStateChanged();
        StartAvatarRefresh();
    }

    private static bool SameIdentity(string url, string user, NoctisAccount account) =>
        string.Equals(url, account.ServerUrl, StringComparison.OrdinalIgnoreCase)
        && string.Equals(user, account.UserName, StringComparison.OrdinalIgnoreCase);

    public async Task SignOutAsync(bool removeDownloads, CancellationToken ct = default)
    {
        // Stop whatever is running for this account first.
        Task? running;
        lock (_gate)
        {
            _syncCts?.Cancel();
            running = _syncTask;
        }
        if (running is not null)
        {
            try { await running.ConfigureAwait(false); } catch { /* cancelled or failed: irrelevant now */ }
        }
        await StopDownloadsAsync().ConfigureAwait(false);
        ClearUnfinishedDownloads();
        // Now, not after the desktop's answer below (up to 5 s): downloads the system had paused
        // would otherwise keep their notification and background job.
        RaiseDownloadProgress(calledOff: true);
        await StopUploadsAsync().ConfigureAwait(false);

        NoctisServerClient? client;
        List<Guid> syncedPlaylists;
        lock (_gate)
        {
            client = _account is null ? null : GetClientLocked();
            // The computer's playlists leave with it; the ones the phone made stay the phone's.
            syncedPlaylists = _sync.Playlists.Keys
                .Where(k => !_sync.PhoneMade.Contains(k.ToLowerInvariant()))
                .Select(k => NoctisRemoteIds.TryParseSyncId(k, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty).ToList();
        }

        if (client is not null)
        {
            // Best effort: the key dies on the desktop too. Offline or already revoked is fine.
            try
            {
                using var shortWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                shortWait.CancelAfter(TimeSpan.FromSeconds(5));
                await Task.Run(() => client.SignOutAsync(shortWait.Token), shortWait.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NoctisServerException or OperationCanceledException)
            {
                DebugLog.Write("Account", "sign-out: key not revoked on the desktop (unreachable or already gone)");
            }
        }

        lock (_gate)
        {
            _store.DeleteAccount();
            _store.DeleteSyncData();
            _sync = new NoctisSyncState();
            RebuildLinkIndexLocked();
            _pending = new NoctisPendingState();
            _client?.Dispose();
            _client = null;
            _account = null;
        }
        ClearAvatar();
        RaiseStateChanged();

        var playlistsRemoved = await Task.Run(async () =>
        {
            // Before the library has loaded there is nothing to remove yet, and the load would
            // bring the desktop's songs back. A failed load: remove what there is.
            await LibraryReady.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
            // Downloads kept: their songs stay and play, no longer on a computer (IsNotOnComputer)
            // until a sign-in to one that has them.
            var kept = removeDownloads ? null : new HashSet<Guid>(_downloaded.Keys);
            await _library.RemoveRemoteTracksAsync(kept).ConfigureAwait(false);
            if (kept is not null) await AddRowsForDownloadsWithoutAsync(kept).ConfigureAwait(false);
            _notOnComputer.Clear();
            foreach (var id in kept ?? new HashSet<Guid>()) _notOnComputer[id] = 0;
            SaveOfflineState();
            var removed = false;
            if (syncedPlaylists.Count > 0)
            {
                var ids = syncedPlaylists.ToHashSet();
                var playlists = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false);
                if (playlists.RemoveAll(p => ids.Contains(p.Id)) > 0)
                {
                    await _persistence.SavePlaylistsAsync(playlists).ConfigureAwait(false);
                    removed = true;
                }
                foreach (var id in ids) PlaylistCovers.DeleteOthers(id, PlaylistCoversDirectory, except: null);
            }
            if (removeDownloads) DeleteAllDownloadFiles();
            else DeletePartFiles();
            DeleteSavedLyrics();
            return removed;
        }).ConfigureAwait(false);
        // Only now: a reload on the StateChanged above would still read the desktop's playlists.
        if (playlistsRemoved) RaisePlaylistsChanged();
        DebugLog.Write("Account", $"signed out (downloads {(removeDownloads ? "removed" : "kept")})");
        RaiseDownloadProgress();
        RaiseStateChanged();
    }

    /// <summary>The server rejected the key: forget the account locally (downloads and the
    /// library stay until the user signs in again or signs out).</summary>
    private volatile bool _signedOutByComputer;
    public bool WasSignedOutByComputer => _signedOutByComputer;

    private void ForgetAccountLocally()
    {
        lock (_gate)
        {
            if (_account is null) return;
            _store.DeleteAccount();
            _client?.Dispose();
            _client = null;
            _account = null;
            _signedOutByComputer = true;
        }
        ClearAvatar();
        ClearUnfinishedDownloads();
        DebugLog.Write("Account", "the desktop no longer accepts this phone's key; signed out locally");
        RaiseStateChanged();
    }

    private NoctisServerClient GetClient()
    {
        lock (_gate) return GetClientLocked();
    }

    private NoctisServerClient GetClientLocked()
    {
        var account = _account ?? throw new NoctisServerException(NoctisErrorKind.SignedOut, "Not signed in.");
        // At the account's public address the web certificate counts too; at home, the pin alone.
        return _client ??= new NoctisServerClient(_handlerFactory, account.ServerUrl, account.Fingerprint, account.DeviceKey,
            webTrust: account.IsPublic(account.ServerUrl))
        {
            StallTimeout = DownloadStallTimeout,
        };
    }

    // ── Sync ─────────────────────────────────────────────────────────────

    public Task<NoctisSyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_syncTask is { IsCompleted: false } running) return running;
            if (_account is null) return Task.FromException<NoctisSyncResult>(new NoctisServerException(NoctisErrorKind.SignedOut, "Not signed in."));
            _syncCts?.Dispose();
            _syncCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _syncCts.Token;
            _isSyncing = true;
            _syncTask = Task.Run(() => RunSyncAsync(token), CancellationToken.None);
            return _syncTask;
        }
    }

    /// <summary>1 while a follow-up sync for newly found phone files is queued.</summary>
    private int _pairingSyncQueued;

    /// <summary>
    /// The phone's scan found files it did not have. A desktop song is paired with the phone's
    /// own copy only while a sync imports the catalog (<see cref="UpdateLinks"/>), and that sync
    /// reads the library as it is then: signed in while the first scan of a big library was still
    /// reading files (or a folder added later), every song the scan reached afterwards stayed
    /// twice, the desktop row and the phone's file, until some later sync (Discord #mobile-beta:
    /// fixed only by signing out and in). So a sync follows, after the one running if any.
    /// Only the service attached last answers (an older instance over the same library is dead).
    /// </summary>
    private void OnLibraryTracksAdded(object? sender, IReadOnlyList<Track> added)
    {
        if (!IsSignedIn || (_recorder is not null && !_recorder.IsAttached(this))) return;
        if (!added.Any(t => t.SourceType == SourceType.Local)) return;
        if (Interlocked.Exchange(ref _pairingSyncQueued, 1) == 1) return;
        Task running;
        lock (_gate) running = _syncTask ?? Task.CompletedTask;
        // After the running sync: it may have read the library before these files were in it.
        _ = running.ContinueWith(_ => PairingSyncAsync(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task PairingSyncAsync()
    {
        Interlocked.Exchange(ref _pairingSyncQueued, 0);
        if (!IsSignedIn) return;
        try
        {
            var result = await SyncNowAsync().ConfigureAwait(false);
            DebugLog.Write("Account", $"sync after new phone files: {result.Songs} songs");
        }
        catch (Exception ex)
        {
            DebugLog.Write("Account", $"sync after new phone files failed: {(ex as NoctisServerException)?.Kind.ToString() ?? ex.GetType().Name}");
        }
    }

    private async Task<NoctisSyncResult> RunSyncAsync(CancellationToken ct)
    {
        RaiseStateChanged();
        try
        {
            NoctisSyncResult result;
            try
            {
                result = await SyncCoreAsync(ct).ConfigureAwait(false);
            }
            catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.Unreachable or NoctisErrorKind.CertificateChanged)
            {
                if (!await TryOtherAddressAsync(ct).ConfigureAwait(false)) throw;
                result = await SyncCoreAsync(ct).ConfigureAwait(false);
            }
            RaiseSyncProgress(NoctisSyncStage.Done, 1, 1);
            DebugLog.Write("Account", $"sync done: {result.Songs} songs, {result.Playlists} playlists, " +
                $"{result.StateChangesPulled} pulled, {result.StateChangesPushed} pushed, {result.PlaysSent} plays");
            return result;
        }
        catch (Exception ex)
        {
            // Sync switched off on the computer still ran to the end (catalog, covers, plays):
            // it reads as finished, not as "didn't finish, try again".
            RaiseSyncProgress(ex is NoctisServerException { Kind: NoctisErrorKind.SyncDisabled } ? NoctisSyncStage.Done : NoctisSyncStage.Failed, 0, 0);
            if (ex is NoctisServerException { Kind: NoctisErrorKind.SignedOut }) ForgetAccountLocally();
            DebugLog.Write("Account", $"sync failed: {(ex is NoctisServerException n ? n.Kind.ToString() : ex.GetType().Name)}");
            throw;
        }
        finally
        {
            _isSyncing = false;
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// The address the phone signed in through stopped answering, or something else answers
    /// there now (another network, the computer's other adapter, an address handed to another
    /// device): the computer's other addresses from its QR code are tried, then the nearby ones
    /// (<see cref="FindNearbyAsync"/>), and the first where the same pinned computer answers
    /// becomes the account's address (the old one joins the others). Before, the only way back
    /// was to sign out and in again. True when it moved.
    /// </summary>
    private async Task<bool> TryOtherAddressAsync(CancellationToken ct)
    {
        NoctisAccount? account;
        lock (_gate) account = _account;
        if (account is null) return false;
        foreach (var url in account.OtherServerUrls)
        {
            NoctisProbe seen;
            try
            {
                seen = await NoctisServerClient.ProbeAsync(_handlerFactory, url, ct).ConfigureAwait(false);
            }
            catch (NoctisServerException)
            {
                continue;
            }
            // The same pinned computer; or, at the account's public address only, whatever
            // the platform trusts for that name (the owner's proxy in front of it).
            var same = PinHex(seen.Fingerprint) == PinHex(account.Fingerprint) || (account.IsPublic(url) && seen.WebTrusted);
            if (!same) continue;
            return MoveTo(account, url);
        }
        // A new address on the same network (the router handed the computer another one).
        return await FindNearbyAsync(account, ct).ConfigureAwait(false) is { } nearby && MoveTo(account, nearby);
    }

    /// <summary>The pinned computer answers at <paramref name="url"/>: the account moves there.</summary>
    private bool MoveTo(NoctisAccount account, string url)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_account, account)) return false;   // signed out or in meanwhile
            var moved = account with
            {
                ServerUrl = url,
                OtherServerUrls = account.OtherServerUrls.Where(u => u != url).Prepend(account.ServerUrl).ToList(),
            };
            // The checkpoint and the unsent edits belong to the same computer: they follow it.
            if (SameIdentity(_sync.ServerUrl, _sync.UserName, account)) _sync.ServerUrl = url;
            if (SameIdentity(_pending.ServerUrl, _pending.UserName, account)) _pending.ServerUrl = url;
            _store.SaveSyncState(_sync);
            _store.SavePending(_pending);
            _store.SaveAccount(moved);
            _client?.Dispose();
            _client = null;
            _account = moved;
        }
        DebugLog.Write("Account", "the desktop answers at another of its addresses now; moved there");
        RaiseStateChanged();
        return true;
    }

    private static string PinHex(string? fingerprint) =>
        new((fingerprint ?? string.Empty).Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant).ToArray());

    private async Task<NoctisSyncResult> SyncCoreAsync(CancellationToken ct)
    {
        var client = GetClient();

        // 1. Catalog → the library.
        _listed = new HashSet<string>();
        _listedKnowsPlayed = _catalogSaysPlayed = _listedSettled = false;
        RaiseSyncProgress(NoctisSyncStage.Catalog, 0, 0);
        await LibraryReady.WaitAsync(ct).ConfigureAwait(false);
        var coverVersions = new Dictionary<Guid, string>();
        var albumLinks = new Dictionary<Guid, List<Guid>>();
        var songLinks = new Dictionary<Guid, List<AlbumSongLink>>();
        var albumArtists = await client.GetAlbumArtistsAsync(ct, coverVersions, albumLinks, songLinks).ConfigureAwait(false);
        var (songs, settled) = await FetchCatalogAsync(client, ct).ConfigureAwait(false);
        var phoneSongsOnly = await PhoneSongsOnlyAsync().ConfigureAwait(false);
        var (tracks, linked) = await ImportCatalogAsync(songs, albumArtists, keepUnlisted: !settled, ct, phoneSongsOnly).ConfigureAwait(false);
        await ApplyAlbumLinksAsync(albumLinks, keepUnlisted: !settled).ConfigureAwait(false);
        await ApplyAlbumSongLinksAsync(songLinks, keepUnlisted: !settled).ConfigureAwait(false);
        RaiseSyncProgress(NoctisSyncStage.Catalog, tracks.Count + linked, tracks.Count + linked);

        // 2. Covers.
        await SyncCoversAsync(client, tracks, coverVersions, ct).ConfigureAwait(false);

        // 3–4. Ledger: pull, push favorite/rating edits, playlists. Sync can be off on the
        // desktop (error 50): the catalog and plays still go through, then the caller hears it.
        var pulled = 0;
        var pushed = 0;
        var playlistCount = 0;
        NoctisServerException? syncOff = null;
        try
        {
            RaiseSyncProgress(NoctisSyncStage.State, 0, 0);
            var pulledPlaylists = new Dictionary<Guid, PlaylistSyncState>();
            long checkpoint;
            (pulled, checkpoint) = await PullAsync(client, pulledPlaylists, ct).ConfigureAwait(false);
            pushed = await PushTrackStatesAsync(client, ct).ConfigureAwait(false);
            RaiseSyncProgress(NoctisSyncStage.Playlists, 0, pulledPlaylists.Count);
            (playlistCount, var playlistsPushed) = await SyncPlaylistsAsync(client, pulledPlaylists, ct).ConfigureAwait(false);
            pushed += playlistsPushed;
            // The checkpoint moves only once every pulled item (playlists too) is applied, so a
            // sync that fails midway re-pulls rather than loses anything.
            lock (_gate) _sync.Seq = checkpoint;
            SaveSyncState();
        }
        catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.SyncDisabled)
        {
            syncOff = ex;
        }

        // 5. Plays (after the edits above went out: a play counted on the computer restamps the
        // song there, and its older edit from the phone would lose to it).
        var plays = await SendPlaysAsync(client, ct).ConfigureAwait(false);

        // 6. The desktop's profile picture and name (best effort: never fail the sync).
        await RefreshAvatarAsync(ct).ConfigureAwait(false);
        var (nameKnown, displayName, serverName, scrobbling) = await FetchDisplayNameAsync(client, ct).ConfigureAwait(false);

        NoctisAccount? updated;
        lock (_gate)
        {
            // An unanswered ask keeps the name shown; an answer without one clears it (the desktop's was removed).
            // The computer's name follows a rename in its Settings (sign-in only had the old one).
            updated = _account is null ? null
                : _account with
                {
                    LastSyncUtc = UtcNow,
                    DisplayName = nameKnown ? displayName : _account.DisplayName,
                    // Where the computer sends the phone's plays: an answer without it is a computer
                    // that sends them nowhere (an older one), so it clears too.
                    ComputerScrobbling = nameKnown ? scrobbling : _account.ComputerScrobbling,
                    ServerName = serverName ?? _account.ServerName,
                };
            if (updated is not null)
            {
                _store.SaveAccount(updated);
                _account = updated;
            }
        }
        RaiseStateChanged();
        // The desktop answers again: lyrics lookups stop using saved copies only.
        EndLyricsQuiet();

        // 7. Lyrics for downloaded songs that have none saved (after LastSyncUtc, so they count as current).
        await PrefetchDownloadedLyricsAsync(ct).ConfigureAwait(false);
        if (syncOff is not null) throw syncOff;
        return new NoctisSyncResult(tracks.Count + linked, playlistCount, pulled, pushed, plays);
    }

    /// <summary>
    /// Only Songs on This Phone (Account; Discord #mobile-beta 12-08, 12-10: "a local only player",
    /// "stop syncing my pc library but keep the playlists and liked"): the computer's songs the phone
    /// has not downloaded stay off its library. Playlists, favorites and plays still sync, for the
    /// songs the phone has (its own files, the ones paired with the computer's, downloads); a synced
    /// playlist shows those and keeps the rest of its songs, unseen, so nothing goes missing on the
    /// computer. Off again, the next sync brings the songs back. False when the settings cannot be read.
    /// </summary>
    private async Task<bool> PhoneSongsOnlyAsync()
    {
        try { return (await _persistence.LoadSettingsAsync().ConfigureAwait(false)).MobilePhoneSongsOnly; }
        catch (Exception ex)
        {
            DebugLog.Write("Account", $"settings not read ({ex.GetType().Name}); all of the computer's songs");
            return false;
        }
    }

    /// <summary>
    /// search3 pages between two getScanStatus reads. Settled = neither read saw a scan and both
    /// counted exactly the songs listed: only then is a song missing from the list really gone.
    /// While the desktop scans it lists only what the scan has reached (it publishes partial
    /// lists every 1.5 s), so an unsettled catalog must never remove anything. Re-read once when
    /// the library merely changed between pages; not during a scan, which outlasts a re-read.
    /// </summary>
    private async Task<(List<RemoteSong> Songs, bool Settled)> FetchCatalogAsync(NoctisServerClient client, CancellationToken ct)
    {
        var progress = new InlineProgress(n => RaiseSyncProgress(NoctisSyncStage.Catalog, n, 0));
        List<RemoteSong> songs = new();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = await client.GetScanStatusAsync(ct).ConfigureAwait(false);
            songs = await client.GetAllSongsAsync(progress, ct).ConfigureAwait(false);
            var after = await client.GetScanStatusAsync(ct).ConfigureAwait(false);
            _catalogSaysPlayed = after.SaysPlayed;
            var scanning = before.Scanning || after.Scanning;
            if (!scanning && before.Count >= 0 && before.Count == after.Count && songs.Count == after.Count) return (songs, true);
            var retry = attempt == 0 && !scanning;
            DebugLog.Write("Account", $"catalog: {songs.Count} songs listed, the desktop counts {before.Count}, then {after.Count}" +
                $"{(scanning ? " (scanning)" : "")}; {(retry ? "re-reading" : "adding only, nothing removed")}");
            if (!retry) break;
        }
        return (songs, false);
    }

    /// <param name="keepUnlisted">The catalog may be partial (desktop scanning or changing): desktop
    /// songs already here that it does not list stay, instead of leaving (and dropping out of the
    /// queue) until the next sync brings them back as new songs.</param>
    /// <param name="phoneSongsOnly">Only Songs on This Phone (<see cref="PhoneSongsOnlyAsync"/>): of the
    /// computer's songs, only the downloaded ones get a row; the rest stay off the phone.</param>
    /// <returns>The desktop songs added as their own rows, and how many more the phone already has
    /// as its own files (linked: one song, the local file plays, see <see cref="UpdateLinks"/>).</returns>
    private async Task<(List<Track> Tracks, int Linked)> ImportCatalogAsync(List<RemoteSong> songs, Dictionary<Guid, string> albumArtists,
        bool keepUnlisted, CancellationToken ct, bool phoneSongsOnly = false)
    {
        // AllTracks: a desktop song hidden on the phone (Hide Song) is still here; read as unknown
        // it took the catalog's state over the phone's and, with keepUnlisted, was dropped.
        var known = new HashSet<Guid>(_library.AllTracks.Where(t => t.SourceType == SourceType.NoctisServer).Select(t => t.Id));
        if (songs.Count == 0 && known.Count > 0)
        {
            // Same rule as a scan: an empty answer never wipes a populated set. A desktop that is
            // still loading its library at startup lists nothing for a moment.
            DebugLog.Write("Account", $"catalog: the desktop listed no songs; keeping the {known.Count} already here");
            int kept;
            lock (_gate) kept = _sync.Links.Count;
            return (_library.AllTracks.Where(t => t.SourceType == SourceType.NoctisServer).ToList(), kept);
        }
        var links = UpdateLinks(songs, keepUnlisted, out var fresh);
        var now = UtcNow;
        var tracks = new List<Track>(songs.Count);
        // Recently Added: a desktop song joins the phone's library when it gets here, not when the
        // computer first saw the file. Carrying the computer's date (often years back for a library
        // synced the first time) put every synced album below the phone's own music, off the rail.
        var arriving = new List<Track>();
        bool redate;
        lock (_gate)
        {
            redate = !_sync.ArrivalDates;
            foreach (var song in songs)
            {
                // The phone has this one as a file of its own: no second row.
                if (links.ContainsKey(song.Id)) continue;
                _suffixes[song.Id] = song.Suffix;
                if (song.Size > 0) _sizes[song.Id] = song.Size;
                if (phoneSongsOnly && !_downloaded.ContainsKey(song.Id)) continue;
                var track = MapSong(song, albumArtists, now);
                if (!known.Contains(song.Id))
                {
                    // New to the phone: the catalog's state (an unsent phone edit wins).
                    var hex = song.Id.ToString("N");
                    if (_pending.Tracks.TryGetValue(hex, out var p))
                    {
                        track.IsFavorite = p.Favorite;
                        if (p.Favorite && p.FavoritedAt is { } at) track.FavoritedAt = at;
                        track.Rating = p.Rating;
                        track.IsDisliked = p.Disliked;
                    }
                    else
                    {
                        track.IsFavorite = song.Starred;
                        track.Rating = song.UserRating;
                        SetBaselineLocked(hex, song.Starred, song.UserRating, false);
                    }
                    // A song back on the computer: the phone's own plays of it (kept while it was gone) count too.
                    var (ownCount, ownLatest) = OwnPlaysLocked(hex);
                    var extra = _sync.Extra.TryGetValue(hex, out var e) ? e : 0;
                    track.PlayCount = PhoneCount(song.PlayCount, ownCount, extra);
                    track.LastPlayed = FollowLastPlayed(null, track.PlayCount, song.Played, ownLatest, unknownOwn: false);
                }
                if (redate || !known.Contains(song.Id)) arriving.Add(track);
                tracks.Add(track);
            }
        }
        StampArrivals(arriving, now);
        if (keepUnlisted)
        {
            var listed = new HashSet<Guid>(songs.Select(s => s.Id));
            var unlisted = _library.AllTracks.Where(t => t.SourceType == SourceType.NoctisServer && !listed.Contains(t.Id) && !links.ContainsKey(t.Id)
                                                         && (!phoneSongsOnly || _downloaded.ContainsKey(t.Id))).ToList();
            if (unlisted.Count > 0) DebugLog.Write("Account", $"catalog: keeping {unlisted.Count} songs the desktop did not list this time");
            tracks.AddRange(unlisted);
        }
        var notOnComputer = SortDownloadsNotListed(songs, links, keepUnlisted);
        SaveSyncState();
        // Only Songs on This Phone keeps the covers of the albums it takes off: switched back, the
        // songs return with the next sync and their covers are still here.
        var albumsBefore = !keepUnlisted && songs.Count > 0 && !phoneSongsOnly
            ? _library.AllTracks.Where(t => t.SourceType == SourceType.NoctisServer).Select(t => t.AlbumId).ToHashSet()
            : null;
        await _library.ReplaceRemoteTracksAsync(notOnComputer.Count > 0 ? tracks.Concat(notOnComputer).ToList() : tracks, ct).ConfigureAwait(false);
        if (albumsBefore is not null) DeleteDroppedAlbumCovers(albumsBefore);
        if (links.Count > 0) DiscardDownloadsOf(links.Keys);
        if (redate) await RedateKnownSongsAsync(arriving, known).ConfigureAwait(false);

        // Known songs: the catalog's favorite/rating (unless an edit is pending); the count and
        // "last played" the computer's plus the phone's own (PhoneCount, FollowLastPlayed).
        // A song just linked to a file of the phone's own: that file takes the desktop's state and
        // keeps what the phone had where the desktop has nothing.
        var updates = new List<(Track Track, bool Favorite, int Rating, bool? Disliked, bool Preferences, bool Fresh, RemoteSong Song)>();
        var pendingChanged = false;
        // A computer that sends "played" says it of every song played there: a song without one has
        // no play left there (getScanStatus noctisPlayed; an older one: "last played" as before).
        var knowsPlayed = _catalogSaysPlayed || songs.Any(s => s.Played is not null);
        lock (_gate)
        {
            foreach (var song in songs)
            {
                var hex = song.Id.ToString("N");
                if (links.TryGetValue(song.Id, out var own) && fresh.Contains(song.Id))
                {
                    bool fav, disliked;
                    int rating;
                    if (_pending.Tracks.TryGetValue(hex, out var p)) (fav, rating, disliked) = (p.Favorite, p.Rating, p.Disliked);
                    else
                    {
                        (fav, rating, disliked) = (own.IsFavorite || song.Starred, song.UserRating > 0 ? song.UserRating : own.Rating, own.IsDisliked);
                        SetBaselineLocked(hex, song.Starred, song.UserRating, false);
                        if (fav != song.Starred || rating != song.UserRating || disliked)
                        {
                            _pending.Tracks[hex] = new PendingTrackState(fav, rating, disliked,
                                fav ? own.FavoritedAt ?? now : null, now);
                            pendingChanged = true;
                        }
                    }
                    updates.Add((own, fav, rating, disliked, true, true, song));
                    continue;
                }
                var lib = links.TryGetValue(song.Id, out var linkedTrack) ? linkedTrack
                    : known.Contains(song.Id) ? _library.GetTrackById(song.Id) : null;
                if (lib is null || (lib.SourceType != SourceType.NoctisServer && !links.ContainsKey(song.Id))) continue;
                var preferences = !_pending.Tracks.ContainsKey(hex);
                if (preferences) SetBaselineLocked(hex, song.Starred, song.UserRating, lib.IsDisliked);
                updates.Add((lib, song.Starred, song.UserRating, null, preferences, false, song));
            }
        }
        if (pendingChanged) SchedulePendingSave();
        _listed = new HashSet<string>(songs.Select(s => s.Id.ToString("N")));
        _listedKnowsPlayed = knowsPlayed;
        _listedSettled = !keepUnlisted;
        if (updates.Count > 0)
        {
            var favoriteChanged = new List<Track>();
            var changed = new List<Track>();
            await OnUiAsync(() =>
            {
                foreach (var (t, fav, rating, disliked, preferences, isFresh, song) in updates)
                {
                    var before = (t.IsFavorite, t.Rating, t.IsDisliked, t.PlayCount, t.LastPlayed);
                    if (preferences)
                    {
                        if (t.IsFavorite != fav) { t.IsFavorite = fav; favoriteChanged.Add(t); }
                        t.Rating = rating;
                        if (disliked is { } d) t.IsDisliked = d;
                    }
                    var hex = song.Id.ToString("N");
                    int target, extra;
                    int ownCount;
                    DateTime? ownLatest;
                    lock (_gate)
                    {
                        (ownCount, ownLatest) = OwnPlaysLocked(hex);
                        var desktop = Math.Max(0, song.PlayCount);
                        // The phone's plays of no known time: a file's own before its link (as
                        // before: the higher of the two counts), or, read once after an update to
                        // this rule, whatever the phone counted past the computer and its known plays.
                        if (isFresh) extra = Math.Max(0, t.PlayCount - desktop);
                        else if (!_sync.CountsKnown) extra = Math.Max(0, t.PlayCount - desktop - ownCount);
                        else extra = _sync.Extra.TryGetValue(hex, out var e) ? e : 0;
                        if (isFresh || !_sync.CountsKnown)
                        {
                            if (extra > 0) _sync.Extra[hex] = extra;
                            else _sync.Extra.Remove(hex);
                        }
                        target = PhoneCount(desktop, ownCount, extra);
                    }
                    t.PlayCount = target;
                    if (knowsPlayed) t.LastPlayed = FollowLastPlayed(t.LastPlayed, target, song.Played, ownLatest, unknownOwn: extra > 0);
                    else if (song.Played is { } pd && (t.LastPlayed is not { } lp || pd > lp)) t.LastPlayed = pd;
                    if ((t.IsFavorite, t.Rating, t.IsDisliked, t.PlayCount, t.LastPlayed) != before) changed.Add(t);
                }
            }).ConfigureAwait(false);
            if (!keepUnlisted)
                lock (_gate) _sync.CountsKnown = true;
            SaveSyncState();
            if (changed.Count > 0) await _library.SaveTrackUserStateAsync(changed).ConfigureAwait(false);
            if (favoriteChanged.Count > 0) await OnUiAsync(() => _library.NotifyFavoritesChanged(favoriteChanged)).ConfigureAwait(false);
        }
        else if (!keepUnlisted)
        {
            lock (_gate) _sync.CountsKnown = true;
            SaveSyncState();
        }
        return (tracks, links.Count);
    }

    /// <summary>
    /// A desktop song's count on the phone: the computer's count (every play it holds, the phone's
    /// sent ones and plays from linked computers too, less the plays removed there: Statistics ›
    /// Play History, PlaySync.Uncount) plus the phone's own plays the computer does not hold:
    /// unsent ones and ones kept on the phone (<paramref name="own"/>, OwnPlaysLocked: Share with
    /// Computer off, a sent play the computer did not count) and ones of no known time
    /// (<paramref name="extra"/>). Set, never added to, so a removal there comes off once and a
    /// play counted on both sides is one play.
    /// </summary>
    internal static int PhoneCount(int desktop, int own, int extra) =>
        (int)Math.Min(int.MaxValue, (long)Math.Max(0, desktop) + Math.Max(0, own) + Math.Max(0, extra));

    /// <summary>
    /// A desktop song's "last played" on the phone: the computer's (<paramref name="desktopPlayed"/>,
    /// its "played", which goes back when its latest play is removed there) or the phone's own
    /// latest play the computer does not hold (<paramref name="ownLatest"/>), whichever is later:
    /// never behind a play the phone still counts. With own plays of no known time
    /// (<paramref name="unknownOwn"/>) it only moves on. No play anywhere: never played.
    /// </summary>
    internal static DateTime? FollowLastPlayed(DateTime? phone, int count, DateTime? desktopPlayed, DateTime? ownLatest, bool unknownOwn)
    {
        var latest = desktopPlayed is { } dp && (ownLatest is not { } o || dp >= o) ? desktopPlayed : ownLatest;
        if (unknownOwn) return phone is { } p && (latest is not { } l || p >= l) ? phone : latest;
        if (latest is null) return count == 0 ? null : phone;
        return latest;
    }

    /// <summary>The phone's own plays of a desktop song the computer does not hold: unsent ones and
    /// ones kept on the phone (Share with Computer off, or sent and not counted there). Under _gate.</summary>
    private (int Count, DateTime? Latest) OwnPlaysLocked(string hex)
    {
        var count = 0;
        DateTime? latest = null;
        foreach (var p in _pending.Plays)
        {
            if (p.Id != hex) continue;
            count++;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(p.Time).UtcDateTime;
            if (latest is null || at > latest) latest = at;
        }
        if (_sync.Kept.TryGetValue(hex, out var kept))
        {
            count += kept.Count;
            if (latest is null || kept.Latest > latest) latest = kept.Latest;
        }
        return (count, latest);
    }

    /// <summary>Sets desktop songs' counts on the phone from the computer's counts just answered
    /// (PhoneCount: plus the phone's own plays).</summary>
    private async Task RecountAsync(Dictionary<Guid, int> counts)
    {
        var changed = new List<Track>();
        await OnUiAsync(() =>
        {
            foreach (var (id, desktop) in counts)
            {
                Track? t;
                int target;
                lock (_gate)
                {
                    t = ResolveSyncTarget(id);
                    if (t is null) continue;
                    var hex = id.ToString("N");
                    var (own, _) = OwnPlaysLocked(hex);
                    target = PhoneCount(desktop, own, _sync.Extra.TryGetValue(hex, out var e) ? e : 0);
                }
                if (t.PlayCount == target) continue;
                t.PlayCount = target;
                changed.Add(t);
            }
        }).ConfigureAwait(false);
        if (changed.Count > 0) await _library.SaveTrackUserStateAsync(changed).ConfigureAwait(false);
    }

    /// <summary>A play of a desktop song the computer will not hold, kept on the phone. Under _gate.</summary>
    private void KeepLocked(string hex, DateTime at)
    {
        _sync.Kept.TryGetValue(hex, out var kept);
        _sync.Kept[hex] = new KeptPlays((kept?.Count ?? 0) + 1, kept is { } k && k.Latest > at ? k.Latest : at);
    }

    /// <summary>The songs the catalog read this sync listed (desktop id "N"): their count and
    /// "last played" are the computer's as of that read, so the ledger's copy (recorded a moment
    /// later or earlier there, LibraryService.SaveTrackUserStateAsync's background record) does not
    /// move them. Only the running sync uses it (syncs run one at a time).</summary>
    private HashSet<string> _listed = new();
    private bool _listedKnowsPlayed;

    /// <summary>The computer says its catalog carries "played" (getScanStatus noctisPlayed).</summary>
    private bool _catalogSaysPlayed;

    /// <summary>This sync's catalog listed every song the computer has (not a partial one).</summary>
    private bool _listedSettled;

    /// <summary>
    /// Discord (Halil): the computer's album links (Link Tracks From, a deluxe edition listing its
    /// original's songs) become the phone's, so its album pages list the same songs; the phone has
    /// no links of its own to keep (nothing on it makes one). They key albums by id, so a phone's
    /// own files of a linked album follow them too. A partial catalog (the computer scanning) only
    /// adds: the links it left out stay until a full one.
    /// </summary>
    private async Task ApplyAlbumLinksAsync(Dictionary<Guid, List<Guid>> albumLinks, bool keepUnlisted)
    {
        var links = albumLinks.SelectMany(kv => kv.Value.Select(source => new AlbumLink { AlbumId = kv.Key, SourceAlbumId = source })).ToList();
        if (keepUnlisted) links.AddRange(_library.AlbumLinks);
        await _library.SetAlbumLinksAsync(links).ConfigureAwait(false);
    }

    /// <summary>
    /// Discord (Halil, 12-13): the single songs the computer's albums list from other releases
    /// (AlbumSongLink, with the place each takes there) become the phone's, as album links do
    /// (<see cref="ApplyAlbumLinksAsync"/>, same partial-catalog rule). A song is the desktop
    /// row of the same id (MapSong keeps the computer's id), or the phone's own file it is paired
    /// with (<see cref="UpdateLinks"/>): the link then names that file. A song the phone does not
    /// have yet waits in the link and joins the album when it arrives (AlbumLinks.Attach).
    /// </summary>
    private async Task ApplyAlbumSongLinksAsync(Dictionary<Guid, List<AlbumSongLink>> songLinks, bool keepUnlisted)
    {
        // The kept ones first: a link the computer sends again replaces its older copy (its place may differ).
        var links = keepUnlisted ? _library.AlbumSongLinks.ToList() : new List<AlbumSongLink>();
        lock (_gate)
            foreach (var l in songLinks.Values.SelectMany(list => list))
                links.Add(_sync.Links.TryGetValue(l.TrackId.ToString("N"), out var own) && NoctisRemoteIds.TryParseSyncId(own, out var ownId)
                    ? new AlbumSongLink { AlbumId = l.AlbumId, TrackId = ownId, DiscNumber = l.DiscNumber, TrackNumber = l.TrackNumber }
                    : l);
        await _library.SetAlbumSongLinksAsync(links).ConfigureAwait(false);
    }

    /// <summary>
    /// Pairs desktop songs with the phone's own files (<see cref="NoctisLocalMatcher"/>) and records
    /// the pairs in the sync state. A pair ends when its file left the library or the desktop dropped
    /// the song (its id goes to <see cref="NoctisSyncState.Retired"/> until the playlists are pointed
    /// back); the desktop song then shows up as its own row again and streams. Returns desktop id ->
    /// the phone's track; <paramref name="fresh"/> holds the pairs formed by this call.
    /// </summary>
    private Dictionary<Guid, Track> UpdateLinks(List<RemoteSong> songs, bool keepUnlisted, out HashSet<Guid> fresh)
    {
        var sticky = new Dictionary<Guid, Guid>();
        lock (_gate)
            foreach (var (d, l) in _sync.Links)
                if (NoctisRemoteIds.TryParseSyncId(d, out var did) && NoctisRemoteIds.TryParseSyncId(l, out var lid)) sticky[did] = lid;

        var matched = NoctisLocalMatcher.Match(songs, _library.Tracks, sticky);
        // The phone's own files, hidden ones too (Hide Song): Tracks and GetTrackById leave a hidden
        // file out, so its pair ended and the computer's copy came back as a row, the song shown again.
        var own = new Dictionary<Guid, Track>();
        foreach (var t in _library.AllTracks)
            if (t.SourceType == SourceType.Local) own.TryAdd(t.Id, t);
        var listed = new HashSet<Guid>(songs.Select(s => s.Id));
        var visible = new HashSet<Guid>(_library.Tracks.Select(t => t.Id));
        var taken = new HashSet<Guid>(matched.Values);
        foreach (var (d, l) in sticky)
        {
            if (matched.ContainsKey(d) || !own.ContainsKey(l)) continue;
            // A hidden file keeps its pair while the computer lists the song. A partial catalog
            // proves nothing about the songs it left out: their pairs stay.
            var keep = listed.Contains(d) ? !visible.Contains(l) : keepUnlisted;
            if (keep && taken.Add(l)) matched[d] = l;
        }

        var result = new Dictionary<Guid, Track>(matched.Count);
        foreach (var (d, l) in matched)
            if (own.TryGetValue(l, out var t)) result[d] = t;
        fresh = new HashSet<Guid>(result.Keys.Where(d => !sticky.TryGetValue(d, out var old) || old != result[d].Id));

        lock (_gate)
        {
            foreach (var (d, l) in sticky)
                if (!result.TryGetValue(d, out var t) || t.Id != l) _sync.Retired[l.ToString("N")] = d.ToString("N");
            _sync.Links = result.ToDictionary(kv => kv.Key.ToString("N"), kv => kv.Value.Id.ToString("N"));
            foreach (var t in result.Values) _sync.Retired.Remove(t.Id.ToString("N"));
            RebuildLinkIndexLocked();
        }
        if (fresh.Count > 0 || sticky.Count != result.Count)
            DebugLog.Write("Account", $"catalog: {result.Count} desktop songs are files already on the phone ({fresh.Count} new)");
        return result;
    }

    private void RebuildLinkIndexLocked()
    {
        var map = new Dictionary<Guid, Guid>(_sync.Links.Count);
        foreach (var (d, l) in _sync.Links)
            if (NoctisRemoteIds.TryParseSyncId(d, out var did) && NoctisRemoteIds.TryParseSyncId(l, out var lid)) map[lid] = did;
        _linkedByLocal = map;
    }

    /// <summary>The desktop song a track stands for: itself when it is a desktop row, or the desktop
    /// song the phone's own file was paired with. Null for a song only the phone has.</summary>
    public Guid? DesktopIdOf(Track track)
    {
        if (track is null) return null;
        if (IsRemote(track)) return track.Id;
        if (track.SourceType != SourceType.Local) return null;
        lock (_gate) return _linkedByLocal.TryGetValue(track.Id, out var d) ? d : null;
    }

    /// <summary>
    /// <paramref name="synced"/> (playlists.json as read at the start of the playlist stage, with this
    /// sync's changes) plus what the phone did to the file since: the stage talks to the computer
    /// (playlist covers) before it writes, and writing the list read at the start dropped a playlist
    /// made on the phone meanwhile, undid an edit (ModifiedAt moved) and brought back a deleted one.
    /// </summary>
    private async Task<List<Playlist>> WithPhoneEditsSinceAsync(List<Playlist> synced, Dictionary<Guid, DateTime> read)
    {
        List<Playlist> current;
        try { current = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            DebugLog.Write("Account", $"playlists re-read failed ({ex.GetType().Name})");
            return synced;
        }
        var now = new Dictionary<Guid, Playlist>();
        foreach (var p in current) now.TryAdd(p.Id, p);
        var result = new List<Playlist>(synced.Count);
        var ids = new HashSet<Guid>();
        foreach (var p in synced)
        {
            if (!ids.Add(p.Id)) continue;
            if (read.TryGetValue(p.Id, out var at))
            {
                if (!now.TryGetValue(p.Id, out var mine)) continue;               // deleted on the phone meanwhile
                if (Newer(mine.ModifiedAt, at)) { result.Add(mine); continue; }  // edited on the phone meanwhile
                // Pin/Unpin leaves ModifiedAt alone (the pin is the phone's own, never synced): the
                // file's current pin wins, or a pin made meanwhile was written back unpinned.
                p.IsPinned = mine.IsPinned;
            }
            result.Add(p);
        }
        foreach (var p in current)
            if (!read.ContainsKey(p.Id) && ids.Add(p.Id)) result.Add(p);           // made on the phone meanwhile
        return result;
    }

    /// <summary>The phone's track a synced id points at: the desktop row, or the file paired with it.</summary>
    private Track? ResolveSyncTarget(Guid desktopId)
    {
        var lib = _library.GetTrackById(desktopId);
        if (lib is { SourceType: SourceType.NoctisServer }) return lib;
        if (_sync.Links.TryGetValue(desktopId.ToString("N"), out var l) && NoctisRemoteIds.TryParseSyncId(l, out var lid)
            && _library.GetTrackById(lid) is { SourceType: SourceType.Local } own) return own;
        return null;
    }

    /// <summary>
    /// Downloads of songs the catalog does not list are never deleted on their own (owner 11-23: a
    /// drive unplugged on the computer, or another computer signed in to, would take music saved for
    /// offline). A settled, non-empty catalog proves the computer no longer has them: they become
    /// <see cref="IsNotOnComputer"/>, and their rows (else one made from the file's tags) stay in the
    /// library and play from the file. Any catalog that lists one takes it back. Returns the rows to
    /// keep beside the catalog's (empty unless settled: a partial catalog keeps every row anyway).
    /// </summary>
    private List<Track> SortDownloadsNotListed(List<RemoteSong> songs, Dictionary<Guid, Track> links, bool keepUnlisted)
    {
        var listed = new HashSet<Guid>(songs.Select(s => s.Id));
        var rows = new List<Track>();
        var changed = false;
        foreach (var id in _notOnComputer.Keys)
            if (listed.Contains(id) && _notOnComputer.TryRemove(id, out _)) changed = true;
        if (!keepUnlisted && songs.Count > 0)
        {
            var known = new Dictionary<Guid, Track>();
            foreach (var t in _library.AllTracks)
                if (t.SourceType == SourceType.NoctisServer) known.TryAdd(t.Id, t);
            foreach (var (id, file) in _downloaded)
            {
                if (listed.Contains(id) || links.ContainsKey(id)) continue;
                rows.Add(known.TryGetValue(id, out var row) ? row : RowFromFile(id, file));
                if (_notOnComputer.TryAdd(id, 0)) changed = true;
            }
            foreach (var id in _notOnComputer.Keys)
                if (!_downloaded.ContainsKey(id) && _notOnComputer.TryRemove(id, out _)) changed = true;
            if (rows.Count > 0) DebugLog.Write("Account", $"catalog: {rows.Count} downloaded songs are no longer on the computer; kept");
        }
        if (changed) SaveOfflineState();
        return rows;
    }

    /// <summary>
    /// The covers of the computer's albums that a settled sync left with no song on the phone (none
    /// of the computer's, none of the phone's own files): sign-out cleaned them, a sync left them on
    /// disk for good. Only after a settled, non-empty catalog (the caller's rule), so a scan or an
    /// empty list never takes one. The cover's version goes too: an album back later fetches it again.
    /// </summary>
    private void DeleteDroppedAlbumCovers(HashSet<Guid> albumsBefore)
    {
        var live = _library.AllTracks.Select(t => t.AlbumId).ToHashSet();
        var removed = 0;
        foreach (var albumId in albumsBefore)
        {
            if (live.Contains(albumId) || albumId == Track.UnknownAlbumBucketId) continue;
            try
            {
                var path = _persistence.GetArtworkPath(albumId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed++;
                }
            }
            catch (Exception ex) { DebugLog.Write("Account", $"cover not removed ({ex.GetType().Name})"); }
            lock (_gate) _sync.Covers.Remove(albumId.ToString("N"));
        }
        if (removed == 0) return;
        SaveSyncState();
        DebugLog.Write("Account", $"covers: {removed} removed with their albums");
    }

    /// <summary>Sign-out keeping downloads: a download an older version left with no row (its song
    /// gone from the library already) gets one from its file's tags, as a settled sync gives it
    /// (<see cref="SortDownloadsNotListed"/>), so No longer on your computer counts it at once.</summary>
    private async Task AddRowsForDownloadsWithoutAsync(HashSet<Guid> kept)
    {
        var rows = _library.AllTracks.Where(t => t.SourceType == SourceType.NoctisServer).ToList();
        var have = rows.Select(t => t.Id).ToHashSet();
        var added = 0;
        foreach (var id in kept)
        {
            if (have.Contains(id) || !_downloaded.TryGetValue(id, out var file)) continue;
            rows.Add(RowFromFile(id, file));
            added++;
        }
        if (added == 0) return;
        await _library.ReplaceRemoteTracksAsync(rows).ConfigureAwait(false);
        DebugLog.Write("Account", $"sign-out: {added} downloads without a row got one from their tags");
    }

    /// <summary>A row for a download with none left in the library: the file's own tags, as far as they go.</summary>
    private Track RowFromFile(Guid id, DownloadedFile file)
    {
        Track? tags = null;
        try { tags = ReadFileTags?.Invoke(file.Path); }
        catch (Exception ex) { DebugLog.Write("Account", $"download tags unreadable ({ex.GetType().Name})"); }
        var artist = string.IsNullOrWhiteSpace(tags?.Artist) ? "Unknown Artist" : tags.Artist;
        var albumArtist = string.IsNullOrWhiteSpace(tags?.AlbumArtist) ? artist : tags.AlbumArtist;
        var album = string.IsNullOrWhiteSpace(tags?.Album) ? "Unknown Album" : tags.Album;
        var now = UtcNow;
        return new Track
        {
            Id = id,
            FilePath = NoctisRemoteIds.ToPath(id),
            SourceType = SourceType.NoctisServer,
            SourceTrackId = NoctisRemoteIds.ToServerTrackId(id),
            Title = string.IsNullOrWhiteSpace(tags?.Title) ? "Unknown Title" : tags.Title,
            Artist = artist,
            AlbumArtist = albumArtist,
            Album = album,
            AlbumId = Track.ComputeAlbumId(albumArtist, album),
            Duration = tags?.Duration ?? TimeSpan.Zero,
            TrackNumber = tags?.TrackNumber ?? 0,
            DiscNumber = tags is { DiscNumber: > 0 } ? tags.DiscNumber : 1,
            Year = tags?.Year ?? 0,
            Genre = tags?.Genre ?? string.Empty,
            Bitrate = tags?.Bitrate ?? 0,
            SampleRate = tags?.SampleRate ?? 0,
            FileSize = file.Size,
            Codec = tags?.Codec ?? string.Empty,
            DateAdded = now,
            LastModified = now,
        };
    }

    private void SaveOfflineState()
    {
        lock (_saveGate)
        {
            var state = new NoctisOfflineState();
            foreach (var id in _notOnComputer.Keys) state.NotOnComputer.Add(id.ToString("N"));
            try { _store.SaveOffline(state); }
            catch (Exception ex) { DebugLog.Write("Account", $"offline state save failed ({ex.GetType().Name})"); }
        }
        RefreshNotOnComputerMarks();
    }

    private int _marksQueued;
    /// <summary>The songs stamped <see cref="Track.IsNotOnComputer"/>: a row the library dropped
    /// (its download removed) is unstamped too, though no walk of the library finds it.</summary>
    private readonly ConcurrentDictionary<Track, byte> _marked = new(ReferenceEqualityComparer.Instance);

    /// <summary>Stamps <see cref="Track.IsNotOnComputer"/> (song rows' mark) to agree with
    /// <see cref="IsNotOnComputer"/>: one walk of the library on a worker per change, coalesced, and
    /// only the songs that flip are set, on the UI thread. Rows read the flag, never the sets. A phone
    /// that never had such a song skips the walk.</summary>
    private void RefreshNotOnComputerMarks()
    {
        if (_notOnComputer.IsEmpty && _marked.IsEmpty) return;
        if (_recorder is not null && !_recorder.IsAttached(this)) return;
        if (Interlocked.Exchange(ref _marksQueued, 1) == 1) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _marksQueued, 0);
            var live = new HashSet<Track>(_library.AllTracks, ReferenceEqualityComparer.Instance);
            var flip = new List<Track>();
            foreach (var t in live.Concat(_marked.Keys.Where(m => !live.Contains(m))))
                if (t.IsNotOnComputer != (IsNotOnComputer(t) && live.Contains(t))) flip.Add(t);
            if (flip.Count == 0) return;
            _marshal(() =>
            {
                foreach (var t in flip)
                {
                    // Read again here: a later change may have come since the walk (its own walk follows).
                    var mark = IsNotOnComputer(t) && live.Contains(t);
                    t.IsNotOnComputer = mark;
                    if (mark) _marked[t] = 0;
                    else _marked.TryRemove(t, out _);
                }
            });
        });
    }

    /// <summary>A desktop song that now plays from a file on the phone has no use for its download.</summary>
    private void DiscardDownloadsOf(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            DownloadedFile? f;
            lock (_downloadCommit) _downloaded.TryRemove(id, out f);
            if (f != null) NoctisServerClient.TryDelete(f.Path);
        }
    }

    /// <summary>
    /// Dates the songs one sync brings in by that sync, so Recently Added lists them with the
    /// phone's own arrivals. They come a tick apart in the computer's order (its date added, newest
    /// first): a first sync of a whole library still shows the computer's latest albums first.
    /// Known songs keep their date, so a later sync never moves them back to the top.
    /// </summary>
    internal static void StampArrivals(List<Track> arriving, DateTime now)
    {
        var ordered = arriving.OrderByDescending(t => t.DateAdded).ThenBy(t => t.AlbumId)
            .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].DateAdded = now - TimeSpan.FromTicks(i);
    }

    /// <summary>Once, after the update that dates desktop songs by arrival: the songs synced before
    /// it still carry the computer's date (the library keeps a known song's instance and date), so
    /// they take the dates <see cref="StampArrivals"/> just gave them.</summary>
    private async Task RedateKnownSongsAsync(List<Track> stamped, HashSet<Guid> known)
    {
        var dates = stamped.Where(t => known.Contains(t.Id)).ToDictionary(t => t.Id, t => t.DateAdded);
        var changed = 0;
        if (dates.Count > 0)
            await OnUiAsync(() =>
            {
                foreach (var (id, date) in dates)
                    if (_library.GetTrackById(id) is { SourceType: SourceType.NoctisServer } lib && lib.DateAdded != date)
                    {
                        lib.DateAdded = date;
                        changed++;
                    }
            }).ConfigureAwait(false);
        if (changed > 0)
        {
            await _library.SaveAsync().ConfigureAwait(false);
            _library.NotifyMetadataChanged();
            DebugLog.Write("Account", $"catalog: {changed} desktop songs dated by their arrival on the phone");
        }
        lock (_gate) _sync.ArrivalDates = true;
        SaveSyncState();
    }

    private static Track MapSong(RemoteSong s, Dictionary<Guid, string> albumArtists, DateTime now)
    {
        var artist = string.IsNullOrWhiteSpace(s.Artist) ? "Unknown Artist" : s.Artist;
        var album = string.IsNullOrWhiteSpace(s.Album) ? "Unknown Album" : s.Album;
        var albumArtist = s.AlbumId is { } a && albumArtists.TryGetValue(a, out var aa) && !string.IsNullOrWhiteSpace(aa) ? aa : artist;
        var created = s.Created is { } c && c <= now ? c : now;
        return new Track
        {
            Id = s.Id,
            FilePath = NoctisRemoteIds.ToPath(s.Id),
            SourceType = SourceType.NoctisServer,
            SourceTrackId = NoctisRemoteIds.ToServerTrackId(s.Id),
            Title = string.IsNullOrWhiteSpace(s.Title) ? "Unknown Title" : s.Title,
            Artist = artist,
            AlbumArtist = albumArtist,
            Album = album,
            // The desktop's own album id, so its albums group (and their covers file) the same way here.
            AlbumId = s.AlbumId ?? Track.ComputeAlbumId(albumArtist, album),
            Duration = TimeSpan.FromSeconds(s.DurationSeconds),
            TrackNumber = s.Track,
            DiscNumber = s.Disc > 0 ? s.Disc : 1,
            Year = s.Year,
            Genre = s.Genre,
            Bitrate = s.BitRate,
            SampleRate = s.SamplingRate,
            FileSize = s.Size,
            Codec = CodecFor(s.Suffix, s.BitRate),
            // The desktop file's ReplayGain (an older desktop sends none): the player levels by it.
            ReplayGainTrackDb = s.TrackGainDb,
            ReplayGainTrackPeak = s.TrackPeak,
            ReplayGainAlbumDb = s.AlbumGainDb,
            // The E badge: what tells the explicit copy from the clean one on an album that holds both.
            IsExplicit = s.Explicit,
            // The computer's date: the order a sync's new songs are dated in (StampArrivals).
            DateAdded = created,
            LastModified = created,
        };
    }

    /// <summary>A codec label Track's badge logic understands (it cannot look at a remote path's extension).</summary>
    internal static string CodecFor(string suffix, int bitrate) => suffix switch
    {
        "flac" => "FLAC",
        "mp3" => "MP3",
        // The server does not say whether an MP4 holds ALAC or AAC; ALAC runs far above AAC's rates.
        "m4a" or "mp4" or "m4b" => bitrate > 600 ? "ALAC" : "AAC",
        "alac" => "ALAC",
        "aac" => "AAC",
        "ogg" or "oga" => "Vorbis",
        "opus" => "Opus",
        "wav" => "PCM",
        "aiff" or "aif" => "AIFF (PCM)",
        "wma" => "WMA",
        "ape" => "Monkey's Audio",
        "wv" => "WavPack",
        "dsf" or "dff" => "DSD",
        _ => suffix.ToUpperInvariant(),
    };

    /// <param name="versions">Each album's cover version on the computer (noctisCover), empty from a
    /// computer that does not say: its covers are asked again once 30 days old.</param>
    private async Task SyncCoversAsync(NoctisServerClient client, List<Track> tracks, Dictionary<Guid, string> versions, CancellationToken ct)
    {
        var now = UtcNow;
        var adopted = false;
        var due = tracks.Select(t => t.AlbumId).Distinct()
            .Where(id => id != Track.UnknownAlbumBucketId
                         && !(_coverMisses.TryGetValue(id, out var missed) && missed == versions.GetValueOrDefault(id, "")))
            .Where(id => CoverIsDue(id, _persistence.GetArtworkPath(id), now, versions, client.ServerClockAhead, ref adopted))
            .ToList();
        if (adopted) SaveSyncState();
        RaiseSyncProgress(NoctisSyncStage.Covers, 0, due.Count);
        if (due.Count == 0) return;

        var done = 0;
        var written = 0;
        var failed = 0;
        var full = false;
        // The catalog decides how many covers are written (one per album, each capped on its
        // own), so they keep the downloads' reserve too, or a desktop could fill the phone with them.
        var coverDir = Path.GetDirectoryName(_persistence.GetArtworkPath(due[0])) ?? _offlineDir;
        // Covers are not worth a sync: a cover that fails (a timeout, a dropped connection) is
        // skipped and asked again next sync, and the favourites, playlists and plays still go.
        // Many failures mean the desktop is gone; stop asking and let the next stage say so.
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = CoverConcurrency, CancellationToken = stage.Token },
                async (albumId, token) =>
                {
                    if (FreeSpace(coverDir) < StorageReserveBytes)
                    {
                        full = true;
                        stage.Cancel();
                        return;
                    }
                    try
                    {
                        if (await client.DownloadCoverAsync(albumId, _persistence.GetArtworkPath(albumId), token).ConfigureAwait(false))
                        {
                            Interlocked.Increment(ref written);
                            if (versions.TryGetValue(albumId, out var version))
                                lock (_gate) _sync.Covers[albumId.ToString("N")] = version;
                        }
                        else
                            _coverMisses[albumId] = versions.GetValueOrDefault(albumId, "");
                    }
                    catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.Server)
                    {
                        _coverMisses[albumId] = versions.GetValueOrDefault(albumId, "");
                    }
                    catch (NoctisServerException ex) when (ex.Kind is not (NoctisErrorKind.SignedOut or NoctisErrorKind.CertificateChanged))
                    {
                        if (Interlocked.Increment(ref failed) >= CoverFailureLimit) stage.Cancel();
                    }
                    RaiseSyncProgress(NoctisSyncStage.Covers, Interlocked.Increment(ref done), due.Count);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* gave up after CoverFailureLimit, or the phone is full */ }
        finally
        {
            if (full) DebugLog.Write("Account", $"covers: {written} saved, then stopped: the phone is too full (the reserve stays free)");
            else if (failed > 0) DebugLog.Write("Account", $"covers: {written} saved, {failed} failed{(stage.IsCancellationRequested && !ct.IsCancellationRequested ? ", stopped asking" : "")}");
            // Rebuild so albums pick the new files up.
            if (written > 0)
            {
                if (versions.Count > 0) SaveSyncState();
                _library.NotifyMetadataChanged();
            }
        }
    }

    /// <summary>The desktop's profile name for the header and the computer's name (getNoctisSyncStatus).
    /// Known = false when the ask failed (unreachable, a desktop without it): the names shown stay.</summary>
    private static async Task<(bool Known, string? Name, string? ServerName, ComputerScrobbling? Scrobbling)> FetchDisplayNameAsync(NoctisServerClient client, CancellationToken ct)
    {
        try
        {
            var (name, server, scrobbling) = await client.GetDisplayNameAsync(ct).ConfigureAwait(false);
            return (true, name, server, scrobbling);
        }
        catch (NoctisServerException ex)
        {
            DebugLog.Write("Account", $"profile name not fetched: {ex.Kind}");
            return (false, null, null, null);
        }
    }

    /// <summary>Whether to download an album's cover: none here yet, or the computer's version of it
    /// changed since the phone's copy (a cover corrected there arrives with the next sync). From a
    /// computer that names no version, a copy over 30 days old. A copy saved before the phone kept
    /// versions is current when written after the computer's file (<paramref name="adopted"/>: that
    /// version is recorded, so an update does not download every cover again). The copy's time is
    /// put on the computer's clock first (<paramref name="clockAhead"/>, from its responses' Date):
    /// compared raw, a computer whose clock runs behind made a cover corrected there after the copy
    /// look older, and the stale copy was kept. Offset unknown: downloaded again, once.</summary>
    private bool CoverIsDue(Guid albumId, string path, DateTime now, Dictionary<Guid, string> versions, TimeSpan? clockAhead, ref bool adopted)
    {
        try
        {
            if (!File.Exists(path)) return true;
            if (!versions.TryGetValue(albumId, out var version)) return now - File.GetLastWriteTimeUtc(path) > CoverMaxAge;
            var key = albumId.ToString("N");
            lock (_gate)
            {
                if (_sync.Covers.TryGetValue(key, out var known)) return known != version;
                if (NoctisServerClient.CoverVersionTime(version) is not { } changed || clockAhead is not { } ahead
                    || File.GetLastWriteTimeUtc(path) + ahead < changed + CoverClockSlack) return true;
                _sync.Covers[key] = version;
            }
            adopted = true;
            return false;
        }
        catch { return true; }
    }

    /// <summary>Pulls the ledger after the checkpoint (looping while the server says there is
    /// more), applies song states, collects playlist states. Returns the applied count and the
    /// new checkpoint (not yet saved).</summary>
    private async Task<(int Applied, long Checkpoint)> PullAsync(NoctisServerClient client, Dictionary<Guid, PlaylistSyncState> playlists,
        CancellationToken ct)
    {
        long since;
        lock (_gate) since = _sync.Seq;
        // From the start (first sign-in, or again after a sign-out removed the desktop's songs
        // and playlists): our own entries are the only copy of what this phone last edited, so
        // they apply too. Later pulls skip them: the phone already has what it pushed.
        var fromStart = since == 0;
        var applied = 0;
        for (var round = 0; round < 1000; round++)
        {
            var page = await client.GetSyncChangesAsync(since, _deviceId, DeviceName, ct).ConfigureAwait(false);
            var trackItems = new List<(Guid Id, PulledItem Item)>();
            var maxSeq = since;
            foreach (var item in page.Items)
            {
                maxSeq = Math.Max(maxSeq, item.Seq);
                // Our own pushes echo back: nothing to apply.
                if (!fromStart && string.Equals(item.Device, _deviceId, StringComparison.Ordinal)) continue;
                if (!NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) continue;
                switch (item.Kind)
                {
                    case SyncKinds.Track:
                        trackItems.Add((id, item));
                        break;
                    case SyncKinds.Playlist when ParsePlaylistState(item.Payload, item.UpdatedUtc) is { } state:
                        playlists[id] = state; // pages are in seq order: the later one is newer
                        break;
                }
            }
            applied += await ApplyTrackItemsAsync(trackItems).ConfigureAwait(false);
            RaiseSyncProgress(NoctisSyncStage.State, applied, 0);

            var next = page.Items.Count > 0 ? maxSeq : since;
            // "more" comes from servers that page the ledger; an older server truncates silently,
            // which shows as a last item below the reported sequence.
            var more = page.More || (page.Items.Count > 0 && maxSeq < page.Seq);
            if (!more || next <= since) return (applied, next);
            since = next;
        }
        return (applied, since);
    }

    private async Task<int> ApplyTrackItemsAsync(List<(Guid Id, PulledItem Item)> items)
    {
        if (items.Count == 0) return 0;
        var now = UtcNow;
        var updates = new List<(Track Track, TrackSyncState State, bool Preferences, string Hex)>();
        var pendingChanged = false;
        lock (_gate)
        {
            foreach (var (id, item) in items)
            {
                var lib = ResolveSyncTarget(id);
                if (lib is null) continue;
                var state = ParseTrackState(item.Payload, now);
                var hex = id.ToString("N");
                var preferences = true;
                if (_pending.Tracks.TryGetValue(hex, out var p))
                {
                    // An unsent phone edit newer than this item wins (it is pushed next).
                    if (p.UpdatedUtc >= item.UpdatedUtc) preferences = false;
                    else { _pending.Tracks.Remove(hex); pendingChanged = true; }
                }
                // Echo guard first: the library save below must not look like a phone edit.
                if (preferences) SetBaselineLocked(hex, state.Favorite, state.Rating, state.Disliked, state.SnoozedUntil);
                updates.Add((lib, state, preferences, hex));
            }
        }
        if (pendingChanged) SchedulePendingSave();
        if (updates.Count == 0) return 0;
        SaveSyncState();

        var changed = new List<Track>();
        var favoriteChanged = new List<Track>();
        await OnUiAsync(() =>
        {
            foreach (var (t, s, preferences, hex) in updates)
            {
                var any = false;
                if (preferences)
                {
                    if (t.IsFavorite != s.Favorite) { t.IsFavorite = s.Favorite; favoriteChanged.Add(t); any = true; }
                    if (s.Favorite && s.FavoritedAt is { } at && t.FavoritedAt != at) { t.FavoritedAt = at; any = true; }
                    if (t.Rating != s.Rating) { t.Rating = s.Rating; any = true; }
                    if (t.IsDisliked != s.Disliked) { t.IsDisliked = s.Disliked; any = true; }
                    // Kept as sent, a past date too (not snoozed): it then equals the agreed state
                    // and the save below is not taken for a phone edit. Absent: an older desktop.
                    if (s.SnoozedUntil is { } snooze && t.SnoozedUntil != snooze) { t.SnoozedUntil = snooze; any = true; }
                }
                // A song the catalog listed this sync has the computer's live count and "last played"
                // already (PhoneCount, FollowLastPlayed): the ledger's copy can be a moment older (a
                // removal there recorded after this pull) and put a removed play back. Any other song
                // (a partial catalog): counts only grow, as before.
                var listed = _listed.Contains(hex);
                if (!listed && s.PlayCount > t.PlayCount) { t.PlayCount = s.PlayCount; any = true; }
                if (!(listed && _listedKnowsPlayed) && s.LastPlayed is { } lp && (t.LastPlayed is null || lp > t.LastPlayed)) { t.LastPlayed = lp; any = true; }
                if (any) changed.Add(t);
            }
        }).ConfigureAwait(false);
        if (changed.Count > 0) await _library.SaveTrackUserStateAsync(changed).ConfigureAwait(false);
        if (favoriteChanged.Count > 0) await OnUiAsync(() => _library.NotifyFavoritesChanged(favoriteChanged)).ConfigureAwait(false);
        return changed.Count;
    }

    /// <summary>Untrusted payload → a clamped state (rating 0..5, counts ≥ 0, times not in the future).</summary>
    internal static TrackSyncState ParseTrackState(JsonElement p, DateTime now)
    {
        static DateTime? NotFuture(DateTime? d, DateTime now) => d is { } v ? (v > now ? now : v) : null;
        return new TrackSyncState(
            NoctisServerClient.Bool(p, "favorite"),
            Math.Clamp(NoctisServerClient.Int(p, "rating"), 0, 5),
            NoctisServerClient.Bool(p, "disliked"),
            Math.Max(0, NoctisServerClient.Int(p, "playCount")),
            NotFuture(NoctisServerClient.Date(p, "lastPlayed"), now),
            NotFuture(NoctisServerClient.Date(p, "favoritedAt"), now),
            NoctisServerClient.Date(p, "snoozedUntil"));
    }

    /// <summary>Untrusted payload → a playlist state: capped strings, only valid non-empty track Guids.</summary>
    internal PlaylistSyncState? ParsePlaylistState(JsonElement p, DateTime updatedUtc)
    {
        if (p.ValueKind != JsonValueKind.Object) return null;
        var now = UtcNow;
        var ids = new List<Guid>();
        if (p.TryGetProperty("trackIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                if (ids.Count >= MaxPlaylistTracks) break;
                if (e.ValueKind != JsonValueKind.String) continue;
                var s = e.GetString();
                if ((Guid.TryParseExact(s, "D", out var g) || Guid.TryParseExact(s, "N", out g)) && g != Guid.Empty) ids.Add(g);
            }
        }
        var modified = NoctisServerClient.Date(p, "modifiedAt") ?? updatedUtc;
        if (modified > now) modified = now;
        // "" = no custom cover, a hash = that picture; absent (an older desktop) or anything else
        // says nothing, and the phone keeps the cover it has.
        var cover = NoctisServerClient.Str(p, "cover");
        if (cover is { Length: > 0 } && !PlaylistCovers.IsHash(cover)) cover = null;
        return new PlaylistSyncState(
            NoctisServerClient.Cap(NoctisServerClient.Str(p, "name"), MaxPlaylistName) ?? string.Empty,
            NoctisServerClient.Cap(NoctisServerClient.Str(p, "description"), MaxPlaylistDescription) ?? string.Empty,
            NoctisServerClient.Cap(NoctisServerClient.Str(p, "color"), 32) ?? string.Empty,
            ids, modified, NoctisServerClient.Bool(p, "deleted"), cover);
    }

    private async Task<int> PushTrackStatesAsync(NoctisServerClient client, CancellationToken ct)
    {
        List<KeyValuePair<string, PendingTrackState>> pending;
        lock (_gate) pending = _pending.Tracks.Where(kv => NoctisRemoteIds.TryParseSyncId(kv.Key, out _)).ToList();
        if (pending.Count == 0) return 0;
        var now = UtcNow;
        var sent = 0;
        var all = pending.Select(kv => (Entry: kv, Item: new PushItem(SyncKinds.Track, kv.Key.ToLowerInvariant(),
            new TrackSyncState(kv.Value.Favorite, Math.Clamp(kv.Value.Rating, 0, 5), kv.Value.Disliked,
                // Plays travel as scrobbles: 0 and no date leave the desktop's max-merge untouched.
                PlayCount: 0, LastPlayed: null,
                FavoritedAt: kv.Value.Favorite ? NotAfter(kv.Value.FavoritedAt, now) : null,
                SnoozedUntil: kv.Value.SnoozedUntil),
            NotAfter(kv.Value.UpdatedUtc, now) ?? now)));
        foreach (var batch in PushChunks(all, x => x.Item))
        {
            var items = batch.Select(x => x.Item).ToList();
            var chunk = batch.Select(x => x.Entry).ToList();
            await client.PushSyncChangesAsync(_deviceId, DeviceName, items, ct).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var (hex, state) in chunk)
                {
                    // Only if untouched since the snapshot: a newer edit stays queued.
                    if (_pending.Tracks.TryGetValue(hex, out var current) && ReferenceEquals(current, state))
                        _pending.Tracks.Remove(hex);
                    SetBaselineLocked(hex, state.Favorite, state.Rating, state.Disliked, state.SnoozedUntil);
                }
            }
            sent += items.Count;
            SchedulePendingSave();
            SaveSyncState();
        }
        return sent;
    }

    /// <summary>
    /// Playlists both ways. The computer's: pulled states apply unless the phone edited that playlist
    /// later (ModifiedAt, last writer wins); both sides having changed one since they last agreed
    /// gives one playlist with both changes (<see cref="MergeEdits"/>); a synced playlist missing or
    /// older on the phone is restored from the last agreed copy ("missing" means a stale in-memory
    /// save dropped it: a phone delete is recorded, RecordPlaylistDeleted); phone edits are pushed.
    /// The phone's own (Discord #mobile-beta 12-01, 12-07): sent to the computer, under their own
    /// id, and kept in step from then on like the computer's; one made on both sides under one name
    /// before they met becomes one (<see cref="MergeSameName"/>). Returns (playlists kept in step, pushed).
    /// </summary>
    private async Task<(int Count, int Pushed)> SyncPlaylistsAsync(NoctisServerClient client, Dictionary<Guid, PlaylistSyncState> pulled,
        CancellationToken ct)
    {
        var phone = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false);
        var read = new Dictionary<Guid, DateTime>();
        foreach (var p in phone) read.TryAdd(p.Id, p.ModifiedAt);
        Dictionary<string, PlaylistSyncState> agreed;
        Dictionary<string, DateTime> deleted;
        HashSet<string> phoneMade;
        bool mergedBefore;
        lock (_gate)
        {
            agreed = new Dictionary<string, PlaylistSyncState>(_sync.Playlists, StringComparer.OrdinalIgnoreCase);
            deleted = new Dictionary<string, DateTime>(_pending.DeletedPlaylists, StringComparer.OrdinalIgnoreCase);
            phoneMade = new HashSet<string>(_sync.PhoneMade, StringComparer.OrdinalIgnoreCase);
            mergedBefore = _sync.PlaylistsMerged;
        }
        // The computer's playlists the phone had before this sync: one of them never takes in a
        // same-named playlist made on the phone since (that one was made beside it on purpose).
        var hadBefore = new HashSet<string>(agreed.Keys, StringComparer.OrdinalIgnoreCase);
        var now = UtcNow;
        var changed = false;
        // Merged with a newer cover of the computer's: the push says nothing about the cover (the
        // computer keeps its own), and the next sync fetches it.
        var theirCover = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Deleted on the phone: gone from the phone's list even if a stale save brought it back,
        // unless the computer edited it after the delete (last writer wins, the edit is newer).
        var resolved = new List<string>();
        foreach (var (hex, at) in deleted)
        {
            if (!NoctisRemoteIds.TryParseSyncId(hex, out var id) || !agreed.ContainsKey(hex)) { resolved.Add(hex); continue; }
            if (pulled.TryGetValue(id, out var state) && (state.Deleted || Newer(state.ModifiedAt, at))) { resolved.Add(hex); continue; }
            pulled.Remove(id);
            if (phone.RemoveAll(p => p.Id == id) > 0) changed = true;
        }
        foreach (var hex in resolved) deleted.Remove(hex);

        foreach (var (id, state) in pulled)
        {
            var hex = id.ToString("N");
            var local = phone.FirstOrDefault(p => p.Id == id);
            var hasLast = agreed.TryGetValue(hex, out var last);
            // A copy never agreed on (one the phone made, kept over a sign-out) counts as edited
            // when it is newer than the computer's.
            var phoneEdited = local is not null && Newer(local.ModifiedAt, hasLast ? last!.ModifiedAt : state.ModifiedAt);
            // Already here before the two agreed on it: the phone's own (signed in again after a
            // sign-out that left it), still not to be taken by the next sign-out.
            if (!hasLast && local is not null && !state.Deleted) phoneMade.Add(hex);
            if (phoneEdited && hasLast && !state.Deleted && !last!.Deleted && Newer(state.ModifiedAt, last.ModifiedAt))
            {
                // Both changed it since they last agreed: neither change is lost; pushed below.
                if (!MergeEdits(local!, last, state, now)) theirCover.Add(hex);
                agreed[hex] = state;
                changed = true;
                continue;
            }
            if (phoneEdited && !Newer(state.ModifiedAt, local!.ModifiedAt))
            {
                // The computer's copy as what was last agreed, so the phone's newer one is pushed.
                if (!hasLast && !state.Deleted) agreed[hex] = state;
                continue;
            }
            if (state.Deleted)
            {
                if (local is not null) { phone.Remove(local); changed = true; }
                agreed.Remove(hex);
                continue;
            }
            if (local is null)
            {
                local = new Playlist { Id = id, CreatedAt = state.ModifiedAt };
                phone.Add(local);
            }
            ApplyPlaylistState(local, state);
            agreed[hex] = state;
            changed = true;
        }

        foreach (var (hex, state) in agreed.ToList())
        {
            if (!NoctisRemoteIds.TryParseSyncId(hex, out var id) || state.Deleted) { agreed.Remove(hex); continue; }
            if (pulled.ContainsKey(id) || deleted.ContainsKey(hex)) continue;
            var local = phone.FirstOrDefault(p => p.Id == id);
            if (local is null)
            {
                local = new Playlist { Id = id, CreatedAt = state.ModifiedAt };
                phone.Add(local);
                ApplyPlaylistState(local, state);
                changed = true;
            }
            else if (Newer(state.ModifiedAt, local.ModifiedAt))
            {
                ApplyPlaylistState(local, state);
                changed = true;
            }
        }

        if (RepointPlaylists(phone)) changed = true;
        if (await SyncPlaylistCoversAsync(client, phone, agreed, ct).ConfigureAwait(false)) changed = true;

        // The phone's own playlists the computer does not have yet (a smart one has no songs of its
        // own to send). One made on both sides under one name before they met becomes one, unless
        // either side has two of that name (made beside each other on purpose).
        var made = phone.Where(p => !p.IsSmartPlaylist && !agreed.ContainsKey(p.Id.ToString("N")) && !deleted.ContainsKey(p.Id.ToString("N"))).ToList();
        if (made.Count > 0)
        {
            var computerByName = agreed
                .Where(kv => !kv.Value.Deleted && !deleted.ContainsKey(kv.Key) && NoctisRemoteIds.TryParseSyncId(kv.Key, out _))
                .Select(kv => (Hex: kv.Key, Local: phone.FirstOrDefault(p => NoctisRemoteIds.TryParseSyncId(kv.Key, out var g) && p.Id == g), kv.Value.Name))
                .Where(x => x.Local is not null)
                .GroupBy(x => NameKey(x.Local!.Name ?? x.Name), StringComparer.Ordinal)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var group in made.GroupBy(p => NameKey(p.Name), StringComparer.Ordinal).ToList())
            {
                if (group.Key.Length == 0 || group.Count() != 1 || !computerByName.TryGetValue(group.Key, out var theirs)) continue;
                if (mergedBefore && hadBefore.Contains(theirs.Hex)) continue;
                var mine = group.First();
                MergeSameName(theirs.Local!, mine, agreed[theirs.Hex], now);
                phone.Remove(mine);
                made.Remove(mine);
                phoneMade.Add(theirs.Hex.ToLowerInvariant());
                changed = true;
                DebugLog.Write("Account", "playlists: one the phone made joined the computer's of the same name");
            }
        }

        var toPush = new List<(string Hex, PlaylistSyncState State)>();
        foreach (var (hex, at) in deleted)
            toPush.Add((hex, PlaylistSyncState.Tombstone(Guid.Empty, NotAfter(Utc(at), now) ?? now)));
        foreach (var (hex, state) in agreed)
        {
            if (deleted.ContainsKey(hex)) continue;
            var local = phone.FirstOrDefault(p => NoctisRemoteIds.TryParseSyncId(hex, out var id) && p.Id == id);
            if (local is null) continue;
            if (!Newer(local.ModifiedAt, state.ModifiedAt))
            {
                // A song of the phone's own in it that the computer has now (sent there, or found
                // there): the computer's copy still names the phone's file, which it cannot show.
                var ids = DesktopTrackIds(local.TrackIds);
                var agreedIds = state.TrackIds ?? new List<Guid>();
                if (ids.SequenceEqual(agreedIds) || !DesktopTrackIds(agreedIds).SequenceEqual(ids)) continue;
                local.ModifiedAt = now;
                changed = true;
            }
            var cover = theirCover.Contains(hex) ? null : await PushedCoverAsync(client, hex, local, state.Cover, ct).ConfigureAwait(false);
            toPush.Add((hex, StateToPush(local, now, cover)));
        }
        var madeHex = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in made)
        {
            var hex = local.Id.ToString("N");
            madeHex.Add(hex);
            toPush.Add((hex, StateToPush(local, now, await PushedCoverAsync(client, hex, local, agreedCover: null, ct).ConfigureAwait(false))));
        }

        if (changed)
        {
            phone = await WithPhoneEditsSinceAsync(phone, read).ConfigureAwait(false);
            await _persistence.SavePlaylistsAsync(phone).ConfigureAwait(false);
            RaisePlaylistsChanged();
        }
        PrunePlaylistCovers(phone);

        var coverMarks = false;
        foreach (var chunk in PushChunks(toPush, p => new PushItem(SyncKinds.Playlist, p.Hex.ToLowerInvariant(), p.State, p.State.ModifiedAt)))
        {
            var items = chunk.Select(p => new PushItem(SyncKinds.Playlist, p.Hex.ToLowerInvariant(), p.State, p.State.ModifiedAt)).ToList();
            await client.PushSyncChangesAsync(_deviceId, DeviceName, items, ct).ConfigureAwait(false);
            var tombstones = false;
            foreach (var (hex, state) in chunk)
            {
                if (!state.Deleted)
                {
                    // No cover said: the computer kept the one agreed before.
                    agreed[hex] = state.Cover is null && agreed.TryGetValue(hex, out var before) ? state with { Cover = before.Cover } : state;
                    if (madeHex.Contains(hex)) phoneMade.Add(hex.ToLowerInvariant());
                    lock (_gate) coverMarks |= _pending.RemovedCovers.Remove(hex);
                    continue;
                }
                // Deleted on the computer now: no longer one of the playlists the phone keeps in step.
                agreed.Remove(hex);
                lock (_gate)
                {
                    if (_pending.DeletedPlaylists.TryGetValue(hex, out var at) && at == deleted[hex])
                        _pending.DeletedPlaylists.Remove(hex);
                }
                tombstones = true;
            }
            if (tombstones || coverMarks) SchedulePendingSave();
        }

        lock (_gate)
        {
            _sync.Playlists = agreed;
            phoneMade.RemoveWhere(hex => !agreed.ContainsKey(hex));
            _sync.PhoneMade = phoneMade;
            _sync.PlaylistsMerged = true;
            // Settled without a push (the computer deleted or re-edited it first): not asked again.
            foreach (var hex in resolved) _pending.DeletedPlaylists.Remove(hex);
        }
        if (resolved.Count > 0) SchedulePendingSave();
        return (agreed.Count, toPush.Count);
    }

    /// <summary>A phone playlist as a push says it, within the server's limits (or it drops the
    /// whole item): name ≤ 200, description ≤ 2000, ≤ 10000 songs, colour #RRGGBB[AA] or none (none
    /// keeps the computer's), the songs as the computer knows them.</summary>
    private PlaylistSyncState StateToPush(Playlist local, DateTime now, string? cover) => new(
        NoctisServerClient.Cap(local.Name ?? string.Empty, MaxPlaylistName)!,
        NoctisServerClient.Cap(local.Description ?? string.Empty, MaxPlaylistDescription)!,
        IsSyncColor(local.Color) ? local.Color! : string.Empty,
        DesktopTrackIds(local.TrackIds),
        NotAfter(Utc(local.ModifiedAt), now) ?? now, Deleted: false, cover);

    /// <summary>A playlist name as two sides compare it: capitals and outer spaces aside (as two
    /// linked computers pair theirs, ComputerLinkService).</summary>
    private static string NameKey(string? name) => (name ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>
    /// The phone and the computer both changed a playlist since they last agreed (<paramref name="last"/>):
    /// the phone's copy takes both changes, stamped now, so the push sends it (before, the older
    /// change was dropped whole: songs added on one side were gone). Songs: the newer side's list
    /// without the ones the other side removed, then the ones the other side added, in its order.
    /// Name, description and colour: the side that changed it; both did, the newer. The cover goes
    /// with the newer side; false when that is the computer's picture, which the phone fetches later.
    /// </summary>
    private bool MergeEdits(Playlist local, PlaylistSyncState last, PlaylistSyncState theirs, DateTime now)
    {
        var phoneNewer = !Newer(theirs.ModifiedAt, local.ModifiedAt);
        local.TrackIds = MergeTrackIds(last.TrackIds ?? new List<Guid>(), DesktopTrackIds(local.TrackIds),
            theirs.TrackIds ?? new List<Guid>(), phoneNewer);
        string Pick(string mine, string agreedValue, string theirsValue) =>
            mine == agreedValue ? theirsValue : theirsValue == agreedValue ? mine : phoneNewer ? mine : theirsValue;
        var name = Pick(local.Name ?? string.Empty, last.Name ?? string.Empty, theirs.Name ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(name)) local.Name = name;
        local.Description = Pick(local.Description ?? string.Empty, last.Description ?? string.Empty, theirs.Description ?? string.Empty);
        var color = Pick(IsSyncColor(local.Color) ? local.Color! : string.Empty, last.Color ?? string.Empty, theirs.Color ?? string.Empty);
        if (IsSyncColor(color)) local.Color = color;
        var stamp = Utc(theirs.ModifiedAt).AddMilliseconds(2);
        local.ModifiedAt = stamp > now ? stamp : now;
        if (phoneNewer || theirs.Cover is null) return true;
        if (theirs.Cover.Length == 0) { local.CoverArtPath = null; return true; }
        return PlaylistCovers.CoverOf(local.CoverArtPath) == theirs.Cover;
    }

    /// <summary>Two changed song lists from one agreed list (<paramref name="agreed"/>), as
    /// <see cref="MergeEdits"/> joins them; ids as the computer knows them.</summary>
    internal static List<Guid> MergeTrackIds(IReadOnlyList<Guid> agreed, IReadOnlyList<Guid> mine, IReadOnlyList<Guid> theirs, bool mineNewer)
    {
        var before = new HashSet<Guid>(agreed);
        var (first, second) = mineNewer ? (mine, theirs) : (theirs, mine);
        var kept = new HashSet<Guid>(second);
        var seen = new HashSet<Guid>();
        var result = new List<Guid>(first.Count + second.Count);
        // The newer list, less what the other side took out.
        foreach (var id in first)
            if (id != Guid.Empty && (!before.Contains(id) || kept.Contains(id)) && seen.Add(id)) result.Add(id);
        // Then what the other side put in.
        foreach (var id in second)
            if (id != Guid.Empty && !before.Contains(id) && seen.Add(id)) result.Add(id);
        return result.Count > MaxPlaylistTracks ? result.GetRange(0, MaxPlaylistTracks) : result;
    }

    /// <summary>
    /// A playlist the phone made, and one of the computer's of the same name made before the two met
    /// (Discord #mobile-beta 12-03: two "Chill" on the phone, "they did not merge"), become one: the
    /// computer's, with the phone's songs too (the newer one's first, each song once), the phone's
    /// description and custom cover where the computer's has none, pinned if either was. Stamped now,
    /// so the push sends it; the phone's own copy goes.
    /// </summary>
    private void MergeSameName(Playlist target, Playlist mine, PlaylistSyncState theirs, DateTime now)
    {
        Dictionary<Guid, Guid> map;
        lock (_gate) map = _linkedByLocal;
        Guid Song(Guid id) => map.TryGetValue(id, out var d) ? d : id;
        var phoneNewer = Newer(mine.ModifiedAt, target.ModifiedAt);
        var (first, second) = phoneNewer ? (mine.TrackIds, target.TrackIds) : (target.TrackIds, mine.TrackIds);
        var seen = new HashSet<Guid>();
        target.TrackIds = first.Concat(second).Where(id => id != Guid.Empty && seen.Add(Song(id))).Take(MaxPlaylistTracks).ToList();
        foreach (var (id, at) in mine.TrackAddedAt) target.TrackAddedAt.TryAdd(id, at);
        if (string.IsNullOrWhiteSpace(target.Description)) target.Description = mine.Description ?? string.Empty;
        // The computer's custom cover stays (fetched when the phone lacks it); with none there, the phone's goes up.
        if (theirs.Cover is not { Length: > 0 } && PlaylistCovers.CoverOf(mine.CoverArtPath) is { Length: > 0 })
            target.CoverArtPath = mine.CoverArtPath;
        target.IsPinned |= mine.IsPinned;
        if (Utc(mine.CreatedAt) < Utc(target.CreatedAt)) target.CreatedAt = mine.CreatedAt;
        var stamp = Utc(target.ModifiedAt).AddMilliseconds(2);
        target.ModifiedAt = stamp > now ? stamp : now;
    }

    /// <summary>
    /// A playlist lists the desktop's song ids. A song the phone has as a file of its own shows
    /// once, as that file, so the playlist points at the file's id; when the pair ends (the file
    /// was deleted, or sign-in changed) it points back at the desktop song. Every playlist on the
    /// phone: one the phone made with a computer song in it lost that song from view when the
    /// phone found its own copy (the computer's row goes then), as it was never pointed.
    /// </summary>
    private bool RepointPlaylists(List<Playlist> phone)
    {
        Dictionary<Guid, Guid> toLocal = new(), retired = new();
        lock (_gate)
        {
            foreach (var (d, l) in _sync.Links)
                if (NoctisRemoteIds.TryParseSyncId(d, out var did) && NoctisRemoteIds.TryParseSyncId(l, out var lid)) toLocal[did] = lid;
            foreach (var (l, d) in _sync.Retired)
                if (NoctisRemoteIds.TryParseSyncId(l, out var lid) && NoctisRemoteIds.TryParseSyncId(d, out var did)) retired[lid] = did;
        }
        if (toLocal.Count == 0 && retired.Count == 0) return false;
        var changed = false;
        foreach (var playlist in phone)
        {
            var ids = playlist.TrackIds;
            for (var i = 0; i < ids.Count; i++)
            {
                if (toLocal.TryGetValue(ids[i], out var local)) { ids[i] = local; changed = true; }
                else if (retired.TryGetValue(ids[i], out var desktop) && _library.GetTrackById(desktop) is not null) { ids[i] = desktop; changed = true; }
            }
        }
        lock (_gate)
        {
            // Pointed back wherever the desktop song is on the phone again; the rest wait for it.
            foreach (var (l, d) in retired)
                if (_library.GetTrackById(d) is not null) _sync.Retired.Remove(l.ToString("N"));
        }
        return changed;
    }

    /// <summary>A phone playlist's songs as the desktop knows them (a paired file under its desktop song's id).</summary>
    private List<Guid> DesktopTrackIds(IEnumerable<Guid> ids)
    {
        Dictionary<Guid, Guid> map;
        lock (_gate) map = _linkedByLocal;
        return ids.Where(g => g != Guid.Empty).Take(MaxPlaylistTracks).Select(g => map.TryGetValue(g, out var d) ? d : g).ToList();
    }

    private static bool IsSyncColor(string? color) =>
        color is { Length: 7 or 9 } && color[0] == '#' && color.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF") == false;

    /// <summary>
    /// Splits a push into requests the server accepts: at most <see cref="PushChunk"/> items and
    /// well under its 4 MB body limit (a playlist can carry 10000 ids, ~400 KB).
    /// </summary>
    internal static IEnumerable<List<T>> PushChunks<T>(IEnumerable<T> source, Func<T, PushItem> item)
    {
        var chunk = new List<T>();
        long bytes = 0;
        foreach (var entry in source)
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(SyncJson.Serialize(item(entry).Payload)) + 200L;
            if (chunk.Count > 0 && (chunk.Count >= PushChunk || bytes + size > MaxPushBytes))
            {
                yield return chunk;
                chunk = new List<T>();
                bytes = 0;
            }
            chunk.Add(entry);
            bytes += size;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private static void ApplyPlaylistState(Playlist local, PlaylistSyncState state)
    {
        if (!string.IsNullOrWhiteSpace(state.Name)) local.Name = state.Name;
        local.Description = state.Description ?? string.Empty;
        if (IsSyncColor(state.Color)) local.Color = state.Color;
        local.TrackIds = state.TrackIds?.Where(g => g != Guid.Empty).Take(MaxPlaylistTracks).ToList() ?? new List<Guid>();
        local.ModifiedAt = Utc(state.ModifiedAt);
        // Removed on the computer (its file goes with PrunePlaylistCovers). A new picture is
        // fetched by SyncPlaylistCoversAsync; none said (an older desktop) keeps the phone's.
        if (state.Cover is { Length: 0 }) local.CoverArtPath = null;
    }

    private async Task<int> SendPlaysAsync(NoctisServerClient client, CancellationToken ct)
    {
        List<PendingPlay> plays;
        // A play still waiting for its verdict (the song is playing) stays for a later sync.
        lock (_gate) plays = _pending.Plays.Where(p => p.Scrobble != PlayScrobbleWire.Pending).ToList();
        if (plays.Count == 0) return 0;
        RaiseSyncProgress(NoctisSyncStage.Plays, 0, plays.Count);
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var sent = 0;
        foreach (var batch in plays.Chunk(ScrobbleBatch))
        {
            var valid = batch
                .Select(p => (Ok: NoctisRemoteIds.TryParseSyncId(p.Id, out var id), Id: id, Time: Math.Clamp(p.Time, 0, nowMs), p.Scrobble))
                .Where(p => p.Ok).Select(p => (p.Id, p.Time, p.Scrobble)).ToList();
            var reply = valid.Count > 0 ? await client.ScrobbleAsync(valid, ct).ConfigureAwait(false) : null;
            var sentSet = new HashSet<PendingPlay>(batch, ReferenceEqualityComparer.Instance);
            var recount = new Dictionary<Guid, int>();
            lock (_gate)
            {
                _pending.Plays.RemoveAll(p => sentSet.Contains(p));
                // A play the computer does not hold (a song it no longer has) stays the phone's own:
                // the computer's count lacks it, and PhoneCount adds it. This computer says which
                // (noctisCounted); an older one counts every play of a song it has, so one whose song
                // this sync's full catalog did not list is kept.
                for (var i = 0; i < valid.Count; i++)
                {
                    var hex = valid[i].Id.ToString("N");
                    var held = reply is not null ? reply[i].Held : !_listedSettled || _listed.Contains(hex);
                    if (!held) KeepLocked(hex, DateTimeOffset.FromUnixTimeMilliseconds(valid[i].Time).UtcDateTime);
                    else if (reply is not null && reply[i].Count >= 0) recount[valid[i].Id] = reply[i].Count;
                }
            }
            // The song's count there now (noctisPlayCounts) holds the play: the phone's count is
            // that plus its own again, also for a play sent twice (its first reply lost, so this
            // sync's catalog had it and the queue still did).
            if (recount.Count > 0) await RecountAsync(recount).ConfigureAwait(false);
            sent += valid.Count;
            SchedulePendingSave();
            RaiseSyncProgress(NoctisSyncStage.Plays, sent, plays.Count);
        }
        if (sent > 0) SaveSyncState();
        return sent;
    }

    // ── Phone-side changes ───────────────────────────────────────────────

    public void RecordPlay(Track track, DateTime playedUtc) => Record(track, playedUtc, null);

    public void RecordStartedPlay(Track track, DateTime playedUtc) => Record(track, playedUtc, PlayScrobbleWire.Pending);

    /// <summary>A desktop song's play kept on the phone (Share with Computer off): never sent, so
    /// the computer's count never holds it. Its time keeps "last played" from moving behind it when
    /// plays removed on the computer come off (<see cref="FollowLastPlayed"/>).</summary>
    public void RecordKeptPlay(Track track, DateTime playedUtc)
    {
        if (DesktopIdOf(track) is not { } desktopId) return;
        var utc = playedUtc.Kind == DateTimeKind.Local ? playedUtc.ToUniversalTime() : DateTime.SpecifyKind(playedUtc, DateTimeKind.Utc);
        var hex = desktopId.ToString("N");
        lock (_gate) KeepLocked(hex, utc);
        SaveSyncState();
    }

    private void Record(Track track, DateTime playedUtc, string? scrobble)
    {
        if (DesktopIdOf(track) is not { } desktopId) return;
        var utc = playedUtc.Kind == DateTimeKind.Local ? playedUtc.ToUniversalTime() : DateTime.SpecifyKind(playedUtc, DateTimeKind.Utc);
        var ms = Math.Clamp(new DateTimeOffset(utc).ToUnixTimeMilliseconds(), 0, _time.GetUtcNow().ToUnixTimeMilliseconds());
        lock (_gate)
        {
            // One song plays at a time: a play still held when the next starts never counted.
            if (scrobble == PlayScrobbleWire.Pending) DecideHeld(_ => true, PlayScrobble.No);
            _pending.Plays.Add(new PendingPlay(desktopId.ToString("N"), ms, scrobble));
            if (_pending.Plays.Count > MaxQueuedPlays)
            {
                // The oldest never reach the computer: they stay the phone's own plays (PhoneCount).
                var dropped = _pending.Plays.Count - MaxQueuedPlays;
                foreach (var old in _pending.Plays.Take(dropped))
                    KeepLocked(old.Id, DateTimeOffset.FromUnixTimeMilliseconds(old.Time).UtcDateTime);
                _pending.Plays.RemoveRange(0, dropped);
            }
        }
        SchedulePendingSave();
    }

    public void DecidePlay(Track track, PlayScrobble verdict)
    {
        if (DesktopIdOf(track) is not { } desktopId) return;
        var id = desktopId.ToString("N");
        bool decided;
        lock (_gate) decided = DecideHeld(p => p.Id == id, verdict, latestOnly: true);
        if (decided) SchedulePendingSave();
    }

    /// <summary>Gives held plays matching <paramref name="match"/> their verdict (the latest only, or
    /// all of them). Under _gate.</summary>
    private bool DecideHeld(Func<PendingPlay, bool> match, PlayScrobble verdict, bool latestOnly = false)
    {
        var any = false;
        for (var i = _pending.Plays.Count - 1; i >= 0; i--)
        {
            var p = _pending.Plays[i];
            if (p.Scrobble != PlayScrobbleWire.Pending || !match(p)) continue;
            _pending.Plays[i] = p with { Scrobble = PlayScrobbleWire.Of(verdict) };
            any = true;
            if (latestOnly) break;
        }
        return any;
    }

    public ComputerScrobbling? ComputerScrobbling
    {
        get { lock (_gate) return _account?.ComputerScrobbling; }
    }

    public Task SavePlayQueueAsync(PlayQueueShare share, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_account is null) return Task.CompletedTask;
        }
        return GetClient().SavePlayQueueAsync(share, ct);
    }

    public bool IsSyncedPlaylist(Guid playlistId)
    {
        lock (_gate) return _account is not null && _sync.Playlists.ContainsKey(playlistId.ToString("N"));
    }

    /// <summary>A playlist the phone deleted: one of the computer's is queued for a tombstone on
    /// the next sync (SyncPlaylistsAsync), which otherwise restored it as a stale save's loss. Also
    /// while the computer has signed the phone out (its key refused): the sync state stays for a
    /// sign-in to the same computer, whose first sync brought the deleted playlist back.</summary>
    public void RecordPlaylistDeleted(Guid playlistId)
    {
        var hex = playlistId.ToString("N");
        lock (_gate)
        {
            if (!_sync.Playlists.ContainsKey(hex)) return;
            _pending.DeletedPlaylists[hex] = UtcNow;
        }
        SchedulePendingSave();
    }

    /// <summary>The library saved user state (from <see cref="NoctisStateRecorder"/>, on a worker
    /// thread): a desktop song whose favorite/rating/dislike differs from the last agreed state is
    /// queued for the next sync. Anything else (play-position saves, our own applied pulls) is not.</summary>
    void ITrackStateRecorder.RecordTrackStates(IEnumerable<Track> tracks)
    {
        var now = UtcNow;
        var changed = false;
        foreach (var t in tracks)
        {
            if (t is null || DesktopIdOf(t) is not { } desktopId) continue;
            var hex = desktopId.ToString("N");
            var fav = t.IsFavorite;
            var rating = Math.Clamp(t.Rating, 0, 5);
            var disliked = t.IsDisliked;
            lock (_gate)
            {
                var agreed = _sync.Baseline.TryGetValue(hex, out var b) ? b : Default;
                // The snooze as the wire says it: an Unsnooze (null here) of a song agreed snoozed
                // is "not snoozed"; a song never snoozed says nothing (TrackSyncState.From).
                var snoozed = TrackSyncState.Utc(t.SnoozedUntil) ?? (agreed.Snoozed != null ? TrackSyncState.NotSnoozed : null);
                var sameSnooze = snoozed == null || snoozed == agreed.Snoozed;
                if (agreed.Favorite == fav && agreed.Rating == rating && agreed.Disliked == disliked && sameSnooze)
                {
                    if (_pending.Tracks.Remove(hex)) changed = true;
                    continue;
                }
                if (_pending.Tracks.TryGetValue(hex, out var p) && p.Favorite == fav && p.Rating == rating && p.Disliked == disliked
                    && p.SnoozedUntil == snoozed)
                    continue;
                _pending.Tracks[hex] = new PendingTrackState(fav, rating, disliked, fav ? t.FavoritedAt : null, now, snoozed);
                changed = true;
            }
        }
        if (changed) SchedulePendingSave();
    }

    private static readonly SyncedTrackState Default = new(false, 0, false);

    /// <summary>The state agreed with the desktop for one song. <paramref name="snoozed"/> null:
    /// nothing was said about the snooze (the catalog, an older desktop), so the agreed one stays.</summary>
    private void SetBaselineLocked(string hex, bool favorite, int rating, bool disliked, DateTime? snoozed = null)
    {
        snoozed ??= _sync.Baseline.TryGetValue(hex, out var old) ? old.Snoozed : null;
        if (!favorite && rating == 0 && !disliked && snoozed == null) _sync.Baseline.Remove(hex);
        else _sync.Baseline[hex] = new SyncedTrackState(favorite, rating, disliked, snoozed);
    }

    private void SchedulePendingSave() => _ = Task.Run(SavePendingNow);

    private void SavePendingNow()
    {
        lock (_saveGate)
        {
            NoctisPendingState copy;
            lock (_gate)
            {
                copy = new NoctisPendingState
                {
                    ServerUrl = _pending.ServerUrl,
                    UserName = _pending.UserName,
                    Tracks = new Dictionary<string, PendingTrackState>(_pending.Tracks),
                    Plays = _pending.Plays.ToList(),
                    DeletedPlaylists = new Dictionary<string, DateTime>(_pending.DeletedPlaylists),
                    RemovedCovers = new Dictionary<string, DateTime>(_pending.RemovedCovers),
                };
            }
            try
            {
                _store.SavePending(copy);
                _pendingSaveFailures = 0;
            }
            catch (Exception ex)
            {
                DebugLog.Write("Account", $"pending save failed ({ex.GetType().Name})");
                // Until a save lands the queued plays live only in memory, so try again shortly
                // instead of waiting for the next change (a process kill in between loses them).
                if (++_pendingSaveFailures <= PendingSaveRetries)
                    _ = Task.Delay(TimeSpan.FromSeconds(_pendingSaveFailures)).ContinueWith(_ => SavePendingNow(), TaskScheduler.Default);
            }
        }
    }

    private const int PendingSaveRetries = 5;
    private int _pendingSaveFailures; // under _saveGate

    private void SaveSyncState()
    {
        lock (_saveGate)
        {
            NoctisSyncState copy;
            lock (_gate)
            {
                copy = new NoctisSyncState
                {
                    ServerUrl = _sync.ServerUrl,
                    UserName = _sync.UserName,
                    Seq = _sync.Seq,
                    Baseline = new Dictionary<string, SyncedTrackState>(_sync.Baseline),
                    Playlists = new Dictionary<string, PlaylistSyncState>(_sync.Playlists),
                    PhoneMade = new HashSet<string>(_sync.PhoneMade),
                    PlaylistsMerged = _sync.PlaylistsMerged,
                    Links = new Dictionary<string, string>(_sync.Links),
                    Retired = new Dictionary<string, string>(_sync.Retired),
                    ArrivalDates = _sync.ArrivalDates,
                    Covers = new Dictionary<string, string>(_sync.Covers),
                    Extra = new Dictionary<string, int>(_sync.Extra),
                    CountsKnown = _sync.CountsKnown,
                    Kept = new Dictionary<string, KeptPlays>(_sync.Kept),
                };
            }
            try { _store.SaveSyncState(copy); }
            catch (Exception ex) { DebugLog.Write("Account", $"sync state save failed ({ex.GetType().Name})"); }
        }
    }

    // ── Downloads ────────────────────────────────────────────────────────

    public bool IsRemote(Track track) =>
        track is not null && track.SourceType == SourceType.NoctisServer
        && NoctisRemoteIds.TryParsePath(track.FilePath, out var id) && id == track.Id;

    public bool IsDownloaded(Track track) => IsRemote(track) && _downloaded.ContainsKey(track.Id);

    public DateTime? DownloadedAt(Track track) =>
        IsRemote(track) && _downloaded.TryGetValue(track.Id, out var file) ? file.SavedUtc : null;

    /// <summary>Walks the dictionary itself: <c>Values</c> copied every download into a new list, on
    /// each progress report (one per song a batch finishes).</summary>
    public long DownloadedBytes
    {
        get
        {
            long total = 0;
            foreach (var (_, file) in _downloaded) total += file.Size;
            return total;
        }
    }

    public int DownloadedCount => _downloaded.Count;

    public bool IsNotOnComputer(Track track) =>
        _notOnComputer.ContainsKey(track.Id) && _downloaded.ContainsKey(track.Id) && IsRemote(track);

    public IReadOnlyList<Track> NotOnComputerTracks
    {
        get
        {
            if (_notOnComputer.IsEmpty) return Array.Empty<Track>();
            // AllTracks: a hidden song's file takes the space all the same.
            var rows = new List<Track>();
            var seen = new HashSet<Guid>();
            foreach (var t in _library.AllTracks)
                if (IsNotOnComputer(t) && seen.Add(t.Id)) rows.Add(t);
            return rows;
        }
    }

    public long NotOnComputerBytes
    {
        get
        {
            long total = 0;
            foreach (var t in NotOnComputerTracks)
                if (_downloaded.TryGetValue(t.Id, out var file)) total += file.Size;
            return total;
        }
    }

    /// <summary>Songs no longer on the computer whose downloads went: with nothing left to play or
    /// stream, their rows leave the library too. Null = all of them.</summary>
    private async Task DropNotOnComputerAsync(IReadOnlyCollection<Guid>? ids)
    {
        var dropped = new HashSet<Guid>();
        foreach (var id in ids ?? _notOnComputer.Keys.ToList())
            if (_notOnComputer.TryRemove(id, out _)) dropped.Add(id);
        if (dropped.Count == 0) return;
        SaveOfflineState();
        var keep = new HashSet<Guid>(_library.AllTracks
            .Where(t => t.SourceType == SourceType.NoctisServer && !dropped.Contains(t.Id)).Select(t => t.Id));
        await _library.RemoveRemoteTracksAsync(keep).ConfigureAwait(false);
    }

    /// <summary>Whether the phone is on an unmetered network (Wi-Fi). Null = unknown, which never blocks
    /// a download. With Settings → Downloads → Wi-Fi only on, a download asked for on mobile data is refused.</summary>
    public Func<bool>? IsOnWifi { get; init; }

    public async Task DownloadAsync(IEnumerable<Track> tracks, CancellationToken ct = default)
    {
        var ids = tracks.Where(IsRemote).Select(t => t.Id).Distinct().Where(id => !_downloaded.ContainsKey(id)).ToList();
        foreach (var id in ids) _withdrawn.TryRemove(id, out _);   // asked for again: no longer removed
        if (ids.Count > 0 && IsOnWifi is { } onWifi && !onWifi()
            && (await _persistence.LoadSettingsAsync().ConfigureAwait(false)).MobileDownloadWifiOnly)
        {
            // Asked for all the same: they wait for Wi-Fi and go on by themselves there (DownloadActivity).
            KeepAskedFor(ids);
            throw new NoctisServerException(NoctisErrorKind.WifiRequired, "Downloads are set to Wi-Fi only.");
        }
        await RunDownloadsAsync(ids, ct).ConfigureAwait(false);
    }

    public Task DownloadAllAsync(CancellationToken ct = default) => DownloadAsync(_library.Tracks.ToList(), ct);

    /// <summary>The system stopped the background job: the running batches stop where they are (the
    /// song in flight is cancelled, its .part deleted), nothing counts as failed.</summary>
    public async Task PauseDownloadsAsync()
    {
        await StopDownloadsAsync().ConfigureAwait(false);
        DebugLog.Write("Account", "downloads paused (the system stopped their background job)");
    }

    /// <summary>The notification's Cancel: as sign-out stops them, without signing out or removing a
    /// file. Cleared after the stop, which keeps a stopped batch's songs asked for.</summary>
    public async Task CancelDownloadsAsync()
    {
        await StopDownloadsAsync().ConfigureAwait(false);
        ClearUnfinishedDownloads();
        DebugLog.Write("Account", "downloads cancelled");
        RaiseDownloadProgress(calledOff: true);
        RaiseStateChanged();
    }

    /// <summary>As <see cref="DownloadAsync"/>, but a song removed while paused (<see cref="_withdrawn"/>)
    /// stays removed: DownloadAsync takes a song asked for again back from it.</summary>
    public Task ResumeDownloadsAsync(IEnumerable<Track> tracks, CancellationToken ct = default) =>
        DownloadAsync(tracks.Where(t => !_withdrawn.ContainsKey(t.Id)).ToList(), ct);

    public async Task<bool> DownloadsWaitForWifiAsync() =>
        IsOnWifi is { } onWifi && !onWifi() && (await _persistence.LoadSettingsAsync().ConfigureAwait(false)).MobileDownloadWifiOnly;

    public bool IsOnWifiNow => IsOnWifi?.Invoke() ?? true;

    public async Task<bool> DownloadsWifiOnlyAsync() =>
        (await _persistence.LoadSettingsAsync().ConfigureAwait(false)).MobileDownloadWifiOnly;

    public async Task<IReadOnlyList<Track>> UnfinishedDownloadsAsync()
    {
        // The library's rows say which songs the computer still lists.
        await LibraryReady.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var tracks = new List<Track>();
            lock (_unfinishedGate)
            {
                var asked = UnfinishedLocked();
                var before = asked.Count;
                foreach (var id in asked.Keys.ToList())
                {
                    // Signed out, landed, removed, or no longer on the computer (its row went with a sync).
                    if (_account is null || _downloaded.ContainsKey(id) || _withdrawn.ContainsKey(id)
                        || _library.GetTrackById(id) is not { } track || !IsRemote(track))
                        asked.Remove(id);
                    else tracks.Add(track);
                }
                if (asked.Count != before) SaveUnfinishedLocked();
            }
            return (IReadOnlyList<Track>)tracks;
        }).ConfigureAwait(false);
    }

    /// <summary>Under <see cref="_unfinishedGate"/>: the songs still asked for, read from downloads.json
    /// on first use; a file from another computer (or with nobody signed in) counts as none.</summary>
    private Dictionary<Guid, int> UnfinishedLocked()
    {
        if (_unfinished != null) return _unfinished;
        _unfinished = new Dictionary<Guid, int>();
        var saved = _store.LoadUnfinishedDownloads();
        var account = _account;
        if (saved != null && account != null && SameIdentity(saved.ServerUrl, saved.UserName, account))
            foreach (var hex in saved.Songs)
                if (NoctisRemoteIds.TryParseSyncId(hex, out var id)) _unfinished[id] = 0;
        return _unfinished;
    }

    /// <summary>Under <see cref="_unfinishedGate"/>; nothing asked for (or signed out): the file goes.</summary>
    private void SaveUnfinishedLocked()
    {
        _unfinishedSavedAt = Environment.TickCount64;
        var account = _account;
        var state = new NoctisUnfinishedDownloads { ServerUrl = account?.ServerUrl ?? string.Empty, UserName = account?.UserName ?? string.Empty };
        if (account != null && _unfinished != null)
            foreach (var id in _unfinished.Keys) state.Songs.Add(id.ToString("N"));
        try { _store.SaveUnfinishedDownloads(state); }
        catch (Exception ex) { DebugLog.Write("Account", $"unfinished downloads save failed ({ex.GetType().Name})"); }
    }

    /// <summary>A batch starts: its songs are asked for until they land, are removed, or it ends.</summary>
    private void HoldUnfinished(List<Guid> ids)
    {
        lock (_unfinishedGate)
        {
            var asked = UnfinishedLocked();
            foreach (var id in ids) asked[id] = asked.GetValueOrDefault(id) + 1;
            SaveUnfinishedLocked();
        }
    }

    /// <summary>Asked for but not started (Wi-Fi only on mobile data): listed for the run on Wi-Fi.</summary>
    private void KeepAskedFor(List<Guid> ids)
    {
        lock (_unfinishedGate)
        {
            var asked = UnfinishedLocked();
            foreach (var id in ids) asked.TryAdd(id, 0);
            SaveUnfinishedLocked();
        }
    }

    /// <summary>Landed or removed: no longer asked for, whichever batch holds it.</summary>
    private void ForgetUnfinished(IEnumerable<Guid> ids, bool saveNow)
    {
        lock (_unfinishedGate)
        {
            var asked = UnfinishedLocked();
            var changed = false;
            foreach (var id in ids) changed |= asked.Remove(id);
            if (changed && (saveNow || Environment.TickCount64 - _unfinishedSavedAt >= UnfinishedSaveEveryMs)) SaveUnfinishedLocked();
        }
    }

    /// <summary>A batch ended: its songs no other batch holds are done with (landed, failed, skipped),
    /// unless it was stopped (<paramref name="keep"/>): then they stay asked for.</summary>
    private void ReleaseUnfinished(List<Guid> ids, bool keep)
    {
        lock (_unfinishedGate)
        {
            var asked = UnfinishedLocked();
            foreach (var id in ids)
            {
                if (!asked.TryGetValue(id, out var holders)) continue;
                if (holders > 1 || keep) asked[id] = Math.Max(0, holders - 1);
                else asked.Remove(id);
            }
            SaveUnfinishedLocked();
        }
    }

    /// <summary>Sign-out, Remove All Downloads, the computer refusing this phone: nothing is asked for.</summary>
    private void ClearUnfinishedDownloads()
    {
        lock (_unfinishedGate)
        {
            _unfinished = new Dictionary<Guid, int>();
            SaveUnfinishedLocked();
        }
    }

    private Task RunDownloadsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return Task.CompletedTask;
        NoctisServerClient client;
        try { client = GetClient(); }
        catch (NoctisServerException ex) { return Task.FromException(ex); }

        Task run;
        lock (_downloadRuns)
        {
            var stop = _downloadCts.Token;
            run = Task.Run(() => DownloadBatchAsync(client, ids, ct, stop), CancellationToken.None);
            _downloadRuns.Add(run);
        }
        _ = run.ContinueWith(t => { lock (_downloadRuns) _downloadRuns.Remove(t); }, TaskScheduler.Default);
        // New downloads get their lyrics saved too, so they show with the desktop off.
        _ = run.ContinueWith(_ => PrefetchDownloadedLyricsAsync(CancellationToken.None), TaskScheduler.Default).Unwrap();
        return run;
    }

    private async Task DownloadBatchAsync(NoctisServerClient client, List<Guid> ids, CancellationToken ct, CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
        var token = linked.Token;
        // Wi-Fi only holds for the whole batch, not only when it was asked for: a Download All
        // that loses Wi-Fi, or has Wi-Fi only turned on while it runs over mobile data (a batch
        // kept running in the background, so the setting can change under it), stops rather than
        // carrying on. The setting is read per song, but only off Wi-Fi, where it matters.
        var onWifi = IsOnWifi;
        var queue = new ConcurrentQueue<Guid>(ids);
        // With no other batch running, this one counts from zero: "Downloading 3 of 22" and
        // "1 failed" are about this run, not every run since the app started.
        if (Interlocked.Add(ref _dlPending, ids.Count) == ids.Count)
        {
            Interlocked.Exchange(ref _dlCompleted, 0);
            Interlocked.Exchange(ref _dlFailed, 0);
            Interlocked.Exchange(ref _dlMissing, 0);
        }
        HoldUnfinished(ids);
        RaiseDownloadProgress();
        NoctisServerException? fatal = null;
        // The computer out of reach, or Wi-Fi gone with Wi-Fi only on: the batch waits, nobody failed.
        NoctisServerException? waitFor = null;
        var dropped = new ConcurrentDictionary<Guid, byte>();
        int done = 0, failed = 0, missing = 0;

        async Task Worker()
        {
            while (queue.TryDequeue(out var id))
            {
                try
                {
                    // Removed while it waited in this batch's queue: skipped, not downloaded anyway.
                    if (token.IsCancellationRequested || _downloaded.ContainsKey(id) || _withdrawn.ContainsKey(id)) continue;
                    using var song = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (!_inFlight.TryAdd(id, song)) continue;
                    try
                    {
                        if (_withdrawn.ContainsKey(id)) continue;   // removed just before it was marked in flight
                        await _downloadSlots.WaitAsync(song.Token).ConfigureAwait(false);
                        try
                        {
                            if (onWifi != null && !onWifi() && (await _persistence.LoadSettingsAsync().ConfigureAwait(false)).MobileDownloadWifiOnly)
                                throw new NoctisServerException(NoctisErrorKind.WifiRequired, "Downloads are set to Wi-Fi only.");
                            await DownloadOneAsync(client, id, song.Token).ConfigureAwait(false);
                            ForgetUnfinished(new[] { id }, saveNow: false);
                            Interlocked.Increment(ref _dlCompleted);
                            Interlocked.Increment(ref done);
                        }
                        finally { _downloadSlots.Release(); }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    // Remove Download on this song mid-transfer: stopped, neither done nor failed.
                    catch (Exception) when (song.IsCancellationRequested || _withdrawn.ContainsKey(id)) { }
                    catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.Unreachable or NoctisErrorKind.WifiRequired)
                    {
                        if (ex.Kind == NoctisErrorKind.Unreachable && await ComputerAnswersAsync(client, token).ConfigureAwait(false))
                        {
                            // The computer answers: this song alone stalled. It fails, the batch carries on.
                            dropped.TryAdd(id, 0);
                            Interlocked.Increment(ref _dlFailed);
                            Interlocked.Increment(ref failed);
                            DebugLog.Write("Account", "download failed: stalled");
                        }
                        else
                        {
                            // Away from home, the computer asleep, the connection gone, Wi-Fi gone: not this
                            // song's failure. The batch stops, its songs left stay asked for (downloads.json),
                            // and the next run (the wakeup, the app's next start or return) goes on with them.
                            Interlocked.CompareExchange(ref waitFor, ex, null);
                            try { linked.Cancel(); } catch (ObjectDisposedException) { }
                        }
                    }
                    catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.SignedOut or NoctisErrorKind.CertificateChanged or NoctisErrorKind.StorageFull)
                    {
                        // Every other song would fail the same way.
                        Interlocked.CompareExchange(ref fatal, ex, null);
                        Interlocked.Increment(ref _dlFailed);
                        Interlocked.Increment(ref failed);
                        try { linked.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.FileMissing)
                    {
                        // The desktop lists the song but its file is gone: nothing to retry here,
                        // and the page says so apart from failures that a retry may fix.
                        Interlocked.Increment(ref _dlMissing);
                        Interlocked.Increment(ref _dlFailed);
                        Interlocked.Increment(ref missing);
                        Interlocked.Increment(ref failed);
                        dropped.TryAdd(id, 0);
                    }
                    catch (Exception ex)
                    {
                        dropped.TryAdd(id, 0);
                        Interlocked.Increment(ref _dlFailed);
                        Interlocked.Increment(ref failed);
                        DebugLog.Write("Account", $"download failed: {(ex is NoctisServerException n ? n.Kind.ToString() : ex.GetType().Name)}");
                    }
                    finally { _inFlight.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(id, song)); }
                }
                finally
                {
                    Interlocked.Decrement(ref _dlPending);
                    RaiseDownloadProgress();
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, DownloadConcurrency).Select(_ => Worker())).ConfigureAwait(false);
        // Stopped (paused by the system, or a sign-out that clears them next) or waiting: its songs left
        // stay asked for, but not the ones that failed.
        var keep = stop.IsCancellationRequested || waitFor != null;
        if (keep) ForgetUnfinished(dropped.Keys, saveNow: false);
        ReleaseUnfinished(ids, keep);
        var waiting = waitFor == null ? 0
            : ids.Count(id => !_downloaded.ContainsKey(id) && !dropped.ContainsKey(id) && !_withdrawn.ContainsKey(id));
        // Once more with every worker done: two workers' last reports can arrive out of order, the
        // later one read before the other finished (a test saw Pending = 1 as the last report of a
        // finished batch), and the page takes Pending > 0 as "still downloading".
        RaiseDownloadProgress(waiting: waiting, waitsForWifi: waitFor?.Kind == NoctisErrorKind.WifiRequired);
        // One line per batch, so a download that silently did nothing is visible in the log.
        var missingNote = Volatile.Read(ref missing) is > 0 and var m ? $" ({m} missing on the computer)" : "";
        var waitNote = waiting > 0 ? $", {waiting} waiting ({waitFor!.Kind})" : "";
        DebugLog.Write("Account", $"downloads: {ids.Count} asked, {Volatile.Read(ref done)} done, " +
            $"{Volatile.Read(ref failed)} failed{missingNote}{waitNote}{(token.IsCancellationRequested ? ", cancelled" : "")}");
        RaiseStateChanged();
        if (fatal is not null)
        {
            if (fatal.Kind == NoctisErrorKind.SignedOut) ForgetAccountLocally();
            throw fatal;
        }
        if (waitFor is not null) throw waitFor;
        ct.ThrowIfCancellationRequested();
    }

    private async Task DownloadOneAsync(NoctisServerClient client, Guid id, CancellationToken ct)
    {
        Directory.CreateDirectory(_offlineDir);
        var need = _sizes.GetValueOrDefault(id) + StorageReserveBytes;
        if (FreeSpace(_offlineDir) < need)
            throw new NoctisServerException(NoctisErrorKind.StorageFull, "The phone is too full to download more.");
        var hex = id.ToString("N");
        var part = InsideOffline(hex + ".part");
        try
        {
            var flac = WantsFlac(id);
            // The reserve holds for what arrives too, not only for the size the catalog gave.
            var contentType = await client.DownloadTrackAsync(id, part, ct, flac,
                hasRoom: () => FreeSpace(_offlineDir) >= StorageReserveBytes).ConfigureAwait(false);
            var final = InsideOffline(hex + "." + ExtensionFor(id, contentType, flac));
            if (_downloaded.TryGetValue(id, out var old) && old.Path != final) NoctisServerClient.TryDelete(old.Path);
            File.Move(part, final, overwrite: true);
            bool removed;
            lock (_downloadCommit)
            {
                removed = _withdrawn.ContainsKey(id);
                if (!removed)
                {
                    var file = new FileInfo(final);
                    _downloaded[id] = new DownloadedFile(final, file.Length, file.LastWriteTimeUtc);
                }
            }
            if (removed)
            {
                // Remove Download came as the last bytes landed: the file goes, as it asked.
                NoctisServerClient.TryDelete(final);
                throw new OperationCanceledException("The download was removed.");
            }
        }
        finally
        {
            NoctisServerClient.TryDelete(part);
        }
    }

    /// <summary>A song's download could not reach the computer: whether it answers a light call now
    /// (that song alone stalled) or not (away from home, asleep, the network gone: the batch waits).</summary>
    private static async Task<bool> ComputerAnswersAsync(NoctisServerClient client, CancellationToken ct)
    {
        try
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(10));
            await client.GetScanStatusAsync(quick.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The download's extension: "flac" when FLAC was asked for and the desktop sent it
    /// (audio/flac), else the catalog's suffix when allow-listed, else the content type's, else
    /// "bin". Never anything the server names (Content-Disposition, path).</summary>
    private string ExtensionFor(Guid id, string? contentType, bool askedFlac = false)
    {
        var type = (contentType ?? string.Empty).ToLowerInvariant();
        if (askedFlac && type is "audio/flac" or "audio/x-flac") return "flac";
        if (_suffixes.TryGetValue(id, out var s) && AllowedExtensions.Contains(s)) return s;
        var ext = type switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/flac" or "audio/x-flac" => "flac",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" => "m4a",
            "audio/aac" or "audio/x-aac" => "aac",
            "audio/ogg" or "application/ogg" => "ogg",
            "audio/opus" => "opus",
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/aiff" or "audio/x-aiff" => "aiff",
            "audio/x-ms-wma" => "wma",
            "audio/x-ape" => "ape",
            "audio/x-wavpack" => "wv",
            "audio/x-dsf" => "dsf",
            "audio/x-dff" => "dff",
            _ => "bin",
        };
        return ext;
    }

    /// <summary>A path in the offline folder; throws if it would land anywhere else.</summary>
    private string InsideOffline(string fileName)
    {
        var full = Path.GetFullPath(Path.Combine(_offlineDir, fileName));
        var root = _offlineDir.EndsWith(Path.DirectorySeparatorChar) ? _offlineDir : _offlineDir + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || Path.GetDirectoryName(full) != Path.TrimEndingDirectorySeparator(_offlineDir))
            throw new InvalidOperationException("Download path escapes the offline folder.");
        return full;
    }

    public Task RemoveDownloadsAsync(IEnumerable<Track> tracks)
    {
        var ids = tracks.Where(IsRemote).Select(t => t.Id).ToList();
        return Task.Run(async () =>
        {
            foreach (var id in ids)
            {
                // A running batch that holds the song skips it, or stops it mid-transfer; removing
                // only the finished file left both to download it anyway.
                DownloadedFile? f;
                lock (_downloadCommit)
                {
                    _withdrawn[id] = 0;
                    _downloaded.TryRemove(id, out f);
                }
                if (f != null) NoctisServerClient.TryDelete(f.Path);
                if (_inFlight.TryGetValue(id, out var song))
                {
                    try { song.Cancel(); }
                    catch (ObjectDisposedException) { /* it just finished */ }
                }
            }
            ForgetUnfinished(ids, saveNow: true);
            await DropNotOnComputerAsync(ids).ConfigureAwait(false);
            RaiseDownloadProgress();
            RaiseStateChanged();
        });
    }

    public async Task RemoveAllDownloadsAsync()
    {
        await StopDownloadsAsync().ConfigureAwait(false);
        ClearUnfinishedDownloads();
        await Task.Run(DeleteAllDownloadFiles).ConfigureAwait(false);
        await DropNotOnComputerAsync(null).ConfigureAwait(false);
        RaiseDownloadProgress(calledOff: true);
        RaiseStateChanged();
    }

    /// <summary>Cancels running downloads and waits for them to wind down.</summary>
    private async Task StopDownloadsAsync()
    {
        Task[] runs;
        lock (_downloadRuns)
        {
            _downloadCts.Cancel();
            _downloadCts = new CancellationTokenSource();
            runs = _downloadRuns.ToArray();
        }
        try { await Task.WhenAll(runs).ConfigureAwait(false); } catch { /* cancelled */ }
        Interlocked.Exchange(ref _dlCompleted, 0);
        Interlocked.Exchange(ref _dlFailed, 0);
        Interlocked.Exchange(ref _dlMissing, 0);
    }

    private void DeleteAllDownloadFiles()
    {
        _downloaded.Clear();
        try
        {
            if (!Directory.Exists(_offlineDir)) return;
            foreach (var f in Directory.EnumerateFiles(_offlineDir)) NoctisServerClient.TryDelete(f);
        }
        catch (Exception ex) { DebugLog.Write("Account", $"removing downloads failed ({ex.GetType().Name})"); }
    }

    private void DeletePartFiles()
    {
        try
        {
            if (!Directory.Exists(_offlineDir)) return;
            foreach (var f in Directory.EnumerateFiles(_offlineDir, "*.part")) NoctisServerClient.TryDelete(f);
        }
        catch { /* best effort */ }
    }

    /// <summary>What is on disk: "&lt;32 hex&gt;.&lt;allowed ext|bin&gt;" files; leftover .part files are removed.
    /// One directory listing, no per-file reads: this runs in the constructor, on the cold start's UI thread.</summary>
    private void IndexDownloads()
    {
        try
        {
            Directory.CreateDirectory(_offlineDir);
            foreach (var file in Directory.EnumerateFiles(_offlineDir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".part", StringComparison.Ordinal)) { NoctisServerClient.TryDelete(file); continue; }
                var dot = name.IndexOf('.');
                if (dot != 32) continue;
                var ext = name[(dot + 1)..];
                if (!(AllowedExtensions.Contains(ext) || ext == "bin")) continue;
                if (!NoctisRemoteIds.IsLowerHex32(name.AsSpan(0, 32)) || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out var id)) continue;
                // The name is enough to play it (ResolvePlaybackUri): a song the queue restores plays
                // this file from the first second. Size and date wait (DownloadedFile).
                _downloaded[id] = new DownloadedFile(Path.GetFullPath(file));
            }
        }
        catch (Exception ex) { DebugLog.Write("Account", $"offline folder unreadable ({ex.GetType().Name})"); }
    }

    // ── Playback ─────────────────────────────────────────────────────────

    public string? ResolvePlaybackUri(string filePath)
    {
        if (!NoctisRemoteIds.TryParsePath(filePath, out var id)) return null;
        if (_downloaded.TryGetValue(id, out var local) && File.Exists(local.Path)) return local.Path;
        var account = _account;
        if (account is null) return null;
        // No key here: the player sends it as the X-Noctis-Key header.
        var url = $"{account.ServerUrl}/rest/stream?id={NoctisRemoteIds.ToServerTrackId(id)}&c={NoctisServerClient.ClientName}&v={NoctisServerClient.ApiVersion}";
        return WantsFlac(id) ? url + "&format=" + NoctisServerClient.FlacFormat : url;
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private Task OnUiAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _marshal(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    private static DateTime Utc(DateTime d) =>
        d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);

    private static DateTime? NotAfter(DateTime? d, DateTime now) => d is { } v ? (Utc(v) > now ? now : Utc(v)) : null;

    /// <summary>a is later than b by more than serializer rounding.</summary>
    private static bool Newer(DateTime a, DateTime b) => Utc(a) - Utc(b) > TimeSpan.FromMilliseconds(1);

    private static string SanitizeDeviceName(string? name)
    {
        var clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > 64) clean = clean[..64];
        return clean.Length == 0 ? "Android phone" : clean;
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void RaisePlaylistsChanged() => PlaylistsChanged?.Invoke(this, EventArgs.Empty);

    private void RaiseSyncProgress(NoctisSyncStage stage, int done, int total) =>
        SyncProgress?.Invoke(this, new NoctisSyncProgress(stage, done, total));

    private void RaiseDownloadProgress(bool calledOff = false, int waiting = 0, bool waitsForWifi = false) =>
        DownloadProgress?.Invoke(this, new NoctisDownloadProgress(Math.Max(0, Volatile.Read(ref _dlPending)),
            Volatile.Read(ref _dlCompleted), Volatile.Read(ref _dlFailed), DownloadedBytes, Volatile.Read(ref _dlMissing), calledOff,
            waiting, waitsForWifi));

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
