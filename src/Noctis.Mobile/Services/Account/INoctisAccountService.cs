using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using Noctis.Models;

namespace Noctis.Mobile.Services.Account;

/// <summary>
/// The phone's signed-in link to a desktop Noctis Server. Persisted under the platform's
/// no-backup directory; the password is never stored, only the per-device key the desktop
/// issued at sign-in.
/// </summary>
public sealed record NoctisAccount
{
    /// <summary>"https://host:port", no trailing slash, no path.</summary>
    public required string ServerUrl { get; init; }
    /// <summary>The computer's other addresses from its QR code (it lists up to four), tried in
    /// turn when <see cref="ServerUrl"/> stops answering; empty for a password sign-in.</summary>
    public IReadOnlyList<string> OtherServerUrls { get; init; } = Array.Empty<string>();
    /// <summary>
    /// The computer's public address ("https://music.example.com"; 12-12), from its QR code or
    /// typed at sign-in; null for a computer that has none. It is <see cref="ServerUrl"/> or one
    /// of <see cref="OtherServerUrls"/>, and the one address trusted by its web certificate (a
    /// reverse proxy's, renewed every few weeks) as well as by the pin: <see cref="IsPublic"/>.
    /// </summary>
    public string? PublicUrl { get; init; }

    /// <summary>Whether <paramref name="url"/> is this account's public address.</summary>
    public bool IsPublic(string? url) =>
        !string.IsNullOrEmpty(PublicUrl) && string.Equals(url, PublicUrl, StringComparison.OrdinalIgnoreCase);
    public required string UserName { get; init; }
    /// <summary>The per-device API key ("nk_…") from noctisSignIn.</summary>
    public required string DeviceKey { get; init; }
    /// <summary>Pinned SHA-256 of the server's leaf certificate, "AB:CD:…" upper-case hex.</summary>
    public required string Fingerprint { get; init; }
    /// <summary>Random id for this install, stable across sign-ins.</summary>
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    /// <summary>The desktop's name as the server reported it.</summary>
    public string ServerName { get; init; } = "";
    /// <summary>The desktop's profile name ("Username" in its Settings), shown over the account's
    /// email; null when the desktop has none, or for an account saved before it was sent.
    /// Refreshed on every sync.</summary>
    public string? DisplayName { get; init; }
    public DateTime? LastSyncUtc { get; init; }
    /// <summary>Where the computer sends the phone's plays (getNoctisSyncStatus), refreshed on every
    /// sync; null for a computer that does not say (too old to forward them) or before the first sync.</summary>
    public ComputerScrobbling? ComputerScrobbling { get; init; }

    /// <summary>Never prints <see cref="DeviceKey"/> (a record's generated ToString would).</summary>
    public override string ToString() => $"NoctisAccount {{ UserName = {UserName}, ServerUrl = {ServerUrl}, DeviceName = {DeviceName} }}";
}

public enum NoctisSyncStage { Idle, Catalog, Covers, State, Playlists, Plays, Done, Failed }

public sealed record NoctisSyncProgress(NoctisSyncStage Stage, int Done, int Total);

public sealed record NoctisSyncResult(int Songs, int Playlists, int StateChangesPulled, int StateChangesPushed, int PlaysSent);

/// <param name="Missing">Of <paramref name="Failed"/>, the songs whose file is missing on the computer.</param>
/// <param name="CalledOff">Sign-out or Remove All Downloads stopped every download (running or paused):
/// nothing is left to download, so the notification goes and the background keeping ends now.</param>
/// <param name="Waiting">In a batch's last report: its songs left waiting, not failed, because the
/// computer could not be reached or Wi-Fi went with Wi-Fi only on (<paramref name="WaitsForWifi"/>).
/// They stay asked for and go on by themselves.</param>
public sealed record NoctisDownloadProgress(int Pending, int Completed, int Failed, long BytesUsed, int Missing = 0, bool CalledOff = false,
    int Waiting = 0, bool WaitsForWifi = false)
{
    /// <summary>The songs asked for: a failed one stays counted ("Downloading 1 of 3 · 1 failed"),
    /// where Completed + Pending shrank the total with every failure.</summary>
    public int Total => Pending + Completed + Failed;

    /// <summary>The songs handled so far, landed or failed: how far the bar has come.</summary>
    public int Handled => Completed + Failed;
}

