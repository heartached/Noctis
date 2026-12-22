using System.Text.Json;
using Noctis.Mobile.Services.Account;
using Noctis.Models;

namespace Noctis.Services.Sync;

/// <summary>This computer's sign-in to another computer's Noctis Server, for <see cref="ComputerLinkService"/>.</summary>
internal sealed record ComputerLinkAccount
{
    /// <summary>"https://host:port" as <see cref="NoctisServerClient.NormalizeServerUrl"/> gives it.</summary>
    public required string ServerUrl { get; init; }
    /// <summary>The other computer's certificate, pinned at sign-in ("AB:CD:…").</summary>
    public required string Fingerprint { get; init; }
    public required string UserName { get; init; }
    /// <summary>The device id this computer signed in with there (random, per link).</summary>
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    /// <summary>The other computer's name as its sign-in reported it.</summary>
    public string ServerName { get; init; } = "";
    /// <summary>The device key, protected for this computer and user (never stored in clear).</summary>
    public required string ProtectedKey { get; init; }
    public DateTime? LastSyncUtc { get; init; }
    /// <summary>The other computer's song id → this computer's file of the same song (both "N" hex),
    /// from the last sync: a pair holds while both songs exist, so a tag edit never moves it.</summary>
    public Dictionary<string, string> Links { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The other computer's playlist id → this computer's playlist that is the same one
    /// (both "N" hex): playlists both computers already had under one name when they first synced.
    /// A playlist one computer got from the other keeps its id and needs no entry.</summary>
    public Dictionary<string, string> PlaylistLinks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>This computer's playlist id ("N" hex) → the custom cover both computers had after the
    /// last sync ("" none, else its <see cref="PlaylistCovers"/> hash). Tells a cover one computer
    /// removed from one it never received, which must not remove the other's.</summary>
    public Dictionary<string, string> SharedCovers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Never prints the key.</summary>
    public override string ToString() => $"ComputerLinkAccount {{ ServerUrl = {ServerUrl}, UserName = {UserName} }}";
}

/// <summary>What one sync did: songs paired with the other computer, items taken from it, items sent to it.
/// <paramref name="NoLocalSongs"/>: skipped, this computer has no songs (yet) to pair.
/// <paramref name="Plays"/>: plays added, updated or removed here from the other computer's play
/// history; <paramref name="PlaysSent"/>: plays and removals sent there.</summary>
internal sealed record ComputerLinkResult(int Paired, int Received, int Sent, bool NoLocalSongs = false, int Plays = 0, int PlaysSent = 0);

/// <summary>
/// Sync with another computer: this computer signs in to the other computer's Noctis Server the
/// way the phone app does (address, the account's name and password, the security code compared
/// by eye; then a device key), and the two sync ledgers (<see cref="ILibrarySyncService"/>) are
/// kept in step. What travels is what the ledger holds: favourites, ratings, dislikes, play counts,
/// last played, snoozes, and playlists with their custom covers (the picture travels the way a
/// phone's does: getNoctisPlaylistCover / noctisUploadPlaylistCover, named by its hash). Music
/// files, lyrics, artwork and settings stay on each computer.
///
/// Each computer has its own files and so its own song ids (a song's id comes from its path).
/// The other computer's catalog is paired with this computer's files by
/// <see cref="NoctisLocalMatcher"/> (title, artist, length or file size), and every song id is
/// translated across the pair; a song only one computer has keeps its id untranslated in
/// playlists, so neither side loses an entry it cannot show.
///
/// Rules, each one tested (ComputerLinkServiceTests):
/// <list type="bullet">
/// <item>Newest change wins, per song and per playlist, by the ledger's stamps. Equal stamps are
/// the same change and are never sent back.</item>
/// <item>A pair seen for the first time merges instead: favourite if either computer has it, the
/// other computer's rating unless it has none, the higher play count and the later last played;
/// both computers then hold the merge. Nothing is unfavourited or unrated by linking.</item>
/// <item>Play counts never go down (the higher count wins), so plays on both computers between two
/// syncs count once each side, not added together.</item>
/// <item>A playlist both computers already had before they first synced (the same name, capitals
/// and outer spaces aside, and only one of that name on each) is one playlist from then on, not
/// two: it keeps the newer one's name, description and order, with the other's extra songs added
/// at the end, and every later edit or delete reaches the other computer's copy.</item>
/// <item>A playlist deleted on one computer is deleted on the other when the delete is newer than
/// the other's last edit of it; a delete of a playlist the other computer never had is not sent.
/// An empty or unreadable playlist list on this computer sends no deletes at all.</item>
/// <item>A playlist's custom cover goes with the playlist's newest change (set, changed or removed).
/// "No cover" only removes the other computer's cover when that computer had sent it (a cover that
/// never arrived is no removal), and a cover one computer lacks for the same change is filled in.</item>
/// <item>Every sync reads the other computer's whole ledger again, so a sync that fails half way
/// loses nothing and a song this computer gets later pairs up on the next sync.</item>
/// <item>Offline: changes wait in each computer's ledger until the next sync that reaches the other one.</item>
/// <item>The other computer at a new address (its router gave it another one): it is looked for on
/// the same network and the link moves there (<see cref="FindAgainAsync"/>).</item>
/// </list>
/// </summary>
internal sealed class ComputerLinkService
{
    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;
    private readonly ILibrarySyncService _ledger;
    private readonly ISyncApplier _applier;
    private readonly NoctisHandlerFactory _handlers;
    private readonly SecretProtector _protector;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly object _gate = new();
    private ComputerLinkAccount? _account;
    private bool _loaded;

    /// <summary>Items one push carries at most (the server takes 2000) and roughly the bytes
    /// (it takes 4 MB; a playlist can list 10000 songs).</summary>
    internal const int PushChunkItems = 500;
    internal const long PushChunkBytes = 1024 * 1024;

    /// <summary>How often a signed-in link syncs on its own.</summary>
    public static readonly TimeSpan AutoSyncInterval = TimeSpan.FromMinutes(10);

