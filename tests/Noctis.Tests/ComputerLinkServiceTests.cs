using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Noctis.Mobile.Services.Account;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.Services.Sync;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Sync with another computer (<see cref="ComputerLinkService"/>), end to end: two real desktop
/// stacks (PersistenceService, LibraryService scanning real files, LibrarySyncService, the
/// LibraryServerAdapter that applies synced state) in two temp folders, each with its music in a
/// different folder so every song has a different id on each computer. Computer A runs the real
/// NoctisServer on loopback; computer B signs in to it the real way (probe, noctisSignIn, device key).
/// </summary>
[Collection("MetadataServiceStatics")]
public class ComputerLinkServiceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "pc-link-" + Guid.NewGuid().ToString("N"));
    private Pc _a = null!, _b = null!;
    private ServerUserStore _users = null!;
    private NoctisServer _server = null!;
    private string _url = "";

    public async ValueTask InitializeAsync()
    {
        _a = new Pc(Path.Combine(_root, "A"), "A", syncOn: true);
        _b = new Pc(Path.Combine(_root, "B"), "B", syncOn: false);
        _users = new ServerUserStore(Path.Combine(_root, "A", "users.db"));
        _users.Create("alice", "correct horse", isAdmin: true);
        _server = new NoctisServer(_a.Adapter, _users, "test", _a.Ledger) { PrivateClientsOnly = true };
        await _server.StartAsync(0, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        _url = $"http://127.0.0.1:{_server.Port}";
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>One computer: its own data folder and music folder (so its own song ids).</summary>
    private sealed class Pc
    {
        public readonly string Music;
        public readonly PersistenceService Persistence;
        public readonly LibraryService Library;
        public readonly LibrarySyncService Ledger;
        public readonly LibraryServerAdapter Adapter;
        public readonly AppSettings Settings;
        public readonly TestComputer Protector;
        public readonly SignallingRecorder Recorder;
        public readonly PlayHistoryService History;

        public Pc(string root, string name, bool syncOn)
        {
            Music = Path.Combine(root, "music-on-" + name);
            Directory.CreateDirectory(Music);
            Protector = new TestComputer(name);
            Persistence = new PersistenceService(Path.Combine(root, "data")) { Protector = Protector };
            Settings = new AppSettings { SyncEnabled = syncOn, SyncDeviceId = "desktop-" + name.ToLowerInvariant() + "-test", SyncDeviceName = "PC " + name, MusicFolders = { Music } };
            Ledger = new LibrarySyncService(() => Settings, Persistence);
            Recorder = new SignallingRecorder(Ledger);
            Library = new LibraryService(new MetadataService(), Persistence, new SqliteLibraryIndexService(Persistence),
                new NoctisAccountLibraryTests.NoOpAudit(), syncRecorder: Recorder);
            History = new PlayHistoryService(Path.Combine(root, "data", "play_history.json"));
            Adapter = new LibraryServerAdapter(Library, Persistence, History);
        }

        /// <summary>A play in this computer's window: counted on the song and logged, as
        /// PlayerViewModel.CountPlay does.</summary>
        public async Task PlayAsync(string title, DateTime? at = null)
        {
            var t = Song(title);
            t.PlayCount++;
            t.LastPlayed = at ?? DateTime.UtcNow;
            History.RecordPlay(t, at ?? DateTime.UtcNow);
            await Library.SaveTrackUserStateAsync(new[] { t });
            Ledger.RecordTrackStates(new[] { t });
        }

        /// <summary>Settings' play count import here, as ImportPlayCountsAsync applies it: the
        /// service's whole-history total for the song, read up to now.</summary>
        public async Task ImportAsync(string title, int total, PlayCountImportMode mode = PlayCountImportMode.KeepHigher)
        {
            var t = Song(title);
            var match = PlayCountImportMatcher.Match(Library.Tracks.ToList(), new[] { new SourcePlayCount(t.Artist, t.Title, null, total) });
            Assert.Equal(1, match.MatchedEntries);
            var changed = PlayCountImportMatcher.Apply(match, mode, PlayCountImportMarks.For(Persistence.DataDirectory), DateTime.UtcNow);
            await Library.SaveTrackUserStateAsync(changed);
            Ledger.RecordTrackStates(changed);
        }

        /// <summary>Statistics › Play History's remove: the plays out of the log, off their songs' counts.</summary>
        public async Task RemovePlaysAsync(params Guid[] ids)
        {
            var removed = History.RemovePlays(ids);
            var changed = PlaySync.Uncount(Library.GetTrackById, removed, History.Events);
            await Library.SaveTrackUserStateAsync(changed);
            Ledger.RecordTrackStates(changed);
        }

        public async Task AddSongsAsync(params string[] titles)
        {
            foreach (var title in titles)
                NoctisAccountLibraryTests.WriteMp3(Path.Combine(Music, title + ".mp3"), title);
            await Persistence.SaveSettingsAsync(Settings);
            await Library.ScanAsync(new[] { Music });
        }

        public Track Song(string title) => Library.Tracks.Single(t => t.Title == title);

        /// <summary>A change made in this computer's window (the library save records it).</summary>
        public async Task EditAsync(string title, Action<Track> change)
        {
            var t = Song(title);
            change(t);
            await Library.SaveTrackUserStateAsync(new[] { t });
            Ledger.RecordTrackStates(new[] { t }); // what the save's background record does, now
        }

        public async Task<Playlist?> PlaylistAsync(Guid id) => (await Persistence.LoadPlaylistsAsync()).SingleOrDefault(p => p.Id == id);

        public async Task SavePlaylistAsync(Playlist playlist)
        {
            var all = await Persistence.LoadPlaylistsAsync();
            all.RemoveAll(p => p.Id == playlist.Id);
            all.Add(playlist);
            await Persistence.SavePlaylistsAsync(all);
        }

        public async Task DeletePlaylistAsync(Guid id)
        {
            var all = await Persistence.LoadPlaylistsAsync();
            all.RemoveAll(p => p.Id == id);
            await Persistence.SavePlaylistsAsync(all);
        }
    }

    /// <summary>The ledger's recorder, as the library save calls it (in the background); then it
    /// completes <see cref="Next"/>, so a test can wait for that background record.</summary>
    private sealed class SignallingRecorder(LibrarySyncService ledger) : ITrackStateRecorder
    {
        public TaskCompletionSource? Next;
        /// <summary>How late the background record runs (a busy computer).</summary>
        public int DelayMs;
        public void RecordTrackStates(IEnumerable<Track> tracks)
        {
            if (DelayMs > 0) System.Threading.Thread.Sleep(DelayMs);
            ledger.RecordTrackStates(tracks);
            System.Threading.Interlocked.Exchange(ref Next, null)?.TrySetResult();
        }
    }

    /// <summary>A computer's secret protection: only the computer that protected a key reads it (as DPAPI).</summary>
    private sealed class TestComputer(string name) : SecretProtector
    {
        public override string ComputerId => "pc-" + name;
        public override string Protect(string value) => string.IsNullOrEmpty(value) ? value
            : "enc:test:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "|" + value));
        public override string Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value) || !value.StartsWith("enc:test:", StringComparison.Ordinal)) return string.Empty;
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(value["enc:test:".Length..])).Split('|', 2);
            return parts.Length == 2 && parts[0] == name ? parts[1] : string.Empty;
        }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private ComputerLinkService Link(Pc pc) =>
        new(pc.Library, pc.Persistence, pc.Ledger, pc.Adapter, NoctisHandlers.Sockets, pc.Protector);

    private async Task<ComputerLinkService> LinkedAsync()
    {
        var link = Link(_b);
        var (url, fingerprint) = await link.ProbeAsync(_url, TestContext.Current.CancellationToken);
        await link.SignInAsync(url, "alice", "correct horse", fingerprint, TestContext.Current.CancellationToken);
        return link;
    }

    private static Task Tick() => Task.Delay(30); // the next change gets a later stamp

    // ── The other computer at a new address (Discord 12-21, Mistery) ─────

    /// <summary>The link as it is after the other computer's address changed: signed in at
    /// <paramref name="address"/>, where nothing answers any more.</summary>
    private async Task<ComputerLinkService> LinkedAtAsync(string address, Func<ComputerLinkAccount, ComputerLinkAccount>? change = null)
    {
        var link = await LinkedAsync();
        var account = link.Account! with { ServerUrl = address };
        if (change is not null) account = change(account);
        File.WriteAllText(LinkFile(_b), System.Text.Json.JsonSerializer.Serialize(account));
        return Link(_b); // the app started again
    }

    private static string LinkFile(Pc pc) =>
        Path.Combine(pc.Persistence.DataDirectory, "sync", $"computer-link-{pc.Protector.ComputerId}.json");

    /// <summary>The router gave the other computer a new address: the link kept the one it was made
    /// with for good, and every sync said "didn't answer" until someone signed out and in again.
    /// It looks at the rest of that network, as the phone does, syncs, and keeps the new address.</summary>
    [Fact]
    public async Task Sync_WhenTheOtherComputerHasANewAddress_FindsIt_AndKeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("One", t => t.IsFavorite = true);
        var link = await LinkedAtAsync($"http://127.0.0.2:{_server.Port}");

        await link.SyncNowAsync(ct);

        Assert.True(_b.Song("One").IsFavorite);
        Assert.Equal(_url, link.Account!.ServerUrl);
        Assert.NotNull(link.Account.LastSyncUtc);
        Assert.Equal(_url, Link(_b).Account!.ServerUrl); // and after a restart
    }

    /// <summary>B's link after a restart, counting the connections it opens; probes are given up on after a second.</summary>
    private ComputerLinkService CountingLink(Func<IReadOnlyList<string>> own, Action opened) =>
        new(_b.Library, _b.Persistence, _b.Ledger, _b.Adapter,
            accept => { opened(); return NoctisHandlers.Sockets(accept); }, _b.Protector)
        { OwnAddresses = own, NearbyProbeTimeout = TimeSpan.FromSeconds(1) };

    /// <summary>Both computers moved to another network (Mistery's laptop): Sync Now asks the network
    /// this computer is on now too. An automatic sync does not: it would ask every address of any
    /// network a laptop joins. And it looks at the old one once an hour at most.</summary>
    [Fact]
    public async Task Sync_OnAnotherNetwork_ByHandFindsIt_AutomaticAsksOnlyTheOldNetwork_AndSeldom()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var old = $"http://127.77.0.2:{_server.Port}"; // nothing answers on 127.77.0.x
        await LinkedAtAsync(old);
        int asked = 0, opened = 0;
        var link = CountingLink(() => { asked++; return new[] { "127.0.0.9" }; }, () => System.Threading.Interlocked.Increment(ref opened));

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => link.SyncNowAsync(ct));
        Assert.Equal(NoctisErrorKind.Unreachable, ex.Kind);
        Assert.Equal(0, asked);
        Assert.InRange(opened, 253, 260);     // the old network, once
        Assert.Equal(old, link.Account!.ServerUrl);

        opened = 0;
        await Assert.ThrowsAsync<NoctisServerException>(() => link.SyncNowAsync(ct));
        Assert.InRange(opened, 1, 3);         // the next automatic sync: only the saved address

        await link.SyncNowAsync(ct, byHand: true);
        Assert.Equal(1, asked);
        Assert.Equal(_url, link.Account!.ServerUrl);
        Assert.NotNull(link.Account.LastSyncUtc);
    }

    /// <summary>Only the computer whose security code was confirmed counts: another Noctis on the
    /// network (its own certificate) is passed over, and alone it is never signed in to.</summary>
    [Fact]
    public async Task Sync_LookingForTheComputer_NeverTakesAnotherNoctis()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "macOS answers on 127.0.0.1 only");
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        using var mine = ServerCertificate.Create();
        using var others = ServerCertificate.Create();
        await _server.StopAsync();
        await _server.StartAsync(0, mine, ct, System.Net.IPAddress.Loopback);
        var port = _server.Port;
        _url = $"https://127.0.0.1:{port}";
        var link = await LinkedAsync();
        Assert.Equal(ServerCertificate.Fingerprint(mine), link.Account!.Fingerprint);

        var otherUsers = new ServerUserStore(Path.Combine(_root, "other-users.db"));
        otherUsers.Create("alice", "correct horse", isAdmin: true);
        var other = new NoctisServer(_a.Adapter, otherUsers, "test", _a.Ledger) { PrivateClientsOnly = true };
        await other.StartAsync(port, others, ct, System.Net.IPAddress.Parse("127.0.0.3"));
        try
        {
            // Another Noctis has the old address now: the right one is found elsewhere.
            File.WriteAllText(LinkFile(_b), System.Text.Json.JsonSerializer.Serialize(link.Account with { ServerUrl = $"https://127.0.0.3:{port}" }));
            var moved = CountingLink(() => Array.Empty<string>(), () => { });
            await moved.SyncNowAsync(ct);
            Assert.Equal(_url, moved.Account!.ServerUrl);

            // The right one is off: the other one is not taken, and the link stays as it is.
            await _server.StopAsync();
            var alone = CountingLink(() => Array.Empty<string>(), () => { });
            var ex = await Assert.ThrowsAsync<NoctisServerException>(() => alone.SyncNowAsync(ct, byHand: true));
            Assert.Equal(NoctisErrorKind.Unreachable, ex.Kind);
            Assert.Equal(_url, alone.Account!.ServerUrl);
        }
        finally { await other.StopAsync(); }
    }

    /// <summary>The addresses asked around this computer: its /24 on the link's port, itself left out;
    /// nothing around a public address or IPv6.</summary>
    [Fact]
    public void SearchAddresses_AroundThisComputer()
    {
        var all = NoctisNearbySearch.Addresses(new[] { "https://192.168.1.20:4747" }, new[] { "192.168.0.7", "8.8.8.8", "fe80::1" }).ToList();
        Assert.Equal(253 + 253, all.Count);
        Assert.Contains("https://192.168.0.8:4747", all);
        Assert.DoesNotContain("https://192.168.0.7:4747", all);
        Assert.DoesNotContain("https://192.168.1.20:4747", all);
        // A link made by name: only the network this computer is on.
        Assert.Equal(253, NoctisNearbySearch.Addresses(new[] { "https://studio-pc.lan:4747" }, new[] { "192.168.0.7" }).Count());
        Assert.Empty(NoctisNearbySearch.Addresses(new[] { "https://studio-pc.lan:4747" }));
    }

    // ── The basics ───────────────────────────────────────────────────────

    [Fact]
    public async Task DifferentMusicFolders_FavouritesRatingsAndPlaylists_TravelBothWays()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        Assert.NotEqual(_a.Song("One").Id, _b.Song("One").Id); // different paths: different ids
        await _a.EditAsync("One", t => t.IsFavorite = true);
        await _a.EditAsync("Two", t => t.Rating = 4);
        var mix = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id, _a.Song("Two").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(mix);
        var link = await LinkedAsync();

        var first = await link.SyncNowAsync(ct);

        Assert.Equal(2, first.Paired);
        Assert.True(_b.Song("One").IsFavorite);
        Assert.Equal(4, _b.Song("Two").Rating);
        var onB = await _b.PlaylistAsync(mix.Id);
        Assert.NotNull(onB);
        Assert.Equal("Mix", onB.Name);
        Assert.Equal(new[] { _b.Song("One").Id, _b.Song("Two").Id }, onB.TrackIds);

        // And back: B's own edits reach A, in A's ids.
        await Tick();
        await _b.EditAsync("One", t => t.IsFavorite = false);
        await _b.EditAsync("Two", t => t.Rating = 2);
        var made = new Playlist { Name = "Made on B", TrackIds = { _b.Song("Two").Id }, ModifiedAt = DateTime.UtcNow };
        await _b.SavePlaylistAsync(made);
        await link.SyncNowAsync(ct);

        Assert.False(_a.Song("One").IsFavorite);
        Assert.Equal(2, _a.Song("Two").Rating);
        var onA = await _a.PlaylistAsync(made.Id);
        Assert.NotNull(onA);
        Assert.Equal(new[] { _a.Song("Two").Id }, onA.TrackIds);
    }

    [Fact]
    public async Task ASecondSync_WithNothingNew_ChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        await _a.EditAsync("One", t => t.IsFavorite = true);
        await _b.EditAsync("Two", t => t.Rating = 3);
        await _a.SavePlaylistAsync(new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow });
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        await Task.Delay(300); // the library saves' own background records settle
        await link.SyncNowAsync(ct);
        await Task.Delay(300);

        var third = await link.SyncNowAsync(ct);

        Assert.Equal(0, third.Received);
        Assert.Equal(0, third.Sent);
        Assert.True(_b.Song("One").IsFavorite);
        Assert.Equal(3, _a.Song("Two").Rating);
    }

    // ── Conflicts ────────────────────────────────────────────────────────

    [Fact]
    public async Task FirstPairing_Merges_NothingIsUnfavouritedOrLost()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("One", t => { t.IsFavorite = true; t.PlayCount = 3; });
        await Tick();
        // B's copy was edited later, without a favourite: by "newest wins" alone A would lose it.
        await _b.EditAsync("One", t => { t.Rating = 5; t.PlayCount = 7; });
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        foreach (var t in new[] { _a.Song("One"), _b.Song("One") })
        {
            Assert.True(t.IsFavorite);
            Assert.Equal(5, t.Rating);
            Assert.Equal(7, t.PlayCount);
        }
    }

    [Fact]
    public async Task AfterPairing_TheNewestChangeWins_OnEitherSide()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);

        // Both computers change the same song between syncs (one was off): the later change wins.
        await Tick();
        await _b.EditAsync("One", t => t.Rating = 2);
        await Tick();
        await _a.EditAsync("One", t => t.Rating = 5);
        await link.SyncNowAsync(ct);
        Assert.Equal(5, _a.Song("One").Rating);
        Assert.Equal(5, _b.Song("One").Rating);

        await Tick();
        await _a.EditAsync("One", t => t.Rating = 1);
        await Tick();
        await _b.EditAsync("One", t => t.Rating = 4);
        await link.SyncNowAsync(ct);
        Assert.Equal(4, _a.Song("One").Rating);
        Assert.Equal(4, _b.Song("One").Rating);
    }

    [Fact]
    public async Task AChangeFromTheOtherComputer_IsAppliedAsOne_TheLedgerKeepsItsStamp()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        var edited = new TaskCompletionSource();
        _a.Recorder.Next = edited;
        await _a.EditAsync("One", t => t.Rating = 2);
        await edited.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); // the edit's background record is done
        await Tick();
        var stamp = DateTime.UtcNow;
        var theirs = new TrackSyncState(Favorite: true, Rating: 5, Disliked: true, PlayCount: 3, LastPlayed: stamp.AddHours(-1), FavoritedAt: stamp);
        var id = _a.Song("One").Id.ToString("N");
        // The library save's background ledger record runs at the worst moment it can: the
        // favourite's notice, right after the save, waits for it.
        var recorded = new TaskCompletionSource();
        _a.Recorder.Next = recorded;
        _a.Library.FavoritesChanged += (_, _) => recorded.Task.Wait(TimeSpan.FromSeconds(10), ct);

        await _a.Ledger.MergeAsync(new[] { new SyncItem(SyncKinds.Track, id, SyncJson.Serialize(theirs), stamp, "desktop-b-test", 0) }, _a.Adapter, ct);
        await recorded.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var song = _a.Song("One");
        Assert.Equal((true, 5, true, 3), (song.IsFavorite, song.Rating, song.IsDisliked, song.PlayCount));
        // Not a change of this computer's (a half-applied one, the old rating, newer than theirs,
        // went back to the other computer on the next sync): their state under their stamp.
        var row = (await _a.Ledger.LocalItemsAsync(ct)).Single(i => i.Kind == SyncKinds.Track && i.Id == id);
        Assert.Equal(SyncJson.Serialize(theirs), row.Payload);
        Assert.Equal(stamp, row.UpdatedUtc);
        Assert.Equal("desktop-b-test", row.Device);
    }

    [Fact]
    public async Task PlayCounts_NeverGoDown()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("One", t => t.PlayCount = 10);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        Assert.Equal(10, _b.Song("One").PlayCount);

        await Tick();
        await _b.EditAsync("One", t => t.PlayCount = 12);
        await link.SyncNowAsync(ct);

        Assert.Equal(12, _a.Song("One").PlayCount);
        Assert.Equal(12, _b.Song("One").PlayCount);
    }

    // ── Play history (Discord 12-02: "plays do not sync between computers") ──

    private static HashSet<Guid> Ids(PlayHistoryService h) => h.Events.Select(e => e.Id!.Value).ToHashSet();

    [Fact]
    public async Task Plays_ReachTheOtherComputer_BothWays_InItsSongIds()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        await _a.PlayAsync("One", DateTime.UtcNow.AddHours(-3));
        await _a.PlayAsync("One", DateTime.UtcNow.AddHours(-2));
        await _b.PlayAsync("Two", DateTime.UtcNow.AddHours(-1));
        var link = await LinkedAsync();

        var first = await link.SyncNowAsync(ct);

        foreach (var pc in new[] { _a, _b })
        {
            Assert.Equal(3, pc.History.Events.Count);
            Assert.Equal(2, pc.History.Events.Count(e => e.TrackId == pc.Song("One").Id));
            Assert.Single(pc.History.Events, e => e.TrackId == pc.Song("Two").Id);
            // Oldest first, as every reader of the log expects.
            Assert.Equal(pc.History.Events.OrderBy(e => e.PlayedAtUtc).Select(e => e.Id), pc.History.Events.Select(e => e.Id));
        }
        Assert.Equal(Ids(_a.History), Ids(_b.History));
        // Each play keeps the computer that logged it: here null (this computer), there its id.
        Assert.All(_a.History.Events.Where(e => e.TrackId == _a.Song("One").Id), e => Assert.Null(e.Device));
        Assert.Equal("desktop-b-test", _a.History.Events.Single(e => e.TrackId == _a.Song("Two").Id).Device);
        Assert.All(_b.History.Events.Where(e => e.TrackId == _b.Song("One").Id), e => Assert.Equal("desktop-a-test", e.Device));
        Assert.Null(_b.History.Events.Single(e => e.TrackId == _b.Song("Two").Id).Device);
        Assert.Equal("PC B", _a.History.DeviceNames["desktop-b-test"]);
        Assert.Equal("PC A", _b.History.DeviceNames["desktop-a-test"]);
        Assert.Equal(2, first.Plays);
        Assert.Equal(1, first.PlaysSent);
    }

    [Fact]
    public async Task Plays_SyncedAgainAndAgain_AreNeverDoubled_NorAreTheSongsCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        await Tick();
        await _a.PlayAsync("One");
        await _a.PlayAsync("One");
        await link.SyncNowAsync(ct);
        await Task.Delay(300); // the library saves' own background records settle
        await link.SyncNowAsync(ct);
        await Task.Delay(300);

        var third = await link.SyncNowAsync(ct);

        Assert.Equal((0, 0), (third.Plays, third.PlaysSent));
        Assert.Equal(2, _a.History.Events.Count);
        Assert.Equal(2, _b.History.Events.Count);
        // The arriving plays do not count again: the count came with the song's state.
        Assert.Equal(2, _a.Song("One").PlayCount);
        Assert.Equal(2, _b.Song("One").PlayCount);
    }

    [Fact]
    public async Task Plays_OnBothComputersBetweenSyncs_EndUpTheSame_InTimeOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        var link = await LinkedAsync();
        var now = DateTime.UtcNow;
        await _b.PlayAsync("Two", now.AddDays(-2));
        await _a.PlayAsync("One", now.AddDays(-3));
        await link.SyncNowAsync(ct);
        // An offline evening on each, the other one's plays in between.
        await _a.PlayAsync("Two", now.AddHours(-5));
        await _b.PlayAsync("One", now.AddHours(-6));
        await _a.PlayAsync("One", now.AddHours(-4));
        await _b.PlayAsync("Two", now.AddDays(-1));
        await link.SyncNowAsync(ct);

        Assert.Equal(6, _a.History.Events.Count);
        Assert.Equal(Ids(_a.History), Ids(_b.History));
        Assert.Equal(_a.History.Events.Select(e => (e.Id, e.PlayedAtUtc)), _b.History.Events.Select(e => (e.Id, e.PlayedAtUtc)));
        Assert.Equal(_a.History.Events.OrderBy(e => e.PlayedAtUtc).Select(e => e.Id), _a.History.Events.Select(e => e.Id));
    }

    /// <summary>
    /// 12-13: a song played on both computers between two syncs counts both plays. Each computer
    /// counts its own play, and a play that arrives from the other computer counts once where it
    /// lands (it was new to that log), so the merge ends with both plays in the log and in the
    /// count (5 + 1 + 1 = 7), on both computers, however many syncs follow. Before, the song's
    /// state was last-writer-wins and an arriving play was not counted: 7 logged, count 6 on one.
    /// </summary>
    [Fact]
    public async Task ASongPlayedOnBothComputers_BetweenTwoSyncs_CountsBothPlays()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        for (var i = 5; i >= 1; i--) await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));
        await link.SyncNowAsync(ct);
        await Task.Delay(300);
        await link.SyncNowAsync(ct);
        foreach (var pc in new[] { _a, _b })
            Assert.Equal((5, 5), (pc.History.Events.Count, pc.Song("One").PlayCount));

        await Tick();
        await _a.PlayAsync("One");
        await Tick();
        await _b.PlayAsync("One");
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }

        foreach (var pc in new[] { _a, _b })
            Assert.Equal((7, 7), (pc.History.Events.Count, pc.Song("One").PlayCount));
    }

    /// <summary>
    /// Plays on both computers between each of three syncs: after every sync both computers hold
    /// the same log and a count equal to it.
    /// </summary>
    [Fact]
    public async Task PlaysOnBothComputers_BetweenEachOfThreeSyncs_BothCountEveryPlay_AfterEachSync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        var link = await LinkedAsync();
        var expected = 0;
        for (var round = 1; round <= 3; round++)
        {
            await Tick();
            await _a.PlayAsync("One");
            await Tick();
            await _b.PlayAsync("One");
            await _b.PlayAsync("Two");
            if (round == 2) await _a.PlayAsync("One");
            expected += round == 2 ? 3 : 2;
            await link.SyncNowAsync(ct);
            await Task.Delay(300);

            foreach (var pc in new[] { _a, _b })
            {
                Assert.Equal(expected, pc.History.Events.Count(e => e.TrackId == pc.Song("One").Id));
                Assert.Equal(expected, pc.Song("One").PlayCount);
                Assert.Equal(round, pc.Song("Two").PlayCount);
            }
            Assert.Equal(Ids(_a.History), Ids(_b.History));
        }
        // A sync with nothing new changes nothing.
        var again = await link.SyncNowAsync(ct);
        Assert.Equal((0, 0), (again.Plays, again.PlaysSent));
        foreach (var pc in new[] { _a, _b })
            Assert.Equal(expected, pc.Song("One").PlayCount);
    }

    /// <summary>
    /// A count imported on one computer (Last.fm / a play count import: no plays in the log) is a
    /// base the other computer takes once (the higher count wins), and the plays logged on either
    /// computer after it add to it on both: 40 imported + 1 + 2 = 43.
    /// </summary>
    [Fact]
    public async Task AnImportedCount_PlusPlaysOnBothComputers_IsTheBaseOnceAndEveryPlay()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await _a.EditAsync("One", t => t.PlayCount = 40); // what PlayCountImportMatcher.Apply does
        await link.SyncNowAsync(ct);
        await Task.Delay(300);
        Assert.Equal(40, _b.Song("One").PlayCount);

        await Tick();
        await _a.PlayAsync("One");
        await Tick();
        await _b.PlayAsync("One");
        await _b.PlayAsync("One");
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }

        foreach (var pc in new[] { _a, _b })
            Assert.Equal((3, 43), (pc.History.Events.Count, pc.Song("One").PlayCount));
    }

    /// <summary>
    /// 12-13: a play count import on A while B's plays had not synced yet. The service's total
    /// already holds B's plays (B scrobbled them), so when they arrived at A and counted there too
    /// the song ended 3 plays over on both computers (the higher count wins). Now the result is the
    /// same whenever the import ran: before the sync, after it, or on both computers; and plays
    /// after the import count on both. 2 plays on A, 3 on B, 4 more elsewhere: the service says 9.
    /// </summary>
    [Theory]
    [InlineData("before", PlayCountImportMode.KeepHigher)]
    [InlineData("after", PlayCountImportMode.KeepHigher)]
    [InlineData("both", PlayCountImportMode.KeepHigher)]
    [InlineData("before", PlayCountImportMode.Replace)]
    [InlineData("both", PlayCountImportMode.Replace)]
    public async Task APlayCountImport_BeforeOrAfterTheOtherComputersPlaysSynced_CountsThemOnce(string when, PlayCountImportMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-50));
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-40));
        for (var i = 3; i >= 1; i--) await _b.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));

        if (when == "after")
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }
        await _a.ImportAsync("One", 9, mode);
        if (when == "both") await _b.ImportAsync("One", 9, mode);
        Assert.Equal(9, _a.Song("One").PlayCount);
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }
        foreach (var pc in new[] { _a, _b })
            Assert.Equal((5, 9), (pc.History.Events.Count, pc.Song("One").PlayCount));

        // Plays after the import, on either computer, count on both.
        await Tick();
        await _a.PlayAsync("One");
        await Tick();
        await _b.PlayAsync("One");
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }
        foreach (var pc in new[] { _a, _b })
            Assert.Equal((7, 11), (pc.History.Events.Count, pc.Song("One").PlayCount));
    }

    /// <summary>An import whose total is below what Noctis counted (plays not scrobbled) leaves the
    /// count and takes nothing in: B's plays arriving later count as before (2 + 3 = 5).</summary>
    [Fact]
    public async Task APlayCountImport_BelowNoctissOwnCount_LeavesTheOtherComputersPlaysCounting()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-50));
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-40));
        for (var i = 3; i >= 1; i--) await _b.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));
        await _a.ImportAsync("One", 1);
        Assert.Equal(2, _a.Song("One").PlayCount);
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }
        foreach (var pc in new[] { _a, _b })
            Assert.Equal((5, 5), (pc.History.Events.Count, pc.Song("One").PlayCount));
    }

    /// <summary>
    /// A removal on one computer crossing new plays on both: the removed play is gone from both
    /// logs and counts, each new play counts once on both (5 - 1 + 1 + 1 = 6).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalCrossingPlaysOnBothComputers_EndsWithTheCountOfThePlaysLogged(bool removeOnA)
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        for (var i = 5; i >= 1; i--) await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));
        await link.SyncNowAsync(ct);
        await Task.Delay(300);

        var remover = removeOnA ? _a : _b;
        await Tick();
        var removedId = remover.History.Events[1].Id!.Value;
        await remover.RemovePlaysAsync(removedId);
        await Tick();
        await _a.PlayAsync("One");
        await Tick();
        await _b.PlayAsync("One");
        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300);
        }

        foreach (var pc in new[] { _a, _b })
        {
            Assert.Equal((6, 6), (pc.History.Events.Count, pc.Song("One").PlayCount));
            Assert.DoesNotContain(pc.History.Events, e => e.Id == removedId);
        }
        Assert.Equal(Ids(_a.History), Ids(_b.History));
    }

    [Fact]
    public async Task APlayRemovedOnOneComputer_GoesOnTheOther_AndNeverComesBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-30));
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10));
        await link.SyncNowAsync(ct);
        Assert.Equal(2, _b.Song("One").PlayCount);
        await Task.Delay(300);

        // Removed on B (it got the plays from A): gone from A too, one off the count on both.
        var latest = _b.History.Events[^1];
        await Tick();
        await _b.RemovePlaysAsync(latest.Id!.Value);
        await link.SyncNowAsync(ct);
        await Task.Delay(300);
        await link.SyncNowAsync(ct);

        foreach (var pc in new[] { _a, _b })
        {
            Assert.Single(pc.History.Events);
            Assert.DoesNotContain(pc.History.Events, e => e.Id == latest.Id);
            Assert.Equal(1, pc.Song("One").PlayCount);
            Assert.Equal(pc.History.Events[0].PlayedAtUtc, pc.Song("One").LastPlayed!.Value, TimeSpan.FromSeconds(1));
        }

        // Removed on A (the computer B signs in to): gone from B.
        var other = _a.History.Events[0].Id!.Value;
        await _a.RemovePlaysAsync(other);
        await link.SyncNowAsync(ct);
        Assert.Empty(_a.History.Events);
        Assert.Empty(_b.History.Events);
        Assert.Equal(0, _b.Song("One").PlayCount);
        Assert.Equal(0, _a.Song("One").PlayCount);
        // The removals are remembered on both: a later sync sends nothing back.
        var again = await link.SyncNowAsync(ct);
        Assert.Equal((0, 0), (again.Plays, again.PlaysSent));
        Assert.Equal(2, _b.History.RemovedPlays.Count);
        Assert.Equal(2, _a.History.RemovedPlays.Count);
    }

    [Fact]
    public async Task APhonesPlay_SentToOneComputer_ReachesTheOther_AsThePhones()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        // The phone signed in to A reports a play (scrobble with its device key).
        await _a.Adapter.ScrobbleAsync(_a.Song("One").Id, DateTime.UtcNow.AddMinutes(-20), false, "phone-s23-0001", "Galaxy S23");
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        Assert.Equal("phone-s23-0001", Assert.Single(_a.History.Events).Device);
        var there = Assert.Single(_b.History.Events);
        Assert.Equal("phone-s23-0001", there.Device);
        Assert.Equal(_b.Song("One").Id, there.TrackId);
        Assert.Equal("Galaxy S23", _b.History.DeviceNames["phone-s23-0001"]);
    }

    /// <summary>
    /// Lead review 12-05: a removal on one computer and a new play on the other, between two syncs.
    /// The song's count is "higher wins" in the state merge, so the removal's one-off must already
    /// be in both computers' state when that merge runs, or the higher count (with the removed
    /// play still in it) comes back on both: count 6 beside 5 logged plays.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]      // removed on A (the computer B signs in to), played on B
    [InlineData(false, 0)]     // removed on B, played on A
    [InlineData(true, 1500)]   // the same, with the library save's background ledger record late
    [InlineData(false, 1500)]
    public async Task ARemovalAndANewPlay_Crossing_EndWithTheSameCount_AsThePlaysLogged(bool removeOnA, int lateRecordMs)
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        for (var i = 5; i >= 1; i--) await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));
        await link.SyncNowAsync(ct);
        await Task.Delay(300); // the library saves' own background records settle
        await link.SyncNowAsync(ct);
        foreach (var pc in new[] { _a, _b })
            Assert.Equal((5, 5), (pc.History.Events.Count, pc.Song("One").PlayCount));

        var (remover, player) = removeOnA ? (_a, _b) : (_b, _a);
        _a.Recorder.DelayMs = _b.Recorder.DelayMs = lateRecordMs;
        await Tick();
        await remover.RemovePlaysAsync(remover.History.Events[2].Id!.Value);
        await Tick();
        await player.PlayAsync("One");
        Assert.Equal(4, remover.Song("One").PlayCount);
        Assert.Equal(6, player.Song("One").PlayCount);

        for (var round = 0; round < 3; round++)
        {
            await link.SyncNowAsync(ct);
            await Task.Delay(300 + 2 * lateRecordMs);
        }

        foreach (var pc in new[] { _a, _b })
        {
            Assert.Equal(5, pc.History.Events.Count);
            Assert.Equal(5, pc.Song("One").PlayCount);
        }
        Assert.Equal(Ids(_a.History), Ids(_b.History));
    }

    /// <summary>
    /// The same crossing with a phone as the other side: removed on the computer, played on the
    /// phone before its next sync. A phone sends its plays as scrobbles (each counted once here)
    /// and its songs' state with play count 0 (NoctisAccountService.PushTrackStatesAsync), so the
    /// computer's count follows its log: 5 plays, count 5.
    /// </summary>
    [Fact]
    public async Task ARemovalHere_AndAPhonePlay_Crossing_EndWithTheCountOfThePlaysLogged()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        _a.Settings.SyncEnabled = true;
        for (var i = 5; i >= 1; i--) await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-10 * i));
        var song = _a.Song("One");
        await _a.RemovePlaysAsync(_a.History.Events[2].Id!.Value);
        Assert.Equal(4, song.PlayCount);
        await Tick();

        // The phone's sync: its play (scrobble), then its state of the song, newer, count 0.
        await _a.Adapter.ScrobbleAsync(song.Id, DateTime.UtcNow.AddMinutes(-1), false, "phone-s23-0001", "Galaxy S23");
        var phoneState = new TrackSyncState(Favorite: true, Rating: 0, Disliked: false, PlayCount: 0, LastPlayed: null, FavoritedAt: DateTime.UtcNow);
        await _a.Ledger.PushAsync("phone-s23-0001", "Galaxy S23",
            new[] { new SyncItem(SyncKinds.Track, song.Id.ToString("N"), SyncJson.Serialize(phoneState), DateTime.UtcNow, "phone-s23-0001", 0) }, _a.Adapter, ct);

        Assert.True(song.IsFavorite); // the phone's state was applied
        Assert.Equal(5, _a.History.Events.Count);
        Assert.Equal(5, song.PlayCount);
    }

    /// <summary>
    /// A play started from a playlist carries PlaylistId / PlaylistName (Statistics › Top
    /// Playlists): the name travels as it is, and the id becomes the other computer's playlist of
    /// that name (playlists paired by name).
    /// </summary>
    [Fact]
    public async Task APlaysPlaylist_TravelsInTheOtherComputersId()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var onA = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        var onB = new Playlist { Name = "Mix", TrackIds = { _b.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(onA);
        await _b.SavePlaylistAsync(onB);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct); // pairs the two "Mix" playlists by name
        Assert.Equal(onB.Id.ToString("N"), link.Account!.PlaylistLinks[onA.Id.ToString("N")]);

        // The play's own members since the branches were merged (they were hand-added JSON here).
        static void FromPlaylist(PlayHistoryService h, Playlist p)
        {
            h.Events[^1].PlaylistId = p.Id;
            h.Events[^1].PlaylistName = p.Name;
        }
        await _a.PlayAsync("One", DateTime.UtcNow.AddMinutes(-2));
        FromPlaylist(_a.History, onA);
        await _b.PlayAsync("One", DateTime.UtcNow.AddMinutes(-1));
        FromPlaylist(_b.History, onB);

        await link.SyncNowAsync(ct);

        foreach (var (pc, mine) in new[] { (_a, onA), (_b, onB) })
        {
            Assert.Equal(2, pc.History.Events.Count);
            Assert.All(pc.History.Events, e =>
            {
                Assert.Equal(mine.Id, e.PlaylistId);
                Assert.Equal("Mix", e.PlaylistName);
            });
        }
    }

    [Fact]
    public async Task APlayOfASongOnlyOneComputerHas_StillTravels_WithItsTitle()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Only On A");
        await _b.AddSongsAsync("One");
        await _a.PlayAsync("Only On A");
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        var play = Assert.Single(_b.History.Events);
        Assert.Equal("Only On A", play.Title);
        Assert.Equal(_a.Song("Only On A").Id, play.TrackId); // no song here to point at

        // B gets the file later: the play moves to B's song on the next sync.
        await _b.AddSongsAsync("Only On A");
        await link.SyncNowAsync(ct);
        Assert.Equal(_b.Song("Only On A").Id, Assert.Single(_b.History.Events).TrackId);
    }

    // ── Songs only one computer has ──────────────────────────────────────

    [Fact]
    public async Task ASongOnlyOneComputerHas_KeepsItsPlaceInPlaylists_OnBothComputers()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Only On A");
        await _b.AddSongsAsync("One", "Only On B");
        var aOnly = _a.Song("Only On A").Id;
        var mix = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id, aOnly }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(mix);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);

        var onB = (await _b.PlaylistAsync(mix.Id))!;
        Assert.Equal(new[] { _b.Song("One").Id, aOnly }, onB.TrackIds); // A's song stays, under A's id

        await Tick();
        onB.TrackIds.Add(_b.Song("Only On B").Id);
        onB.ModifiedAt = DateTime.UtcNow;
        await _b.SavePlaylistAsync(onB);
        await link.SyncNowAsync(ct);

        var onA = (await _a.PlaylistAsync(mix.Id))!;
        Assert.Equal(new[] { _a.Song("One").Id, aOnly, _b.Song("Only On B").Id }, onA.TrackIds);
    }

    [Fact]
    public async Task ASongBAddsLater_PairsOnTheNextSync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Later");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("Later", t => t.IsFavorite = true);
        var link = await LinkedAsync();
        Assert.Equal(1, (await link.SyncNowAsync(ct)).Paired);

        await _b.AddSongsAsync("Later");
        Assert.Equal(2, (await link.SyncNowAsync(ct)).Paired);

        Assert.True(_b.Song("Later").IsFavorite);
    }

    // ── The same playlists on both computers before linking ──────────────

    [Fact]
    public async Task APlaylistBothComputersHave_UnderOneName_BecomesOnePlaylist_NotTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two", "Three");
        await _b.AddSongsAsync("One", "Two", "Three");
        // Made on each computer by hand (or imported from the same file): two different ids.
        var onA = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id, _a.Song("Two").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(onA);
        await Tick();
        var onB = new Playlist { Name = "mix ", TrackIds = { _b.Song("One").Id, _b.Song("Three").Id }, ModifiedAt = DateTime.UtcNow };
        await _b.SavePlaylistAsync(onB);
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        // One playlist each, holding every song either had (nothing is lost by linking).
        var allA = await _a.Persistence.LoadPlaylistsAsync();
        var allB = await _b.Persistence.LoadPlaylistsAsync();
        Assert.Single(allA);
        Assert.Single(allB);
        Assert.Equal(onA.Id, allA[0].Id);
        Assert.Equal(onB.Id, allB[0].Id);
        Assert.Equal(new[] { "One", "Three", "Two" }, allA[0].TrackIds.Select(id => _a.Library.GetTrackById(id)!.Title).OrderBy(t => t));
        Assert.Equal(new[] { "One", "Three", "Two" }, allB[0].TrackIds.Select(id => _b.Library.GetTrackById(id)!.Title).OrderBy(t => t));

        // From then on it is one playlist: an edit on A changes B's existing one, and back.
        await Tick();
        var edit = (await _a.PlaylistAsync(onA.Id))!;
        edit.TrackIds.Remove(_a.Song("Two").Id);
        edit.ModifiedAt = DateTime.UtcNow;
        await _a.SavePlaylistAsync(edit);
        await link.SyncNowAsync(ct);
        allB = await _b.Persistence.LoadPlaylistsAsync();
        Assert.Single(allB);
        Assert.DoesNotContain(_b.Song("Two").Id, allB[0].TrackIds);

        await Tick();
        var back = (await _b.PlaylistAsync(onB.Id))!;
        back.Name = "Mix 2";
        back.ModifiedAt = DateTime.UtcNow;
        await _b.SavePlaylistAsync(back);
        await link.SyncNowAsync(ct);
        allA = await _a.Persistence.LoadPlaylistsAsync();
        Assert.Single(allA);
        Assert.Equal("Mix 2", allA[0].Name);

        // A delete follows the pair too.
        await Tick();
        await _a.DeletePlaylistAsync(onA.Id);
        await link.SyncNowAsync(ct);
        Assert.Empty(await _b.Persistence.LoadPlaylistsAsync());
    }

    [Fact]
    public async Task TheSamePlaylistId_OnBothComputers_AtTheFirstSync_TheNewerEditWins()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        // A copied data folder: one id on both computers; B's copy was edited later.
        var id = Guid.NewGuid();
        await _a.SavePlaylistAsync(new Playlist { Id = id, Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow.AddDays(-2) });
        await _b.SavePlaylistAsync(new Playlist { Id = id, Name = "Mix", TrackIds = { _b.Song("One").Id, _b.Song("Two").Id }, ModifiedAt = DateTime.UtcNow.AddDays(-1) });
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        Assert.Equal(new[] { _b.Song("One").Id, _b.Song("Two").Id }, (await _b.PlaylistAsync(id))!.TrackIds);
        Assert.Equal(new[] { _a.Song("One").Id, _a.Song("Two").Id }, (await _a.PlaylistAsync(id))!.TrackIds);
    }

    // ── Deletes ──────────────────────────────────────────────────────────

    [Fact]
    public async Task APlaylistDeletedOnOneComputer_IsDeletedOnTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var fromA = new Playlist { Name = "From A", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        var fromB = new Playlist { Name = "From B", TrackIds = { _b.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(fromA);
        await _b.SavePlaylistAsync(fromB);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        Assert.NotNull(await _a.PlaylistAsync(fromB.Id));
        Assert.NotNull(await _b.PlaylistAsync(fromA.Id));

        await Tick();
        await _a.DeletePlaylistAsync(fromA.Id);
        await _b.DeletePlaylistAsync(fromB.Id);
        await link.SyncNowAsync(ct);

        Assert.Null(await _b.PlaylistAsync(fromA.Id));
        Assert.Null(await _a.PlaylistAsync(fromB.Id));
    }

    [Fact]
    public async Task AnEmptyPlaylistList_OnThisComputer_DeletesNothingOnTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var mix = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(mix);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        Assert.NotNull(await _b.PlaylistAsync(mix.Id));

        // playlists.json emptied on B (a damaged or replaced file reads as no playlists).
        await Tick();
        await _b.Persistence.SavePlaylistsAsync(new List<Playlist>());
        await link.SyncNowAsync(ct);

        Assert.NotNull(await _a.PlaylistAsync(mix.Id));
    }

    // ── Custom playlist covers (Discord 11-26: they reached phones, never the other computer) ──

    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
    private static readonly byte[] Png2 = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 8, 9 };
    private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6 };

    /// <summary>The playlist's cover set in this computer's window (playlist_covers/&lt;id&gt;.ext, as
    /// the Edit Playlist dialog writes it), or removed (null), with the edit's new ModifiedAt.</summary>
    private static async Task SetCoverAsync(Pc pc, Guid playlistId, byte[]? picture, string ext = ".png")
    {
        var playlist = (await pc.PlaylistAsync(playlistId))!;
        var dir = PlaylistCovers.CoversDirectory(pc.Persistence.DataDirectory);
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, $"{playlistId}*")) File.Delete(old);
        playlist.CoverArtPath = null;
        if (picture is not null)
        {
            playlist.CoverArtPath = Path.Combine(dir, playlistId + ext);
            await File.WriteAllBytesAsync(playlist.CoverArtPath, picture);
        }
        playlist.ModifiedAt = DateTime.UtcNow;
        await pc.SavePlaylistAsync(playlist);
    }

    private static async Task<string?> CoverAsync(Pc pc, Guid playlistId)
    {
        var playlist = await pc.PlaylistAsync(playlistId);
        Assert.NotNull(playlist);
        var cover = PlaylistCovers.CoverOf(playlist.CoverArtPath);
        // Each computer's own file, under its own data folder.
        if (cover is { Length: > 0 }) Assert.StartsWith(pc.Persistence.DataDirectory, playlist.CoverArtPath!);
        return cover;
    }

    [Fact]
    public async Task ACustomCover_SetChangedAndRemoved_ReachesTheOtherComputer_BothWays()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var mix = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(mix);
        await SetCoverAsync(_a, mix.Id, Png);
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_b, mix.Id));

        // Changed on A: B's is replaced.
        await Tick();
        await SetCoverAsync(_a, mix.Id, Jpeg, ".jpg");
        await link.SyncNowAsync(ct);
        Assert.Equal(PlaylistCovers.Hash(Jpeg), await CoverAsync(_b, mix.Id));

        // Changed on B: A's is replaced (the picture is sent, not B's path).
        await Tick();
        await SetCoverAsync(_b, mix.Id, Png2);
        await link.SyncNowAsync(ct);
        Assert.Equal(PlaylistCovers.Hash(Png2), await CoverAsync(_a, mix.Id));
        Assert.Equal(PlaylistCovers.Hash(Png2), await CoverAsync(_b, mix.Id));

        // Removed on A: removed on B.
        await Tick();
        await SetCoverAsync(_a, mix.Id, null);
        await link.SyncNowAsync(ct);
        Assert.Equal("", await CoverAsync(_b, mix.Id));

        // And settled: nothing more to send either way.
        await Tick();
        await SetCoverAsync(_b, mix.Id, Png);
        await link.SyncNowAsync(ct);
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_a, mix.Id));
        await Task.Delay(300, ct);
        await link.SyncNowAsync(ct);
        var settled = await link.SyncNowAsync(ct);
        Assert.Equal(0, settled.Received);
        Assert.Equal(0, settled.Sent);
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_a, mix.Id));
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_b, mix.Id));
    }

    [Fact]
    public async Task APlaylistPairedByName_GetsTheOthersCover_AndAnEditOnTheOtherSideKeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var onA = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(onA);
        await SetCoverAsync(_a, onA.Id, Png);
        await Tick();
        // B's own "Mix" (another id), edited later, without a cover.
        var onB = new Playlist { Name = "Mix", TrackIds = { _b.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _b.SavePlaylistAsync(onB);
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_b, onB.Id));
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_a, onA.Id));

        await Tick();
        var rename = (await _b.PlaylistAsync(onB.Id))!;
        rename.Name = "Mix 2";
        rename.ModifiedAt = DateTime.UtcNow;
        await _b.SavePlaylistAsync(rename);
        await link.SyncNowAsync(ct);

        Assert.Equal("Mix 2", (await _a.PlaylistAsync(onA.Id))!.Name);
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_a, onA.Id));
    }

    /// <summary>A cover B could not get (here: not a picture, which the other computer never serves)
    /// is no removal: B's later edit of the playlist leaves A's cover where it is.</summary>
    [Fact]
    public async Task ACoverThatNeverArrived_IsNotRemovedByTheOthersNextEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var mix = new Playlist { Name = "Mix", TrackIds = { _a.Song("One").Id }, ModifiedAt = DateTime.UtcNow };
        await _a.SavePlaylistAsync(mix);
        await SetCoverAsync(_a, mix.Id, Encoding.UTF8.GetBytes("not a picture"));
        var aCover = await CoverAsync(_a, mix.Id);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        Assert.Equal("", await CoverAsync(_b, mix.Id));

        await Tick();
        var rename = (await _b.PlaylistAsync(mix.Id))!;
        rename.Name = "Mix 2";
        rename.ModifiedAt = DateTime.UtcNow;
        await _b.SavePlaylistAsync(rename);
        await link.SyncNowAsync(ct);

        Assert.Equal("Mix 2", (await _a.PlaylistAsync(mix.Id))!.Name);
        Assert.Equal(aCover, await CoverAsync(_a, mix.Id));
    }

    /// <summary>Playlists synced before covers travelled: both ledgers hold the same change (one
    /// stamp), each with its own computer's cover. The cover one computer lacks is filled in.</summary>
    [Fact]
    public async Task PlaylistsSyncedBeforeCoversTravelled_GetTheCoverTheyLack()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var at = DateTime.UtcNow.AddHours(-1);
        var fromA = new Playlist { Name = "Cover on A", ModifiedAt = at };
        var fromB = new Playlist { Name = "Cover on B", ModifiedAt = at };
        foreach (var pc in new[] { _a, _b })
        {
            await pc.SavePlaylistAsync(new Playlist { Id = fromA.Id, Name = fromA.Name, ModifiedAt = at });
            await pc.SavePlaylistAsync(new Playlist { Id = fromB.Id, Name = fromB.Name, ModifiedAt = at });
        }
        await SetCoverAsync(_a, fromA.Id, Png);
        await SetCoverAsync(_b, fromB.Id, Jpeg, ".jpg");
        foreach (var pc in new[] { _a, _b })
        {
            // Back to the old stamp, and both ledgers as the old sync left them: one change (A's), own covers.
            var all = await pc.Persistence.LoadPlaylistsAsync();
            foreach (var p in all) p.ModifiedAt = at;
            await pc.Persistence.SavePlaylistsAsync(all);
            var store = new SyncStore(Path.Combine(pc.Persistence.DataDirectory, "sync", "sync.db"));
            foreach (var p in all)
                store.Upsert(SyncKinds.Playlist, p.Id.ToString("N"), SyncJson.Serialize(PlaylistSyncState.From(p)), at, "desktop-a-test");
        }
        var link = await LinkedAsync();

        await link.SyncNowAsync(ct);

        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_b, fromA.Id));
        Assert.Equal(PlaylistCovers.Hash(Jpeg), await CoverAsync(_a, fromB.Id));
        Assert.Equal(PlaylistCovers.Hash(Png), await CoverAsync(_a, fromA.Id));
        Assert.Equal(PlaylistCovers.Hash(Jpeg), await CoverAsync(_b, fromB.Id));
    }

    // ── Sign-in, offline, sign-out ───────────────────────────────────────

    [Fact]
    public async Task ChangesMadeWhileTheOtherComputerIsOff_ArriveAtTheNextSync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One", "Two");
        await _b.AddSongsAsync("One", "Two");
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);

        await _server.StopAsync();
        await Tick();
        await _b.EditAsync("One", t => t.IsFavorite = true);
        await Assert.ThrowsAsync<NoctisServerException>(() => link.SyncNowAsync(ct));
        await _a.EditAsync("Two", t => t.Rating = 3);

        // A back on the same address.
        _server = new NoctisServer(_a.Adapter, _users, "test", _a.Ledger) { PrivateClientsOnly = true };
        await _server.StartAsync(new Uri(_url).Port, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        await link.SyncNowAsync(ct);

        Assert.True(_a.Song("One").IsFavorite);
        Assert.Equal(3, _b.Song("Two").Rating);
    }

    [Fact]
    public async Task SyncOffOnTheOtherComputer_SaysSo()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        _a.Settings.SyncEnabled = false;
        var link = await LinkedAsync();

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => link.SyncNowAsync(TestContext.Current.CancellationToken));

        Assert.Equal(NoctisErrorKind.SyncDisabled, ex.Kind);
    }

    [Fact]
    public async Task TheLink_SurvivesARestart_IsThisComputersOnly_AndSignOutKeepsTheData()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("One", t => t.IsFavorite = true);
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);

        Assert.True(Link(_b).IsLinked);                              // a restart reads it back
        var keyFile = Directory.GetFiles(Path.Combine(_b.Persistence.DataDirectory, "sync"), "computer-link-*.json").Single();
        Assert.DoesNotContain("nk_", File.ReadAllText(keyFile));    // the key is never stored in clear
        var other = new ComputerLinkService(_b.Library, _b.Persistence, _b.Ledger, _b.Adapter, NoctisHandlers.Sockets, new TestComputer("C"));
        Assert.False(other.IsLinked);                                // another computer on the same data folder

        await link.SignOutAsync(ct);

        Assert.False(link.IsLinked);
        Assert.False(Link(_b).IsLinked);
        Assert.True(_b.Song("One").IsFavorite);
        Assert.Empty(_users.Devices());                              // its key is gone on A
    }

    [Fact]
    public async Task WhileSignedOut_NothingIsRecorded_AndPhoneSyncOffStaysOff()
    {
        await _b.AddSongsAsync("One");
        _ = Link(_b); // created (as the app does at start), not signed in

        await _b.EditAsync("One", t => t.IsFavorite = true);

        Assert.Equal(0, _b.Ledger.CurrentSeq);
        Assert.False(_b.Ledger.IsEnabled);
    }

    [Fact]
    public async Task ALibraryNotLoadedYet_SyncsNothing_AndKeepsThePairs()
    {
        var ct = TestContext.Current.CancellationToken;
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        await link.SyncNowAsync(ct);
        Assert.Single(link.Account!.Links);

        // The app just started: the same data folder, its library not loaded yet.
        var starting = new LibraryService(new MetadataService(), _b.Persistence, new SqliteLibraryIndexService(_b.Persistence),
            new NoctisAccountLibraryTests.NoOpAudit(), syncRecorder: _b.Ledger);
        var early = new ComputerLinkService(starting, _b.Persistence, _b.Ledger, _b.Adapter, NoctisHandlers.Sockets, _b.Protector);

        Assert.Equal(new ComputerLinkResult(0, 0, 0, NoLocalSongs: true), await early.SyncNowAsync(ct));
        Assert.True(early.LastSyncFoundNoSongs);
        Assert.Single(Link(_b).Account!.Links);
    }

    // ── The Settings card ────────────────────────────────────────────────

    /// <summary>Signed in, before the first sync: "Connected to", not "Synced with … · Not synced yet" (11-19).</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsCard_BeforeTheFirstSync_SaysConnected_ThenSynced()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = link };

        vm.RefreshComputerLinkState();
        Assert.True(vm.IsComputerLinked);
        Assert.StartsWith("Connected to ", vm.ComputerLinkStatus);
        Assert.EndsWith(" · Not synced yet", vm.ComputerLinkStatus);
        Assert.DoesNotContain("Synced with", vm.ComputerLinkStatus);

        await vm.SyncComputerLinkNowCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.ComputerLinkError);
        Assert.StartsWith("Synced with ", vm.ComputerLinkStatus);
        Assert.Contains(" · Last synced", vm.ComputerLinkStatus);
    }

    /// <summary>Sync now on a computer with no songs yet (11-19): the sync is skipped on purpose (it
    /// would drop every pair), and the card says why instead of a silent "Not synced yet".</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsCard_SyncNow_WithNoSongsHere_SaysWhyNothingSynced()
    {
        await _a.AddSongsAsync("One");
        var link = await LinkedAsync(); // B has scanned nothing
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = link };

        await vm.SyncComputerLinkNowCommand.ExecuteAsync(null);

        Assert.True(link.LastSyncFoundNoSongs);
        Assert.Null(link.Account!.LastSyncUtc);
        Assert.Equal(string.Empty, vm.ComputerLinkError);
        Assert.Equal("Connected to " + NameOf(link) + " · No songs in this library yet. Add a music folder, then sync.", vm.ComputerLinkStatus);

        // Songs scanned: the next Sync now works and the note goes.
        await _b.AddSongsAsync("One");
        await vm.SyncComputerLinkNowCommand.ExecuteAsync(null);

        Assert.False(link.LastSyncFoundNoSongs);
        Assert.StartsWith("Synced with ", vm.ComputerLinkStatus);
        Assert.Contains(" · Last synced", vm.ComputerLinkStatus);
    }

    private static string NameOf(ComputerLinkService link) =>
        string.IsNullOrWhiteSpace(link.Account!.ServerName) ? link.Account.ServerUrl : link.Account.ServerName;

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsCard_ConnectShowsTheCode_SignInSyncs_SignOutReturnsToTheForm()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        await _a.EditAsync("One", t => t.IsFavorite = true);
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = Link(_b) };
        Assert.True(vm.IsComputerLinkFormVisible);
        // The steps name the other computer's switches as its Settings shows them.
        Assert.Equal("On the other computer, turn on “Noctis on your phone” and “Sync with your phone”, then enter the address shown under Phone app › Connect a phone › Enter manually and your account here.",
            vm.ComputerLinkHelp);

        vm.ComputerLinkAddress = _url;
        vm.ComputerLinkUser = "alice";
        vm.ComputerLinkPassword = "wrong";
        await vm.ConnectComputerLinkCommand.ExecuteAsync(null);
        Assert.True(vm.IsComputerLinkConfirming);
        Assert.False(vm.IsComputerLinkFormVisible);
        await vm.ConfirmComputerLinkCommand.ExecuteAsync(null);
        Assert.False(vm.IsComputerLinked);
        Assert.Equal("The email or password isn't right.", vm.ComputerLinkError);

        vm.ComputerLinkPassword = "correct horse";
        await vm.ConfirmComputerLinkCommand.ExecuteAsync(null);

        Assert.True(vm.IsComputerLinked, vm.ComputerLinkError);
        Assert.Equal(string.Empty, vm.ComputerLinkError);
        Assert.Equal(string.Empty, vm.ComputerLinkPassword);              // not kept after sign-in
        Assert.StartsWith("Synced with ", vm.ComputerLinkStatus);
        Assert.Contains("Last synced", vm.ComputerLinkStatus);
        Assert.True(_b.Song("One").IsFavorite);                           // signing in syncs

        await vm.SignOutComputerLinkCommand.ExecuteAsync(null);
        Assert.False(vm.IsComputerLinked);
        Assert.True(vm.IsComputerLinkFormVisible);
    }

    /// <summary>Discord 12-02: on the computer that signed in to another one, the account card still
    /// offered "Create your account" (no account of its own), as if it synced with nobody.</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task AccountCard_SignedInToAnotherComputer_ShowsThatAccount_NotCreateYourAccount()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = Link(_b) };
        vm.RefreshComputerLinkState();
        Assert.False(vm.HasPrimaryAccount);
        Assert.True(vm.IsCreateAccountVisible);
        Assert.False(vm.IsLinkedAccountVisible);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.ComputerLinkAddress = _url;
        vm.ComputerLinkUser = "alice";
        vm.ComputerLinkPassword = "correct horse";
        await vm.ConnectComputerLinkCommand.ExecuteAsync(null);
        await vm.ConfirmComputerLinkCommand.ExecuteAsync(null);

        Assert.True(vm.IsComputerLinked, vm.ComputerLinkError);
        Assert.False(vm.HasPrimaryAccount);                 // still no account of its own here
        Assert.False(vm.IsCreateAccountVisible);
        Assert.True(vm.IsLinkedAccountVisible);
        Assert.Contains(nameof(vm.IsCreateAccountVisible), changed);
        Assert.Equal("Signed in as alice", vm.ComputerLinkAccountTitle);
        Assert.Equal($"Your account is on {NameOf(vm.ComputerLink!)}, and this computer syncs with it.", vm.ComputerLinkAccountHelp);
        Assert.StartsWith("Synced with ", vm.ComputerLinkStatus);

        await vm.SignOutComputerLinkCommand.ExecuteAsync(null);
        Assert.True(vm.IsCreateAccountVisible);
        Assert.False(vm.IsLinkedAccountVisible);
        Assert.Equal(string.Empty, vm.ComputerLinkAccountTitle);
    }

    /// <summary>Discord 12-02: "very weirdly worded". Each failure says what to check, in plain words.</summary>
    [Fact]
    public void SettingsCard_ErrorTexts_ArePlain()
    {
        static string Text(NoctisErrorKind kind) => Noctis.ViewModels.SettingsViewModel.ComputerLinkErrorText(new NoctisServerException(kind, "english client text"));

        Assert.Equal("The other computer didn't answer. On that computer: is Noctis open? Is “Noctis on your phone” turned on? Are both computers on the same network?",
            Text(NoctisErrorKind.Unreachable));
        foreach (var kind in new[] { NoctisErrorKind.UnknownHost, NoctisErrorKind.NotNoctis, NoctisErrorKind.InvalidAddress })
            Assert.Equal("That address doesn't lead to Noctis on the other computer. Enter the address shown there under Phone app › Connect a phone › Enter manually.", Text(kind));
        Assert.Equal("The other computer's security code changed. Sign out here, then sign in again and compare the new code.",
            Text(NoctisErrorKind.CertificateChanged));
        Assert.DoesNotContain("english client text", Text(NoctisErrorKind.CertificateChanged));
    }

    /// <summary>Owner 12-12: the card's red text leaves on its own after three seconds, and a
    /// refresh of the card does not bring the same failure back.</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsCard_TheRedText_LeavesOnItsOwn_AndIsNotSaidTwice()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = link };
        Assert.Equal(TimeSpan.FromSeconds(3), vm.ComputerLinkErrorHold);
        vm.ComputerLinkErrorHold = TimeSpan.FromMilliseconds(80);

        _a.Settings.SyncEnabled = false;
        await vm.SyncComputerLinkNowCommand.ExecuteAsync(null);
        Assert.NotEqual(string.Empty, vm.ComputerLinkError);

        for (var i = 0; i < 100 && vm.ComputerLinkError.Length > 0; i++)
        {
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(string.Empty, vm.ComputerLinkError);

        // The failure is still the last sync's outcome; the card does not say it again.
        Assert.NotNull(link.LastError);
        vm.RefreshComputerLinkState();
        Assert.Equal(string.Empty, vm.ComputerLinkError);

        // A new failure of another kind is said.
        vm.ComputerLinkAddress = "not an address/at all";
        await vm.SignOutComputerLinkCommand.ExecuteAsync(null);
        await vm.ConnectComputerLinkCommand.ExecuteAsync(null);
        Assert.NotEqual(string.Empty, vm.ComputerLinkError);

        // Leaving Settings takes it away at once.
        vm.OnSettingsLeft();
        Assert.Equal(string.Empty, vm.ComputerLinkError);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task SettingsCard_AFailedSync_LeavesTheCard_OnceASyncWorksAgain()
    {
        await _a.AddSongsAsync("One");
        await _b.AddSongsAsync("One");
        var link = await LinkedAsync();
        var vm = new Noctis.ViewModels.SettingsViewModel(_b.Persistence, new FakeLibraryService(), new NoOpPlayHistory()) { ComputerLink = link };

        _a.Settings.SyncEnabled = false;
        await vm.SyncComputerLinkNowCommand.ExecuteAsync(null);
        Assert.NotEqual(string.Empty, vm.ComputerLinkError);
        Assert.NotNull(link.LastError);

        // The next sync (the automatic one: straight on the service) works again.
        _a.Settings.SyncEnabled = true;
        await link.SyncNowAsync(TestContext.Current.CancellationToken);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Null(link.LastError);
        Assert.Equal(string.Empty, vm.ComputerLinkError);
        Assert.True(vm.IsComputerLinked);
    }

    [Fact]
    public void Merge_RulesForAFirstPairing()
    {
        var at1 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var at2 = at1.AddDays(3);
        var theirs = new TrackSyncState(Favorite: false, Rating: 0, Disliked: true, PlayCount: 4, LastPlayed: at2, FavoritedAt: null);
        var mine = new TrackSyncState(Favorite: true, Rating: 3, Disliked: false, PlayCount: 9, LastPlayed: at1, FavoritedAt: at1);

        var merged = ComputerLinkService.Merge(theirs, mine);

        Assert.Equal(new TrackSyncState(true, 3, false, 9, at2, at1), merged);
        Assert.Equal(4, ComputerLinkService.Merge(theirs with { Rating = 4 }, mine).Rating); // both rated: the other computer's
        Assert.Same(mine, ComputerLinkService.Merge(null, mine));
    }
}