/// <summary>Sending the phone's own songs to the computer: <paramref name="Done"/> of <paramref name="Total"/> handled.</summary>
public sealed record NoctisUploadProgress(int Done, int Total);

/// <param name="Sent">Songs the computer added.</param>
/// <param name="AlreadyThere">Songs the computer already had (same song, or the same file).</param>
/// <param name="Failed">Songs that could not be read or sent; the next press tries them again.</param>
/// <param name="Previously">Songs sent by an earlier press, not asked about again.</param>
public sealed record NoctisUploadResult(int Sent, int AlreadyThere, int Failed, int Previously);

public interface INoctisAccountService
{
    NoctisAccount? Account { get; }
    bool IsSignedIn { get; }
    bool IsSyncing { get; }

    /// <summary>The computer refused this phone's key (removed there, or its password changed) and
    /// the phone signed itself out. Cleared by the next sign-in. Lets the Account page say why
    /// when the sync at app start was the one that found out.</summary>
    bool WasSignedOutByComputer => false;

    /// <summary>The desktop's profile picture as a local file (fetched at sign-in and on each sync,
    /// kept across restarts), or null: signed out, or the desktop has none. A new picture gets a
    /// new path (image caches key by path).</summary>
    string? AvatarPath { get; }

    /// <summary>Raised (any thread) when Account, IsSyncing, AvatarPath or download state changes.</summary>
    event EventHandler? StateChanged;
    event EventHandler<NoctisSyncProgress>? SyncProgress;
    event EventHandler<NoctisDownloadProgress>? DownloadProgress;

    /// <summary>Raised (any thread) right after the service rewrote playlists.json: a sync applied
    /// the desktop's playlists, or sign-out removed them. Whoever shows playlists re-reads it.</summary>
    event EventHandler? PlaylistsChanged;

    /// <summary>
    /// First contact: connects without credentials and returns the server certificate's
    /// SHA-256 fingerprint for the user to compare with the desktop's Settings.
    /// </summary>
    Task<string> ProbeFingerprintAsync(string serverUrl, CancellationToken ct = default);

    /// <summary><see cref="ProbeFingerprintAsync"/>, and whether the platform trusts the certificate
    /// for the address's name (a reverse proxy at a public domain; never the computer's own).</summary>
    async Task<NoctisProbe> ProbeAsync(string serverUrl, CancellationToken ct = default)
        => new(await ProbeFingerprintAsync(serverUrl, ct).ConfigureAwait(false), false);

    /// <summary>Signs in with the fingerprint the user confirmed; stores the device key.</summary>
    Task SignInAsync(string serverUrl, string userName, string password, string confirmedFingerprint,
        CancellationToken ct = default);

    /// <summary>
    /// Signs in at a public address whose certificate the platform trusts (<see cref="NoctisProbe.WebTrusted"/>):
    /// nothing to compare by eye, and the address is kept as the account's public one, so a
    /// renewed certificate does not sign the phone out. <paramref name="seenFingerprint"/> is
    /// the certificate the probe saw.
    /// </summary>
    Task SignInAtPublicAddressAsync(string serverUrl, string userName, string password, string seenFingerprint,
        CancellationToken ct = default)
        => SignInAsync(serverUrl, userName, password, seenFingerprint, ct);

    /// <summary>
    /// Signs in with the desktop's QR code: tries its addresses in order, each through a client
    /// pinned to the code's fingerprint, so the one-time secret is only ever sent over a TLS
    /// connection to that certificate. Stores the device key and pin as a password sign-in does.
    /// A code that names the computer's public address is tried there last (the phone is not at
    /// home), over a connection the platform trusts for that name or that shows the pin.
    /// </summary>
    Task SignInWithPairingAsync(Noctis.Services.Server.PairingPayload pairing, CancellationToken ct = default);

    /// <summary>Revokes this device's key on the server (best effort), forgets the account,
    /// removes the desktop's songs from the phone library and, if asked, the downloads (kept, their
    /// songs stay and play, <see cref="IsNotOnComputer"/>).</summary>
    Task SignOutAsync(bool removeDownloads, CancellationToken ct = default);

    /// <summary>Full sync: catalog, covers, favorites/ratings, playlists, queued plays.</summary>
    Task<NoctisSyncResult> SyncNowAsync(CancellationToken ct = default);

