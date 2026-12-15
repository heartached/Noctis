using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: with "Find lyrics for the whole library" on, a big library kept the disk busy for
/// hours and the app's memory high. Measured on 50,000 songs: every batch of 200 read and wrote the
/// whole lookup ledger nine times; songs with their own synced lyrics file were queued again by every
/// daily sweep and after every start-up; each batch that found something rewrote all of library.json;
/// and turning the switch off let the batch in flight run to its end. No network: the source is a fake.
/// </summary>
public class LyricsAutoFindCostTests : IDisposable
{
    private const string Lrc = "[00:01.00]Hello world";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "autofindcost-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLibraryService _library = new();
    private readonly AppSettings _settings = new() { LyricsAutoFindLibrary = true };
    private DateTime _clock = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private int _detections;

    public LyricsAutoFindCostTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string LedgerPath => Path.Combine(_dir, "ledger.json");

    private LyricsBulkService Bulk(Func<LrcLibResult?> answer, Func<CancellationToken, Task>? beforeAnswer = null) => new(
        null!,
        new LyricsWriter(new LyricsSaveTargetTests.RecordingMetadata(), null,
            new AppWrittenSidecarRegistry(Path.Combine(_dir, "registry.json")), Path.Combine(_dir, "cache"))
        {
            SaveTarget = () => LyricsSaveTarget.Sidecar,
        },
        _library,
        () => _settings,
        () => new[]
        {
            new LyricsBulkSource("A", _ => true, async (a, t, d, c) =>
            {
                if (beforeAnswer is not null) await beforeAnswer(c);
                return answer();
            }),
        },
        LedgerPath)
    {
        Clock = () => _clock,
        Delay = (t, _) => { _clock += t; return Task.CompletedTask; },
        DetectFormats = (tracks, ct) =>
        {
            Interlocked.Add(ref _detections, tracks.Count);
            return ExistingLyricsLoader.DetectFormats(tracks, ct);
        },
    };

    private LyricsAutoFindService Auto(ILyricsBulkService bulk) =>
        new(bulk, _library, () => _settings, TimeSpan.FromHours(1)) { IsOnline = () => true, BatchPause = TimeSpan.Zero };

    private Track Song(string name, string? plain = null, string? sidecar = null)
    {
        var audio = Path.Combine(_dir, name + ".flac");
        File.WriteAllText(audio, "x");
        if (sidecar is not null) File.WriteAllText(Path.ChangeExtension(audio, ".lrc"), sidecar);
        var t = new Track
        {
            Title = name, Artist = "Artist", FilePath = audio, SourceType = SourceType.Local,
            Duration = TimeSpan.FromMinutes(3), Lyrics = plain ?? string.Empty,
        };
        _library.TrackList.Add(t);
        return t;
    }

    [Fact]
    public async Task ASongWithItsOwnSyncedLyricsFile_IsNotQueuedByTheNextSweep()
    {
        // The library row knows nothing of the user's .lrc: the run reads it, says "already synced",
        // and used to record nothing, so every daily sweep (and every start-up) queued it again and
        // re-read its folder and file.
        Song("own", sidecar: Lrc);
        Song("none");
        var bulk = Bulk(() => null);
        using var auto = Auto(bulk);

        await auto.SweepAsync();
        Assert.Equal(2, _detections);

        _clock += TimeSpan.FromDays(1);
        _detections = 0;
        await auto.SweepAsync();
        Assert.Equal(0, _detections);
        Assert.Equal(0, auto.PendingCount);
    }

    [Fact]
    public void ARowWithTimedTextInThePlainField_IsLeftOutOfTheSweep()
    {
        // Timed lyrics embedded in the plain lyrics tag (USLT with time stamps): a default run skips the
        // song as "already synced" and recorded nothing, so the sweep queued it every day.
        var timed = Song("timed", plain: Lrc);
        var none = Song("none");
        var bulk = Bulk(() => null);

        Assert.Equal(new[] { none }, bulk.WithoutRecentLookups(new[] { timed, none }));
    }