    /// <summary>The first automatic sync after start waits this long (the library loads first).</summary>
    public static readonly TimeSpan FirstAutoSyncDelay = TimeSpan.FromMinutes(1);

    public ComputerLinkService(ILibraryService library, IPersistenceService persistence, ILibrarySyncService ledger,
        ISyncApplier applier, NoctisHandlerFactory handlers, SecretProtector? protector = null)
    {
        _library = library;
        _persistence = persistence;
        _ledger = ledger;
        _applier = applier;
        _handlers = handlers;
        _protector = protector ?? SecretProtector.Current;
        // Signed in: this computer's own changes go into its ledger (with phone sync off too),
        // which is what the next sync sends.
        if (ledger is LibrarySyncService concrete) concrete.AlsoRecord = () => IsLinked;
    }

    /// <summary>Per computer and Windows user (a data folder shared by two computers keeps two links).</summary>
    private string AccountPath => Path.Combine(_persistence.DataDirectory, "sync", $"computer-link-{_protector.ComputerId}.json");

    public ComputerLinkAccount? Account
    {
        get
        {
            lock (_gate)
            {
                if (!_loaded) { _account = Load(); _loaded = true; }
                return _account;
            }
        }
    }

    public bool IsLinked => Account is not null;
    public bool IsSyncing { get; private set; }

    /// <summary>Raised (any thread) when the account, the syncing flag or the last sync changes.</summary>
    public event EventHandler? StateChanged;

    // ── Sign-in ──────────────────────────────────────────────────────────

    /// <summary>First contact: the address as it will be used, and the other computer's security
    /// code to compare with its Settings (Phone app › Connect a phone › Enter manually).</summary>
    public async Task<(string Url, string Fingerprint)> ProbeAsync(string address, CancellationToken ct = default)
    {
        var url = NoctisServerClient.NormalizeServerUrl(address);
        var fingerprint = await NoctisServerClient.ProbeFingerprintAsync(_handlers, url, ct).ConfigureAwait(false);
        return (url, fingerprint);
    }

    /// <summary>Signs in with the security code the user confirmed and keeps the device key.</summary>
    public async Task SignInAsync(string address, string userName, string password, string confirmedFingerprint, CancellationToken ct = default)
    {
        var url = NoctisServerClient.NormalizeServerUrl(address);
        var fingerprint = url.StartsWith("https://", StringComparison.Ordinal)
            ? NoctisServerClient.NormalizeFingerprint(confirmedFingerprint)
            : string.Empty;
        var deviceId = "computer-" + Guid.NewGuid().ToString("N")[..16];
        var deviceName = ClampName(_ledger.DeviceName);
        using var client = new NoctisServerClient(_handlers, url, fingerprint, deviceKey: null);
        var result = await client.SignInAsync(userName.Trim(), password, deviceId, deviceName, ct).ConfigureAwait(false);
        var account = new ComputerLinkAccount
        {
            ServerUrl = url,
            Fingerprint = fingerprint,
            UserName = result.User ?? userName.Trim(),
            DeviceId = deviceId,
            DeviceName = deviceName,
            ServerName = result.Server ?? string.Empty,
            ProtectedKey = _protector.Protect(result.ApiKey),
        };
        lock (_gate)
        {
            Save(account);
            _account = account;
            _loaded = true;
        }
        DebugLog.Write("ComputerLink", $"signed in to {account.ServerName} as {account.UserName}");
        RaiseStateChanged();
    }

    /// <summary>Takes back this computer's key there (best effort) and forgets the link. What was
    /// synced stays on both computers.</summary>
    public async Task SignOutAsync(CancellationToken ct = default)
    {
        var account = Account;
        if (account is null) return;
        try
        {
            using var client = Client(account);
            await client.SignOutAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NoctisServerException or OperationCanceledException or IOException)
        {
            DebugLog.Write("ComputerLink", $"sign-out not confirmed by the other computer: {ex.Message}");
        }
        lock (_gate)
        {
            try { File.Delete(AccountPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DebugLog.Write("ComputerLink", $"could not remove the link file: {ex.Message}"); }
            _account = null;
            _loaded = true;
        }
        LastError = null;
        LastSyncFoundNoSongs = false;
        RaiseStateChanged();
    }

    // ── Sync ─────────────────────────────────────────────────────────────

    /// <summary>One full sync (see the class rules). One runs at a time; a second call waits for it.</summary>
    /// <param name="byHand">Sync Now was pressed: a computer that does not answer is looked for on the
    /// network this computer is on now too, not only where it was (<see cref="FindAgainAsync"/>).</param>
    public async Task<ComputerLinkResult> SyncNowAsync(CancellationToken ct = default, bool byHand = false)
    {
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = Account ?? throw new InvalidOperationException("Not signed in to another computer.");
            IsSyncing = true;
            RaiseStateChanged();
            ComputerLinkResult result;
            try
            {
                try
                {
                    using var client = Client(account);
                    result = await SyncCoreAsync(client, account, ct).ConfigureAwait(false);
                }
                // Nothing at the saved address, or another Noctis there now.
                catch (NoctisServerException ex) when (ex.Kind is NoctisErrorKind.Unreachable or NoctisErrorKind.CertificateChanged)
                {
                    if (await FindAgainAsync(account, byHand, ct).ConfigureAwait(false) is not { } moved) throw;
                    using var client = Client(moved);
                    result = await SyncCoreAsync(client, moved, ct).ConfigureAwait(false);
                }
            }
            catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.SignedOut)
            {
                // The other computer removed this one (or its password changed): the key is dead.
                DebugLog.Write("ComputerLink", "the other computer refused the key; signed out");
                lock (_gate)
                {
                    try { File.Delete(AccountPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    _account = null;
                }
                throw;
            }
            DebugLog.Write("ComputerLink", $"synced: {result.Paired} songs paired, {result.Received} received, {result.Sent} sent");
            LastError = null;
            LastSyncFoundNoSongs = result.NoLocalSongs;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Automatic or Sync Now: Settings shows the last one's outcome, so a sync that works
            // again takes an earlier failure off the card.
            LastError = ex;
            LastSyncFoundNoSongs = false;
            throw;
        }
        finally
        {
            IsSyncing = false;
            _syncGate.Release();
            RaiseStateChanged();
        }
    }

    /// <summary>How long one address may take to answer while looking for the other computer. Tests shorten it.</summary>
    internal TimeSpan NearbyProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);
    private const int NearbyProbesAtOnce = 64;