    /// <summary>Queue a finished play of a desktop song (sent as a scrobble on the next sync).</summary>
    void RecordPlay(Track track, DateTime playedUtc);

    /// <summary>Queue a play that has just started, held until <see cref="DecidePlay"/> says whether
    /// it passed the scrobble rule (the computer sends on only those, in Through Computer mode).</summary>
    void RecordStartedPlay(Track track, DateTime playedUtc) => RecordPlay(track, playedUtc);

    /// <summary>A desktop song's play kept on the phone (Share with Computer off): never sent.</summary>
    void RecordKeptPlay(Track track, DateTime playedUtc) { }

    /// <summary>The scrobble verdict for the latest play of <paramref name="track"/> still held by
    /// <see cref="RecordStartedPlay"/>; it is sent with that verdict on the next sync.</summary>
    void DecidePlay(Track track, PlayScrobble verdict) { }

    /// <summary>Where the computer sends the phone's plays, as its last sync said; null when unknown
    /// (not synced yet, or a computer too old to forward them).</summary>
    ComputerScrobbling? ComputerScrobbling => null;

    /// <summary>Plays queued for the computer that the next sync has not sent yet.</summary>
    int PendingPlayCount => 0;

    /// <summary>"Pick Up on Computer": tells the computer the queue and place the phone is at (the
    /// Subsonic savePlayQueue call). Throws when the computer is unreachable or too old to know it;
    /// does nothing signed out.</summary>
    Task SavePlayQueueAsync(PlayQueueShare share, CancellationToken ct = default) => Task.CompletedTask;

    // ── The computer's own player (Account › Remote) ──

    /// <summary>What the computer's player is doing; with <paramref name="withQueue"/>, its Up Next
    /// too. Throws <see cref="NoctisServerException"/> (Unreachable, Outdated, RemoteNotAllowed…).</summary>
    Task<ComputerPlayback> GetComputerPlaybackAsync(bool withQueue, CancellationToken ct = default) =>
        Task.FromException<ComputerPlayback>(new NoctisServerException(NoctisErrorKind.Outdated, "No remote."));

    /// <summary>Runs one press of the remote on the computer and returns its player after it.</summary>
    Task<ComputerPlayback> ControlComputerAsync(ComputerCommand command, bool withQueue, CancellationToken ct = default) =>
        Task.FromException<ComputerPlayback>(new NoctisServerException(NoctisErrorKind.Outdated, "No remote."));