    [Fact]
    public async Task ManyBatches_ReadTheLedgerOnce_AndAppendOnlyWhatTheyRecorded()
    {
        // A big library's ledger: 100,000 songs looked up earlier (an 11 MB file).
        var earlier = new BulkRunLedger(LedgerPath, () => _clock);
        for (var i = 0; i < 100_000; i++) earlier.Record(Guid.NewGuid(), 0);
        earlier.Save();
        var fileBytes = new FileInfo(LedgerPath).Length;
        var songs = Enumerable.Range(0, 400).Select(i => Song("s" + i)).ToList();
        var bulk = Bulk(() => null);

        // Two batches of 200, as the background lookup runs them: each used to read the whole file and
        // write it back every 25 songs (20 reads and 18 whole-file writes here, about 200 MB).
        for (var b = 0; b < 2; b++)
            await bulk.FetchAsync(songs.Skip(b * 200).Take(200).ToList(), new LyricsBulkOptions(), null, CancellationToken.None);

        var ledger = bulk.CurrentLedger!;
        Assert.Equal(1, ledger.FileReads);
        Assert.Equal(0, ledger.FileWrites);
        // 200 songs paced 350 ms apart are 70 s of a batch: two appends during it, one at its end.
        Assert.InRange(ledger.JournalAppends, 2, 6);
        Assert.InRange(ledger.BytesWritten, 1, 400 * 200); // about 110 bytes a song, not the 11 MB file
        Assert.True(fileBytes > 10_000_000);
        if (Environment.GetEnvironmentVariable("NOCTIS_LF_LEDGER_OUT") is { Length: > 0 } report)
            File.WriteAllText(report, $"ledger file {fileBytes} B; 2 batches of 200 songs: {ledger.JournalAppends} appends, " +
                $"{ledger.BytesWritten} B written, {ledger.FileWrites} whole-file writes");
        Assert.Equal(100_400, new BulkRunLedger(LedgerPath, () => _clock).Count);

        // The end of the pass folds the journal in.
        bulk.CompactLedger();
        Assert.False(File.Exists(LedgerPath + ".journal"));
        Assert.Equal(100_400, new BulkRunLedger(LedgerPath, () => _clock).Count);
    }

    [Fact]
    public void ALedger_ReadsAnOldFileWithoutAJournal_AndSkipsATornLastJournalLine()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(LedgerPath, "{\"" + id + "\":{\"CheckedUtc\":\"" + _clock.AddDays(-1).ToString("O") + "\",\"Rank\":0,\"Generation\":0}}");
        var a = new BulkRunLedger(LedgerPath, () => _clock);
        Assert.True(a.CheckedRecently(id, 0));

        var id2 = Guid.NewGuid();
        a.Record(id2, 1);
        a.Save();
        // A crash in the middle of the next append: half a line at the end.
        File.AppendAllText(LedgerPath + ".journal", "{\"Id\":\"" + Guid.NewGuid() + "\",\"Entry\":{\"Check");