    /// <summary>An automatic sync looks for the other computer at most this often: it is mostly just
    /// switched off, and a whole network's worth of pings every ten minutes is too many.</summary>
    internal TimeSpan AutoSearchInterval { get; init; } = TimeSpan.FromHours(1);
    private long _lastAutoSearch = long.MinValue;

    /// <summary>This computer's own addresses on networks with a router, for a search by hand.</summary>
    internal Func<IReadOnlyList<string>> OwnAddresses { get; init; } = () => Array.Empty<string>();

    /// <summary>
    /// The other computer stopped answering at the address the link was made with (Discord 12-21,
    /// Mistery): the rest of that address's network is asked for it (<see cref="NoctisNearbySearch"/>,
    /// only the pinned certificate counts), and the link moves to where it answers. Before, the only
    /// way back was to sign out and in again. With <paramref name="byHand"/> the network this computer
    /// is on now is asked too (both moved to another one); an automatic sync never does that: it would
    /// ask every address of any network a laptop joins, every ten minutes. Null when it was not found,
    /// or still answers where it was (the sync broke off for another reason).
    /// </summary>
    private async Task<ComputerLinkAccount?> FindAgainAsync(ComputerLinkAccount account, bool byHand, CancellationToken ct)
    {
        if (await NoctisNearbySearch.AnswersAsync(_handlers, account.ServerUrl, account.Fingerprint, NearbyProbeTimeout, ct).ConfigureAwait(false))
            return null;
        ct.ThrowIfCancellationRequested();
        var candidates = NoctisNearbySearch.Addresses(new[] { account.ServerUrl }, byHand ? OwnAddresses() : null).ToList();
        if (candidates.Count == 0) return null;
        if (!byHand)
        {
            var now = Environment.TickCount64;
            if (_lastAutoSearch != long.MinValue && now - _lastAutoSearch < AutoSearchInterval.TotalMilliseconds) return null;
            _lastAutoSearch = now;
        }
        DebugLog.Write("ComputerLink", $"no answer at the saved address; asking {candidates.Count} nearby addresses");
        var url = await NoctisNearbySearch.FindAsync(_handlers, candidates, account.Fingerprint, NearbyProbeTimeout, NearbyProbesAtOnce, ct).ConfigureAwait(false);
        if (url is null)
        {
            DebugLog.Write("ComputerLink", "the other computer is not at any nearby address");
            return null;
        }
        ComputerLinkAccount moved;
        lock (_gate)
        {
            if (!ReferenceEquals(_account, account)) return null; // signed out or in meanwhile
            moved = account with { ServerUrl = url };
            Save(moved);
            _account = moved;
        }
        DebugLog.Write("ComputerLink", "found the other computer at a new address; the link moved there");
        RaiseStateChanged();
        return moved;
    }

    private async Task<ComputerLinkResult> SyncCoreAsync(NoctisServerClient client, ComputerLinkAccount account, CancellationToken ct)
    {
        // 1. Pair the other computer's songs with this computer's files. A library not loaded yet
        // (the app just started) or empty pairs nothing and changes nothing: syncing then would
        // drop every pair and merge them again as new on the next sync.
        // With the songs of a drive that is away: their pairs (and so their plays and state) hold.
        var tracks = _library.Tracks.Concat(_library.OfflineTracks).ToList();
        if (!tracks.Any(t => t.SourceType == SourceType.Local))
        {
            DebugLog.Write("ComputerLink", "no songs in this library (yet): sync skipped");
            return new ComputerLinkResult(0, 0, 0, NoLocalSongs: true);
        }
        var songs = await client.GetAllSongsAsync(null, ct).ConfigureAwait(false);
        var sticky = new Dictionary<Guid, Guid>();
        foreach (var (r, l) in account.Links)
            if (NoctisRemoteIds.TryParseSyncId(r, out var rid) && NoctisRemoteIds.TryParseSyncId(l, out var lid)) sticky[rid] = lid;
        var toLocal = NoctisLocalMatcher.Match(songs, tracks, sticky);
        // A song the catalog left out (the other computer is scanning) keeps its pair while this
        // computer still has the file: a partial list proves nothing about it.
        var listed = new HashSet<Guid>(songs.Select(s => s.Id));
        var claimed = new HashSet<Guid>(toLocal.Values);
        foreach (var (r, l) in sticky)
            if (!listed.Contains(r) && _library.GetTrackById(l) is { SourceType: SourceType.Local } && claimed.Add(l)) toLocal[r] = l;
        var toRemote = toLocal.ToDictionary(kv => kv.Value, kv => kv.Key);
        var fresh = toLocal.Where(kv => !sticky.TryGetValue(kv.Key, out var old) || old != kv.Value).Select(kv => kv.Key).ToHashSet();

        // 1b. Play history both ways, before the songs' state: a removed play comes off its
        // song's count here first, so the state merge below sees the count both computers agree on.
        var (playsIn, playsOut) = await SyncPlaysAsync(client, account, toLocal, toRemote, ct).ConfigureAwait(false);

        // 2. The other computer's whole ledger.
        var remote = await PullAllAsync(client, account, ct).ConfigureAwait(false);

        // 3. Into this computer's ledger and library, newest change wins. This computer's
        // playlists go into its ledger first: without their stamps there, anything the other
        // computer has would win over a playlist edited here later (the first sync).
        var now = DateTime.UtcNow;
        var before = await _ledger.LocalItemsAsync(ct).ConfigureAwait(false);
        var playlists = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false);
        var (listToLocal, freshLists) = PairPlaylists(account, remote, before, playlists);
        var listToRemote = listToLocal.ToDictionary(kv => kv.Value, kv => kv.Key);
        var localCovers = playlists.Where(p => p is not null)
            .GroupBy(p => p.Id).ToDictionary(g => g.Key, g => PlaylistCovers.CoverOf(g.First().CoverArtPath));
        // This computer's stamp per playlist: the other computer's change wins only when newer.
        var stamps = new Dictionary<Guid, DateTime>();
        foreach (var item in before)
            if (item.Kind == SyncKinds.Playlist && NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) stamps[id] = item.UpdatedUtc;
        var staging = PlaylistCovers.StagingDirectory(_persistence.DataDirectory);
        var staged = new List<string>();
        string? Shared(Guid localId) => account.SharedCovers.TryGetValue(localId.ToString("N"), out var c) ? c : null;
        Task<bool> FetchAsync(Guid remoteId, string hash) => FetchCoverAsync(client, remoteId, hash, staging, staged, ct);