    /// <summary>A local file of the computer's cover of <paramref name="albumId"/>: the one a sync
    /// fetched, else fetched now into the same place. Null when the computer has none.</summary>
    Task<string?> GetComputerCoverAsync(Guid albumId, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>getNoctisAnimatedCover: the computer's animated cover of <paramref name="albumId"/> into
    /// <paramref name="destination"/>, or NotModified when <paramref name="etag"/> is still its version.
    /// None when signed out, or the computer has none (or is older than the call). Throws
    /// NoctisServerException when the computer cannot be reached.</summary>
    Task<AnimatedCoverDownload> FetchAnimatedCoverAsync(Guid albumId, string destination, string? etag, CancellationToken ct) =>
        Task.FromResult(new AnimatedCoverDownload(AnimatedCoverFetch.None, null));

    /// <summary>A playlist kept in step with the computer: one of the computer's, or one the phone made
    /// and a sync has sent there. One made on the phone since the last sync is not, yet.</summary>
    bool IsSyncedPlaylist(Guid playlistId) => false;

    /// <summary>The phone deleted a playlist: one kept in step with the computer is deleted there too
    /// on the next sync (instead of being restored as a stale save's loss); one not sent yet is ignored.</summary>
    void RecordPlaylistDeleted(Guid playlistId) { }

    /// <summary>The phone removed a playlist's custom cover: one of the computer's loses it there too
    /// on the next sync; a phone-only one is ignored.</summary>
    void RecordPlaylistCoverRemoved(Guid playlistId) { }

    // ── Downloads ──
    bool IsRemote(Track track);

    /// <summary>The desktop song id a track stands for: a desktop song itself, or one of the phone's
    /// own files the sync paired with a desktop song (shown once, plays the file, syncs under the
    /// desktop's id). Null for a song only the phone has.</summary>
    Guid? DesktopIdOf(Track track) => IsRemote(track) ? track.Id : null;
    bool IsDownloaded(Track track);

    /// <summary>When the phone saved <paramref name="track"/>'s offline copy (the file's time), null
    /// when it has none or the host cannot tell: Home's Downloaded rail puts the newest first.</summary>
    DateTime? DownloadedAt(Track track) => null;
    long DownloadedBytes { get; }
    int DownloadedCount { get; }
    Task DownloadAsync(IEnumerable<Track> tracks, CancellationToken ct = default);
    Task DownloadAllAsync(CancellationToken ct = default);
    Task RemoveDownloadsAsync(IEnumerable<Track> tracks);
    Task RemoveAllDownloadsAsync();

    /// <summary>The system stopped the background job the downloads ran under (IDownloadKeeper.Paused):
    /// the running downloads stop, their partial files go, nothing is removed or counted as failed.</summary>
    Task PauseDownloadsAsync() => Task.CompletedTask;

    /// <summary>The download notification's Cancel: the running downloads stop (the song in flight
    /// too, its .part deleted), songs downloaded already stay, and nothing is left asked for (no
    /// resume at the next start, no wait for Wi-Fi or the computer). Ends with a called-off report.</summary>
    Task CancelDownloadsAsync() => Task.CompletedTask;

    /// <summary>Goes on with paused downloads: as <see cref="DownloadAsync"/>, except that a song
    /// removed (Remove Download) while they were paused stays removed.</summary>
    Task ResumeDownloadsAsync(IEnumerable<Track> tracks, CancellationToken ct = default) => DownloadAsync(tracks, ct);

    /// <summary>The songs a download run left unfinished (the app ended mid-way, or the system paused
    /// it) and still asked for: on the computer signed in to now, still listed by it, neither
    /// downloaded nor removed since. Empty when signed out. The next start resumes them
    /// (DownloadActivity.ResumeUnfinishedAsync).</summary>
    Task<IReadOnlyList<Track>> UnfinishedDownloadsAsync() => Task.FromResult<IReadOnlyList<Track>>(Array.Empty<Track>());

    /// <summary>Settings › Downloads › Wi-Fi only is on and the phone is on mobile data: a download
    /// now would be refused, so resumed downloads wait for Wi-Fi.</summary>
    Task<bool> DownloadsWaitForWifiAsync() => Task.FromResult(false);

    /// <summary>Settings › Downloads › Wi-Fi only is on, on any network: the background run for the
    /// songs left waits for an unmetered one (DownloadActivity, IDownloadWakeup).</summary>
    Task<bool> DownloadsWifiOnlyAsync() => Task.FromResult(false);

    /// <summary>The phone is on Wi-Fi (or Ethernet) now; true when the host cannot tell.</summary>
    bool IsOnWifiNow => true;

    /// <summary>A downloaded desktop song the computer no longer has (a settled catalog without it,
    /// or signed out keeping the downloads): its file stays and plays until the user removes it
    /// (<see cref="RemoveDownloadsAsync"/>, which then takes its row too). Never deleted on its own:
    /// a drive unplugged on the computer, or another computer signed in to, would take music saved
    /// for offline. The song coming back on the computer makes it an ordinary download again.</summary>
    bool IsNotOnComputer(Track track) => false;

    /// <summary>The songs <see cref="IsNotOnComputer"/> holds for (Account › Downloads lists them).</summary>
    IReadOnlyList<Track> NotOnComputerTracks => Array.Empty<Track>();

    /// <summary>The space their files take.</summary>
    long NotOnComputerBytes => 0;

    // ── The phone's own songs → the computer ──

    /// <summary>A send of the phone's songs is running.</summary>
    bool IsUploading { get; }

    /// <summary>Raised (any thread) after each song of a send.</summary>
    event EventHandler<NoctisUploadProgress>? UploadProgress;

    /// <summary>
    /// Sends the phone's own songs (not the desktop's) that the computer does not have yet, one at
    /// a time, into its library. Songs sent before (remembered per account) are skipped, so a
    /// cancelled or failed send resumes on the next call. One send at a time: a call while one
    /// runs gets the running one, and cancelling its token stops that one too.
    /// </summary>
    Task<NoctisUploadResult> SendLocalSongsAsync(CancellationToken ct = default);

    /// <summary>
    /// For the player: the local file of a downloaded desktop song, else its authenticated
    /// https stream URL; null when <paramref name="filePath"/> is not a desktop song.
    /// </summary>
    string? ResolvePlaybackUri(string filePath);
}