        var reread = new BulkRunLedger(LedgerPath, () => _clock);
        Assert.True(reread.CheckedRecently(id, 0));
        Assert.True(reread.CheckedRecently(id2, 1));
        Assert.Equal(2, reread.Count);
    }

    [Fact]
    public async Task ABatchThatFoundLyrics_SavesTheLyrics_NotTheWholeLibrary()
    {
        var t = Song("found");
        var bulk = Bulk(() => new LrcLibResult { SyncedLyrics = Lrc, PlainLyrics = "Hello world" });

        var s = await bulk.FetchAsync(new[] { t }, new LyricsBulkOptions(), null, CancellationToken.None);

        Assert.Equal(1, s.Synced);
        Assert.Equal((0, 1), (_library.SaveCount, _library.LyricsSaveCount));
    }

    [Fact]
    public void ALedgerSave_WithNothingNew_WritesNothing_AndAnotherLedgersSaveIsPickedUp()
    {
        var a = new BulkRunLedger(LedgerPath, () => _clock);
        var id = Guid.NewGuid();
        a.Record(id, 0);
        a.Save();
        a.Save();
        Assert.Equal(1, a.FileWrites);

        // Find Lyrics' run (another ledger of the same file) saves; the long-lived one sees it on refresh.
        var other = new BulkRunLedger(LedgerPath, () => _clock);
        var id2 = Guid.NewGuid();
        other.Record(id2, 1);
        other.Save();
        a.Refresh();
        Assert.True(a.CheckedRecently(id2, 1));
        Assert.True(a.CheckedRecently(id, 0));

        // Reset Everything deletes the file and its journal: what it held is forgotten.
        File.Delete(LedgerPath);
        File.Delete(LedgerPath + ".journal");
        a.Refresh();
        Assert.False(a.CheckedRecently(id, 0));
    }

    [Fact]
    public async Task TurningTheLibrarySwitchOff_StopsTheBatchInFlight_AndKeepsTheNewSongs()
    {
        _settings.LyricsAutoFindNew = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Each lookup takes a long time (a slow source): the batch would run for minutes.
        var bulk = Bulk(() => null, async ct =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        });
        var old = Song("old");
        using var auto = Auto(bulk);
        var fresh = Song("fresh");
        auto.Enqueue(new[] { fresh });
        var run = auto.SweepAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _settings.LyricsAutoFindLibrary = false;
        auto.StopLibrarySweep();

        // Used to go on to the end of the batch (up to 200 songs).
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, auto.PendingCount);
    }

    [Fact]
    public async Task TheStatus_SaysStarting_ThenHowFarItIs_ThenUpToDate()
    {
        for (var i = 0; i < 3; i++) Song("s" + i);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = 0;
        var bulk = Bulk(() => null, async _ =>
        {
            if (Interlocked.Increment(ref answered) == 3) await release.Task;
        });
        using var auto = Auto(bulk);
        auto.ScheduleLibrarySweep();
        Assert.Equal(LyricsAutoFindState.Starting, auto.Status.State);

        var run = auto.SweepAsync();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (auto.Status.Done < 2 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(new LyricsAutoFindStatus(LyricsAutoFindState.Running, 2, 3), auto.Status);

        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LyricsAutoFindState.UpToDate, auto.Status.State);

        _settings.LyricsAutoFindLibrary = false;
        Assert.Equal(LyricsAutoFindState.Off, auto.Status.State);
    }

    [Fact]
    public async Task WhileTheLibraryIsScanned_TheSweepWaits()
    {
        Song("a");
        _library.IsScanning = true;
        var bulk = Bulk(() => null);
        using var auto = Auto(bulk);

        await auto.SweepAsync();
        Assert.Equal(0, _detections);
        Assert.Equal(0, auto.PendingCount);

        _library.IsScanning = false;
        await auto.SweepAsync();
        Assert.Equal(1, _detections);
    }

    [Fact]
    public async Task OnlyABackgroundRun_ReadsAtBackgroundDiskPriority()
    {
        // The Find Lyrics dialog's run (someone is waiting on it) must not queue behind other disk work.
        var t = Song("one");
        var background = new List<bool>();
        var bulk = new LyricsBulkService(null!, new LyricsWriter(new LyricsSaveTargetTests.RecordingMetadata(), null,
                new AppWrittenSidecarRegistry(Path.Combine(_dir, "registry.json")), Path.Combine(_dir, "cache")),
            _library, () => _settings, () => new[] { new LyricsBulkSource("A", _ => true, (a, b, d, c) => Task.FromResult<LrcLibResult?>(null)) },
            LedgerPath)
        {
            Clock = () => _clock,
            Delay = (d, _) => { _clock += d; return Task.CompletedTask; },
            DetectFormats = (tracks, ct) =>
            {
                lock (background) background.Add(BackgroundMode.Active);
                return ExistingLyricsLoader.DetectFormats(tracks, ct);
            },
        };

        await bulk.FetchAsync(new[] { t }, new LyricsBulkOptions(Recheck: true), null, CancellationToken.None);
        await bulk.FetchAsync(new[] { t }, new LyricsBulkOptions(Recheck: true, Background: true), null, CancellationToken.None);

        Assert.Equal(new[] { false, true }, background);
    }

    [Fact]
    public async Task ASongWithItsOwnLyricsFile_IsLookedAtAgainAfterTheEntryLifetime_AndLookedUpOnceTheFileIsGone()
    {
        var own = Song("own", sidecar: Lrc);
        var asked = 0;
        var bulk = Bulk(() => { Interlocked.Increment(ref asked); return null; });
        using var auto = Auto(bulk);

        await auto.SweepAsync();
        Assert.Equal(0, asked);
        Assert.True(bulk.CurrentLedger!.HadTimedLyrics(own.Id));

        // The user deletes the .lrc. Within the lifetime the sweep trusts the entry (a probe of every
        // song's folder each day is what it avoids); after it, the song is queued and looked up.
        File.Delete(Path.ChangeExtension(own.FilePath, ".lrc"));
        _clock += TimeSpan.FromDays(29);
        _detections = 0;
        await auto.SweepAsync();
        Assert.Equal(0, _detections);

        _clock += TimeSpan.FromDays(2);
        await auto.SweepAsync();
        Assert.Equal(1, _detections);
        Assert.Equal(1, asked);
    }

    private sealed class NoAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task LyricsABulkRunSavesAndRemoves_AreAllThereAfterARestart_WithoutALibrarySave()
    {
        var data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(data);
        Track Make(string name)
        {
            var audio = Path.Combine(_dir, name + ".flac");
            File.WriteAllText(audio, "x");
            return new Track
            {
                Title = name, Artist = "Artist", Album = "Album", FilePath = audio, SourceType = SourceType.Local,
                Duration = TimeSpan.FromMinutes(3), FileSize = 1, LastModified = _clock, DateAdded = _clock,
                ReplayGainChecked = true,
            };
        }
        var found = Make("found");
        var removed = Make("removed");
        var plain = Make("plain");
        var untouched = Make("untouched");
        removed.Lyrics = "old words";
        removed.SyncedLyrics = Lrc;
        untouched.Lyrics = "kept words";
        var first = new PersistenceService(data);
        await first.SaveLibraryAsync(new List<Track> { found, removed, plain, untouched });

        var library = new LibraryService(new MetadataService(), first, new SqliteLibraryIndexService(first), new NoAudit());
        await library.LoadAsync();
        await library.BackgroundInit;
        await library.LabelBackfill;
        var libraryJson = Path.Combine(data, "library.json");
        var written = File.GetLastWriteTimeUtc(libraryJson);
        var bytes = File.ReadAllBytes(libraryJson);

        var answers = new Dictionary<string, LrcLibResult?>
        {
            ["found"] = new LrcLibResult { SyncedLyrics = Lrc, PlainLyrics = "Hello world" },
            ["plain"] = new LrcLibResult { PlainLyrics = "Only words" },
        };
        var bulk = new LyricsBulkService(null!, new LyricsWriter(new LyricsSaveTargetTests.RecordingMetadata(), null,
                new AppWrittenSidecarRegistry(Path.Combine(_dir, "registry.json")), Path.Combine(_dir, "cache")) { SaveTarget = () => LyricsSaveTarget.Sidecar },
            library, () => _settings,
            () => new[] { new LyricsBulkSource("A", _ => true, (a, t, d, c) => Task.FromResult(answers.GetValueOrDefault(t))) },
            Path.Combine(data, "lyrics_bulk_ledger.json"))
        { Clock = () => _clock, Delay = (d, _) => { _clock += d; return Task.CompletedTask; } };
        var loaded = library.Tracks.ToDictionary(t => t.Title);
        var s = await bulk.FetchAsync(new[] { loaded["found"], loaded["plain"] }, new LyricsBulkOptions(), null, CancellationToken.None);
        Assert.Equal((1, 1), (s.Synced, s.PlainOnly));
        Assert.Equal(1, await bulk.RemoveAsync(new[] { loaded["removed"] }, null, CancellationToken.None));

        // No library save happened: library.json is the same file, byte for byte.
        Assert.Equal(written, File.GetLastWriteTimeUtc(libraryJson));
        Assert.Equal(bytes, File.ReadAllBytes(libraryJson));
        var before = library.Tracks.ToDictionary(t => t.Id,
            t => (t.Lyrics, t.SyncedLyrics, t.NoLyrics, t.LyricsOffsetMs, System.Text.Json.JsonSerializer.Serialize(t)));

        // A restart: a new persistence and library over the same folder.
        var second = new PersistenceService(data);
        var after = new LibraryService(new MetadataService(), second, new SqliteLibraryIndexService(second), new NoAudit());
        await after.LoadAsync();
        await after.BackgroundInit;
        Assert.Equal(4, after.Tracks.Count);
        foreach (var t in after.Tracks)
            Assert.Equal(before[t.Id], (t.Lyrics, t.SyncedLyrics, t.NoLyrics, t.LyricsOffsetMs, System.Text.Json.JsonSerializer.Serialize(t)));
        var again = after.Tracks.ToDictionary(t => t.Title);
        Assert.Equal(Lrc, again["found"].SyncedLyrics);
        Assert.Equal("Only words", again["plain"].Lyrics);
        Assert.Equal((string.Empty, string.Empty), (again["removed"].Lyrics, again["removed"].SyncedLyrics));
        Assert.Equal("kept words", again["untouched"].Lyrics);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task ASongABrokenSourceCutOff_WaitsLongerEachTime_AndTheMonthOnceASourceAnswers()
    {
        // Used to be asked again by every daily sweep for as long as the source kept failing.
        Song("cut");
        var failing = true;
        var asked = 0;
        var bulk = Bulk(() =>
        {
            Interlocked.Increment(ref asked);
            if (failing) throw new HttpRequestException("down");
            return null;
        });
        using var auto = Auto(bulk);
        var start = _clock;
        async Task<int> SweepAt(double days)
        {
            _clock = start + TimeSpan.FromDays(days);
            var before = asked;
            await auto.SweepAsync();
            return asked - before;
        }

        Assert.Equal(1, await SweepAt(0));
        Assert.Equal(0, await SweepAt(0.5));
        Assert.Equal(1, await SweepAt(1));     // 1 day after the first
        Assert.Equal(0, await SweepAt(3));
        Assert.Equal(1, await SweepAt(4.1));   // 3 days after the second
        Assert.Equal(0, await SweepAt(10));
        Assert.Equal(1, await SweepAt(11.2));  // 7 days after the third
        Assert.Equal(0, await SweepAt(30));    // then the month
        failing = false;
        Assert.Equal(1, await SweepAt(41.3));
        // A complete answer: nothing found, the normal month from now on.
        Assert.Equal(0, await SweepAt(42.4));
        Assert.Equal(0, await SweepAt(70));
        Assert.Equal(1, await SweepAt(71.4));
    }
}