        var songById = songs.ToDictionary(s => s.Id);
        var incoming = new List<SyncItem>();
        foreach (var item in remote.Values)
        {
            if (!NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) continue;
            switch (item.Kind)
            {
                case SyncKinds.Track when toLocal.TryGetValue(id, out var lid) && !fresh.Contains(id):
                    incoming.Add(new SyncItem(SyncKinds.Track, lid.ToString("N"), item.Payload.GetRawText(), item.UpdatedUtc, item.Device, 0));
                    break;
                case SyncKinds.Playlist when freshLists.Contains(id):
                    break; // paired just now: merged below
                case SyncKinds.Playlist when SyncJson.Deserialize<PlaylistSyncState>(item.Payload.GetRawText()) is { } state:
                {
                    var remoteId = id;
                    if (listToLocal.TryGetValue(id, out var listId)) id = listId;
                    var exists = localCovers.TryGetValue(id, out var mine);
                    var wins = !stamps.TryGetValue(id, out var stamp) || item.UpdatedUtc > stamp;
                    // The other computer's cover, its picture fetched first (only for a change that
                    // wins: an older one is dropped by the merge anyway).
                    var cover = state.Deleted ? null
                        : !wins ? mine
                        : await IncomingCoverAsync(state.Cover, mine, exists, Shared(id), hash => FetchAsync(remoteId, hash)).ConfigureAwait(false);
                    state = state with { TrackIds = Translate(state.TrackIds, toLocal), Cover = cover };
                    incoming.Add(new SyncItem(SyncKinds.Playlist, id.ToString("N"), SyncJson.Serialize(state), item.UpdatedUtc, item.Device, 0));
                    break;
                }
            }
        }
        foreach (var rid in fresh)
        {
            var lid = toLocal[rid];
            if (_library.GetTrackById(lid) is not { } local) continue;
            remote.TryGetValue(Key(SyncKinds.Track, rid), out var theirs);
            var their = theirs is not null
                ? SyncJson.Deserialize<TrackSyncState>(theirs.Payload.GetRawText())
                : songById.TryGetValue(rid, out var song)
                    ? new TrackSyncState(song.Starred, song.UserRating, false, song.PlayCount, null, null)
                    : null;
            var mine = TrackSyncState.From(local);
            var merged = Merge(their, mine);
            if (theirs is not null && SyncJson.Serialize(merged) == SyncJson.Serialize(their))
                // Nothing to add from here: their change as it is, with their stamp (not sent back).
                incoming.Add(new SyncItem(SyncKinds.Track, lid.ToString("N"), theirs.Payload.GetRawText(), theirs.UpdatedUtc, theirs.Device, 0));
            else if (HasState(merged, now))
                // The merge, newer than either side: applied here, then sent there.
                incoming.Add(new SyncItem(SyncKinds.Track, lid.ToString("N"), SyncJson.Serialize(merged), now, _ledger.DeviceId, 0));
        }
        foreach (var rid in freshLists)
        {
            // The same playlist made on both computers: one from now on, nothing lost.
            var lid = listToLocal[rid];
            if (playlists.FirstOrDefault(p => p is not null && p.Id == lid) is not { } local) continue;
            var theirs = remote[Key(SyncKinds.Playlist, rid)];
            if (SyncJson.Deserialize<PlaylistSyncState>(theirs.Payload.GetRawText()) is not { } their) continue;
            var mine = PlaylistSyncState.From(local);
            var theirIds = Translate(their.TrackIds, toLocal);
            var mineNewer = (local.ModifiedAt.Kind == DateTimeKind.Utc ? local.ModifiedAt : local.ModifiedAt.ToUniversalTime()) >= theirs.UpdatedUtc;
            // The newer one's custom cover; the other one's when the newer one has none.
            var myCover = localCovers.TryGetValue(lid, out var cover) ? cover : null;
            var mergedCover = mineNewer && myCover is { Length: > 0 } ? myCover
                : their.Cover is { Length: > 0 } t && t != myCover && PlaylistCovers.IsHash(t) && await FetchAsync(rid, t).ConfigureAwait(false) ? t
                : myCover;
            var merged = (mineNewer ? mine : their) with
            {
                TrackIds = (mineNewer ? mine.TrackIds.Concat(theirIds) : theirIds.Concat(mine.TrackIds))
                    .Distinct().Take(LibrarySyncService.MaxPlaylistTracks).ToList(),
                ModifiedAt = now,
                Deleted = false,
                Cover = mergedCover,
            };
            incoming.Add(new SyncItem(SyncKinds.Playlist, lid.ToString("N"), SyncJson.Serialize(merged), now, _ledger.DeviceId, 0));
        }
        var received = incoming.Count == 0 ? 0 : await _ledger.MergeAsync(incoming, _applier, ct).ConfigureAwait(false);

