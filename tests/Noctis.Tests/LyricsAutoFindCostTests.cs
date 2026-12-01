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
    public async Task ManyBatches_ReadTheLedgerOnce_AndWriteItTwicePerBatch()
    {
        // A big library's ledger: 20,000 songs looked up earlier.
        var earlier = new BulkRunLedger(LedgerPath, () => _clock);
        for (var i = 0; i < 20_000; i++) earlier.Record(Guid.NewGuid(), 0);
        earlier.Save();
        var songs = Enumerable.Range(0, 300).Select(i => Song("s" + i)).ToList();
        var bulk = Bulk(() => null);

        // Three batches of 100, as the background lookup runs them: each used to read the whole file,
        // and write it back every 25 songs (18 reads and 15 writes here).
        for (var b = 0; b < 3; b++)
            await bulk.FetchAsync(songs.Skip(b * 100).Take(100).ToList(), new LyricsBulkOptions(), null, CancellationToken.None);

        var ledger = bulk.CurrentLedger!;
        Assert.Equal(1, ledger.FileReads);
        // 100 songs paced 350 ms apart are 35 s of a batch: one save after 30 s, one at its end.
        Assert.Equal(6, ledger.FileWrites);
        Assert.Equal(20_300, new BulkRunLedger(LedgerPath, () => _clock).Count);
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

        // Reset Everything deletes the file: what it held is forgotten.
        File.Delete(LedgerPath);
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
}
