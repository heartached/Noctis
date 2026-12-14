using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Mobile.Services.Account;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.Services.Sync;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The phone's account service end to end against the REAL NoctisServer on loopback Kestrel
/// (plain http, which the client allows for loopback only; TLS pinning has its own HTTPS test).
/// Every test signs in the real way (probe, noctisSignIn, device key in the X-Noctis-Key
/// header) against a ledger paged two items at a time: catalog → NoctisServer tracks with the desktop's ids that survive a rescan, covers,
/// downloads and the playback switch, favorites both ways without echo, playlists both ways,
/// scrobbles, sync-off, a revoked key and sign-out. The phone side is a real LibraryService on
/// a real PersistenceService.
/// </summary>
[Collection("MetadataServiceStatics")]
public partial class NoctisAccountServiceTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "acc-e2e-" + Guid.NewGuid().ToString("N"));
    private ServerUserStore _users = null!;
    private string _apiKey = "";
    private DesktopPersistence _deskPersistence = null!;
    private DesktopLibrary _desk = null!;
    private LibrarySyncService _sync = null!;
    private readonly AppSettings _deskSettings = new() { SyncEnabled = true, SyncDeviceId = "desktop-test", SyncDeviceName = "Test PC" };
    private NoctisServer _server = null!;
    private string _url = "";
    private byte[] _audio = Array.Empty<byte>();
    private byte[] _art = Array.Empty<byte>();
    private readonly List<int> _coverSizes = new();

    private PersistenceService _phonePersistence = null!;
    private LibraryService _phoneLibrary = null!;
    private readonly NoctisStateRecorder _recorder = new();

    private static readonly Guid AlbumA = Guid.NewGuid(), AlbumB = Guid.NewGuid();
    private Track _t1 = null!, _t2 = null!, _t3 = null!;
    private Guid _deskMixId;

    private string AccountDir => Path.Combine(_dir, "phone-nobackup", "account");
    private string OfflineDir => Path.Combine(_dir, "phone-files", "offline");
    private string PhoneMusic => Path.Combine(_dir, "phone-music");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _users = new ServerUserStore(Path.Combine(_dir, "users.db"));
        _users.Create("alice", "correct horse", isAdmin: true);
        _apiKey = _users.RegenerateApiKey("alice");

        _audio = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        var audioPath = Path.Combine(_dir, "song.flac");
        File.WriteAllBytes(audioPath, _audio);
        _art = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
        var artPath = Path.Combine(_dir, "cover.jpg");
        File.WriteAllBytes(artPath, _art);

        _t1 = new Track { Id = Guid.NewGuid(), Title = "Alpha", Artist = "The Xylophones", AlbumArtist = "The Xylophones", Album = "First", AlbumId = AlbumA, FilePath = audioPath, Duration = TimeSpan.FromSeconds(200), TrackNumber = 1, Year = 2001, Genre = "Rock", FileSize = _audio.Length, Bitrate = 900, SampleRate = 44100 };
        _t2 = new Track { Id = Guid.NewGuid(), Title = "Beta", Artist = "The Xylophones feat. Z", AlbumArtist = "The Xylophones", Album = "First", AlbumId = AlbumA, FilePath = audioPath, Duration = TimeSpan.FromSeconds(100), TrackNumber = 2, Year = 2001, Genre = "Rock", FileSize = _audio.Length, Rating = 3 };
        _t3 = new Track { Id = Guid.NewGuid(), Title = "Gamma", Artist = "Yolanda", AlbumArtist = "Yolanda", Album = "Second", AlbumId = AlbumB, FilePath = audioPath, Duration = TimeSpan.FromSeconds(50), TrackNumber = 1, Year = 2010, Genre = "Jazz", FileSize = _audio.Length, IsFavorite = true, PlayCount = 5 };

        _deskPersistence = new DesktopPersistence();
        _deskMixId = Guid.NewGuid();
        _deskPersistence.Playlists.Add(new Playlist { Id = _deskMixId, Name = "Desk mix", TrackIds = { _t1.Id, _t3.Id }, ModifiedAt = DateTime.UtcNow.AddHours(-1) });
        _desk = new DesktopLibrary(new[] { _t1, _t2, _t3 },
            new[]
            {
                new Album { Id = AlbumA, Name = "First", Artist = "The Xylophones", Year = 2001, TrackCount = 2 },
                new Album { Id = AlbumB, Name = "Second", Artist = "Yolanda", Year = 2010, TrackCount = 1 },
            },
            new[] { new Artist { Id = Guid.NewGuid(), Name = "The Xylophones" }, new Artist { Id = Guid.NewGuid(), Name = "Yolanda" } },
            _deskPersistence.Playlists, artPath);
        // Two items per pull page, so every sync walks the "more" loop.
        _sync = new LibrarySyncService(() => _deskSettings, _deskPersistence) { ChangesPageSize = 2 };
        _desk.Sync = _sync;
        _desk.DataDirectory = _deskPersistence.DataDirectory;
        _server = new NoctisServer(_desk, _users, "test", _sync, coverResizer: (_, path, size, _) =>
        {
            lock (_coverSizes) _coverSizes.Add(size);
            return Task.FromResult<string?>(path);
        }) { PrivateClientsOnly = true };
        await _server.StartAsync(0, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        _url = $"http://127.0.0.1:{_server.Port}";

        _phonePersistence = new PersistenceService(Path.Combine(_dir, "phone-files"));
        _phoneLibrary = new LibraryService(new MetadataService(), _phonePersistence, new SqliteLibraryIndexService(_phonePersistence),
            new NoctisAccountLibraryTests.NoOpAudit(), syncRecorder: _recorder);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync();
        _deskPersistence.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>The phone app starting over the same files (first launch or a restart).</summary>
    private NoctisAccountService Restart() =>
        new(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());

    /// <summary>A phone signed in the real way: probe, confirm the fingerprint, noctisSignIn.</summary>
    private async Task<NoctisAccountService> SignedInAsync()
    {
        var svc = Restart();
        var fingerprint = await svc.ProbeFingerprintAsync(_url, TestContext.Current.CancellationToken);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, TestContext.Current.CancellationToken);
        return svc;
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 10_000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("condition never became true");
            await Task.Delay(20);
        }
    }

    private Track Phone(Track desk) => _phoneLibrary.GetTrackById(desk.Id)!;

    private static string RemotePath(Track t) => "noctis-remote://tr-" + t.Id.ToString("N");

    // ── Catalog, covers, rescans ─────────────────────────────────────────

    [Fact]
    public async Task CatalogSync_AddsTheDesktopSongs_WithTheDesktopIds_AndCovers_AndTheySurviveARescan()
    {
        var svc = await SignedInAsync();
        var stages = new List<NoctisSyncStage>();
        svc.SyncProgress += (_, p) => { lock (stages) stages.Add(p.Stage); };

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Songs);
        var remote = _phoneLibrary.Tracks.Where(t => t.SourceType == SourceType.NoctisServer).ToList();
        Assert.Equal(new[] { _t1.Id, _t2.Id, _t3.Id }.OrderBy(g => g), remote.Select(t => t.Id).OrderBy(g => g));
        var p1 = Phone(_t1);
        Assert.Equal(RemotePath(_t1), p1.FilePath);
        Assert.Equal("Alpha", p1.Title);
        Assert.Equal(AlbumA, p1.AlbumId);
        Assert.Equal("The Xylophones", Phone(_t2).AlbumArtist); // from the album list, not the song's own artist
        Assert.Equal("FLAC", p1.Codec);
        Assert.True(p1.IsLossless);
        Assert.Equal(TimeSpan.FromSeconds(200), p1.Duration);
        Assert.Equal(3, Phone(_t2).Rating);
        Assert.True(Phone(_t3).IsFavorite);
        Assert.Equal(5, Phone(_t3).PlayCount);
        Assert.Contains(NoctisSyncStage.Catalog, stages);
        Assert.Contains(NoctisSyncStage.Done, stages);
        Assert.NotNull(svc.Account!.LastSyncUtc);

        // Covers land where the library looks for them; an album without art is skipped.
        Assert.Equal(_art, File.ReadAllBytes(_phonePersistence.GetArtworkPath(AlbumA)));
        Assert.False(File.Exists(_phonePersistence.GetArtworkPath(AlbumB)));
        lock (_coverSizes) Assert.Equal(new[] { 512 }, _coverSizes);
        await Until(() => _phoneLibrary.GetAlbumById(AlbumA)?.ArtworkPath is not null);

        // A phone rescan of its own folder keeps them.
        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, TestContext.Current.CancellationToken);
        Assert.Equal(4, _phoneLibrary.Tracks.Count);
        Assert.Same(p1, Phone(_t1));

        // A second sync with nothing new changes nothing.
        var again = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, again.StateChangesPulled);
        Assert.Equal(0, again.StateChangesPushed);
        Assert.Same(p1, Phone(_t1));
    }

    [Fact]
    public async Task SyncedSongs_JoinRecentlyAdded_WhenTheyReachThePhone_InTheComputersOrder_AndStayPut()
    {
        var ct = TestContext.Current.CancellationToken;
        // The computer added these long ago; the phone's own song came shortly before the sync.
        _t1.DateAdded = _t2.DateAdded = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _t3.DateAdded = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, ct);
        var local = Assert.Single(_phoneLibrary.Tracks);
        local.DateAdded = DateTime.UtcNow.AddMinutes(-5);
        List<Guid> Rail() => MobileLibrary.RecentlyAddedAlbums(_phoneLibrary, 12).Select(a => a.Id).ToList();

        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        // On top of the phone's song, the computer's newer album first.
        Assert.Equal(new[] { AlbumB, AlbumA, local.AlbumId }, Rail());
        Assert.True(Phone(_t1).DateAdded > local.DateAdded);
        var dates = new[] { _t1, _t2, _t3 }.ToDictionary(t => t.Id, t => Phone(t).DateAdded);

        // A sync with nothing new moves nothing.
        await svc.SyncNowAsync(ct);
        Assert.All(dates, d => Assert.Equal(d.Value, _phoneLibrary.GetTrackById(d.Key)!.DateAdded));

        // A song the computer gets later arrives with that sync, whatever its date there.
        var albumC = Guid.NewGuid();
        var t4 = new Track { Id = Guid.NewGuid(), Title = "Delta", Artist = "Zed", AlbumArtist = "Zed", Album = "Third", AlbumId = albumC, FilePath = _t1.FilePath, Duration = TimeSpan.FromSeconds(60), TrackNumber = 1, FileSize = _audio.Length, DateAdded = new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        _desk.Show(_t1, _t2, _t3, t4);
        await svc.SyncNowAsync(ct);
        Assert.Equal(new[] { albumC, AlbumB, AlbumA, local.AlbumId }, Rail());
        Assert.All(dates, d => Assert.Equal(d.Value, _phoneLibrary.GetTrackById(d.Key)!.DateAdded));

        // A phone synced before this rule kept the computer's dates: the next sync re-dates them once.
        foreach (var t in new[] { _t1, _t2, _t3, t4 }) Phone(t).DateAdded = t.DateAdded;
        var syncFile = Path.Combine(AccountDir, "sync.json");
        File.WriteAllText(syncFile, File.ReadAllText(syncFile).Replace("\"arrivalDates\":true", "\"arrivalDates\":false"));
        var updated = Restart();
        await updated.SyncNowAsync(ct);
        Assert.Equal(new[] { AlbumB, AlbumA, albumC, local.AlbumId }, Rail());
        Assert.Contains("\"arrivalDates\":true", File.ReadAllText(syncFile));
    }

    /// <summary>The socket handler, with the requests <paramref name="fail"/> picks failing the way
    /// a dropped connection does.</summary>
    private sealed class FlakyHandler(HttpMessageHandler inner, Func<HttpRequestMessage, bool> fail) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            fail(request) ? throw new HttpRequestException("connection reset") : base.SendAsync(request, ct);
    }

    private NoctisAccountService WithHandler(Func<HttpRequestMessage, bool> fail) =>
        new(_phoneLibrary, _phonePersistence, accept => new FlakyHandler(NoctisHandlers.Sockets(accept), fail),
            AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());

    [Fact]
    public async Task ACoverThatFailsToDownload_DoesNotStopTheRestOfTheSync()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var coversFail = true;
        var svc = WithHandler(r => coversFail && r.RequestUri!.AbsolutePath.EndsWith("getCoverArt.view", StringComparison.Ordinal));
        _t1.Rating = 2;
        _sync.RecordTrackStates(new[] { _t1 });

        var result = await svc.SyncNowAsync(ct);

        Assert.Equal(3, result.Songs);
        Assert.Equal(1, result.Playlists);                 // the stages after covers still ran
        Assert.Equal(2, Phone(_t1).Rating);
        Assert.NotNull(svc.Account!.LastSyncUtc);
        Assert.False(File.Exists(_phonePersistence.GetArtworkPath(AlbumA)));

        // A failed download is not "this album has no cover": the next sync asks again.
        coversFail = false;
        await svc.SyncNowAsync(ct);
        Assert.Equal(_art, File.ReadAllBytes(_phonePersistence.GetArtworkPath(AlbumA)));
    }

    /// <summary>A cover corrected on the computer reached the phone only once the phone's copy was
    /// 30 days old. The computer's album list says which version of each cover it has: a changed
    /// one comes on the next sync, an unchanged one is not asked again.</summary>
    [Fact]
    public async Task ACoverChangedOnTheComputer_ArrivesWithTheNextSync_AndAnUnchangedOneIsNotAskedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var phoneCover = _phonePersistence.GetArtworkPath(AlbumA);
        Assert.Equal(_art, File.ReadAllBytes(phoneCover));

        // Corrected on the computer (a new file there, written after the phone's copy).
        var corrected = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7, 6, 5 };
        var deskCover = Path.Combine(_dir, "cover.jpg");
        File.WriteAllBytes(deskCover, corrected);
        File.SetLastWriteTimeUtc(deskCover, File.GetLastWriteTimeUtc(phoneCover).AddMinutes(1));
        lock (_coverSizes) _coverSizes.Clear();
        await svc.SyncNowAsync(ct);
        Assert.Equal(corrected, File.ReadAllBytes(phoneCover));
        lock (_coverSizes) Assert.Single(_coverSizes);

        // Nothing changed since: not downloaded again.
        lock (_coverSizes) _coverSizes.Clear();
        await svc.SyncNowAsync(ct);
        lock (_coverSizes) Assert.Empty(_coverSizes);

        // A phone from before the versions (none saved) whose copy is newer than the computer's
        // file keeps it: an update does not download every cover again.
        var syncFile = Path.Combine(AccountDir, "sync.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(syncFile))!.AsObject();
        Assert.True(json.Remove("covers"));
        File.WriteAllText(syncFile, json.ToJsonString());
        File.SetLastWriteTimeUtc(phoneCover, File.GetLastWriteTimeUtc(deskCover).AddMinutes(1));
        var updated = Restart();
        await updated.SyncNowAsync(ct);
        lock (_coverSizes) Assert.Empty(_coverSizes);
        Assert.Equal(corrected, File.ReadAllBytes(phoneCover));
    }

    /// <summary>An album with no cover on the computer was remembered as "no cover" for the rest of
    /// the app's run: a cover added on the computer meanwhile only reached the phone after a restart.</summary>
    [Fact]
    public async Task ACoverAddedOnTheComputer_WhileTheAppRuns_ArrivesWithTheNextSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var second = _phonePersistence.GetArtworkPath(AlbumB);
        Assert.False(File.Exists(second));

        // No cover still: not asked again.
        lock (_coverSizes) _coverSizes.Clear();
        await svc.SyncNowAsync(ct);
        lock (_coverSizes) Assert.Empty(_coverSizes);

        _desk.SecondHasCover = true;
        await svc.SyncNowAsync(ct);
        Assert.Equal(_art, File.ReadAllBytes(second));
    }

    /// <summary>The computer's responses dated <paramref name="ahead"/> from this machine's clock (a PC
    /// whose clock is off).</summary>
    private sealed class SkewedClock(HttpMessageHandler inner, TimeSpan ahead) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            response.Headers.Date = DateTimeOffset.UtcNow + ahead;
            return response;
        }
    }

    /// <summary>The first sync after the update that brought cover versions: a phone copy is adopted
    /// as current when written after the computer's cover file. That compared the phone's clock with
    /// the computer's: with the computer's an hour behind, a cover corrected there after the phone's
    /// copy still looked older, and the stale copy was kept.</summary>
    [Fact]
    public async Task ACoverCorrectedBeforeTheUpdate_OnAComputerWhoseClockIsBehind_IsNotKeptStale()
    {
        var ct = TestContext.Current.CancellationToken;
        var behind = TimeSpan.FromHours(-1);
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var phoneCover = _phonePersistence.GetArtworkPath(AlbumA);
        Assert.Equal(_art, File.ReadAllBytes(phoneCover));

        // Corrected on the computer ten minutes after the phone's copy, stamped by its clock (an hour behind).
        var corrected = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7, 6, 5 };
        var deskCover = Path.Combine(_dir, "cover.jpg");
        File.WriteAllBytes(deskCover, corrected);
        File.SetLastWriteTimeUtc(deskCover, File.GetLastWriteTimeUtc(phoneCover).AddMinutes(10) + behind);
        // A phone from before the versions: none saved.
        var syncFile = Path.Combine(AccountDir, "sync.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(syncFile))!.AsObject();
        Assert.True(json.Remove("covers"));
        File.WriteAllText(syncFile, json.ToJsonString());

        var updated = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => new SkewedClock(NoctisHandlers.Sockets(accept), behind),
            AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());
        await updated.SyncNowAsync(ct);

        Assert.Equal(corrected, File.ReadAllBytes(phoneCover));
    }

    /// <summary>The album list without cover versions (a computer from before them): the copy on
    /// the phone is kept until it is 30 days old, as before.</summary>
    [Fact]
    public void AnAlbumWithoutACoverVersion_ParsesWithNone_AndABadOneIsIgnored()
    {
        Assert.Null(NoctisServerClient.ParseCoverVersion(null));
        Assert.Null(NoctisServerClient.ParseCoverVersion("not hex"));
        Assert.Null(NoctisServerClient.ParseCoverVersion(new string('f', 40)));
        Assert.Equal("8de1a2b3c4d5e6f", NoctisServerClient.ParseCoverVersion("8DE1A2B3C4D5E6F"));
    }

    // ── Albums linked on the computer (Link Tracks From) ─────────────────

    /// <summary>Discord (Halil, "deluxe track linking ... doesn't reflect on mobile"): an album
    /// linked on the computer lists the linked songs on the phone too, at their disc and track
    /// places; the original album keeps its own songs. Unlinking on the computer undoes it at the
    /// next sync.</summary>
    [Fact]
    public async Task AnAlbumLinkedOnTheComputer_ListsTheLinkedSongsOnThePhone_AndUnlinkingThereUndoesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var second = _desk.Albums.Single(a => a.Id == AlbumB);
        AlbumLinks.Attach(_desk.Albums.ToDictionary(a => a.Id), new[] { new AlbumLink { AlbumId = AlbumB, SourceAlbumId = AlbumA } });
        var svc = await SignedInAsync();

        await svc.SyncNowAsync(ct);

        var edition = _phoneLibrary.GetAlbumById(AlbumB)!;
        // The edition's own song (track 1, no count of a longer list) follows the linked ones (12-13).
        Assert.Equal(new[] { _t1.Id, _t2.Id, _t3.Id }, edition.EditionTracks.Select(t => t.Id));
        Assert.Equal(3, edition.TrackCount);
        Assert.Equal(new[] { _t1.Id, _t2.Id }, _phoneLibrary.GetAlbumById(AlbumA)!.EditionTracks.Select(t => t.Id));
        Assert.Equal((AlbumB, AlbumA), _phoneLibrary.AlbumLinks.Select(l => (l.AlbumId, l.SourceAlbumId)).Single());

        second.LinkedTracks = new();
        second.LinkedAlbumIds = new();
        second.EditionTracks = second.Tracks;
        await svc.SyncNowAsync(ct);

        Assert.Empty(_phoneLibrary.AlbumLinks);
        Assert.Equal(new[] { _t3.Id }, _phoneLibrary.GetAlbumById(AlbumB)!.EditionTracks.Select(t => t.Id));
    }

    /// <summary>An album's noctisLinks (the albums it lists songs from): album ids only, each once,
    /// anything else skipped; none from a computer from before it.</summary>
    [Fact]
    public void AnAlbumsLinks_ParseAsAlbumIds_AndJunkIsSkipped()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using var doc = System.Text.Json.JsonDocument.Parse(
            $"[{{\"noctisLinks\":[\"al-{a:N}\",\"tr-{b:N}\",\"al-{a:N}\",7,\"al-{b:N}\"]}},{{\"noctisLinks\":\"al-{a:N}\"}},{{}}]");
        var albums = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(new[] { a, b }, NoctisServerClient.ParseAlbumLinks(albums[0]));
        Assert.Empty(NoctisServerClient.ParseAlbumLinks(albums[1]));
        Assert.Empty(NoctisServerClient.ParseAlbumLinks(albums[2]));
    }

    // ── Single songs an album lists from another release (AlbumSongLink) ──

    /// <summary>Discord (Halil, 12-13): an album on the computer that lists a single song of
    /// another release at a named place (AlbumSongLink, as Link &amp; Save Space leaves one) lists it
    /// there on the phone too: the link names the song by the computer's id, which is the phone's
    /// row's id. Unlinking on the computer undoes it at the next sync.</summary>
    [Fact]
    public async Task ASongLinkedOnTheComputer_IsListedAtItsPlaceOnThePhone_AndUnlinkingThereUndoesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var second = _desk.Albums.Single(a => a.Id == AlbumB);
        AlbumLinks.Attach(_desk.Albums.ToDictionary(a => a.Id), null, new[]
        {
            new AlbumSongLink { AlbumId = AlbumB, TrackId = _t1.Id, TrackNumber = 3 },
            new AlbumSongLink { AlbumId = AlbumB, TrackId = _t2.Id },
        }, new[] { _t1, _t2, _t3 }.ToDictionary(t => t.Id));
        var svc = await SignedInAsync();

        await svc.SyncNowAsync(ct);

        Assert.Equal(_t1.Id, Phone(_t1).Id);
        Assert.Equal(SourceType.NoctisServer, Phone(_t1).SourceType);
        var edition = _phoneLibrary.GetAlbumById(AlbumB)!;
        Assert.Equal(second.EditionTracks.Select(t => t.Id), edition.EditionTracks.Select(t => t.Id));
        Assert.Equal(new[] { _t3.Id, _t2.Id, _t1.Id }, edition.EditionTracks.Select(t => t.Id));
        Assert.Equal(new[] { 1, 2, 3 }, AlbumPageViewModel.NumberedRows(edition).Select(r => r.Number));
        Assert.Equal(3, edition.TrackCount);
        Assert.Equal(new[] { _t1.Id, _t2.Id }, _phoneLibrary.GetAlbumById(AlbumA)!.EditionTracks.Select(t => t.Id));
        Assert.Equal(new[] { (_t2.Id, 0, 0), (_t1.Id, 1, 3) },
            _phoneLibrary.AlbumSongLinks.Where(l => l.AlbumId == AlbumB).Select(l => (l.TrackId, l.DiscNumber, l.TrackNumber)));
        Assert.Empty(_phoneLibrary.AlbumLinks);

        second.LinkedTracks = new();
        second.SongLinkedIds = new();
        second.EditionPlaces = new();
        second.EditionTracks = second.Tracks;
        await svc.SyncNowAsync(ct);

        Assert.Empty(_phoneLibrary.AlbumSongLinks);
        Assert.Equal(new[] { _t3.Id }, _phoneLibrary.GetAlbumById(AlbumB)!.EditionTracks.Select(t => t.Id));
    }

    /// <summary>A partial catalog (the computer scanning) only adds song links, as it does album links:
    /// one the scan has not listed yet stays until a full catalog.</summary>
    [Fact]
    public async Task APartialCatalog_KeepsTheSongLinksItDidNotList()
    {
        var ct = TestContext.Current.CancellationToken;
        var second = _desk.Albums.Single(a => a.Id == AlbumB);
        AlbumLinks.Attach(_desk.Albums.ToDictionary(a => a.Id), null,
            new[] { new AlbumSongLink { AlbumId = AlbumB, TrackId = _t1.Id, TrackNumber = 3 } },
            new[] { _t1, _t2, _t3 }.ToDictionary(t => t.Id));
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Single(_phoneLibrary.AlbumSongLinks);

        second.LinkedTracks = new();
        second.SongLinkedIds = new();
        second.EditionPlaces = new();
        second.EditionTracks = second.Tracks;
        _desk.IsScanning = true;
        await svc.SyncNowAsync(ct);
        Assert.Equal((AlbumB, _t1.Id, 3), _phoneLibrary.AlbumSongLinks.Select(l => (l.AlbumId, l.TrackId, l.TrackNumber)).Single());

        _desk.IsScanning = false;
        await svc.SyncNowAsync(ct);
        Assert.Empty(_phoneLibrary.AlbumSongLinks);
    }

    /// <summary>A linked song the phone has as its own file (paired with the computer's song, so no
    /// row of the computer's id is on the phone): the link names that file, which the album lists
    /// at the link's place.</summary>
    [Fact]
    public async Task ASongLinkedOnTheComputer_ThatThePhoneHasAsAFile_ListsTheFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        AlbumLinks.Attach(_desk.Albums.ToDictionary(a => a.Id), null,
            new[] { new AlbumSongLink { AlbumId = AlbumA, TrackId = _t3.Id, TrackNumber = 3 } },
            new[] { _t1, _t2, _t3 }.ToDictionary(t => t.Id));
        var svc = await SignedInAsync();

        await svc.SyncNowAsync(ct);

        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Equal(local.Id, _phoneLibrary.AlbumSongLinks.Single().TrackId);
        var first = _phoneLibrary.GetAlbumById(AlbumA)!;
        Assert.Equal(new[] { _t1.Id, _t2.Id, local.Id }, first.EditionTracks.Select(t => t.Id));
        Assert.Equal(new[] { 1, 2, 3 }, AlbumPageViewModel.NumberedRows(first).Select(r => r.Number));
    }

    /// <summary>An album's noctisSongLinks: song ids with their place (none, or a bad one, = the
    /// song's own), each song once, at most 500, anything else skipped; none from a computer from before it.</summary>
    [Fact]
    public void AnAlbumsSongLinks_ParseAsSongsWithPlaces_JunkIsSkipped_AndTheyAreCapped()
    {
        var album = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        using var doc = System.Text.Json.JsonDocument.Parse(
            $"[{{\"noctisSongLinks\":[{{\"id\":\"tr-{a:N}\",\"discNumber\":2,\"track\":5}},{{\"id\":\"al-{b:N}\"}},\"tr-{b:N}\",7," +
            $"{{\"id\":\"tr-{a:N}\",\"track\":9}},{{\"id\":\"tr-{b:N}\"}},{{\"id\":\"tr-{c:N}\",\"discNumber\":-1,\"track\":\"x\"}}," +
            $"{{\"id\":\"tr-{album:N}\",\"discNumber\":5000,\"track\":100000}}]}},{{\"noctisSongLinks\":{{\"id\":\"tr-{a:N}\"}}}},{{}}]");
        var albums = doc.RootElement.EnumerateArray().ToList();

        var links = NoctisServerClient.ParseAlbumSongLinks(albums[0], album);
        Assert.Equal(new[] { (a, 2, 5), (b, 0, 0), (c, 0, 0), (album, 0, 0) }, links.Select(l => (l.TrackId, l.DiscNumber, l.TrackNumber)));
        Assert.All(links, l => Assert.Equal(album, l.AlbumId));
        Assert.Empty(NoctisServerClient.ParseAlbumSongLinks(albums[1], album));
        Assert.Empty(NoctisServerClient.ParseAlbumSongLinks(albums[2], album));

        var many = string.Join(",", Enumerable.Range(0, 600).Select(_ => $"{{\"id\":\"tr-{Guid.NewGuid():N}\"}}"));
        using var big = System.Text.Json.JsonDocument.Parse($"{{\"noctisSongLinks\":[{many}]}}");
        Assert.Equal(500, NoctisServerClient.ParseAlbumSongLinks(big.RootElement, album).Count);
    }

    // ── The desktop's profile picture ────────────────────────────────────

    private string DeskAvatar(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string[] PhoneAvatarFiles() => Directory.GetFiles(AccountDir, "avatar-*");

    [Fact]
    public async Task Avatar_ArrivesWithSignIn_ChangesWithASync_SurvivesARestart_AndLeavesWithSignOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 1, 1 };
        _desk.Avatar = DeskAvatar("avatar-a.png", first);

        var svc = Restart();
        var changes = 0;
        svc.StateChanged += (_, _) => Interlocked.Increment(ref changes);
        var fingerprint = await svc.ProbeFingerprintAsync(_url, ct);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, ct);
        await svc.AvatarRefresh;
        var firstPath = svc.AvatarPath;
        Assert.NotNull(firstPath);
        Assert.Equal(first, File.ReadAllBytes(firstPath!));
        Assert.Equal(Path.GetFullPath(AccountDir), Path.GetDirectoryName(Path.GetFullPath(firstPath!)));
        Assert.True(changes >= 2);                       // signed in, then the picture arrived

        // The phone starts again: the picture is there before any network call.
        var restarted = Restart();
        Assert.Equal(firstPath, restarted.AvatarPath);

        // An unchanged picture keeps its path (nothing reloads); a new one gets a new path.
        await svc.SyncNowAsync(ct);
        Assert.Equal(firstPath, svc.AvatarPath);
        var second = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 2, 2 };
        _desk.Avatar = DeskAvatar("avatar-b.jpg", second);
        await svc.SyncNowAsync(ct);
        Assert.NotEqual(firstPath, svc.AvatarPath);
        Assert.Equal(second, File.ReadAllBytes(svc.AvatarPath!));
        Assert.Equal(new[] { svc.AvatarPath }, PhoneAvatarFiles());   // the old one is gone, no temp left

        // The desktop removed its picture: the phone drops it too.
        _desk.Avatar = null;
        await svc.SyncNowAsync(ct);
        Assert.Null(svc.AvatarPath);
        Assert.Empty(PhoneAvatarFiles());

        _desk.Avatar = DeskAvatar("avatar-c.png", first);
        await svc.SyncNowAsync(ct);
        Assert.NotNull(svc.AvatarPath);
        await svc.SignOutAsync(removeDownloads: false, ct);
        Assert.Null(svc.AvatarPath);
        Assert.Empty(PhoneAvatarFiles());
        Assert.Null(Restart().AvatarPath);
    }

    [Fact]
    public async Task Avatar_ThatFailsToDownload_NeverFailsSignInOrSync()
    {
        var ct = TestContext.Current.CancellationToken;
        _desk.Avatar = DeskAvatar("avatar-a.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 9 });
        var avatarFails = true;
        var svc = WithHandler(r => avatarFails && r.RequestUri!.AbsolutePath.EndsWith("getAvatar.view", StringComparison.Ordinal));
        var fingerprint = await svc.ProbeFingerprintAsync(_url, ct);

        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, ct);
        await svc.AvatarRefresh;
        Assert.True(svc.IsSignedIn);
        Assert.Null(svc.AvatarPath);

        var result = await svc.SyncNowAsync(ct);
        Assert.Equal(3, result.Songs);
        Assert.Null(svc.AvatarPath);
        Assert.Empty(PhoneAvatarFiles());

        // A failed fetch keeps the picture already shown; the next good one brings it.
        avatarFails = false;
        await svc.SyncNowAsync(ct);
        var shown = svc.AvatarPath;
        Assert.NotNull(shown);
        avatarFails = true;
        await svc.SyncNowAsync(ct);
        Assert.Equal(shown, svc.AvatarPath);
    }

    [Fact]
    public async Task SyncBeforeThePhoneLibraryHasLoaded_WaitsForIt_AndKeepsTheLocalSongs()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, ct);
        await SignedInAsync();

        // The app starts again and "Sync now" is tapped before library.json has been read.
        LibraryService NewPhoneLibrary() => new(new MetadataService(), _phonePersistence, new SqliteLibraryIndexService(_phonePersistence),
            new NoctisAccountLibraryTests.NoOpAudit(), syncRecorder: _recorder);
        var library = NewPhoneLibrary();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new NoctisAccountService(library, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir, "Test Phone",
            _recorder, marshal: a => a()) { LibraryReady = loaded.Task };

        var sync = svc.SyncNowAsync(ct);
        await Task.Delay(300, ct);
        await library.LoadAsync();
        loaded.SetResult();
        await sync;

        Assert.Equal(4, library.Tracks.Count);
        var reloaded = NewPhoneLibrary();
        await reloaded.LoadAsync();
        Assert.Contains(reloaded.Tracks, t => t.SourceType == SourceType.Local);
        Assert.Equal(4, reloaded.Tracks.Count);
    }

    [Fact]
    public async Task SyncNow_IsSingleFlight()
    {
        var svc = await SignedInAsync();
        var a = svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var b = svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Same(a, b);
        Assert.True(svc.IsSyncing || a.IsCompleted);
        await a;
        Assert.False(svc.IsSyncing);
    }

    [Fact]
    public async Task CatalogSync_WhileTheDesktopScans_KeepsTheSongsTheScanHasNotReachedYet()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var p2 = Phone(_t2);
        p2.PlayCount = 7;

        // Mid-scan the desktop lists only what the scan has reached so far.
        _desk.IsScanning = true;
        _desk.Show(_t1);
        var during = await svc.SyncNowAsync(ct);

        Assert.Equal(3, during.Songs);
        Assert.Equal(3, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));
        Assert.Same(p2, Phone(_t2));
        Assert.Equal(7, Phone(_t2).PlayCount);

        // The scan ends without _t3: now it is really gone.
        _desk.IsScanning = false;
        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Same(p2, Phone(_t2));
    }

    [Fact]
    public async Task CatalogSync_NeverDropsMostSongs_WhileTheDesktopListKeepsChanging()
    {
        var ct = TestContext.Current.CancellationToken;
        var many = Enumerable.Range(0, 80).Select(i => new Track
        {
            Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "Yolanda", AlbumArtist = "Yolanda", Album = "Second", AlbumId = AlbumB,
            FilePath = _t1.FilePath, Duration = TimeSpan.FromSeconds(60), TrackNumber = i + 2, FileSize = _audio.Length,
        }).ToList();
        _desk.Show(new[] { _t1, _t2, _t3 }.Concat(many).ToArray());
        var svc = await SignedInAsync();
        Assert.Equal(83, (await svc.SyncNowAsync(ct)).Songs);

        // A desktop that does not report its scans (an older version): the list starts over
        // and grows between requests, so no two reads agree.
        var reached = 0;
        _desk.Show(_t1, _t2, _t3);
        _desk.BeforeSnapshot = () =>
        {
            if (reached < many.Count) _desk.Show(new[] { _t1, _t2, _t3 }.Concat(many.Take(++reached)).ToArray());
        };
        await svc.SyncNowAsync(ct);
        Assert.Equal(83, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));

        // Settled (two reads agree, not scanning): the 80 are really gone.
        _desk.BeforeSnapshot = null;
        _desk.Show(_t1, _t2, _t3);
        await svc.SyncNowAsync(ct);
        Assert.Equal(3, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));
    }

    /// <summary>An album the computer dropped kept its cover on the phone after the sync took its
    /// songs (only sign-out cleaned covers). A settled sync now removes the cover of an album no
    /// song on the phone is in any more; mid-scan or an empty list proves nothing, so it stays.</summary>
    [Fact]
    public async Task ASettledSync_RemovesTheCoversOfAlbumsNoSongIsInAnyMore()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var cover = _phonePersistence.GetArtworkPath(AlbumA);
        Assert.True(File.Exists(cover));

        _desk.IsScanning = true;
        _desk.Show(_t3);
        await svc.SyncNowAsync(ct);
        Assert.True(File.Exists(cover));

        _desk.IsScanning = false;
        _desk.Show();
        await svc.SyncNowAsync(ct);
        Assert.True(File.Exists(cover));

        // One of the album's songs left: the album is still here, so is its cover.
        _desk.Show(_t1, _t3);
        await svc.SyncNowAsync(ct);
        Assert.True(File.Exists(cover));

        _desk.Show(_t3);
        await svc.SyncNowAsync(ct);
        Assert.Null(_phoneLibrary.GetTrackById(_t1.Id));
        Assert.False(File.Exists(cover));
    }

    // ── Downloads and playback ───────────────────────────────────────────

    /// <summary>A downloaded song the computer no longer has (deleted there, a drive unplugged, or
    /// another computer signed in to) left the library with the next settled sync while its file
    /// stayed, counted in Downloaded with no row left to remove it from. Deleting it with the sync
    /// was rejected (owner 11-23: it takes music saved for offline): the song stays, plays from its
    /// file under On This Phone and is listed as no longer on the computer. Mid-scan or an empty
    /// list proves nothing.</summary>
    [Fact]
    public async Task ADownloadedSong_TheComputerDropped_StaysAndPlays_ListedAsNoLongerOnTheComputer()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1), Phone(_t3) }, ct);
        var file3 = Path.GetFullPath(Path.Combine(OfflineDir, _t3.Id.ToString("N") + ".flac"));
        Assert.True(File.Exists(file3));

        // Mid-scan the list proves nothing.
        _desk.IsScanning = true;
        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        Assert.Empty(svc.NotOnComputerTracks);

        // Nor does an empty list (a computer still loading its library).
        _desk.IsScanning = false;
        _desk.Show();
        await svc.SyncNowAsync(ct);
        Assert.Empty(svc.NotOnComputerTracks);

        // Settled without _t3: listed, its row, file and place in Downloaded kept; it plays the file.
        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        var p3 = Assert.Single(svc.NotOnComputerTracks);
        Assert.Same(p3, Phone(_t3));
        Assert.Equal("Gamma", p3.Title);
        Assert.Equal("Yolanda", p3.Artist);
        Assert.Equal(TimeSpan.FromSeconds(50), p3.Duration);
        Assert.True(svc.IsNotOnComputer(p3));
        Assert.False(svc.IsNotOnComputer(Phone(_t1)));
        Assert.True(File.Exists(file3));
        Assert.True(svc.IsDownloaded(p3));
        Assert.Equal(2, svc.DownloadedCount);
        Assert.Equal(_audio.Length, svc.NotOnComputerBytes);
        Assert.Equal(file3, svc.ResolvePlaybackUri(p3.FilePath));
        Assert.True(LibrarySources.Includes(svc, p3, LibrarySource.Phone));
        Assert.False(LibrarySources.Includes(svc, p3, LibrarySource.Computer));
        Assert.True(LibrarySources.Includes(svc, Phone(_t1), LibrarySource.Computer));

        // The app starting again still knows.
        var again = Restart();
        Assert.Equal(_t3.Id, Assert.Single(again.NotOnComputerTracks).Id);
    }

    /// <summary>Song lists mark a song no longer on the computer: Track.IsNotOnComputer, stamped by
    /// the service once per change (never looked up per row), on that song only, and taken off when
    /// the computer has it again or its download goes.</summary>
    [Fact]
    public async Task SongsNoLongerOnTheComputer_CarryTheRowMark_OnlyWhileTheyAre()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1), Phone(_t3) }, ct);
        Assert.DoesNotContain(_phoneLibrary.AllTracks, t => t.IsNotOnComputer);

        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        var p3 = Phone(_t3);
        await Until(() => p3.IsNotOnComputer);
        Assert.False(Phone(_t1).IsNotOnComputer);
        Assert.False(Phone(_t2).IsNotOnComputer);

        _desk.Show(_t1, _t2, _t3);
        await svc.SyncNowAsync(ct);
        await Until(() => !p3.IsNotOnComputer);

        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        await Until(() => Phone(_t3).IsNotOnComputer);
        await svc.SignOutAsync(removeDownloads: false, ct);
        await Until(() => Phone(_t1).IsNotOnComputer);   // signed out: no computer has any of them
        Assert.True(Phone(_t3).IsNotOnComputer);
        var p1 = Phone(_t1);
        await svc.RemoveDownloadsAsync(new[] { p1 });
        await Until(() => !p1.IsNotOnComputer);
    }

    /// <summary>Remove on a song no longer on the computer deletes its file and, with nothing left
    /// to stream, its row; Downloaded's count and space follow at once. Remove All the same.</summary>
    [Fact]
    public async Task RemovingSongsNoLongerOnTheComputer_DeletesTheirFilesAndRows_AndTheCountsFollow()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2), Phone(_t3) }, ct);
        _desk.Show(_t1);
        await svc.SyncNowAsync(ct);
        Assert.Equal(2, svc.NotOnComputerTracks.Count);
        Assert.Equal(3, svc.DownloadedCount);

        await svc.RemoveDownloadsAsync(new[] { Phone(_t2) });
        Assert.False(File.Exists(Path.Combine(OfflineDir, _t2.Id.ToString("N") + ".flac")));
        Assert.Null(_phoneLibrary.GetTrackById(_t2.Id));
        Assert.Equal(2, svc.DownloadedCount);
        Assert.Equal(2L * _audio.Length, svc.DownloadedBytes);
        Assert.Equal(_t3.Id, Assert.Single(svc.NotOnComputerTracks).Id);
        Assert.Equal(_audio.Length, svc.NotOnComputerBytes);

        await svc.RemoveDownloadsAsync(svc.NotOnComputerTracks);
        Assert.Empty(svc.NotOnComputerTracks);
        Assert.Equal(0, svc.NotOnComputerBytes);
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Equal(1, svc.DownloadedCount);
        Assert.True(svc.IsDownloaded(Phone(_t1)));
        Assert.Empty(Restart().NotOnComputerTracks);
    }

    /// <summary>The song comes back on the computer (the drive plugged in again): an ordinary
    /// downloaded song again, the same row and file, nothing downloaded twice.</summary>
    [Fact]
    public async Task ASongBackOnTheComputer_IsAnOrdinaryDownloadAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t3) }, ct);
        var p3 = Phone(_t3);
        _desk.Show(_t1, _t2);
        await svc.SyncNowAsync(ct);
        Assert.True(svc.IsNotOnComputer(p3));

        _desk.Show(_t1, _t2, _t3);
        await svc.SyncNowAsync(ct);

        Assert.Empty(svc.NotOnComputerTracks);
        Assert.False(svc.IsNotOnComputer(p3));
        Assert.Same(p3, Phone(_t3));
        Assert.Single(_phoneLibrary.AllTracks, t => t.Id == _t3.Id);
        Assert.True(svc.IsDownloaded(p3));
        Assert.Equal(1, svc.DownloadedCount);
        Assert.Single(Directory.GetFiles(OfflineDir));
        Assert.True(LibrarySources.Includes(svc, p3, LibrarySource.Computer));
    }

    /// <summary>Sign out keeping the downloads: the downloaded songs stay in the library and play,
    /// listed as no longer on the computer (there is none now); the rest leave. Signing in to the
    /// same computer again makes them ordinary downloads again.</summary>
    [Fact]
    public async Task SignOutKeepingDownloads_KeepsTheDownloadedSongsPlayable_AndSigningBackInTakesThemBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);

        await svc.SignOutAsync(removeDownloads: false, ct);

        var p1 = Phone(_t1);
        Assert.NotNull(p1);
        Assert.Null(_phoneLibrary.GetTrackById(_t2.Id));
        Assert.True(svc.IsNotOnComputer(p1));
        Assert.Same(p1, Assert.Single(svc.NotOnComputerTracks));
        Assert.Equal(Path.GetFullPath(Path.Combine(OfflineDir, _t1.Id.ToString("N") + ".flac")), svc.ResolvePlaybackUri(p1.FilePath));

        var again = await SignedInAsync();
        await again.SyncNowAsync(ct);
        Assert.Empty(again.NotOnComputerTracks);
        Assert.True(again.IsDownloaded(Phone(_t1)));
        Assert.Equal(3, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));
        Assert.Equal(1, again.DownloadedCount);
    }

    /// <summary>A download an older version left behind with no row (its song gone from the library
    /// already): the file's own tags tell what it is, so it is listed and plays like the others.</summary>
    [Fact]
    public async Task ADownloadWithNoRowLeft_IsShownByItsTags_WhenTheComputerNoLongerHasIt()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(OfflineDir);
        var lost = Guid.NewGuid();
        var file = Path.GetFullPath(Path.Combine(OfflineDir, lost.ToString("N") + ".mp3"));
        File.WriteAllBytes(file, _audio);
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir, "Test Phone",
            _recorder, marshal: a => a())
        {
            ReadFileTags = path => path == file
                ? new Track { Title = "Lost Song", Artist = "Someone", Album = "Somewhere", Duration = TimeSpan.FromSeconds(42) }
                : null,
        };
        await svc.SignInAsync(_url, "alice", "correct horse", await svc.ProbeFingerprintAsync(_url, ct), ct);

        await svc.SyncNowAsync(ct);

        var row = Assert.Single(svc.NotOnComputerTracks);
        Assert.Equal(lost, row.Id);
        Assert.Equal("Lost Song", row.Title);
        Assert.Equal("Someone", row.Artist);
        Assert.Equal("Somewhere", row.Album);
        Assert.Equal(TimeSpan.FromSeconds(42), row.Duration);
        Assert.Same(row, _phoneLibrary.GetTrackById(lost));
        Assert.Equal(file, svc.ResolvePlaybackUri(row.FilePath));
        Assert.Equal(_audio.Length, svc.NotOnComputerBytes);
        Assert.Equal(3, (await svc.SyncNowAsync(ct)).Songs);   // the catalog's count, not the kept rows
    }

    /// <summary>Sign-out keeping downloads gave a download an older version left with no row none:
    /// it stayed uncounted in No longer on your computer until some later complete sync. Sign-out
    /// now builds its row from the file's tags, so the list is right at once.</summary>
    [Fact]
    public async Task SignOutKeepingDownloads_GivesADownloadWithNoRowItsRow_FromItsTags()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(OfflineDir);
        var lost = Guid.NewGuid();
        var file = Path.GetFullPath(Path.Combine(OfflineDir, lost.ToString("N") + ".mp3"));
        File.WriteAllBytes(file, _audio);
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir, "Test Phone",
            _recorder, marshal: a => a())
        {
            ReadFileTags = path => path == file
                ? new Track { Title = "Lost Song", Artist = "Someone", Album = "Somewhere", Duration = TimeSpan.FromSeconds(42) }
                : null,
        };
        await svc.SignInAsync(_url, "alice", "correct horse", await svc.ProbeFingerprintAsync(_url, ct), ct);
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        // An unsettled sync (the computer scanning) left the old download without a row.
        await _phoneLibrary.RemoveRemoteTracksAsync(new HashSet<Guid> { _t1.Id, _t2.Id, _t3.Id });
        Assert.Null(_phoneLibrary.GetTrackById(lost));

        await svc.SignOutAsync(removeDownloads: false, ct);

        Assert.Equal(new[] { _t1.Id, lost }.OrderBy(g => g), svc.NotOnComputerTracks.Select(t => t.Id).OrderBy(g => g));
        var row = _phoneLibrary.GetTrackById(lost)!;
        Assert.Equal("Lost Song", row.Title);
        Assert.Equal("Someone", row.Artist);
        Assert.Equal(file, svc.ResolvePlaybackUri(row.FilePath));
        Assert.Equal(2L * _audio.Length, svc.NotOnComputerBytes);
        Assert.Same(Phone(_t1), svc.NotOnComputerTracks.Single(t => t.Id == _t1.Id));
    }

    /// <summary>Signed in to another computer (a different library): this computer's downloads are
    /// not on it, so they stay and play, listed as no longer on the computer, while its streamed
    /// songs go. Back on the first computer they are ordinary downloads again.</summary>
    [Fact]
    public async Task AnotherComputer_ListsTheFirstOnesDownloads_AndTheFirstTakesThemBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);

        var other = new Track { Id = Guid.NewGuid(), Title = "Delta", Artist = "Zed", AlbumArtist = "Zed", Album = "Third", AlbumId = Guid.NewGuid(),
            FilePath = _t1.FilePath, Duration = TimeSpan.FromSeconds(30), FileSize = _audio.Length };
        using var otherPersistence = new DesktopPersistence();
        var otherDesk = new DesktopLibrary(new[] { other }, Array.Empty<Album>(), Array.Empty<Artist>(), otherPersistence.Playlists,
            Path.Combine(_dir, "cover.jpg"));
        var otherSync = new LibrarySyncService(() => _deskSettings, otherPersistence);
        otherDesk.Sync = otherSync;
        otherDesk.DataDirectory = otherPersistence.DataDirectory;
        var otherServer = new NoctisServer(otherDesk, _users, "test", otherSync) { PrivateClientsOnly = true };
        await otherServer.StartAsync(0, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        try
        {
            var otherUrl = $"http://127.0.0.1:{otherServer.Port}";
            await svc.SignOutAsync(removeDownloads: false, ct);
            await svc.SignInAsync(otherUrl, "alice", "correct horse", await svc.ProbeFingerprintAsync(otherUrl, ct), ct);
            await svc.SyncNowAsync(ct);

            Assert.NotNull(_phoneLibrary.GetTrackById(other.Id));
            Assert.Null(_phoneLibrary.GetTrackById(_t2.Id));
            var p1 = Assert.Single(svc.NotOnComputerTracks);
            Assert.Equal(_t1.Id, p1.Id);
            Assert.True(svc.IsDownloaded(p1));
            Assert.NotNull(svc.ResolvePlaybackUri(p1.FilePath));
            Assert.True(File.Exists(svc.ResolvePlaybackUri(p1.FilePath)));
        }
        finally
        {
            await otherServer.StopAsync();
        }

        await svc.SignOutAsync(removeDownloads: false, ct);
        await svc.SignInAsync(_url, "alice", "correct horse", await svc.ProbeFingerprintAsync(_url, ct), ct);
        await svc.SyncNowAsync(ct);
        Assert.Empty(svc.NotOnComputerTracks);
        Assert.True(svc.IsDownloaded(Phone(_t1)));
        Assert.Null(_phoneLibrary.GetTrackById(other.Id));
        Assert.Equal(1, svc.DownloadedCount);
    }

    /// <summary>Sign out removing the downloads keeps no song back.</summary>
    [Fact]
    public async Task SignOutRemovingDownloads_KeepsNoSongBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);

        await svc.SignOutAsync(removeDownloads: true, ct);

        Assert.DoesNotContain(_phoneLibrary.AllTracks, t => t.SourceType == SourceType.NoctisServer);
        Assert.Empty(svc.NotOnComputerTracks);
        Assert.Equal(0, svc.DownloadedCount);
    }

    /// <summary>Every download progress report (one per song a batch finishes) reads the space the
    /// downloads take: on a phone with thousands of downloads that copied the whole set into a new
    /// list each time, garbage for the phone's GC through a Download Everything. Measured: bytes
    /// allocated by 200 reads with 3,000 downloads.</summary>
    [Fact]
    public void DownloadedBytes_DoesNotCopyEveryDownload_OnEachRead()
    {
        Directory.CreateDirectory(OfflineDir);
        for (var i = 0; i < 3000; i++) File.WriteAllBytes(Path.Combine(OfflineDir, Guid.NewGuid().ToString("N") + ".mp3"), new byte[] { 1, 2 });
        var svc = Restart();
        Assert.Equal(6000, svc.DownloadedBytes);

        var before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (var i = 0; i < 200; i++) sum += svc.DownloadedBytes;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(200 * 6000, sum);
        Assert.True(allocated < 64 * 1024, $"{allocated} bytes allocated by 200 reads");
    }

    [Fact]
    public async Task Download_WritesTheFile_AndPlaybackSwitchesToIt_ThenBackWhenRemoved()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var p1 = Phone(_t1);
        Assert.True(svc.IsRemote(p1));
        Assert.False(svc.IsDownloaded(p1));

        var stream = svc.ResolvePlaybackUri(p1.FilePath);
        Assert.Equal($"{_url}/rest/stream?id=tr-{_t1.Id:N}&c=NoctisAndroid&v=1.16.1", stream);
        Assert.DoesNotContain(_apiKey, stream);

        var progress = new List<NoctisDownloadProgress>();
        svc.DownloadProgress += (_, p) => { lock (progress) progress.Add(p); };
        await svc.DownloadAsync(new[] { p1 }, TestContext.Current.CancellationToken);

        var file = Path.Combine(OfflineDir, _t1.Id.ToString("N") + ".flac");
        Assert.Equal(_audio, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(OfflineDir, "*.part"));
        Assert.True(svc.IsDownloaded(p1));
        Assert.Equal(1, svc.DownloadedCount);
        Assert.Equal(_audio.Length, svc.DownloadedBytes);
        Assert.Equal(Path.GetFullPath(file), svc.ResolvePlaybackUri(p1.FilePath));
        lock (progress) Assert.Contains(progress, p => p.Completed >= 1 && p.Pending == 0);

        // A restart finds the file again.
        var restarted = Restart();
        Assert.True(restarted.IsDownloaded(p1));
        Assert.Equal(Path.GetFullPath(file), restarted.ResolvePlaybackUri(p1.FilePath));

        await svc.RemoveDownloadsAsync(new[] { p1 });
        Assert.False(File.Exists(file));
        Assert.Equal(stream, svc.ResolvePlaybackUri(p1.FilePath));
        Assert.Equal(0, svc.DownloadedCount);
    }

    [Fact]
    public async Task Downloads_StopWithStorageFull_WhenThePhoneHasNoRoomLeft()
    {
        await SignedInAsync();
        // The same phone, restarted with only the reserve (minus a byte) free.
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            FreeSpace = _ => NoctisAccountService.StorageReserveBytes - 1,
        };
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAllAsync(TestContext.Current.CancellationToken));
        Assert.Equal(NoctisErrorKind.StorageFull, ex.Kind);
        Assert.Equal(0, svc.DownloadedCount);
        Assert.Empty(Directory.Exists(OfflineDir) ? Directory.GetFiles(OfflineDir) : Array.Empty<string>());
        Assert.True(svc.IsSignedIn); // a full phone is not a reason to forget the account
    }

    /// <summary>Settings → Downloads → Download on Wi-Fi Only (on by default): on mobile data a download
    /// is refused before anything is fetched; on Wi-Fi, or with the setting off, it runs.</summary>
    [Fact]
    public async Task Downloads_AreRefusedOnMobileData_WhenWifiOnlyIsOn_AndRunOtherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var onWifi = false;
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            IsOnWifi = () => onWifi,
        };
        await svc.SyncNowAsync(ct);

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAllAsync(ct));
        Assert.Equal(NoctisErrorKind.WifiRequired, ex.Kind);
        Assert.Equal(0, svc.DownloadedCount);
        Assert.Empty(Directory.Exists(OfflineDir) ? Directory.GetFiles(OfflineDir) : Array.Empty<string>());
        Assert.True(svc.IsSignedIn);

        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = false);   // "Any Network"
        await svc.DownloadAllAsync(ct);
        Assert.True(svc.DownloadedCount > 0);

        await svc.RemoveAllDownloadsAsync();
        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = true);
        onWifi = true;
        await svc.DownloadAllAsync(ct);
        Assert.True(svc.DownloadedCount > 0);
    }

    /// <summary>A Download All started on Wi-Fi that loses it: the rest of the batch is not fetched over
    /// mobile data (the check ran only when the batch was asked for).</summary>
    [Fact]
    public async Task Downloads_StopMidBatch_WhenWifiIsLost_AndWifiOnlyIsOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var checks = 0;
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            IsOnWifi = () => Interlocked.Increment(ref checks) <= 1,   // on Wi-Fi when asked, mobile data right after
        };
        await svc.SyncNowAsync(ct);

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAllAsync(ct));
        Assert.Equal(NoctisErrorKind.WifiRequired, ex.Kind);
        Assert.Equal(0, svc.DownloadedCount);
        Assert.True(svc.IsSignedIn);
    }

    /// <summary>Download on Wi-Fi Only turned on while a batch runs over mobile data: the setting was
    /// read once when the batch started, so the rest still came over mobile data. Each song now
    /// heeds the setting as it stands (read only off Wi-Fi, where it matters).</summary>
    [Fact]
    public async Task Downloads_StopMidBatch_WhenWifiOnlyIsTurnedOnOnMobileData()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = false);
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            IsOnWifi = () => false,
        };
        await svc.SyncNowAsync(ct);
        var gate = new object();
        var turnedOn = false;
        svc.DownloadProgress += (_, p) =>
        {
            if (p.Completed == 0) return;
            lock (gate)
            {
                if (turnedOn) return;
                _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = true).GetAwaiter().GetResult();
                turnedOn = true;
            }
        };

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2), Phone(_t3) }, ct));

        Assert.Equal(NoctisErrorKind.WifiRequired, ex.Kind);
        Assert.InRange(svc.DownloadedCount, 1, 2);   // two were already under way, the third never started
        // The song left is not a failure: it stays asked for, for the run on Wi-Fi.
        Assert.Equal(3 - svc.DownloadedCount, (await Restart().UnfinishedDownloadsAsync()).Count);
    }

    /// <summary>A tap on mobile data with Wi-Fi only on: nothing downloads, but the songs are asked
    /// for (downloads.json), so they go on by themselves on Wi-Fi.</summary>
    [Fact]
    public async Task Downloads_TappedOnMobileDataWithWifiOnly_WaitForWifi()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = true);
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            IsOnWifi = () => false,
        };
        await svc.SyncNowAsync(ct);

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAsync(new[] { Phone(_t1) }, ct));

        Assert.Equal(NoctisErrorKind.WifiRequired, ex.Kind);
        Assert.False(svc.IsOnWifiNow);
        Assert.Equal(new[] { _t1.Id }, (await Restart().UnfinishedDownloadsAsync()).Select(t => t.Id));
    }

    /// <summary>The computer out of reach (away from home, switched off): the songs are not failed
    /// and not dropped. The batch stops, its last report says they wait (none failed), they stay
    /// asked for, and once the computer answers they download.</summary>
    [Fact]
    public async Task Downloads_ComputerUnreachable_WaitInsteadOfFailing()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        NoctisDownloadProgress? last = null;
        svc.DownloadProgress += (_, p) => last = p;
        var port = _server.Port;
        await _server.StopAsync();

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2) }, ct));

        Assert.Equal(NoctisErrorKind.Unreachable, ex.Kind);
        Assert.Equal(0, last!.Failed);
        Assert.Equal(2, last.Waiting);
        Assert.False(last.WaitsForWifi);
        Assert.Equal(new[] { _t1.Id, _t2.Id }.OrderBy(i => i), (await Restart().UnfinishedDownloadsAsync()).Select(t => t.Id).OrderBy(i => i));

        await _server.StartAsync(port, certificate: null, ct, System.Net.IPAddress.Loopback);
        await svc.ResumeDownloadsAsync(new[] { Phone(_t1), Phone(_t2) }, ct);

        Assert.Equal(2, svc.DownloadedCount);
        Assert.Empty(await Restart().UnfinishedDownloadsAsync());
    }

    /// <summary>Downloads paused by the system and resumed: a song the user removed meanwhile is not
    /// fetched again (DownloadAsync would take it back as asked for again); the rest are.</summary>
    [Fact]
    public async Task ResumedDownloads_SkipASongRemovedWhilePaused()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.PauseDownloadsAsync();
        await svc.RemoveDownloadsAsync(new[] { Phone(_t2) });

        await svc.ResumeDownloadsAsync(new[] { Phone(_t1), Phone(_t2) }, ct);

        Assert.True(svc.IsDownloaded(Phone(_t1)));
        Assert.False(svc.IsDownloaded(Phone(_t2)));
        Assert.Equal(1, svc.DownloadedCount);
    }

    /// <summary>A service whose downloads stop at their first step until <paramref name="gate"/> is
    /// set (the free-space check, which the sync's covers make too: only from the first download
    /// on), so a test can end "the process" mid-run; <paramref name="entered"/> is set once a song
    /// got there.</summary>
    private NoctisAccountService HeldAtFirstSong(ManualResetEventSlim gate, ManualResetEventSlim entered) =>
        new(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a())
        {
            FreeSpace = path =>
            {
                if (Path.GetFullPath(path) != Path.GetFullPath(OfflineDir)) return long.MaxValue;
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
                return long.MaxValue;
            },
        };

    /// <summary>The app ended mid-download (swiped away, killed): the next start lists the songs still
    /// asked for (downloads.json in the account folder), so they go on by themselves instead of
    /// waiting for another tap. A finished run leaves nothing.</summary>
    [Fact]
    public async Task UnfinishedDownloads_AreListedAtTheNextStart_AndNotOnceFinished()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var svc = HeldAtFirstSong(gate, entered);
        await svc.SyncNowAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var run = svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2), Phone(_t3) }, cts.Token);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var restarted = Restart();   // the next start, over the files the ended one left
        var unfinished = await restarted.UnfinishedDownloadsAsync();
        Assert.Equal(new[] { _t1.Id, _t2.Id, _t3.Id }.OrderBy(i => i), unfinished.Select(t => t.Id).OrderBy(i => i));

        cts.Cancel();
        gate.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        // A run that ends (here: cancelled by its caller, not paused) leaves nothing to resume.
        Assert.Empty(await Restart().UnfinishedDownloadsAsync());
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        Assert.Empty(await Restart().UnfinishedDownloadsAsync());
    }

    /// <summary>The download notification's Cancel mid-run: the run ends, a song downloaded before
    /// stays, the songs left are neither downloaded nor asked for (no resume at the next start), and
    /// the last report is a call-off with nothing pending.</summary>
    [Fact]
    public async Task CancelDownloads_StopsTheRun_KeepsWhatLanded_AndLeavesNothingAskedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var svc = HeldAtFirstSong(gate, entered);
        await svc.SyncNowAsync(ct);
        gate.Set();
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        Assert.True(svc.IsDownloaded(Phone(_t1)));
        gate.Reset();
        entered.Reset();
        NoctisDownloadProgress? last = null;
        svc.DownloadProgress += (_, p) => last = p;

        var run = svc.DownloadAsync(new[] { Phone(_t2), Phone(_t3) }, ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var cancel = svc.CancelDownloadsAsync();
        gate.Set();
        await cancel;
        await run;

        Assert.True(svc.IsDownloaded(Phone(_t1)));
        Assert.False(svc.IsDownloaded(Phone(_t2)));
        Assert.False(svc.IsDownloaded(Phone(_t3)));
        Assert.Empty(await Restart().UnfinishedDownloadsAsync());
        Assert.True(last!.CalledOff);
        Assert.Equal(0, last.Pending);
    }

    /// <summary>Downloads the system paused stay listed (the app may end before the job runs again);
    /// a song removed meanwhile or gone from the computer's catalog is not, and after Remove All
    /// Downloads nothing is.</summary>
    [Fact]
    public async Task UnfinishedDownloads_SkipRemovedAndGoneSongs_AndEndWithRemoveAll()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var svc = HeldAtFirstSong(gate, entered);
        await svc.SyncNowAsync(ct);

        var run = svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2), Phone(_t3) }, ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var pause = svc.PauseDownloadsAsync();
        gate.Set();
        await pause;
        await run;
        Assert.Equal(3, (await Restart().UnfinishedDownloadsAsync()).Count);

        await svc.RemoveDownloadsAsync(new[] { Phone(_t2) });
        Assert.Equal(new[] { _t1.Id, _t3.Id }.OrderBy(i => i), (await Restart().UnfinishedDownloadsAsync()).Select(t => t.Id).OrderBy(i => i));

        // The computer dropped t3 (its row went with a sync): not asked for any more.
        await _phoneLibrary.RemoveRemoteTracksAsync(new HashSet<Guid> { _t1.Id, _t2.Id });
        Assert.Equal(new[] { _t1.Id }, (await Restart().UnfinishedDownloadsAsync()).Select(t => t.Id));

        await svc.RemoveAllDownloadsAsync();
        Assert.Empty(await Restart().UnfinishedDownloadsAsync());
    }

    [Fact]
    public async Task UnfinishedDownloads_EndWithSignOut()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var svc = HeldAtFirstSong(gate, entered);
        await svc.SyncNowAsync(ct);
        var run = svc.DownloadAsync(new[] { Phone(_t1), Phone(_t2) }, ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var pause = svc.PauseDownloadsAsync();
        gate.Set();
        await pause;
        await run;
        Assert.Equal(2, (await Restart().UnfinishedDownloadsAsync()).Count);

        await svc.SignOutAsync(removeDownloads: false, ct);

        Assert.Empty(await svc.UnfinishedDownloadsAsync());
        Assert.False(File.Exists(Path.Combine(AccountDir, "downloads.json")));
    }

    /// <summary>Wi-Fi only on mobile data: resumed downloads wait for Wi-Fi instead of failing.</summary>
    [Fact]
    public async Task DownloadsWaitForWifi_OnlyWithWifiOnlyOnMobileData()
    {
        await SignedInAsync();
        var onWifi = false;
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a()) { IsOnWifi = () => onWifi };

        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = true);
        Assert.True(await svc.DownloadsWaitForWifiAsync());
        onWifi = true;
        Assert.False(await svc.DownloadsWaitForWifiAsync());
        // The background run for the songs left asks for Wi-Fi whatever the network now.
        Assert.True(await svc.DownloadsWifiOnlyAsync());
        onWifi = false;
        await _phonePersistence.UpdateSettingsAsync(s => s.MobileDownloadWifiOnly = false);
        Assert.False(await svc.DownloadsWaitForWifiAsync());
        Assert.False(await svc.DownloadsWifiOnlyAsync());
    }

    /// <summary>Sign-out and Remove All Downloads tell the phone's download activity that every
    /// download is called off (DownloadActivity ends the keeper and the card even while paused);
    /// sign-out says so before waiting for the desktop's answer.</summary>
    [Fact]
    public async Task SignOut_AndRemoveAll_ReportTheDownloadsCalledOff()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var reports = new List<NoctisDownloadProgress>();
        svc.DownloadProgress += (_, p) => { lock (reports) reports.Add(p); };

        await svc.RemoveAllDownloadsAsync();
        lock (reports) Assert.True(reports.Last().CalledOff);

        var signedInWhenCalledOff = (bool?)null;
        svc.DownloadProgress += (_, p) => { if (p.CalledOff) signedInWhenCalledOff ??= svc.IsSignedIn; };
        await svc.SignOutAsync(removeDownloads: false, ct);
        Assert.True(signedInWhenCalledOff);
    }

    [Fact]
    public async Task Covers_AreNotFetched_WhenThePhoneHasNoRoomLeft()
    {
        await SignedInAsync();
        // Covers are written for every album the catalog lists, each up to its own cap: with the
        // phone at the reserve they must stop like downloads do, instead of filling the volume.
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            FreeSpace = _ => NoctisAccountService.StorageReserveBytes - 1,
        };

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Songs);                      // the rest of the sync still goes
        Assert.Equal(1, result.Playlists);
        Assert.False(File.Exists(_phonePersistence.GetArtworkPath(AlbumA)));
        lock (_coverSizes) Assert.Empty(_coverSizes);       // not even asked for
        Assert.True(svc.IsSignedIn);

        // Room again: the next sync fetches them.
        var roomy = Restart();
        await roomy.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(_art, File.ReadAllBytes(_phonePersistence.GetArtworkPath(AlbumA)));
    }

    [Fact]
    public async Task Downloads_StopWithStorageFull_WhenTheReserveRunsOutMidDownload()
    {
        await SignedInAsync();
        // Room when each song starts (the catalog's size may be missing or wrong), none once a
        // download is under way: the reserve must hold for what arrives, not only what was promised.
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, NoctisHandlers.Sockets, AccountDir, OfflineDir,
            "Test Phone", _recorder, marshal: a => a())
        {
            FreeSpace = dir => Directory.Exists(dir) && Directory.GetFiles(dir, "*.part").Length > 0
                ? NoctisAccountService.StorageReserveBytes - 1
                : long.MaxValue,
        };
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.DownloadAllAsync(TestContext.Current.CancellationToken));
        Assert.Equal(NoctisErrorKind.StorageFull, ex.Kind);
        Assert.Equal(0, svc.DownloadedCount);
        Assert.Empty(Directory.Exists(OfflineDir) ? Directory.GetFiles(OfflineDir) : Array.Empty<string>());
    }

    /// <summary>The socket handler, with one song's download going silent after its first bytes.</summary>
    private sealed class StallingDownload(HttpMessageHandler inner, Guid stalled) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (!request.RequestUri!.AbsolutePath.EndsWith("download.view", StringComparison.Ordinal)
                || !request.RequestUri.Query.Contains(stalled.ToString("N"), StringComparison.Ordinal))
                return response;
            var real = response.Content;
            response.Content = new StreamContent(new NoctisAccountClientTests.StallingStream(new byte[] { 1, 2, 3 }));
            response.Content.Headers.ContentType = real.Headers.ContentType;
            real.Dispose();
            return response;
        }
    }

    /// <summary>The socket handler, with every song's download held until the test lets them go.</summary>
    private sealed class HeldDownloads(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _waiting = new();
        public string[] Waiting { get { lock (_waiting) return _waiting.ToArray(); } }
        public void Release() => _go.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("download.view", StringComparison.Ordinal))
            {
                lock (_waiting) _waiting.Add(request.RequestUri.Query);
                await _go.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>
    /// Remove Download on a song of a running batch: the batch went on and downloaded it anyway,
    /// a song still queued when it came up and one already downloading once its file landed.
    /// </summary>
    [Fact]
    public async Task RemoveDownload_DuringABatch_StopsThatSong_WhetherQueuedOrDownloading()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        HeldDownloads? held = null;
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => held = new HeldDownloads(NoctisHandlers.Sockets(accept)),
            AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());
        await svc.SyncNowAsync(ct);
        NoctisDownloadProgress? last = null;
        svc.DownloadProgress += (_, p) => last = p;

        var batch = svc.DownloadAllAsync(ct);
        await Until(() => held is { Waiting.Length: 2 });   // two downloading, one queued
        var desk = new[] { _t1, _t2, _t3 };
        var downloading = desk.Where(t => held!.Waiting.Any(q => q.Contains(t.Id.ToString("N"), StringComparison.Ordinal))).ToList();
        var queued = desk.Except(downloading).Single();
        var kept = downloading[1];
        await svc.RemoveDownloadsAsync(new[] { Phone(downloading[0]), Phone(queued) });
        held!.Release();
        await batch.WaitAsync(TimeSpan.FromSeconds(20), ct);

        Assert.True(svc.IsDownloaded(Phone(kept)));
        Assert.False(svc.IsDownloaded(Phone(downloading[0])));
        Assert.False(svc.IsDownloaded(Phone(queued)));
        Assert.Equal(1, svc.DownloadedCount);
        Assert.Single(Directory.GetFiles(OfflineDir));
        Assert.Equal(new NoctisDownloadProgress(0, 1, 0, _audio.Length), last);   // removed is not failed

        // Asked for again later, it downloads as usual.
        await svc.DownloadAsync(new[] { Phone(queued) }, ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
        Assert.True(svc.IsDownloaded(Phone(queued)));
    }

    [Fact]
    public async Task ADownloadThatStalls_FailsThatSong_AndTheBatchCarriesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => new StallingDownload(NoctisHandlers.Sockets(accept), _t2.Id),
            AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a())
        {
            DownloadStallTimeout = TimeSpan.FromMilliseconds(300),
        };
        await svc.SyncNowAsync(ct);
        NoctisDownloadProgress? last = null;
        svc.DownloadProgress += (_, p) => last = p;

        await svc.DownloadAllAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);

        Assert.Equal(2, svc.DownloadedCount);
        Assert.False(svc.IsDownloaded(Phone(_t2)));
        Assert.Equal(new NoctisDownloadProgress(0, 2, 1, 2L * _audio.Length), last);
        Assert.Empty(Directory.GetFiles(OfflineDir, "*.part"));
    }

    [Fact]
    public async Task ADownloadOfASongWhoseFileIsGoneOnTheComputer_CountsAsMissing_NotAsAServerError()
    {
        // The owner's log (10-11): every "Download everything" item failed as "download: Server (HTTP 200)";
        // the desktop listed songs whose files no longer exist and answered error 70 for each.
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        _t2.FilePath = Path.Combine(_dir, "deleted since.flac");               // gone after the phone's catalog
        NoctisDownloadProgress? last = null;
        svc.DownloadProgress += (_, p) => last = p;

        await svc.DownloadAllAsync(ct);

        Assert.Equal(new NoctisDownloadProgress(0, 2, 1, 2L * _audio.Length, Missing: 1), last);
        Assert.False(svc.IsDownloaded(Phone(_t2)));
        Assert.Equal(NoctisErrorKind.FileMissing, NoctisServerClient.MapError(70, signingIn: false, "download").Kind);
        Assert.Equal(NoctisErrorKind.Server, NoctisServerClient.MapError(70, signingIn: false, "getSong").Kind);
        // The next catalog leaves it out, so the phone stops offering it.
        await svc.SyncNowAsync(ct);
        Assert.Null(_phoneLibrary.GetTrackById(_t2.Id));
    }

    [Fact]
    public async Task ANewDownloadBatch_CountsFromZero()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        NoctisDownloadProgress? first = null, last = null;
        svc.DownloadProgress += (_, p) => { first ??= p; last = p; };

        await svc.DownloadAsync(new[] { Phone(_t2), Phone(_t3) }, ct);

        Assert.Equal(new NoctisDownloadProgress(2, 0, 0, _audio.Length), first);   // "0 of 2", not "1 of 3"
        Assert.Equal(new NoctisDownloadProgress(0, 2, 0, 3L * _audio.Length), last);
    }

    [Fact]
    public async Task DownloadAll_FetchesEveryDesktopSong_AndRemoveAllEmptiesTheFolder()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        await svc.DownloadAllAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, svc.DownloadedCount);
        Assert.Equal(3L * _audio.Length, svc.DownloadedBytes);

        await svc.RemoveAllDownloadsAsync();
        Assert.Equal(0, svc.DownloadedCount);
        Assert.Empty(Directory.GetFiles(OfflineDir));
    }

    [Fact]
    public async Task ResolvePlaybackUri_AcceptsOnlyTheStrictDesktopSongPath()
    {
        var svc = await SignedInAsync();
        var hex = _t1.Id.ToString("N");
        var stream = svc.ResolvePlaybackUri("noctis-remote://tr-" + hex);
        Assert.Equal($"{_url}/rest/stream?id=tr-{hex}&c=NoctisAndroid&v=1.16.1", stream);
        Assert.DoesNotContain(svc.Account!.DeviceKey, stream);
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://tr-../../x"));
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://tr-" + hex.ToUpperInvariant()));
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://tr-" + hex + "/"));
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://tr-" + hex + "?apiKey=x"));
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://tr-" + _t1.Id.ToString("D")));
        Assert.Null(svc.ResolvePlaybackUri("noctis-remote://al-" + hex));
        Assert.Null(svc.ResolvePlaybackUri(Path.Combine(_dir, "song.flac")));
        Assert.Null(svc.ResolvePlaybackUri(""));
        Assert.Null(svc.ResolvePlaybackUri(null!));
    }

    // ── Favorites and ratings, both ways ─────────────────────────────────

    [Fact]
    public async Task PhoneFavorite_IsPushed_TheDesktopAppliesIt_AndNothingEchoesBack()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var p1 = Phone(_t1);

        p1.IsFavorite = true;
        p1.Rating = 4;
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { p1 });
        await Until(() => svc.PendingTrackCount == 1);

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.StateChangesPushed);
        var applied = Assert.Single(_desk.AppliedTracks, a => a.Id == _t1.Id);
        Assert.True(applied.State.Favorite);
        Assert.Equal(4, applied.State.Rating);
        Assert.Equal(0, applied.State.PlayCount);   // plays travel as scrobbles only
        Assert.Null(applied.State.LastPlayed);
        Assert.True(_t1.IsFavorite);
        Assert.Equal(4, _t1.Rating);
        Assert.Equal(0, svc.PendingTrackCount);

        var again = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, again.StateChangesPushed);
        Assert.Single(_desk.AppliedTracks, a => a.Id == _t1.Id);
        Assert.True(Phone(_t1).IsFavorite);
    }

    /// <summary>The phone's shell over this test's real phone library (no account wiring: the
    /// library's save reaches the account service through the recorder, as on the phone).</summary>
    private ShellViewModel PhoneShell()
    {
        var player = new FakeAudioPlayer();
        var history = new FakeHistoryLog();
        var nowPlaying = new NowPlayingViewModel(player, _phoneLibrary, _phonePersistence, history, marshal: a => a());
        return new ShellViewModel(
            new LibraryViewModel(_phoneLibrary, _phonePersistence, new MobileFixtures.NoPicker(), history, marshal: a => a()),
            nowPlaying,
            new LyricsPageViewModel(player, nowPlaying, new FakeTrackFiles(), _phonePersistence, work => Task.FromResult(work())));
    }

    [Fact]
    public async Task RatingFromTheSongMenu_IsPushed_TheDesktopAppliesIt_AndAClearFollows()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var shell = PhoneShell();
        var p1 = Phone(_t1);

        var menu = ContextSheetViewModel.ForTrack(shell, p1);
        Assert.True(menu.CanRate);
        await menu.RateCommand.ExecuteAsync(4);
        Assert.Equal(4, p1.Rating);
        await Until(() => svc.PendingTrackCount == 1);

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, result.StateChangesPushed);
        var applied = Assert.Single(_desk.AppliedTracks, a => a.Id == _t1.Id);
        Assert.Equal(4, applied.State.Rating);
        Assert.False(applied.State.Favorite);
        Assert.Equal(4, _t1.Rating);
        Assert.Equal(0, svc.PendingTrackCount);

        await ContextSheetViewModel.ForTrack(shell, Phone(_t1)).ClearRatingCommand.ExecuteAsync(null);
        await Until(() => svc.PendingTrackCount == 1);
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, _desk.AppliedTracks.Last(a => a.Id == _t1.Id).State.Rating);
        Assert.Equal(0, _t1.Rating);
    }

    // ── Snooze for a Month, both ways (Discord #mobile-beta) ─────────────

    [Fact]
    public async Task SnoozeFromTheSongMenu_IsPushed_TheDesktopAppliesIt_AndAnUnsnoozeFollows()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var shell = PhoneShell();

        var menu = ContextSheetViewModel.ForTrack(shell, Phone(_t1));
        Assert.True(menu.CanSnooze);
        Assert.False(menu.IsSnoozed);
        await menu.ToggleSnoozeCommand.ExecuteAsync(null);
        Assert.True(Phone(_t1).IsSnoozed);
        await Until(() => svc.PendingTrackCount == 1);

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, result.StateChangesPushed);
        var applied = Assert.Single(_desk.AppliedTracks, a => a.Id == _t1.Id);
        Assert.NotNull(applied.State.SnoozedUntil);
        Assert.True(_t1.IsSnoozed);
        Assert.Equal(0, svc.PendingTrackCount);
        Assert.Equal(0, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).StateChangesPushed);   // no echo

        var again = ContextSheetViewModel.ForTrack(shell, Phone(_t1));
        Assert.True(again.IsSnoozed);
        Assert.Equal("Unsnooze", again.SnoozeLabel);
        await again.ToggleSnoozeCommand.ExecuteAsync(null);
        Assert.False(Phone(_t1).IsSnoozed);
        await Until(() => svc.PendingTrackCount == 1);
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TrackSyncState.NotSnoozed, _desk.AppliedTracks.Last(a => a.Id == _t1.Id).State.SnoozedUntil);
        Assert.False(_t1.IsSnoozed);
        Assert.Equal(0, svc.PendingTrackCount);
    }

    [Fact]
    public async Task DesktopSnooze_IsPulled_AnUnsnoozeToo_AndNeitherIsRecordedAsAPhoneEdit()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        _t2.SnoozedUntil = DateTime.UtcNow.AddDays(30);
        _sync.RecordTrackStates(new[] { _t2 });
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.True(Phone(_t2).IsSnoozed);

        // The desktop's Settings › Snoozed Tracks › Un-snooze clears the date (null).
        _t2.SnoozedUntil = null;
        _sync.RecordTrackStates(new[] { _t2 });
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.False(Phone(_t2).IsSnoozed);

        await Task.Delay(300);
        Assert.Equal(0, svc.PendingTrackCount);
        Assert.Equal(0, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).StateChangesPushed);
        Assert.DoesNotContain(_desk.AppliedTracks, a => a.Id == _t2.Id);
    }

    [Fact]
    public async Task AFavoriteFromAPhoneThatSaysNothingAboutSnooze_LeavesTheDesktopSnoozeAlone()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var until = DateTime.UtcNow.AddDays(20);
        _t1.SnoozedUntil = until;   // snoozed on the desktop; this phone has not pulled it yet

        Phone(_t1).IsFavorite = true;   // the phone's song was never snoozed: its push has no snoozedUntil
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { Phone(_t1) });
        await Until(() => svc.PendingTrackCount == 1);
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        var applied = Assert.Single(_desk.AppliedTracks, a => a.Id == _t1.Id);
        Assert.True(applied.State.Favorite);
        Assert.Null(applied.State.SnoozedUntil);
        Assert.Equal(until, _t1.SnoozedUntil);
    }

    [Fact]
    public async Task DesktopChange_IsPulled_AndApplyingItIsNotRecordedAsAPhoneEdit()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        _t2.IsDisliked = true;
        _t2.Rating = 5;
        _t2.PlayCount = 9;
        _t2.LastPlayed = DateTime.UtcNow.AddMinutes(-5);
        _sync.RecordTrackStates(new[] { _t2 });

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        var p2 = Phone(_t2);
        Assert.True(result.StateChangesPulled >= 1);
        Assert.True(p2.IsDisliked);
        Assert.Equal(5, p2.Rating);
        Assert.Equal(9, p2.PlayCount);
        Assert.NotNull(p2.LastPlayed);

        // The library save of the applied state reaches the recorder; it must not queue a push.
        await Task.Delay(300);
        Assert.Equal(0, svc.PendingTrackCount);
        var again = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, again.StateChangesPushed);
        Assert.DoesNotContain(_desk.AppliedTracks, a => a.Id == _t2.Id);
    }

    [Fact]
    public async Task ALedgerLongerThanOnePage_IsFollowedToTheEnd()
    {
        // Five items (three songs, two playlists) at two per page: three pulls in one sync.
        _t1.Rating = 2; _t2.Rating = 4; _t3.IsDisliked = true;
        _sync.RecordTrackStates(new[] { _t1, _t2, _t3 });
        _deskPersistence.Playlists.Add(new Playlist { Name = "Second list", TrackIds = { _t2.Id }, ModifiedAt = DateTime.UtcNow });
        var svc = await SignedInAsync();

        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Playlists);
        Assert.Equal(2, Phone(_t1).Rating);
        Assert.Equal(4, Phone(_t2).Rating);
        Assert.True(Phone(_t3).IsDisliked);
        var again = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, again.StateChangesPulled);
    }

    [Fact]
    public async Task NewerPhoneEdit_WinsOverAnOlderDesktopItem()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        _t1.Rating = 1;
        _sync.RecordTrackStates(new[] { _t1 });          // desktop edit first…
        await Task.Delay(20);
        var p1 = Phone(_t1);
        p1.Rating = 5;                                    // …the phone's is later
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { p1 });
        await Until(() => svc.PendingTrackCount == 1);

        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5, Phone(_t1).Rating);
        Assert.Equal(5, _t1.Rating);
    }

    // ── Playlists ────────────────────────────────────────────────────────

    [Fact]
    public async Task SignInAgain_BringsBackWhatThePhoneLastEdited()
    {
        // 11-03 on the S23: a playlist last edited on the phone was gone after sign out + sign in.
        // The pull skipped the phone's own ledger entries ("echoes"), but sign-out had removed
        // its copies, so nothing brought them back.
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        var lists = await _phonePersistence.LoadPlaylistsAsync();
        var mix = lists.Single(p => p.Id == _deskMixId);
        mix.TrackIds.Add(_t2.Id);
        mix.ModifiedAt = DateTime.UtcNow;
        await _phonePersistence.SavePlaylistsAsync(lists);
        var p1 = Phone(_t1);
        p1.IsFavorite = true;
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { p1 });
        await Until(() => svc.PendingTrackCount == 1);
        await svc.SyncNowAsync(ct);
        Assert.Equal(new[] { _t1.Id, _t3.Id, _t2.Id }, _deskPersistence.Playlists.Single(p => p.Id == _deskMixId).TrackIds);

        await svc.SignOutAsync(removeDownloads: false, ct);
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);

        var again = await SignedInAsync();
        var result = await again.SyncNowAsync(ct);

        Assert.Equal(1, result.Playlists);
        Assert.Equal(new[] { _t1.Id, _t3.Id, _t2.Id },
            (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId).TrackIds);
        Assert.True(Phone(_t1).IsFavorite);
        Assert.Equal(0, (await again.SyncNowAsync(ct)).StateChangesPushed);   // applying them queued nothing
    }

    [Fact]
    public async Task Playlists_RoundTrip_DesktopToPhone_PhoneEditsBack_DesktopRenameAndDelete()
    {
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { new() { Name = "Phone only" } });
        var svc = await SignedInAsync();

        var first = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, first.Playlists);                  // the computer's, and the phone's own sent there
        var phoneLists = await _phonePersistence.LoadPlaylistsAsync();
        var mix = Assert.Single(phoneLists, p => p.Id == _deskMixId);
        Assert.Equal("Desk mix", mix.Name);
        Assert.Equal(new[] { _t1.Id, _t3.Id }, mix.TrackIds);
        Assert.Contains(phoneLists, p => p.Name == "Phone only");

        // Phone adds a song (what LibraryViewModel.AddToPlaylistAsync does).
        mix.TrackIds.Add(_t2.Id);
        mix.ModifiedAt = DateTime.UtcNow;
        await _phonePersistence.SavePlaylistsAsync(phoneLists);
        var second = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.True(second.StateChangesPushed >= 1);
        var applied = _desk.AppliedPlaylists.Last(a => a.Id == _deskMixId);
        Assert.Equal(new[] { _t1.Id, _t3.Id, _t2.Id }, applied.State.TrackIds);
        Assert.Equal(new[] { _t1.Id, _t3.Id, _t2.Id }, _deskPersistence.Playlists.Single(p => p.Id == _deskMixId).TrackIds);
        Assert.Single(_deskPersistence.Playlists, p => p.Name == "Phone only");

        // Desktop renames it.
        await Task.Delay(20);
        var deskMix = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        deskMix.Name = "Renamed";
        deskMix.ModifiedAt = DateTime.UtcNow;
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Renamed", (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId).Name);

        // A stale phone save that dropped it (in-memory list from before the sync) is repaired.
        await _phonePersistence.SavePlaylistsAsync((await _phonePersistence.LoadPlaylistsAsync()).Where(p => p.Id != _deskMixId).ToList());
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Contains(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId && p.Name == "Renamed");
        Assert.Contains(_deskPersistence.Playlists, p => p.Id == _deskMixId); // and never deleted on the desktop

        // Desktop deletes it: the tombstone removes it from the phone.
        _deskPersistence.Playlists.RemoveAll(p => p.Id == _deskMixId);
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var after = await _phonePersistence.LoadPlaylistsAsync();
        Assert.DoesNotContain(after, p => p.Id == _deskMixId);
        Assert.Contains(after, p => p.Name == "Phone only");
    }

    // ── Plays ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plays_AreQueuedAcrossRestarts_AndSentAsScrobbles()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);

        var playedAt = DateTime.UtcNow.AddMinutes(-3);
        svc.RecordPlay(Phone(_t1), playedAt);
        svc.RecordPlay(new Track { FilePath = Path.Combine(_dir, "local.mp3") }, DateTime.UtcNow); // not a desktop song
        Assert.Equal(1, svc.PendingPlayCount);
        var pendingFile = Path.Combine(AccountDir, "pending.json");
        await Until(() => File.Exists(pendingFile) && File.ReadAllText(pendingFile).Contains(_t1.Id.ToString("N")));

        var restarted = Restart();
        Assert.Equal(1, restarted.PendingPlayCount);
        var result = await restarted.SyncNowAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.PlaysSent);
        Assert.Equal(new[] { _t1.Id }, _desk.Scrobbled);
        // Sent with its own time (ms), not the sync's.
        var sentAt = Assert.Single(_desk.ScrobbleTimes);
        Assert.InRange((sentAt - playedAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, restarted.PendingPlayCount);
        var again = await restarted.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, again.PlaysSent);
        Assert.Single(_desk.Scrobbled);

        // The desktop's count comes back through the ledger.
        Assert.Equal(1, Phone(_t1).PlayCount);
    }

    /// <summary>
    /// The phone counts its own plays (NowPlayingViewModel.CountPlay, for Home's Most Played and
    /// Sort by Most Played). Shared (Share with Computer on), the computer counts the same play and
    /// sends it back: one play, not two. Not shared (ShellViewModel.RecordRemotePlay keeps it,
    /// RecordKeptPlay), the phone keeps its own on top of the computer's count.
    /// </summary>
    [Fact]
    public async Task APhoneCountedPlay_IsNotCountedTwice_ByTheSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var before = Phone(_t1).PlayCount;

        Phone(_t1).PlayCount++;                                  // counted on the phone
        svc.RecordPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-1));   // and shared
        var shared = await svc.SyncNowAsync(ct);
        Assert.Equal(1, shared.PlaysSent);
        Assert.Equal(before + 1, _t1.PlayCount);                 // the computer counted it
        Assert.Equal(before + 1, Phone(_t1).PlayCount);          // one play, not two

        Phone(_t1).PlayCount++;                                  // Share with Computer off: not sent
        svc.RecordKeptPlay(Phone(_t1), DateTime.UtcNow);
        await svc.SyncNowAsync(ct);
        Assert.Equal(before + 2, Phone(_t1).PlayCount);

        _t1.PlayCount = before + 9;                              // played more on the computer
        _t1.LastPlayed = DateTime.UtcNow;
        _sync.RecordTrackStates(new[] { _t1 });
        await svc.SyncNowAsync(ct);
        Assert.Equal(before + 10, Phone(_t1).PlayCount);         // the computer's 9 more + the phone's own
    }

    /// <summary>The computer's Statistics › Play History removes plays (PlaySync.Uncount lowers the
    /// song's count and "last played", and the ledger records it).</summary>
    private void RemovedOnComputer(Track t, int count, DateTime? lastPlayed = null)
    {
        t.PlayCount = count;
        if (lastPlayed is not null) t.LastPlayed = lastPlayed;
        _sync.RecordTrackStates(new[] { t });
    }

    /// <summary>
    /// The phone keeps no copy of the computer's play log: a desktop song's count on it is the
    /// computer's plus the phone's own plays the computer does not hold (PhoneCount). A removal
    /// there comes off at the phone's next sync (it was away meanwhile), once; the phone's own
    /// unsent and kept plays stay; nothing goes below the computer's.
    /// </summary>
    [Fact]
    public async Task PlaysRemovedOnTheComputer_ComeOffThePhonesCount_AtItsNextSync_Once()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);

        Phone(_t3).PlayCount++;                                  // a shared phone play
        svc.RecordPlay(Phone(_t3), DateTime.UtcNow.AddMinutes(-2));
        await svc.SyncNowAsync(ct);
        Assert.Equal(6, _t3.PlayCount);
        Phone(_t3).PlayCount++;                                  // Share with Computer off: the phone's alone
        svc.RecordKeptPlay(Phone(_t3), DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(7, Phone(_t3).PlayCount);

        // The phone is away while the computer removes two plays (the phone's shared one among them).
        RemovedOnComputer(_t3, 4);
        await svc.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);                   // 4 on the computer + the phone's own
        await svc.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);                   // not taken off twice

        // Played and removed on the computer between two syncs: the phone never counted it.
        RemovedOnComputer(_t3, 5);
        RemovedOnComputer(_t3, 4);
        await svc.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);

        // Across a restart (sync.json), with a phone play queued while the computer removes one.
        var restarted = Restart();
        Phone(_t3).PlayCount++;
        restarted.RecordPlay(Phone(_t3), DateTime.UtcNow.AddMinutes(-1));
        RemovedOnComputer(_t3, 3);
        await restarted.SyncNowAsync(ct);
        Assert.Equal(4, _t3.PlayCount);                          // the computer counted the phone's play
        Assert.Equal(5, Phone(_t3).PlayCount);                   // 3 + the sent play + the phone's own
        await restarted.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);

        // Everything removed there: the phone's own play stays, nothing goes below it.
        RemovedOnComputer(_t3, 0);
        await restarted.SyncNowAsync(ct);
        Assert.Equal(1, Phone(_t3).PlayCount);
        RemovedOnComputer(_t3, 2);                               // played there again
        await restarted.SyncNowAsync(ct);
        Assert.Equal(3, Phone(_t3).PlayCount);
    }

    /// <summary>A phone from before this rule: what it counted past the computer is read once as its
    /// own plays of no known time (a removal made meanwhile cannot be told from them), and a
    /// queued play with the computer's count far higher never lowers anything.</summary>
    [Fact]
    public async Task APhoneSyncedBeforeThisRule_KeepsWhatItCounted_AndFollowsFromThen()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Phone(_t3).PlayCount++;                                  // a play an older phone kept (no record of it)
        Phone(_t1).PlayCount++;                                  // and one queued for the computer
        svc.RecordPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-1));
        var syncFile = Path.Combine(AccountDir, "sync.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(syncFile))!.AsObject();
        Assert.True(node.Remove("countsKnown"));                 // as an older phone wrote it
        node.Remove("kept");
        node.Remove("extra");
        File.WriteAllText(syncFile, node.ToJsonString());
        await Until(() => File.ReadAllText(Path.Combine(AccountDir, "pending.json")).Contains(_t1.Id.ToString("N")));

        _t1.PlayCount = 12;                                      // played far more on the computer
        RemovedOnComputer(_t3, 4);
        var updated = Restart();
        await updated.SyncNowAsync(ct);
        Assert.Equal(13, _t1.PlayCount);
        Assert.Equal(13, Phone(_t1).PlayCount);                  // the computer's, the sent play in it
        Assert.Equal(6, Phone(_t3).PlayCount);                   // 4 + the 2 it counted past the computer

        RemovedOnComputer(_t3, 3);
        await updated.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);
        await updated.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);
    }

    [Theory]
    [InlineData(4, 1, 0, 5)]
    [InlineData(0, 1, 0, 1)]
    [InlineData(-3, 0, 0, 0)]
    [InlineData(3, 1, 2, 6)]
    public void PhoneCount_IsTheComputersPlusThePhonesOwn(int desktop, int own, int extra, int expected) =>
        Assert.Equal(expected, NoctisAccountService.PhoneCount(desktop, own, extra));

    // ── "Last played" follows the computer ──

    /// <summary>The computer removes a song's latest play: its "last played" goes back there, and on
    /// the phone at its next sync. Never behind a play the phone kept: then that one's time.</summary>
    [Fact]
    public async Task LastPlayed_GoesBack_WhenTheComputersLatestPlayIsRemoved_NeverBehindAPhonePlay()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        DateTime early = now.AddHours(-3), kept = now.AddHours(-2), late = now.AddMinutes(-20), later = now.AddMinutes(-10);
        _t3.LastPlayed = early;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Equal(early, Phone(_t3).LastPlayed);

        RemovedOnComputer(_t3, 6, late);                         // played on the computer
        await svc.SyncNowAsync(ct);
        Assert.Equal((6, late), (Phone(_t3).PlayCount, Phone(_t3).LastPlayed));
        RemovedOnComputer(_t3, 5, early);                        // that play removed there
        await svc.SyncNowAsync(ct);
        Assert.Equal((5, early), (Phone(_t3).PlayCount, Phone(_t3).LastPlayed));

        // A play kept on the phone, then the computer's later one played and removed.
        Phone(_t3).PlayCount++;
        Phone(_t3).LastPlayed = kept;
        svc.RecordKeptPlay(Phone(_t3), kept);
        RemovedOnComputer(_t3, 6, later);
        await svc.SyncNowAsync(ct);
        Assert.Equal((7, later), (Phone(_t3).PlayCount, Phone(_t3).LastPlayed));
        RemovedOnComputer(_t3, 5, early);
        await svc.SyncNowAsync(ct);
        Assert.Equal((6, kept), (Phone(_t3).PlayCount, Phone(_t3).LastPlayed));

        // Every play gone there and none kept: never played.
        var other = Phone(_t2);
        RemovedOnComputer(_t2, 1, late);
        await svc.SyncNowAsync(ct);
        Assert.Equal(late, other.LastPlayed);
        RemovedOnComputer(_t2, 0);
        _t2.LastPlayed = null;
        await svc.SyncNowAsync(ct);
        Assert.Equal((0, (DateTime?)null), (other.PlayCount, other.LastPlayed));
    }

    [Theory]
    [InlineData(5, 3, null, false, 3)]       // the computer's, back
    [InlineData(5, 3, 4, false, 4)]          // a later own play wins
    [InlineData(5, null, 4, false, 4)]
    [InlineData(5, 3, null, true, 5)]        // own plays of no known time: it only moves on
    [InlineData(2, 3, null, true, 3)]
    public void FollowLastPlayed_TakesTheLaterOfTheComputersAndThePhonesOwn(int phoneHour, int? desktopHour, int? ownHour, bool unknownOwn, int expectedHour)
    {
        var day = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        DateTime? At(int? h) => h is { } v ? day.AddHours(v) : null;
        Assert.Equal(At(expectedHour), NoctisAccountService.FollowLastPlayed(At(phoneHour), 3, At(desktopHour), At(ownHour), unknownOwn));
    }

    [Fact]
    public void FollowLastPlayed_NoPlayAnywhere_IsNeverPlayed() =>
        Assert.Null(NoctisAccountService.FollowLastPlayed(DateTime.UtcNow, 0, null, null, unknownOwn: false));

    // ── The ledger a moment behind the catalog ──

    /// <summary>
    /// A removal on the computer lowers the song at once (the catalog reads it live) while its ledger
    /// record comes from LibraryService.SaveTrackUserStateAsync's background task a moment later. A
    /// sync between them pulled the older record (the removed play still in it) after the catalog:
    /// the phone showed the play again until its next sync. A song the catalog listed is now the
    /// catalog's alone.
    /// </summary>
    [Fact]
    public async Task ALedgerRecordOlderThanTheCatalog_DoesNotPutARemovedPlayBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        _t3.LastPlayed = now.AddHours(-3);
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        RemovedOnComputer(_t3, 6, now.AddMinutes(-5));           // played there, recorded in the ledger
        _t3.PlayCount = 5;                                       // removed there, its record not written yet
        _t3.LastPlayed = now.AddHours(-3);
        await svc.SyncNowAsync(ct);
        Assert.Equal((5, now.AddHours(-3)), (Phone(_t3).PlayCount, Phone(_t3).LastPlayed));
        _sync.RecordTrackStates(new[] { _t3 });                  // the record lands
        await svc.SyncNowAsync(ct);
        Assert.Equal(5, Phone(_t3).PlayCount);
    }

    // ── Sent plays the computer does not count ──

    /// <summary>The scrobble's reply is lost after the computer counted it: the phone sends it again,
    /// the computer counts it once (the retry guard), says it holds it and gives the song's count,
    /// which the phone's follows (the catalog read before the resend had it and the queue too).</summary>
    [Fact]
    public async Task ARetriedPlay_TheComputerAlreadyCounted_IsOnePlay()
    {
        var ct = TestContext.Current.CancellationToken;
        var lost = 0;
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => new LostReply(NoctisHandlers.Sockets(accept),
            r => r.RequestUri!.AbsolutePath.Contains("/scrobble", StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref lost, 1) == 0),
            AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());
        var fingerprint = await svc.ProbeFingerprintAsync(_url, ct);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, ct);
        await svc.SyncNowAsync(ct);
        var before = _t1.PlayCount;
        Phone(_t1).PlayCount++;
        svc.RecordPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-1));
        // The lost reply reads as the computer unreachable: the sync runs again (RunSyncAsync), its
        // catalog already holding the play while the queue still has it, and sends it again.
        try { await svc.SyncNowAsync(ct); } catch (NoctisServerException) { await svc.SyncNowAsync(ct); }
        Assert.Equal(1, lost);
        Assert.Equal(before + 1, _t1.PlayCount);                 // the retry counted once
        Assert.Equal(before + 1, Phone(_t1).PlayCount);          // and the phone shows it once
        await svc.SyncNowAsync(ct);
        Assert.Equal(before + 1, Phone(_t1).PlayCount);
    }

    /// <summary>A play of a song the computer no longer has is not counted there: the phone keeps it
    /// as its own, so when the song is back the phone's count still holds it. Shown for this
    /// computer (it says so: noctisCounted) and an older one (it does not: the catalog read next
    /// does not list the song).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlayOfASongTheComputerNoLongerHas_StaysThePhones(bool olderComputer)
    {
        var ct = TestContext.Current.CancellationToken;
        OlderComputer? older = null;
        var svc = olderComputer
            ? new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => older = new OlderComputer(NoctisHandlers.Sockets(accept)),
                AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a())
            : Restart();
        var fingerprint = await svc.ProbeFingerprintAsync(_url, ct);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, ct);
        await svc.SyncNowAsync(ct);
        var desk = _t2.PlayCount;
        Phone(_t2).PlayCount++;
        svc.RecordPlay(Phone(_t2), DateTime.UtcNow.AddMinutes(-1));
        _desk.Show(_t1, _t3);                                    // gone from the computer before the phone syncs
        await svc.SyncNowAsync(ct);
        Assert.Equal(desk, _t2.PlayCount);                       // not counted there
        if (olderComputer) Assert.True(older!.StrippedScrobbles > 0);
        _desk.Show(_t1, _t2, _t3);
        await svc.SyncNowAsync(ct);
        Assert.Equal(desk + 1, Phone(_t2).PlayCount);            // the phone's play kept
        await svc.SyncNowAsync(ct);
        Assert.Equal(desk + 1, Phone(_t2).PlayCount);
    }

    /// <summary>A play under the computer's "Scrobble after" rule (verdict no) and one sent while the
    /// computer has sync switched off: the computer counts both, so the phone shows each once.</summary>
    [Fact]
    public async Task PlaysUnderTheScrobbleRule_AndWithSyncOffThere_AreCountedOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var before = _t1.PlayCount;
        Phone(_t1).PlayCount++;
        svc.RecordStartedPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-3));
        svc.DecidePlay(Phone(_t1), PlayScrobble.No);             // too short to scrobble
        await svc.SyncNowAsync(ct);
        Assert.Equal(before + 1, _t1.PlayCount);
        Assert.Equal(before + 1, Phone(_t1).PlayCount);

        _deskSettings.SyncEnabled = false;
        Phone(_t1).PlayCount++;
        svc.RecordPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-1));
        await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(ct));
        Assert.Equal(before + 2, _t1.PlayCount);
        Assert.Equal(before + 2, Phone(_t1).PlayCount);
        await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(ct));
        Assert.Equal(before + 2, Phone(_t1).PlayCount);
    }

    /// <summary>The requests <paramref name="lose"/> picks reach the computer; their replies are lost.</summary>
    private sealed class LostReply(HttpMessageHandler inner, Func<HttpRequestMessage, bool> lose) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (lose(request)) throw new HttpRequestException("connection reset");
            return response;
        }
    }

    /// <summary>A computer from before noctisCounted / noctisPlayed / played: the replies without them.</summary>
    private sealed class OlderComputer(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int StrippedScrobbles;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            var path = request.RequestUri!.AbsolutePath;
            if (!(path.Contains("/scrobble", StringComparison.OrdinalIgnoreCase) || path.Contains("getScanStatus", StringComparison.OrdinalIgnoreCase)
                || path.Contains("search3", StringComparison.OrdinalIgnoreCase)) || response.Content is null) return response;
            var body = await response.Content.ReadAsStringAsync(ct);
            if (System.Text.Json.Nodes.JsonNode.Parse(body) is not { } node) return response;
            Strip(node);
            if (path.Contains("/scrobble", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref StrippedScrobbles);
            var content = new StringContent(node.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            response.Content = content;
            return response;
        }

        private static void Strip(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonObject o)
            {
                foreach (var key in new[] { "noctisCounted", "noctisPlayed", "played" }) o.Remove(key);
                foreach (var (_, v) in o.ToList()) Strip(v);
            }
            else if (node is System.Text.Json.Nodes.JsonArray a)
                foreach (var v in a) Strip(v);
        }
    }

    [Fact]
    public async Task StartedPlays_WaitForTheirVerdict_AndOnlyThroughComputerCountedOnesAreForwarded_Once()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Null(svc.ComputerScrobbling);                              // this computer does not say

        // Through Computer, counted: held while it plays, then sent on by the computer, once.
        svc.RecordStartedPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-9));
        Assert.Equal(0, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).PlaysSent);
        Assert.Equal(1, svc.PendingPlayCount);
        svc.DecidePlay(Phone(_t1), PlayScrobble.Computer);
        Assert.Equal(1, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).PlaysSent);
        Assert.Equal(new[] { _t1.Id }, _desk.Forwarded);

        // Skipped (the next song started before it counted), and sent by the phone itself: counted only.
        svc.RecordStartedPlay(Phone(_t2), DateTime.UtcNow.AddMinutes(-6));
        svc.RecordStartedPlay(Phone(_t3), DateTime.UtcNow.AddMinutes(-5));
        svc.DecidePlay(Phone(_t3), PlayScrobble.Phone);
        svc.DecidePlay(Phone(_t2), PlayScrobble.Computer);                // too late: already decided as skipped
        Assert.Equal(2, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).PlaysSent);
        Assert.Equal(new[] { _t1.Id }, _desk.Forwarded);
        Assert.Equal(3, _desk.Scrobbled.Count);

        // A play held when the app went away can no longer be decided: counted, never forwarded.
        svc.RecordStartedPlay(Phone(_t1), DateTime.UtcNow.AddMinutes(-2));
        var pendingFile = Path.Combine(AccountDir, "pending.json");
        await Until(() => File.Exists(pendingFile) && File.ReadAllText(pendingFile).Contains("pending"));
        var restarted = Restart();
        restarted.DecidePlay(Phone(_t1), PlayScrobble.Computer);
        Assert.Equal(1, (await restarted.SyncNowAsync(TestContext.Current.CancellationToken)).PlaysSent);
        Assert.Equal(new[] { _t1.Id }, _desk.Forwarded);
        Assert.Equal(4, _desk.Scrobbled.Count);

        // The computer says where it sends them: the next sync keeps it.
        _desk.ScrobbleServices = (true, false);
        await restarted.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new ComputerScrobbling(true, false), restarted.ComputerScrobbling);

        // 12-13: and its "Don't scrobble" list, which the phone keeps over a restart (and leaves
        // out of the plays it sends itself, PhoneScrobblingTests).
        var keys = new[] { Noctis.Helpers.ScrobbleExclusionKeys.ForTrack(_t1.Id), Noctis.Helpers.ScrobbleExclusionKeys.ForArtist("Someone") };
        _desk.ScrobbleExcluded = keys;
        await restarted.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new ComputerScrobbling(true, false, keys), restarted.ComputerScrobbling);
        Assert.Equal(keys, Restart().ComputerScrobbling?.Excluded);
    }

    [Fact]
    public async Task Plays_ReachTheDisk_EvenWhileSomethingIsReadingThePendingFile()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        var pendingFile = Path.Combine(AccountDir, "pending.json");
        Assert.True(File.Exists(pendingFile));

        // A reader (virus scanner, indexer) holding the file open the way File.ReadAllText does:
        // Windows refuses to replace it until the handle goes, so the save must wait it out.
        using (new FileStream(pendingFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            svc.RecordPlay(Phone(_t1), DateTime.UtcNow);
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }

        // Our own read can land while the save is replacing the file: that is "not yet".
        await Until(() =>
        {
            try { return File.ReadAllText(pendingFile).Contains(_t1.Id.ToString("N")); }
            catch (IOException) { return false; }
        });
        Assert.Equal(1, Restart().PendingPlayCount);
    }

    // ── Failures and sign-out ────────────────────────────────────────────

    [Fact]
    public async Task SyncOff_StillImportsTheCatalog_ThenReportsSyncDisabled()
    {
        _deskSettings.SyncEnabled = false;
        var svc = await SignedInAsync();

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(TestContext.Current.CancellationToken));

        Assert.Equal(NoctisErrorKind.SyncDisabled, ex.Kind);
        Assert.Equal(3, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));
        Assert.True(svc.IsSignedIn);
        Assert.False(svc.IsSyncing);
    }

    [Fact]
    public async Task RejectedKey_SignsOutLocally_KeepingTheLibraryAndDownloads()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        await svc.DownloadAsync(new[] { Phone(_t1) }, TestContext.Current.CancellationToken);

        // The desktop removes this phone (Settings → Account & Devices → Remove).
        Assert.True(_users.RevokeDevice("alice", svc.DeviceId));
        var changed = 0;
        svc.StateChanged += (_, _) => Interlocked.Increment(ref changed);
        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(TestContext.Current.CancellationToken));

        Assert.Equal(NoctisErrorKind.SignedOut, ex.Kind);
        Assert.False(svc.IsSignedIn);
        Assert.False(File.Exists(Path.Combine(AccountDir, "account.json")));
        Assert.True(changed > 0);
        Assert.Equal(3, _phoneLibrary.Tracks.Count(t => t.SourceType == SourceType.NoctisServer));
        // Downloads stay and still resolve; streaming needs an account.
        Assert.NotNull(svc.ResolvePlaybackUri(RemotePath(_t1)));
        Assert.Null(svc.ResolvePlaybackUri(RemotePath(_t2)));

        // Signing in again works and picks up where it left off.
        var fingerprint = await svc.ProbeFingerprintAsync(_url, TestContext.Current.CancellationToken);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, TestContext.Current.CancellationToken);
        Assert.Equal(3, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).Songs);
    }

    /// <summary>The desktop's player for the remote tests: always the same song.</summary>
    private sealed class StillRemote : IServerRemote
    {
        public Task<RemoteSnapshot> SnapshotAsync(int upNextLimit) => Task.FromResult(new RemoteSnapshot(
            new RemoteTrack(Guid.NewGuid(), AlbumA, "Alpha", "The Xylophones", "First", 200_000),
            true, 1000, 200_000, 50, false, RemoteRepeat.Off, Array.Empty<RemoteTrack>(), 0));

        public Task<bool> ControlAsync(RemoteCommand command) => Task.FromResult(true);
    }

    /// <summary>Discord beta 11-22 ("Remote is not working for me"; the reply: sign out and in).
    /// Only a sync tried the computer's other addresses: once the address the phone signed in
    /// through stopped answering, Remote said "Can't reach" and Try Again asked the same dead
    /// address until a sync ran or the user signed in again. An ask now moves too.</summary>
    [Fact]
    public async Task RemoteAsk_ThatCannotReachTheAddress_MovesToTheComputersOtherAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        _server.Remote = new StillRemote();
        var first = await SignedInAsync();
        var dead = "http://127.0.0.1:1";
        new NoctisAccountStore(AccountDir).SaveAccount(first.Account! with { ServerUrl = dead, OtherServerUrls = new[] { _url } });

        var svc = Restart();
        var state = await svc.GetComputerPlaybackAsync(withQueue: false, ct);

        Assert.Equal("Alpha", state.Track!.Title);
        Assert.Equal(_url, svc.Account!.ServerUrl);
        Assert.Equal(_url, new NoctisAccountStore(AccountDir).LoadAccount()!.ServerUrl);
    }

    /// <summary>The computer got a new address from the router, one the QR code never carried:
    /// every saved address failed and only signing in again helped. Now the phone asks the rest of
    /// the saved address's network on the same port, and moves to where the same pinned computer
    /// answers. Here the computer listens on 127.0.0.1 only and the phone knows it as 127.0.0.2.</summary>
    [Fact]
    public async Task RemoteAsk_WhenNoSavedAddressAnswers_FindsTheComputerNearby()
    {
        var ct = TestContext.Current.CancellationToken;
        _server.Remote = new StillRemote();
        var first = await SignedInAsync();
        var port = _server.Port;
        await _server.StopAsync();
        await _server.StartAsync(port, certificate: null, ct, System.Net.IPAddress.Loopback);
        var moved = $"http://127.0.0.2:{port}";
        new NoctisAccountStore(AccountDir).SaveAccount(first.Account! with { ServerUrl = moved, OtherServerUrls = Array.Empty<string>() });

        var svc = Restart();
        var state = await svc.GetComputerPlaybackAsync(withQueue: false, ct);

        Assert.Equal("Alpha", state.Track!.Title);
        Assert.Equal(_url, svc.Account!.ServerUrl);
        Assert.Contains(moved, svc.Account.OtherServerUrls);
        Assert.Equal(_url, new NoctisAccountStore(AccountDir).LoadAccount()!.ServerUrl);
    }

    /// <summary>The neighbourhood asked: the rest of each saved private address's /24 on its port;
    /// nothing for a name, a public address or IPv6; never a saved address twice.</summary>
    [Fact]
    public void NearbyAddresses_AreTheSavedPrivateNetworksOnly()
    {
        var near = NoctisAccountService.NearbyAddresses(new[] { "https://192.168.1.20:5443", "https://192.168.1.30:5443" }).ToList();
        Assert.Equal(252, near.Count);
        Assert.DoesNotContain("https://192.168.1.20:5443", near);
        Assert.DoesNotContain("https://192.168.1.30:5443", near);
        Assert.Contains("https://192.168.1.21:5443", near);
        Assert.All(near, u => Assert.StartsWith("https://192.168.1.", u));
        Assert.Equal(253, NoctisAccountService.NearbyAddresses(new[] { "https://10.0.5.9:5443" }).Count());
        Assert.Equal(253, NoctisAccountService.NearbyAddresses(new[] { "https://172.20.1.9:5443" }).Count());
        Assert.Empty(NoctisAccountService.NearbyAddresses(new[] { "https://studio-pc.lan:5443", "https://8.8.8.8:5443", "https://[fe80::1]:5443", "https://172.32.0.1:5443" }));
    }

    /// <summary>A key the desktop removed: Remote said "signed out" while the Account page still
    /// showed the phone signed in (and offered Remote again) until a sync noticed. Now the
    /// remote's ask forgets the account as a sync, upload or download does.</summary>
    [Fact]
    public async Task RemoteAsk_WithARejectedKey_SignsOutLocally()
    {
        var ct = TestContext.Current.CancellationToken;
        _server.Remote = new StillRemote();
        var svc = await SignedInAsync();
        Assert.True(_users.RevokeDevice("alice", svc.DeviceId));

        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.GetComputerPlaybackAsync(withQueue: false, ct));

        Assert.Equal(NoctisErrorKind.SignedOut, ex.Kind);
        Assert.False(svc.IsSignedIn);
        Assert.True(svc.WasSignedOutByComputer);
    }

    [Fact]
    public async Task SignOut_RemovesDesktopSongs_TheirPlaylists_Downloads_AndTheAccount()
    {
        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, TestContext.Current.CancellationToken);
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { new() { Name = "Phone only" } });
        var svc = await SignedInAsync();
        var deviceId = svc.DeviceId;
        var key = svc.Account!.DeviceKey;
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        await svc.DownloadAsync(new[] { Phone(_t1) }, TestContext.Current.CancellationToken);
        svc.RecordPlay(Phone(_t2), DateTime.UtcNow);
        Assert.Equal(4, _phoneLibrary.Tracks.Count);

        await svc.SignOutAsync(removeDownloads: true, TestContext.Current.CancellationToken);

        Assert.Null(_users.ByApiKey(key));                // revoked on the desktop too
        Assert.False(svc.IsSignedIn);
        Assert.Null(svc.Account);
        Assert.False(File.Exists(Path.Combine(AccountDir, "account.json")));
        Assert.False(File.Exists(Path.Combine(AccountDir, "sync.json")));
        Assert.Equal(SourceType.Local, Assert.Single(_phoneLibrary.Tracks).SourceType);
        Assert.Equal("Phone only", Assert.Single(await _phonePersistence.LoadPlaylistsAsync()).Name);
        Assert.Empty(Directory.GetFiles(OfflineDir));
        Assert.Equal(0, svc.DownloadedCount);
        Assert.Equal(0, svc.PendingPlayCount);
        Assert.Null(svc.ResolvePlaybackUri(RemotePath(_t1)));
        await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(TestContext.Current.CancellationToken));
        // The install keeps its device id for the next sign-in.
        Assert.Equal(deviceId, Restart().DeviceId);
    }

    /// <summary>The Library tab over the phone's real library and playlists.json.</summary>
    private async Task<LibraryViewModel> LibraryTabAsync()
    {
        var tab = new LibraryViewModel(_phoneLibrary, _phonePersistence, new MobileFixtures.NoPicker(), marshal: a => a());
        await tab.InitializeAsync();
        return tab;
    }

    [Fact]
    public async Task SignOut_TheLibraryTabReloadsPlaylists_AfterTheDesktopOnesAreGone()
    {
        var ct = TestContext.Current.CancellationToken;
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { new() { Name = "Phone only" } });
        using var rig = MobileFixtures.MakeRig();
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        var shell = new ShellViewModel(tab, rig.Shell.Player, rig.Shell.Lyrics) { Account = svc, Marshal = a => a() };
        await svc.SyncNowAsync(ct);
        await Until(() => tab.Playlists.Any(p => p.Id == _deskMixId));

        await svc.SignOutAsync(removeDownloads: false, ct);

        await Until(() => tab.Playlists.All(p => p.Id != _deskMixId));
        Assert.Equal("Phone only", Assert.Single(tab.Playlists).Name);
        // A phone edit afterwards does not write them back.
        await tab.CreatePlaylistAsync("After");
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        GC.KeepAlive(shell);
    }

    /// <summary>
    /// Owner 10-20, the phone's playlist editing through the real server and ledger: Rename and
    /// Remove from Playlist (LibraryViewModel's, as the phone's menus run them) reach the
    /// desktop's playlists.json on the next sync; Delete Playlist sends a tombstone, so the
    /// desktop deletes it too and the next sync no longer restores it (it did: "missing" was
    /// read as a stale save's loss), even when a stale save brings the phone's copy back.
    /// A playlist made on the phone goes there too (12-14); one not sent yet has no delete to send.
    /// </summary>
    [Fact]
    public async Task PhonePlaylistRenameRemoveAndDelete_ReachTheDesktop()
    {
        var ct = TestContext.Current.CancellationToken;
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await tab.ReloadPlaylistsAsync();
        var mix = tab.Playlists.Single(p => p.Id == _deskMixId);
        Assert.True(svc.IsSyncedPlaylist(_deskMixId));

        await Task.Delay(20, ct);
        await tab.RenamePlaylistAsync(mix, "Phone named");
        await tab.RemoveFromPlaylistAsync(mix, new[] { Phone(_t3) });
        var phoneOnly = await tab.CreatePlaylistAsync("Phone only");
        Assert.False(svc.IsSyncedPlaylist(phoneOnly.Id));
        await svc.SyncNowAsync(ct);
        var desk = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        Assert.Equal("Phone named", desk.Name);
        Assert.Equal(new[] { _t1.Id }, desk.TrackIds);
        Assert.Contains(_deskPersistence.Playlists, p => p.Id == phoneOnly.Id && p.Name == "Phone only");
        Assert.True(svc.IsSyncedPlaylist(phoneOnly.Id));

        // Delete: what ShellViewModel.DeletePlaylistAsync does.
        var stale = await _phonePersistence.LoadPlaylistsAsync();   // a copy from before the delete
        await Task.Delay(20, ct);
        svc.RecordPlaylistDeleted(_deskMixId);
        var notSent = await tab.CreatePlaylistAsync("Not sent yet");
        svc.RecordPlaylistDeleted(notSent.Id);                      // ignored: not on the computer yet
        await tab.DeletePlaylistAsync(mix);
        await _phonePersistence.SavePlaylistsAsync(stale);          // a stale save brings it back
        await svc.SyncNowAsync(ct);
        Assert.DoesNotContain(_deskPersistence.Playlists, p => p.Id == _deskMixId);
        Assert.True(_desk.AppliedPlaylists.Last(a => a.Id == _deskMixId).State.Deleted);
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.False(svc.IsSyncedPlaylist(_deskMixId));

        // And it stays gone: no later sync, nor a restart, restores it.
        var restarted = Restart();
        await restarted.SyncNowAsync(ct);
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.DoesNotContain(_deskPersistence.Playlists, p => p.Id == _deskMixId);
        Assert.Contains(await _phonePersistence.LoadPlaylistsAsync(), p => p.Name == "Phone only");
    }

    /// <summary>Last writer wins for a delete too: the desktop editing the playlist after the
    /// phone deleted it (before the phone synced) keeps it, on both.</summary>
    [Fact]
    public async Task PhoneDelete_ThenADesktopEditAfterIt_TheEditWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        svc.RecordPlaylistDeleted(_deskMixId);
        await _phonePersistence.SavePlaylistsAsync((await _phonePersistence.LoadPlaylistsAsync()).Where(p => p.Id != _deskMixId).ToList());
        await Task.Delay(20, ct);
        var desk = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        desk.Name = "Edited later";
        desk.ModifiedAt = DateTime.UtcNow;

        await svc.SyncNowAsync(ct);
        Assert.Contains(_deskPersistence.Playlists, p => p.Id == _deskMixId);
        Assert.Equal("Edited later", (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId).Name);
        await svc.SyncNowAsync(ct);   // the delete is settled, not sent later
        Assert.Contains(_deskPersistence.Playlists, p => p.Id == _deskMixId);
    }

    [Fact]
    public async Task PhonePlaylistEdits_GoOntoWhatTheSyncWrote_NotOntoTheTabsOldCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        var tab = await LibraryTabAsync();             // read before the first sync: no desktop playlist
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);                     // writes "Desk mix"; nothing reloads the tab here

        await tab.CreatePlaylistAsync("Phone list");

        var saved = await _phonePersistence.LoadPlaylistsAsync();
        Assert.Contains(saved, p => p.Id == _deskMixId);
        Assert.Contains(saved, p => p.Name == "Phone list");

        // The tab (or an open sheet) holds a copy; the desktop renames the playlist meanwhile.
        await tab.ReloadPlaylistsAsync();
        var held = tab.Playlists.Single(p => p.Id == _deskMixId);
        await Task.Delay(20, ct);
        var deskMix = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        deskMix.Name = "Renamed";
        deskMix.ModifiedAt = DateTime.UtcNow;
        await svc.SyncNowAsync(ct);

        await tab.AddToPlaylistAsync(held, new[] { Phone(_t2) });

        var mix = (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId);
        Assert.Equal("Renamed", mix.Name);
        Assert.Equal(new[] { _t1.Id, _t3.Id, _t2.Id }, mix.TrackIds);
        Assert.Contains(await _phonePersistence.LoadPlaylistsAsync(), p => p.Name == "Phone list");
    }

    [Fact]
    public async Task SignOut_KeepingDownloads_LeavesTheFiles()
    {
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        await svc.DownloadAsync(new[] { Phone(_t1) }, TestContext.Current.CancellationToken);

        await svc.SignOutAsync(removeDownloads: false, TestContext.Current.CancellationToken);

        Assert.Single(Directory.GetFiles(OfflineDir));
        Assert.Equal(1, svc.DownloadedCount);
    }

    /// <summary>
    /// Sign out with Also Remove Downloads off: the desktop songs leave the library but the
    /// downloaded ones, which stay and play. The song lists offered the Downloaded filter with no
    /// downloaded song left in the library, where it could only empty the list. Offered while
    /// signed in, or while a listed song is.
    /// </summary>
    [Fact]
    public async Task SignOutKeepingDownloads_TheSongListsNoLongerOfferAnAlwaysEmptyDownloadedFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        var player = new FakeAudioPlayer();
        var nowPlaying = new NowPlayingViewModel(player, _phoneLibrary, _phonePersistence, new FakeHistoryLog(), marshal: a => a());
        var shell = new ShellViewModel(
            new LibraryViewModel(_phoneLibrary, _phonePersistence, new MobileFixtures.NoPicker(), new FakeHistoryLog(), marshal: a => a()),
            nowPlaying,
            new LyricsPageViewModel(player, nowPlaying, new FakeTrackFiles(), _phonePersistence, work => Task.FromResult(work())))
        {
            Account = svc,
            Marshal = a => a(),
        };
        await shell.Library.InitializeAsync();
        var songs = new SongListPageViewModel(shell, "Songs", () => shell.Library.Songs);
        Assert.True(songs.CanFilterDownloaded);
        songs.OnlyDownloaded = true;
        Assert.Equal(1, songs.SongCount);

        await svc.SignOutAsync(removeDownloads: false, ct);
        songs.Refresh();

        Assert.Equal(1, svc.DownloadedCount);       // the file is kept
        Assert.Equal(1, songs.TotalCount);           // and its song with it; the others left the library
        Assert.True(songs.CanFilterDownloaded);
        Assert.Equal(1, songs.SongCount);

        // With the kept download removed too, the filter could only empty the list: it goes.
        await svc.RemoveDownloadsAsync(svc.NotOnComputerTracks);
        songs.Refresh();
        Assert.Equal(0, songs.TotalCount);
        Assert.False(songs.CanFilterDownloaded);
        Assert.False(songs.OnlyDownloaded);          // a filter that is gone does not stay on
    }

    // ── Sign-in and TLS pinning ──────────────────────────────────────────

    [Fact]
    public async Task SignIn_WrongPassword_IsBadCredentials()
    {
        var svc = Restart();
        Assert.Equal(string.Empty, await svc.ProbeFingerprintAsync(_url, TestContext.Current.CancellationToken)); // plain-http loopback has no certificate
        var ex = await Assert.ThrowsAsync<NoctisServerException>(() =>
            svc.SignInAsync(_url, "alice", "wrong password", "", TestContext.Current.CancellationToken));
        Assert.Equal(NoctisErrorKind.BadCredentials, ex.Kind);
        Assert.False(svc.IsSignedIn);
        Assert.False(File.Exists(Path.Combine(AccountDir, "account.json")));
    }

    [Fact]
    public async Task SignIn_IssuesADeviceKey_ThatSyncs_AndStoresNoPassword()
    {
        var svc = Restart();
        var fingerprint = await svc.ProbeFingerprintAsync(_url, TestContext.Current.CancellationToken);

        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, TestContext.Current.CancellationToken);

        Assert.True(svc.IsSignedIn);
        Assert.False(string.IsNullOrEmpty(svc.Account!.DeviceKey));
        Assert.NotEqual(_apiKey, svc.Account.DeviceKey);
        Assert.Equal(svc.DeviceId, svc.Account.DeviceId);
        Assert.Equal("alice", svc.Account.UserName);
        Assert.Equal("Test PC", svc.Account.ServerName);
        var device = Assert.Single(_users.Devices());
        Assert.Equal(svc.DeviceId, device.DeviceId);
        Assert.Equal("Test Phone", device.DeviceName);
        Assert.True(File.Exists(Path.Combine(AccountDir, "account.json")));
        Assert.DoesNotContain("correct horse", File.ReadAllText(Path.Combine(AccountDir, "account.json")));
        var result = await svc.SyncNowAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Songs);
    }

    [Fact]
    public async Task Https_ProbeReturnsTheFingerprint_PinnedCallsWork_AndAnyOtherCertificateIsRefusedBeforeCredentialsLeave()
    {
        // Schannel refuses ephemeral private keys for a server credential (see NoctisServerTests).
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        using var cert = ServerCertificate.LoadOrCreate(Path.Combine(_dir, "tls"));
        using var other = ServerCertificate.Create();
        await using var https = new NoctisServer(_desk, _users, "test", _sync);
        var authenticated = 0;
        https.ClientAuthenticated += (_, _) => Interlocked.Increment(ref authenticated);
        await https.StartAsync(0, cert, TestContext.Current.CancellationToken, System.Net.IPAddress.Loopback);
        var url = $"https://127.0.0.1:{https.Port}";
        var svc = Restart();

        var fingerprint = await svc.ProbeFingerprintAsync(url + "/", TestContext.Current.CancellationToken);
        Assert.Equal(ServerCertificate.Fingerprint(cert), fingerprint);
        Assert.Equal(0, authenticated); // the probe carries no credentials

        using (var pinned = new NoctisServerClient(NoctisHandlers.Sockets, url, fingerprint, _apiKey))
            Assert.Equal(3, await pinned.GetSongCountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, authenticated);

        var wrong = ServerCertificate.Fingerprint(other);
        using (var mismatched = new NoctisServerClient(NoctisHandlers.Sockets, url, wrong, _apiKey))
        {
            var ex = await Assert.ThrowsAsync<NoctisServerException>(() => mismatched.GetSongCountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(NoctisErrorKind.CertificateChanged, ex.Kind);
        }
        var signIn = await Assert.ThrowsAsync<NoctisServerException>(() =>
            svc.SignInAsync(url, "alice", "correct horse", wrong, TestContext.Current.CancellationToken));
        Assert.Equal(NoctisErrorKind.CertificateChanged, signIn.Kind);
        Assert.Equal(1, authenticated); // neither the key nor the password reached the server
        Assert.False(svc.IsSignedIn);

        // The right pin but a wrong password gets as far as the password check.
        var bad = await Assert.ThrowsAsync<NoctisServerException>(() =>
            svc.SignInAsync(url, "alice", "nope nope", fingerprint, TestContext.Current.CancellationToken));
        Assert.Equal(NoctisErrorKind.BadCredentials, bad.Kind);

        // The right pin and password: signed in, the pin stored, and a full sync over TLS.
        await svc.SignInAsync(url, "alice", "correct horse", fingerprint, TestContext.Current.CancellationToken);
        Assert.Equal(fingerprint, svc.Account!.Fingerprint);
        Assert.Equal(3, (await svc.SyncNowAsync(TestContext.Current.CancellationToken)).Songs);
    }

    // ── Desktop fakes ────────────────────────────────────────────────────

    /// <summary>The desktop's playlists.json: the ledger reads it on every pull, the applier writes it.</summary>
    // ── Desktop songs the phone already has as files ─────────────────────

    /// <summary>The phone's scanned "Phone song" (Tester, ~1 s) is also on the desktop as Gamma.</summary>
    private async Task<Track> PhoneHasDesktopGammaAsync()
    {
        _t3.Title = "Phone song";
        _t3.Artist = "Tester";
        _t3.Duration = TimeSpan.FromSeconds(1);
        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, TestContext.Current.CancellationToken);
        return _phoneLibrary.Tracks.Single(t => t.SourceType == SourceType.Local);
    }

    [Fact]
    public async Task SongAlreadyOnThePhone_ShowsOnce_PlaysTheFile_AndTakesTheDesktopState()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();

        var result = await svc.SyncNowAsync(ct);

        Assert.Equal(3, result.Songs);                                   // the desktop count
        Assert.Equal(3, _phoneLibrary.Tracks.Count);                     // the file + Alpha + Beta, not 4
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Equal(SourceType.Local, local.SourceType);
        Assert.False(svc.IsRemote(local));
        Assert.False(svc.IsDownloaded(local));
        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));
        Assert.True(local.IsFavorite);                                   // Gamma is a favorite on the desktop
        Assert.Equal(5, local.PlayCount);

        // The desktop playlist lists Gamma; on the phone it points at the file.
        var mix = Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.Equal(new[] { _t1.Id, local.Id }, mix.TrackIds);

        // Another sync changes nothing.
        var again = await svc.SyncNowAsync(ct);
        Assert.Equal(3, again.Songs);
        Assert.Equal(3, _phoneLibrary.Tracks.Count);
        Assert.Same(local, _phoneLibrary.GetTrackById(local.Id));
    }

    /// <summary>Hide Song on a file paired with a desktop song: the next sync no longer saw the file
    /// (hidden songs are out of the library's list), ended the pair and brought the computer's copy
    /// back as a row of its own, the hidden song showing again (and twice once unhidden).</summary>
    [Fact]
    public async Task HidingAPairedFile_KeepsTheSongHidden_TheComputersCopyDoesNotComeBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));

        await _phoneLibrary.SetFolderHiddenAsync(local.FilePath, hidden: true);   // Hide Song
        await svc.SyncNowAsync(ct);

        Assert.DoesNotContain(_phoneLibrary.Tracks, t => t.Id == _t3.Id || t.Id == local.Id);
        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));

        // Unhidden: the one song again, not the file and the computer's copy side by side.
        await _phoneLibrary.SetFolderHiddenAsync(local.FilePath, hidden: false);
        await svc.SyncNowAsync(ct);
        Assert.Equal(3, _phoneLibrary.Tracks.Count);
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
    }

    [Fact]
    public async Task EditsAndPlaysOfAPairedFile_GoToTheDesktopUnderTheDesktopId()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        local.IsFavorite = false;
        local.Rating = 3;
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { local });
        await Until(() => svc.PendingTrackCount == 1);
        svc.RecordPlay(local, DateTime.UtcNow);
        Assert.Equal(1, svc.PendingPlayCount);

        var result = await svc.SyncNowAsync(ct);

        Assert.Equal(1, result.PlaysSent);
        var applied = Assert.Single(_desk.AppliedTracks, a => a.Id == _t3.Id);
        Assert.False(applied.State.Favorite);
        Assert.Equal(3, applied.State.Rating);
        Assert.Equal(0, svc.PendingTrackCount);
        Assert.Equal(0, svc.PendingPlayCount);
    }

    [Fact]
    public async Task AFavoriteOnThePhoneOwnFile_SurvivesThePairing_AndReachesTheDesktop()
    {
        var ct = TestContext.Current.CancellationToken;
        _t3.IsFavorite = false;
        _t3.PlayCount = 0;
        var local = await PhoneHasDesktopGammaAsync();
        local.IsFavorite = true;
        await _phoneLibrary.SaveTrackUserStateAsync(new[] { local });
        var svc = await SignedInAsync();

        var result = await svc.SyncNowAsync(ct);

        Assert.True(local.IsFavorite);
        Assert.Equal(1, result.StateChangesPushed);
        Assert.True(Assert.Single(_desk.AppliedTracks, a => a.Id == _t3.Id).State.Favorite);
    }

    [Fact]
    public async Task ASongTheScanFindsAfterASync_IsPairedWithoutAnotherManualSync()
    {
        // Discord #mobile-beta (Android beta 2): signed in while the phone's own scan was still
        // running, the library showed the desktop song and the phone's file side by side until
        // a sign-out and sign-in (a new sync) paired them.
        var ct = TestContext.Current.CancellationToken;
        _t3.Title = "Phone song";
        _t3.Artist = "Tester";
        _t3.Duration = TimeSpan.FromSeconds(1);
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.NotNull(_phoneLibrary.GetTrackById(_t3.Id));

        Directory.CreateDirectory(PhoneMusic);
        NoctisAccountLibraryTests.WriteMp3(Path.Combine(PhoneMusic, "local.mp3"), "Phone song");
        await _phonePersistence.SaveSettingsAsync(new AppSettings { MusicFolders = { PhoneMusic } });
        await _phoneLibrary.ScanAsync(new[] { PhoneMusic }, ct);
        var local = _phoneLibrary.Tracks.Single(t => t.SourceType == SourceType.Local);

        await Until(() => svc.DesktopIdOf(local) == _t3.Id && _phoneLibrary.GetTrackById(_t3.Id) is null && !svc.IsSyncing);
        Assert.Equal(3, _phoneLibrary.Tracks.Count);                     // the file + Alpha + Beta, not 4
        var mix = Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.Equal(new[] { _t1.Id, local.Id }, mix.TrackIds);
    }

    [Fact]
    public async Task APairedSongDownload_IsDropped_TheFilePlaysInstead()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t3) }, ct);
        Assert.Equal(1, svc.DownloadedCount);

        await PhoneHasDesktopGammaAsync();
        await svc.SyncNowAsync(ct);

        Assert.Equal(0, svc.DownloadedCount);
        Assert.Empty(Directory.GetFiles(OfflineDir));
        Assert.Equal(3, _phoneLibrary.Tracks.Count);
    }

    [Fact]
    public async Task SignOut_KeepsThePairedFileAndItsState_OnlyTheDesktopRowsGo()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.True(local.IsFavorite);

        await svc.SignOutAsync(removeDownloads: true, ct);

        var kept = Assert.Single(_phoneLibrary.Tracks);
        Assert.Same(local, kept);
        Assert.True(kept.IsFavorite);
        Assert.Equal(5, kept.PlayCount);
        Assert.Null(svc.DesktopIdOf(kept));
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
    }

    [Fact]
    public async Task DeletingThePairedFile_BringsTheDesktopSongBack_AndRepointsItsPlaylists()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        await _phoneLibrary.RemoveTrackAsync(local.Id);
        await svc.SyncNowAsync(ct);

        var desktopRow = _phoneLibrary.GetTrackById(_t3.Id);
        Assert.NotNull(desktopRow);
        Assert.Equal(SourceType.NoctisServer, desktopRow!.SourceType);
        Assert.True(svc.IsRemote(desktopRow));
        Assert.NotNull(svc.ResolvePlaybackUri(desktopRow.FilePath));      // streams from the computer
        Assert.Equal(3, _phoneLibrary.Tracks.Count);
        var mix = Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.Equal(new[] { _t1.Id, _t3.Id }, mix.TrackIds);
    }

    [Fact]
    public async Task AFileScannedAfterSignIn_IsPairedOnTheNextSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Equal(SourceType.NoctisServer, _phoneLibrary.GetTrackById(_t3.Id)!.SourceType);

        var local = await PhoneHasDesktopGammaAsync();
        await svc.SyncNowAsync(ct);

        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));
        var mix = Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.Equal(new[] { _t1.Id, local.Id }, mix.TrackIds);
    }

    [Fact]
    public async Task APlaylistEditedOnThePhone_IsPushedWithTheDesktopIds()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        var playlists = await _phonePersistence.LoadPlaylistsAsync();
        var mix = playlists.Single(p => p.Id == _deskMixId);
        mix.TrackIds.Reverse();
        mix.ModifiedAt = DateTime.UtcNow.AddMinutes(1);
        await _phonePersistence.SavePlaylistsAsync(playlists);
        await svc.SyncNowAsync(ct);

        Assert.Equal(new[] { _t3.Id, _t1.Id }, _deskPersistence.Playlists.Single(p => p.Id == _deskMixId).TrackIds);
        Assert.Equal(new[] { local.Id, _t1.Id }, (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId).TrackIds);
    }

    // ── Custom playlist covers (mobile beta 2, 11-07) ────────────────────

    private static readonly byte[] PngA = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 1, 1 };
    private static readonly byte[] PngB = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 2, 2, 2 };
    private static readonly byte[] JpegC = { 0xFF, 0xD8, 0xFF, 0xE0, 3, 3, 3 };

    private string DeskCovers => PlaylistCovers.CoversDirectory(_deskPersistence.DataDirectory);
    private string PhoneCovers => PlaylistCovers.CoversDirectory(_phonePersistence.DataDirectory);

    /// <summary>The desktop's Change cover / Remove custom cover (EditPlaylistDialog): the file in
    /// playlist_covers as &lt;id&gt;.ext and a ModifiedAt bump.</summary>
    private void DeskSetsCover(byte[]? bytes)
    {
        var mix = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        if (bytes is null) mix.CoverArtPath = null;
        else
        {
            Directory.CreateDirectory(DeskCovers);
            var path = Path.Combine(DeskCovers, $"{_deskMixId}{PlaylistCovers.ImageExtension(bytes)}");
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(Random.Shared.Next(1, 1000)));
            mix.CoverArtPath = path;
        }
        mix.ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>The phone's Change Cover / Remove Cover (LibraryViewModel), on playlists.json.</summary>
    private async Task PhoneSetsCoverAsync(NoctisAccountService svc, Guid id, byte[]? bytes)
    {
        var lists = await _phonePersistence.LoadPlaylistsAsync();
        var p = lists.Single(x => x.Id == id);
        if (bytes is null)
        {
            svc.RecordPlaylistCoverRemoved(id);
            p.CoverArtPath = null;
        }
        else
        {
            var temp = Path.Combine(_dir, "picked-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(temp, bytes);
            p.CoverArtPath = PlaylistCovers.Store(temp, id, PhoneCovers);
        }
        p.ModifiedAt = DateTime.UtcNow;
        await _phonePersistence.SavePlaylistsAsync(lists);
    }

    /// <summary>The socket handler, running <paramref name="before"/> ahead of each request.</summary>
    private sealed class HookHandler(HttpMessageHandler inner, Func<HttpRequestMessage, Task> before) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await before(request);
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>The sync reads playlists.json, fetches the computer's playlist covers, then writes the
    /// list it read back: a playlist made on the phone in between was dropped by that write, an edit
    /// made in between undone and a playlist deleted in between brought back.</summary>
    [Fact]
    public async Task PhonePlaylistChanges_MadeWhileTheSyncFetchesCovers_AreKept()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var gym = new Playlist { Name = "Gym", ModifiedAt = DateTime.UtcNow.AddHours(-1) };
        var old = new Playlist { Name = "Old", ModifiedAt = DateTime.UtcNow.AddHours(-1) };
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { gym, old });
        DeskSetsCover(PngA);
        var made = new Playlist { Name = "Made mid-sync" };
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => new HookHandler(NoctisHandlers.Sockets(accept), async r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("getNoctisPlaylistCover.view", StringComparison.Ordinal)) return;
            // Meanwhile on the phone: New Playlist, a rename, a delete (LibraryViewModel's re-read, edit, save).
            var lists = await _phonePersistence.LoadPlaylistsAsync();
            lists.Add(made);
            var g = lists.Single(p => p.Id == gym.Id);
            g.Name = "Gym 2";
            g.ModifiedAt = DateTime.UtcNow;
            lists.RemoveAll(p => p.Id == old.Id);
            await _phonePersistence.SavePlaylistsAsync(lists);
        }), AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());

        await svc.SyncNowAsync(ct);

        var after = await _phonePersistence.LoadPlaylistsAsync();
        Assert.Contains(after, p => p.Id == made.Id);
        Assert.Equal("Gym 2", after.Single(p => p.Id == gym.Id).Name);
        Assert.DoesNotContain(after, p => p.Id == old.Id);
        Assert.Equal(PngA, File.ReadAllBytes(after.Single(p => p.Id == _deskMixId).CoverArtPath!));   // the sync's own change still lands
    }

    /// <summary>A pin made on the phone while the sync fetches covers: pinning does not move the
    /// playlist's ModifiedAt (it is the phone's own, never sent), so the re-read before the write did
    /// not see it as an edit and the write put the playlist back unpinned.</summary>
    [Fact]
    public async Task APlaylistPinnedWhileTheSyncFetchesCovers_StaysPinned()
    {
        var ct = TestContext.Current.CancellationToken;
        await SignedInAsync();
        var gym = new Playlist { Name = "Gym", ModifiedAt = DateTime.UtcNow.AddHours(-1) };
        var pinnedBefore = new Playlist { Name = "Pinned", IsPinned = true, ModifiedAt = DateTime.UtcNow.AddHours(-1) };
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { gym, pinnedBefore });
        DeskSetsCover(PngA);
        var svc = new NoctisAccountService(_phoneLibrary, _phonePersistence, accept => new HookHandler(NoctisHandlers.Sockets(accept), async r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("getNoctisPlaylistCover.view", StringComparison.Ordinal)) return;
            // Meanwhile on the phone: Pin on one, Unpin on the other (LibraryViewModel.SetPlaylistPinnedAsync).
            var lists = await _phonePersistence.LoadPlaylistsAsync();
            lists.Single(p => p.Id == gym.Id).IsPinned = true;
            lists.Single(p => p.Id == pinnedBefore.Id).IsPinned = false;
            await _phonePersistence.SavePlaylistsAsync(lists);
        }), AccountDir, OfflineDir, "Test Phone", _recorder, marshal: a => a());

        await svc.SyncNowAsync(ct);

        var after = await _phonePersistence.LoadPlaylistsAsync();
        Assert.True(after.Single(p => p.Id == gym.Id).IsPinned);
        Assert.False(after.Single(p => p.Id == pinnedBefore.Id).IsPinned);
        Assert.Equal(PngA, File.ReadAllBytes(after.Single(p => p.Id == _deskMixId).CoverArtPath!));   // the sync's own change still lands
    }

    private async Task<Playlist> PhoneMixAsync() => (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == _deskMixId);

    private Playlist DeskMix => _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);

    [Fact]
    public async Task PlaylistCovers_TravelBothWays_SetChangedAndRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        DeskSetsCover(PngA);
        var svc = await SignedInAsync();

        // Desktop → phone: the picture arrives with the playlist, named after its bytes.
        await svc.SyncNowAsync(ct);
        var mix = await PhoneMixAsync();
        Assert.Equal(PngA, File.ReadAllBytes(mix.CoverArtPath!));
        Assert.StartsWith(Path.GetFullPath(PhoneCovers), Path.GetFullPath(mix.CoverArtPath!));

        // Changed on the desktop (same file name, new bytes): the phone follows, one file kept.
        DeskSetsCover(JpegC);
        await svc.SyncNowAsync(ct);
        mix = await PhoneMixAsync();
        Assert.Equal(JpegC, File.ReadAllBytes(mix.CoverArtPath!));
        Assert.Single(Directory.GetFiles(PhoneCovers, $"{_deskMixId}*"));

        // Phone → desktop: its picture is sent, and the desktop shows it.
        await PhoneSetsCoverAsync(svc, _deskMixId, PngB);
        await svc.SyncNowAsync(ct);
        Assert.Equal(PlaylistCovers.Hash(PngB), _desk.AppliedPlaylists.Last(a => a.Id == _deskMixId).State.Cover);
        Assert.Equal(PngB, File.ReadAllBytes(DeskMix.CoverArtPath!));
        Assert.Single(Directory.GetFiles(DeskCovers, $"{_deskMixId}*"));   // the desktop's <id>.jpg went
        // Settled: the next sync sends and fetches nothing, and the phone keeps its file.
        var path = (await PhoneMixAsync()).CoverArtPath;
        var again = await svc.SyncNowAsync(ct);
        Assert.Equal(0, again.StateChangesPushed);
        Assert.Equal(path, (await PhoneMixAsync()).CoverArtPath);

        // Removed on the phone: removed on the desktop.
        await PhoneSetsCoverAsync(svc, _deskMixId, null);
        await svc.SyncNowAsync(ct);
        Assert.Equal("", _desk.AppliedPlaylists.Last(a => a.Id == _deskMixId).State.Cover);
        Assert.Null(DeskMix.CoverArtPath);
        Assert.Null((await PhoneMixAsync()).CoverArtPath);

        // Set again on the desktop, then removed there: the phone follows both.
        DeskSetsCover(PngA);
        await svc.SyncNowAsync(ct);
        Assert.Equal(PngA, File.ReadAllBytes((await PhoneMixAsync()).CoverArtPath!));
        DeskSetsCover(null);
        await svc.SyncNowAsync(ct);
        Assert.Null((await PhoneMixAsync()).CoverArtPath);
    }

    /// <summary>A phone with no cover only because the fetch failed has not removed it: a phone
    /// edit of the playlist meanwhile keeps the desktop's cover, and the next sync fetches it.</summary>
    [Fact]
    public async Task ACoverThatFailedToArrive_IsNeverSentBackAsRemoved_AndArrivesLater()
    {
        var ct = TestContext.Current.CancellationToken;
        DeskSetsCover(PngA);
        await SignedInAsync();
        var fail = true;
        var svc = WithHandler(r => fail && r.RequestUri!.AbsolutePath.EndsWith("getNoctisPlaylistCover.view", StringComparison.Ordinal));
        await svc.SyncNowAsync(ct);
        Assert.Null((await PhoneMixAsync()).CoverArtPath);

        var lists = await _phonePersistence.LoadPlaylistsAsync();
        var mix = lists.Single(p => p.Id == _deskMixId);
        mix.Name = "Renamed on phone";
        mix.ModifiedAt = DateTime.UtcNow;
        await _phonePersistence.SavePlaylistsAsync(lists);
        await svc.SyncNowAsync(ct);
        Assert.Equal("Renamed on phone", DeskMix.Name);
        Assert.Null(_desk.AppliedPlaylists.Last(a => a.Id == _deskMixId).State.Cover);   // nothing said
        Assert.Equal(PngA, File.ReadAllBytes(DeskMix.CoverArtPath!));

        fail = false;
        await svc.SyncNowAsync(ct);
        Assert.Equal(PngA, File.ReadAllBytes((await PhoneMixAsync()).CoverArtPath!));
    }

    /// <summary>A playlist made on the phone goes to the computer with its cover (12-14; before, it
    /// stayed on the phone).</summary>
    [Fact]
    public async Task APhoneMadePlaylistsCover_GoesToTheComputerWithIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var own = new Playlist { Name = "Phone only" };
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { own });
        var svc = await SignedInAsync();
        await PhoneSetsCoverAsync(svc, own.Id, PngB);

        await svc.SyncNowAsync(ct);

        Assert.Equal(PngB, File.ReadAllBytes(_deskPersistence.Playlists.Single(p => p.Id == own.Id).CoverArtPath!));
        Assert.Equal(PngB, File.ReadAllBytes((await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == own.Id).CoverArtPath!));
        Assert.Equal(0, (await svc.SyncNowAsync(ct)).StateChangesPushed);
    }

    private sealed class DesktopPersistence : TestPersistenceService
    {
        public List<Playlist> Playlists { get; } = new();
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(Playlists.ToList());
    }

    /// <summary>In-memory desktop library that behaves like LibraryServerAdapter + the desktop's
    /// recorder: applied and scrobbled state is re-recorded into the ledger (echo-guarded there).</summary>
    private sealed class DesktopLibrary : IServerLibrary
    {
        private readonly List<Track> _tracks;
        private readonly List<Album> _albums;
        private readonly List<Artist> _artists;
        private readonly List<Playlist> _playlists;
        private readonly string _art;
        public LibrarySyncService? Sync { get; set; }
        public List<Guid> Scrobbled { get; } = new();
        public List<DateTime> ScrobbleTimes { get; } = new();
        public List<(Guid Id, TrackSyncState State)> AppliedTracks { get; } = new();
        public List<(Guid Id, PlaylistSyncState State)> AppliedPlaylists { get; } = new();

        public DesktopLibrary(IEnumerable<Track> tracks, IEnumerable<Album> albums, IEnumerable<Artist> artists, List<Playlist> playlists, string art)
        {
            _tracks = tracks.ToList(); _albums = albums.ToList(); _artists = artists.ToList(); _playlists = playlists; _art = art;
            foreach (var a in _albums) a.Tracks = _tracks.Where(t => t.AlbumId == a.Id).ToList();
        }

        public bool IsScanning { get; set; }

        /// <summary>Runs before every request reads the library (a scan moving along).</summary>
        public Action? BeforeSnapshot { get; set; }

        public IReadOnlyList<Album> Albums => _albums;

        /// <summary>What the desktop's library lists from now on.</summary>
        public void Show(params Track[] tracks)
        {
            lock (_tracks) { _tracks.Clear(); _tracks.AddRange(tracks); }
        }

        public Task<LibrarySnapshot> SnapshotAsync()
        {
            BeforeSnapshot?.Invoke();
            lock (_tracks)
                return Task.FromResult(new LibrarySnapshot(_tracks.ToList(), _albums.ToList(), _artists.ToList(), _playlists.ToList()));
        }

        /// <summary>The second album gets a cover on the computer (it has none at first).</summary>
        public bool SecondHasCover { get; set; }
        public string? ArtworkPath(Guid albumId) => albumId == AlbumA || (SecondHasCover && albumId == AlbumB) ? _art : null;

        /// <summary>The desktop's profile picture (getAvatar); null = none.</summary>
        public string? Avatar { get; set; }
        public string? AvatarPath(string userName) => Avatar;

        public Task SetStarredAsync(IReadOnlyList<Guid> trackIds, IReadOnlyList<Guid> albumIds, IReadOnlyList<Guid> artistIds, bool starred)
        {
            foreach (var t in _tracks.Where(t => trackIds.Contains(t.Id))) t.IsFavorite = starred;
            return Task.CompletedTask;
        }

        public Task ScrobbleAsync(Guid trackId, DateTime playedUtc)
        {
            lock (Scrobbled) ScrobbleTimes.Add(playedUtc);
            return ScrobbleAsync(trackId);
        }

        /// <summary>Plays the desktop sent on to its Last.fm / ListenBrainz (noctisScrobble=computer).</summary>
        public List<Guid> Forwarded { get; } = new();
        public (bool LastFm, bool ListenBrainz)? ScrobbleServices { get; set; }
        /// <summary>The desktop's "Don't scrobble" keys (null: an older desktop that sends none).</summary>
        public string[]? ScrobbleExcluded { get; set; }
        public Task<IReadOnlyList<string>?> ScrobbleExcludedKeysAsync() => Task.FromResult<IReadOnlyList<string>?>(ScrobbleExcluded);

        public Task ScrobbleAsync(Guid trackId, DateTime playedUtc, bool forward)
        {
            if (forward) lock (Scrobbled) Forwarded.Add(trackId);
            return ScrobbleAsync(trackId, playedUtc);
        }

        public Task ScrobbleAsync(Guid trackId)
        {
            lock (Scrobbled) Scrobbled.Add(trackId);
            var t = _tracks.FirstOrDefault(x => x.Id == trackId);
            if (t is not null)
            {
                t.PlayCount++;
                t.LastPlayed = DateTime.UtcNow;
                Sync?.RecordTrackStates(new[] { t });
            }
            return Task.CompletedTask;
        }

        public Task<Playlist> CreatePlaylistAsync(string name, IReadOnlyList<Guid> trackIds)
        {
            var p = new Playlist { Name = name, TrackIds = trackIds.ToList() };
            _playlists.Add(p);
            return Task.FromResult(p);
        }

        public Task<bool> UpdatePlaylistAsync(Guid id, string? name, IReadOnlyList<Guid> add, IReadOnlyList<int> removeIndexes) =>
            Task.FromResult(false);

        public Task<bool> DeletePlaylistAsync(Guid id) => Task.FromResult(_playlists.RemoveAll(p => p.Id == id) > 0);

        public Task ApplyTrackStateAsync(Guid trackId, TrackSyncState state)
        {
            AppliedTracks.Add((trackId, state));
            var t = _tracks.FirstOrDefault(x => x.Id == trackId);
            if (t is null) return Task.CompletedTask;
            t.IsFavorite = state.Favorite;
            if (state.FavoritedAt.HasValue) t.FavoritedAt = state.FavoritedAt;
            if (state.PlayCount > t.PlayCount) t.PlayCount = state.PlayCount;
            if (state.LastPlayed.HasValue && (t.LastPlayed is null || state.LastPlayed > t.LastPlayed)) t.LastPlayed = state.LastPlayed;
            t.Rating = Math.Clamp(state.Rating, 0, 5);
            t.IsDisliked = state.Disliked;
            // As LibraryServerAdapter.ApplyTrackStateAsync: absent = say nothing, past = not snoozed.
            if (state.SnoozedUntil is { } snooze) t.SnoozedUntil = snooze > DateTime.UtcNow ? snooze : null;
            Sync?.RecordTrackStates(new[] { t });
            return Task.CompletedTask;
        }

        public Task ApplyPlaylistStateAsync(Guid playlistId, PlaylistSyncState state)
        {
            AppliedPlaylists.Add((playlistId, state));
            var existing = _playlists.FirstOrDefault(p => p.Id == playlistId);
            if (state.Deleted)
            {
                if (existing is not null) _playlists.Remove(existing);
                return Task.CompletedTask;
            }
            if (existing is null)
            {
                existing = new Playlist { Id = playlistId, CreatedAt = state.ModifiedAt };
                _playlists.Add(existing);
            }
            if (!string.IsNullOrWhiteSpace(state.Name)) existing.Name = state.Name;
            existing.Description = state.Description ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(state.Color)) existing.Color = state.Color;
            existing.TrackIds = state.TrackIds?.ToList() ?? new List<Guid>();
            existing.ModifiedAt = state.ModifiedAt;
            if (DataDirectory is { } data)
                PlaylistCovers.Apply(existing, state.Cover, PlaylistCovers.CoversDirectory(data), PlaylistCovers.StagingDirectory(data));
            return Task.CompletedTask;
        }

        /// <summary>The desktop's data folder (LibraryServerAdapter's covers and staging); null = takes no covers.</summary>
        public string? DataDirectory { get; set; }
        public string? PlaylistCoverStagingDirectory => DataDirectory is null ? null : PlaylistCovers.StagingDirectory(DataDirectory);
    }
}