        // 3b. The same change on both computers (one stamp) with a cover only the other one shows:
        // playlists synced before covers travelled, or a picture an earlier sync could not fetch.
        foreach (var item in remote.Values)
        {
            if (item.Kind != SyncKinds.Playlist || !NoctisRemoteIds.TryParseSyncId(item.Id, out var rid)) continue;
            var lid = listToLocal.TryGetValue(rid, out var l) ? l : rid;
            if (!stamps.TryGetValue(lid, out var stamp) || stamp != item.UpdatedUtc) continue;
            if (SyncJson.Deserialize<PlaylistSyncState>(item.Payload.GetRawText()) is not { Deleted: false, Cover: { Length: > 0 } theirs }
                || !PlaylistCovers.IsHash(theirs) || !localCovers.TryGetValue(lid, out var mine) || mine is not { Length: 0 }
                || Shared(lid) == theirs || !await FetchAsync(rid, theirs).ConfigureAwait(false)) continue;
            var here = (await _persistence.LoadPlaylistsAsync().ConfigureAwait(false)).FirstOrDefault(p => p is not null && p.Id == lid);
            if (here is null || PlaylistCovers.CoverOf(here.CoverArtPath) is not { Length: 0 }) continue;
            await _applier.ApplyPlaylistStateAsync(lid, PlaylistSyncState.From(here) with { Cover = theirs }).ConfigureAwait(false);
            received++;
        }

        // 4. This computer's changes the other computer does not have yet.
        var mineItems = await _ledger.LocalItemsAsync(ct).ConfigureAwait(false);
        var playlistsReadable = playlists.Count > 0;
        var current = await _persistence.LoadPlaylistsAsync().ConfigureAwait(false);
        var sentCovers = new Dictionary<Guid, string?>();
        var outgoing = new List<PushItem>();
        foreach (var item in mineItems)
        {
            if (!NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) continue;
            switch (item.Kind)
            {
                case SyncKinds.Track when toRemote.TryGetValue(id, out var rid):
                {
                    remote.TryGetValue(Key(SyncKinds.Track, rid), out var theirs);
                    if (theirs is not null && item.UpdatedUtc <= theirs.UpdatedUtc) continue;
                    if (SyncJson.Deserialize<TrackSyncState>(item.Payload) is not { } state) continue;
                    outgoing.Add(new PushItem(SyncKinds.Track, rid.ToString("N"), state, item.UpdatedUtc));
                    break;
                }
                case SyncKinds.Playlist:
                {
                    var localId = id;
                    if (listToRemote.TryGetValue(id, out var remoteId)) id = remoteId;
                    remote.TryGetValue(Key(SyncKinds.Playlist, id), out var theirs);
                    var their = theirs is null ? null : SyncJson.Deserialize<PlaylistSyncState>(theirs.Payload.GetRawText());
                    if (SyncJson.Deserialize<PlaylistSyncState>(item.Payload) is not { } state) continue;
                    var stamp = item.UpdatedUtc;
                    var fill = false;
                    if (theirs is not null && stamp <= theirs.UpdatedUtc)
                    {
                        // The same change there without this computer's cover (synced before covers
                        // travelled): sent again just after it, with the picture.
                        if (stamp != theirs.UpdatedUtc || state.Deleted || their is not { Deleted: false, Cover: { Length: 0 } }
                            || state.Cover is not { Length: > 0 } || Shared(localId) == state.Cover) continue;
                        stamp = stamp.AddMilliseconds(1);
                        fill = true;
                    }
                    if (state.Deleted)
                    {
                        // A delete of a playlist the other computer never had, or with this
                        // computer's playlist list empty (unreadable, or a fresh install), stays here.
                        if (theirs is null || !playlistsReadable) continue;
                        if (their is { Deleted: true }) continue;
                    }
                    var cover = state.Deleted ? null
                        : await OutgoingCoverAsync(client, state.Cover, their is { Deleted: false } ? their.Cover : null, Shared(localId),
                            current.FirstOrDefault(p => p is not null && p.Id == localId), ct).ConfigureAwait(false);
                    if (fill && cover != state.Cover) continue;
                    state = state with { TrackIds = Translate(state.TrackIds, toRemote), Cover = cover };
                    sentCovers[id] = cover;
                    outgoing.Add(new PushItem(SyncKinds.Playlist, id.ToString("N"), state, stamp));
                    break;
                }
            }
        }
        var sent = 0;
        foreach (var chunk in Chunks(outgoing))
        {
            await client.PushSyncChangesAsync(account.DeviceId, account.DeviceName, chunk, ct).ConfigureAwait(false);
            sent += chunk.Count;
        }

        foreach (var file in staged) NoctisServerClient.TryDelete(file);

        // The cover each playlist now has on both computers (what was sent there, else what it had).
        var shared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in await _persistence.LoadPlaylistsAsync().ConfigureAwait(false))
        {
            if (p is null) continue;
            var rid = listToRemote.TryGetValue(p.Id, out var r) ? r : p.Id;
            var there = sentCovers.TryGetValue(rid, out var s) ? s
                : remote.TryGetValue(Key(SyncKinds.Playlist, rid), out var item)
                  && SyncJson.Deserialize<PlaylistSyncState>(item.Payload.GetRawText()) is { Deleted: false } state ? state.Cover : null;
            if (there is not null && PlaylistCovers.CoverOf(p.CoverArtPath) == there) shared[p.Id.ToString("N")] = there;
        }

        // 5. Done: the pairs and the time, only now (a failed sync pairs again next time).
        lock (_gate)
        {
            if (_account is null || _account.DeviceId != account.DeviceId) return new ComputerLinkResult(toLocal.Count, received, sent, Plays: playsIn, PlaysSent: playsOut);
            var updated = _account with
            {
                LastSyncUtc = DateTime.UtcNow,
                Links = toLocal.ToDictionary(kv => kv.Key.ToString("N"), kv => kv.Value.ToString("N"), StringComparer.OrdinalIgnoreCase),
                PlaylistLinks = listToLocal.ToDictionary(kv => kv.Key.ToString("N"), kv => kv.Value.ToString("N"), StringComparer.OrdinalIgnoreCase),
                SharedCovers = shared,
            };
            Save(updated);
            _account = updated;
        }
        return new ComputerLinkResult(toLocal.Count, received, sent, Plays: playsIn, PlaysSent: playsOut);
    }

    /// <summary>
    /// The play logs of both computers made the same (<see cref="PlaySync"/>): this computer sends
    /// its day digests, takes the other computer's plays and removals of the days that differ (its
    /// songs in this computer's ids where paired), and sends back its own of those days that the
    /// other one lacks. Day by day, oldest first, a page at a time. A computer from before play sync
    /// is skipped (the rest of the sync goes on). Returns (changes taken, plays and removals sent).
    /// </summary>
    private async Task<(int Received, int Sent)> SyncPlaysAsync(NoctisServerClient client, ComputerLinkAccount account,
        Dictionary<Guid, Guid> toLocal, Dictionary<Guid, Guid> toRemote, CancellationToken ct)
    {
        if (_applier.PlayHistory is not { } history) return (0, 0);
        var own = _ledger.DeviceId;
        var ownName = _ledger.DeviceName;
        // Plays that arrived before their song was paired carry the other computer's song id.
        var remap = toLocal.Where(kv => kv.Key != kv.Value && _library.GetTrackById(kv.Key) is null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (remap.Count > 0) history.RemapTrackIds(remap);
        // A play's playlist (Statistics' top playlists) in the other computer's id: the pairs of
        // playlists both computers had under one name, from the last sync (a pair made by this
        // sync's playlist step translates from the next one on).
        var listToLocal = new Dictionary<Guid, Guid>();
        foreach (var (r, l) in account.PlaylistLinks)
            if (NoctisRemoteIds.TryParseSyncId(r, out var rid) && NoctisRemoteIds.TryParseSyncId(l, out var lid)) listToLocal[rid] = lid;
        var listToRemote = listToLocal.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
        int received = 0, sent = 0, after = 0;
        for (var round = 0; round < 1000; round++)
        {
            PlayPage page;
            try
            {
                var digests = PlaySync.Digest(history.Events, history.RemovedPlays);
                page = await client.GetPlayDaysAsync(account.DeviceId, account.DeviceName, digests.Values, after, ct).ConfigureAwait(false);
            }
            catch (NoctisServerException ex) when (ex.Kind == NoctisErrorKind.Outdated)
            {
                DebugLog.Write("ComputerLink", "the other computer is too old to sync play history: skipped");
                return (received, sent);
            }
            if (page.Days.Count == 0) break;
            var days = new HashSet<int>(page.Days);
            var theirs = page.Plays.Select(p => PlaySync.Translated(p, toLocal.TryGetValue(p.TrackId, out var l) ? l : p.TrackId, listToLocal, null)).ToList();
            var merged = await _applier.MergePlaysAsync(theirs, page.Removed, page.Devices, own).ConfigureAwait(false);
            received += merged.Changes;
            // The changed counts into the ledger now, before the state merge below (PlaySync, counts).
            if (merged.Recounted is { Count: > 0 } recounted) _ledger.RecordTrackStates(recounted);

            // This computer's plays and removals of those days the other computer lacks, or has
            // with less (a skip, a shorter listening time).
            var known = page.Plays.Where(p => p.Id is not null).GroupBy(p => p.Id!.Value).ToDictionary(g => g.Key, g => g.First());
            var removedThere = new HashSet<Guid>(page.Removed.Select(r => r.Id));
            var plays = history.Events
                .Where(e => e.Id is { } id && days.Contains(PlaySync.DayKey(e.PlayedAtUtc)) && !removedThere.Contains(id)
                    && (!known.TryGetValue(id, out var k) || (e.Skipped && !k.Skipped) || (e.ListenedMs ?? -1) > (k.ListenedMs ?? -1)))
                .Select(e => PlaySync.Outgoing(e, toRemote.TryGetValue(e.TrackId, out var r) ? r : e.TrackId, own, listToRemote))
                .ToList();
            var removed = history.RemovedPlays.Where(r => days.Contains(PlaySync.DayKey(r.PlayedAtUtc)) && !removedThere.Contains(r.Id)).ToList();
            var devices = PlaySync.DevicesOf(plays, history.DeviceNames, own, ownName);
            for (var i = 0; i < removed.Count; i += PlaySync.MaxRemovedPerPush)
                await client.PushPlaysAsync(account.DeviceId, account.DeviceName, Array.Empty<PlayHistoryEvent>(),
                    removed.GetRange(i, Math.Min(PlaySync.MaxRemovedPerPush, removed.Count - i)), devices, ct).ConfigureAwait(false);
            for (var i = 0; i < plays.Count; i += PlaySync.MaxPlaysPerPush)
                await client.PushPlaysAsync(account.DeviceId, account.DeviceName,
                    plays.GetRange(i, Math.Min(PlaySync.MaxPlaysPerPush, plays.Count - i)), Array.Empty<RemovedPlay>(), devices, ct).ConfigureAwait(false);
            sent += plays.Count + removed.Count;
            after = page.Days.Max();
            if (!page.More) break;
        }
        if (received > 0 || sent > 0) DebugLog.Write("ComputerLink", $"plays: {received} taken, {sent} sent");
        return (received, sent);
    }

    /// <summary>
    /// The other computer's playlist id → this computer's playlist that is the same one: the pairs
    /// kept from earlier syncs, plus (<c>Fresh</c>) playlists both computers had before they ever
    /// synced. A new pair needs the same name (capitals and outer spaces aside), exactly one
    /// playlist of that name on each computer, and neither id known to the other computer in any
    /// way (a playlist that already travelled keeps its own id).
    /// </summary>
    private static (Dictionary<Guid, Guid> ToLocal, HashSet<Guid> Fresh) PairPlaylists(ComputerLinkAccount account,
        Dictionary<string, PulledItem> remote, IReadOnlyList<SyncItem> localLedger, List<Playlist> playlists)
    {
        var toLocal = new Dictionary<Guid, Guid>();
        var fresh = new HashSet<Guid>();
        var localLedgerIds = new HashSet<Guid>();
        foreach (var item in localLedger)
            if (item.Kind == SyncKinds.Playlist && NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) localLedgerIds.Add(id);
        var remoteIds = new HashSet<Guid>();
        var remoteLive = new List<(Guid Id, string Name)>();
        foreach (var item in remote.Values)
        {
            if (item.Kind != SyncKinds.Playlist || !NoctisRemoteIds.TryParseSyncId(item.Id, out var id)) continue;
            remoteIds.Add(id);
            if (SyncJson.Deserialize<PlaylistSyncState>(item.Payload.GetRawText()) is { Deleted: false } state)
                remoteLive.Add((id, NameKey(state.Name)));
        }
        var taken = new HashSet<Guid>();
        foreach (var (r, l) in account.PlaylistLinks)
        {
            if (!NoctisRemoteIds.TryParseSyncId(r, out var rid) || !NoctisRemoteIds.TryParseSyncId(l, out var lid)) continue;
            // Kept while both ledgers know their side (a delete is known too, and must travel).
            if (rid == lid || !remoteIds.Contains(rid) || !localLedgerIds.Contains(lid) || !taken.Add(lid)) continue;
            toLocal[rid] = lid;
        }
        // Two of one name on either computer (paired and shared ones count) is not a clear pair.
        var live = playlists.Where(p => p is not null).Select(p => (p.Id, Name: NameKey(p.Name))).ToList();
        var localByName = live.GroupBy(p => p.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        foreach (var group in remoteLive.GroupBy(p => p.Name, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0 || group.Count() != 1 || !localByName.TryGetValue(group.Key, out var lid)) continue;
            var rid = group.First().Id;
            // Neither one known to the other computer yet, nor paired already.
            if (toLocal.ContainsKey(rid) || localLedgerIds.Contains(rid) || taken.Contains(lid) || remoteIds.Contains(lid)) continue;
            toLocal[rid] = lid;
            fresh.Add(rid);
        }
        return (toLocal, fresh);
    }

    /// <summary>
    /// The cover a winning change from the other computer says here: theirs (its picture fetched by
    /// <paramref name="fetch"/>), except that "none" there keeps this computer's cover unless the
    /// other computer had it (<paramref name="shared"/>: it removed it), and a picture that could not
    /// be fetched keeps this computer's (tried again next sync). Null says nothing (kept as it is).
    /// </summary>
    internal static async Task<string?> IncomingCoverAsync(string? theirs, string? mine, bool exists, string? shared, Func<string, Task<bool>> fetch)
    {
        if (theirs is null || theirs == mine) return theirs ?? mine;
        if (theirs.Length == 0)
            return !exists ? theirs : mine is null ? null : mine.Length > 0 && shared != mine ? mine : theirs;
        return PlaylistCovers.IsHash(theirs) && await fetch(theirs).ConfigureAwait(false) ? theirs : mine;
    }

    /// <summary>
    /// The cover a change from here says there: this computer's (its picture sent first), except
    /// that "none" here keeps the other computer's cover unless this computer had it
    /// (<paramref name="shared"/>: removed here), and a picture that could not be sent keeps theirs.
    /// </summary>
    private static async Task<string?> OutgoingCoverAsync(NoctisServerClient client, string? mine, string? theirs, string? shared,
        Playlist? local, CancellationToken ct)
    {
        if (mine is null || mine == theirs) return mine ?? theirs;
        if (mine.Length == 0) return theirs is { Length: > 0 } && shared != theirs ? theirs : mine;
        if (local?.CoverArtPath is not { Length: > 0 } path || PlaylistCovers.CoverOf(path) != mine) return theirs;
        try
        {
            return await client.UploadPlaylistCoverAsync(path, ct).ConfigureAwait(false) == mine ? mine : theirs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is NoctisServerException { Kind: NoctisErrorKind.Server })
        {
            DebugLog.Write("ComputerLink", $"playlist cover not sent: {(ex is NoctisServerException n ? n.Kind.ToString() : ex.GetType().Name)}");
            return theirs;
        }
    }

    /// <summary>The other computer's cover of its playlist <paramref name="remoteId"/>, fetched into
    /// <paramref name="staging"/> under <paramref name="hash"/> for <see cref="PlaylistCovers.Apply"/>.
    /// False when it cannot be had now (none there, not a picture, changed since): best effort.</summary>
    private static async Task<bool> FetchCoverAsync(NoctisServerClient client, Guid remoteId, string hash, string staging,
        List<string> staged, CancellationToken ct)
    {
        var dest = Path.Combine(staging, hash);
        if (File.Exists(dest) && PlaylistCovers.CoverOf(dest) == hash) return true;
        var download = Path.Combine(staging, ".download-" + remoteId.ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            if (!await client.GetPlaylistCoverAsync(remoteId, download, ct).ConfigureAwait(false)) return false;
            string got;
            using (var file = new FileStream(download, FileMode.Open, FileAccess.Read, FileShare.Read)) got = PlaylistCovers.Hash(file);
            if (got != hash) return false;
            File.Move(download, dest, overwrite: true);
            staged.Add(dest);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is NoctisServerException { Kind: not NoctisErrorKind.SignedOut })
        {
            DebugLog.Write("ComputerLink", $"playlist cover not fetched: {(ex is NoctisServerException n ? n.Kind.ToString() : ex.GetType().Name)}");
            return false;
        }
        finally
        {
            NoctisServerClient.TryDelete(download);
            NoctisServerClient.TryDelete(download + ".part");
        }
    }

    private static string NameKey(string? name) => (name ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>The other computer's ledger from the start, the latest item per (kind, id).</summary>
    private static async Task<Dictionary<string, PulledItem>> PullAllAsync(NoctisServerClient client, ComputerLinkAccount account, CancellationToken ct)
    {
        var items = new Dictionary<string, PulledItem>(StringComparer.Ordinal);
        long since = 0;
        for (var round = 0; round < 1000; round++)
        {
            var page = await client.GetSyncChangesAsync(since, account.DeviceId, account.DeviceName, ct).ConfigureAwait(false);
            var maxSeq = since;
            foreach (var item in page.Items)
            {
                maxSeq = Math.Max(maxSeq, item.Seq);
                if (item.Kind is SyncKinds.Track or SyncKinds.Playlist && NoctisRemoteIds.TryParseSyncId(item.Id, out var id))
                    items[Key(item.Kind, id)] = item; // pages come in seq order: the later is newer
            }
            var more = page.More || (page.Items.Count > 0 && maxSeq < page.Seq);
            if (!more || maxSeq <= since) break;
            since = maxSeq;
        }
        return items;
    }

    private static string Key(string kind, Guid id) => kind + ":" + id.ToString("N");

    /// <summary>Song ids across the pairs; an id without a pair stays as it is.</summary>
    private static List<Guid> Translate(IEnumerable<Guid>? ids, IReadOnlyDictionary<Guid, Guid> map) =>
        (ids ?? Enumerable.Empty<Guid>()).Where(g => g != Guid.Empty).Take(LibrarySyncService.MaxPlaylistTracks)
            .Select(g => map.TryGetValue(g, out var to) ? to : g).ToList();

    /// <summary>
    /// A song both computers have, paired for the first time: favourite if either has it (then not
    /// disliked), the other computer's rating unless it has none, dislike if either has it, the
    /// higher play count, the later last played and snooze, the earlier favourite date.
    /// </summary>
    internal static TrackSyncState Merge(TrackSyncState? theirs, TrackSyncState mine)
    {
        if (theirs is null) return mine;
        var favorite = theirs.Favorite || mine.Favorite;
        DateTime? favoritedAt = !favorite ? null
            : theirs.FavoritedAt is { } a && mine.FavoritedAt is { } b ? (a < b ? a : b)
            : theirs.FavoritedAt ?? mine.FavoritedAt;
        return new TrackSyncState(
            favorite,
            theirs.Rating > 0 ? theirs.Rating : mine.Rating,
            !favorite && (theirs.Disliked || mine.Disliked),
            Math.Max(theirs.PlayCount, mine.PlayCount),
            Later(theirs.LastPlayed, mine.LastPlayed),
            favoritedAt,
            Later(theirs.SnoozedUntil, mine.SnoozedUntil));
    }

    /// <summary>Anything worth a ledger item (a song nobody touched needs none).</summary>
    private static bool HasState(TrackSyncState s, DateTime now) =>
        s.Favorite || s.Rating > 0 || s.Disliked || s.PlayCount > 0 || s.LastPlayed is not null || s.SnoozedUntil > now;

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static IEnumerable<List<PushItem>> Chunks(List<PushItem> items)
    {
        var chunk = new List<PushItem>();
        long bytes = 0;
        foreach (var item in items)
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(SyncJson.Serialize(item.Payload)) + 200L;
            if (chunk.Count > 0 && (chunk.Count >= PushChunkItems || bytes + size > PushChunkBytes))
            {
                yield return chunk;
                chunk = new List<PushItem>();
                bytes = 0;
            }
            chunk.Add(item);
            bytes += size;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    // ── Automatic sync ───────────────────────────────────────────────────

    private CancellationTokenSource? _auto;

    /// <summary>Syncs after <see cref="FirstAutoSyncDelay"/>, then every <see cref="AutoSyncInterval"/>
    /// while signed in. A failed sync (the other computer off, another network) waits for the next turn.</summary>
    public void StartAutoSync()
    {
        if (_auto is not null) return;
        var cts = new CancellationTokenSource();
        _auto = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(FirstAutoSyncDelay, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            using var timer = new PeriodicTimer(AutoSyncInterval);
            do
            {
                if (!IsLinked) continue;
                try { await SyncNowAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
                catch (Exception ex) { DebugLog.Write("ComputerLink", $"automatic sync failed: {ex.Message}"); continue; }
            }
            while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false));
        }, cts.Token);
    }

    /// <summary>Why the last sync (automatic or Sync Now) failed; null after one that worked or a sign-out.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>The last sync was skipped because this computer has no songs (yet): nothing to pair,
    /// so nothing was synced. Settings says so instead of a silent "Not synced yet".</summary>
    public bool LastSyncFoundNoSongs { get; private set; }

    // ── Storage ──────────────────────────────────────────────────────────

    private NoctisServerClient Client(ComputerLinkAccount account) =>
        new(_handlers, account.ServerUrl, account.Fingerprint, _protector.Unprotect(account.ProtectedKey));

    private ComputerLinkAccount? Load()
    {
        try
        {
            if (!File.Exists(AccountPath)) return null;
            var account = JsonSerializer.Deserialize<ComputerLinkAccount>(File.ReadAllText(AccountPath));
            // A key this computer cannot read (a copied file, another Windows user) is no sign-in.
            if (account is null || string.IsNullOrEmpty(_protector.Unprotect(account.ProtectedKey))) return null;
            return account;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            DebugLog.Write("ComputerLink", $"link file unreadable: {ex.Message}");
            return null;
        }
    }

    private void Save(ComputerLinkAccount account)
    {
        var path = AccountPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(account));
        PersistenceService.TryRestrictToOwner(temp, isDirectory: false);
        File.Move(temp, path, overwrite: true);
    }

    private static string ClampName(string? name)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length == 0) clean = Environment.MachineName;
        return clean.Length > 64 ? clean[..64] : clean;
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
