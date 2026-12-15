using System.Collections.Concurrent;
using Noctis.Models;
using Noctis.Services.AudioAnalysis;
using Xunit;

namespace Noctis.Tests.AudioAnalysis;

/// <summary>
/// 11-29: every LibraryUpdated starts a backfill pass, and a track whose cached result is
/// below the confidence thresholds (or failed) stays "pending" for good. Each pass re-walked
/// all of them (68% of a 7,260-track library: File.Exists, FileInfo and a SQLite lookup per
/// track) without applying anything, 40 times in 15 minutes. A track already checked against
/// its cached result this session is now skipped while the library's size/mtime for it are
/// unchanged; a changed file is checked again.
/// </summary>
public class BackfillSettledTracksTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-backfill-" + Guid.NewGuid().ToString("N"));

    public BackfillSettledTracksTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class CountingStore : IAudioAnalysisStore
    {
        public readonly ConcurrentDictionary<string, TrackAnalysisRecord> Rows = new(StringComparer.OrdinalIgnoreCase);
        public int Gets;

        public Task<TrackAnalysisRecord?> GetAsync(string filePath, CancellationToken ct)
        {
            Interlocked.Increment(ref Gets);
            return Task.FromResult(Rows.TryGetValue(filePath, out var r) ? r : null);
        }

        public Task UpsertAsync(TrackAnalysisRecord record, CancellationToken ct)
        {
            Rows[record.FilePath] = record;
            return Task.CompletedTask;
        }
    }

    private sealed class CountingAnalysis : IAudioAnalysisService
    {
        public int Calls;
        public AudioAnalysisResult Result = new(0, 0, "", 0);
        public bool IsAvailable => true;

        public Task<AudioAnalysisResult> AnalyzeAsync(string filePath, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Result);
        }

        public void ReleaseBuffers() { }
    }

    private Track AddTrack(FakeLibraryService library, string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[64]);
        var info = new FileInfo(path);
        var track = new Track
        {
            Id = Guid.NewGuid(), FilePath = path, Title = name, Bpm = 0, MusicalKey = "",
            FileSize = info.Length, LastModified = info.LastWriteTimeUtc,
        };
        library.TrackList.Add(track);
        return track;
    }

    private static TrackAnalysisRecord LowConfidence(Track t)
    {
        var info = new FileInfo(t.FilePath);
        return new TrackAnalysisRecord(t.FilePath, info.Length, info.LastWriteTimeUtc.ToString("O"),
            Bpm: 128, BpmConfidence: 0.05, MusicalKey: "C major", KeyConfidence: 0.01, AnalyzedUtc: DateTime.UtcNow.ToString("O"));
    }

    private static async Task RunPassAsync(AudioAnalysisCoordinator coordinator)
    {
        coordinator.StartBackfill();
        var run = coordinator.CurrentRun;
        Assert.NotNull(run);
        await run!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SecondPass_SkipsTracksAlreadyCheckedThisSession()
    {
        var library = new FakeLibraryService();
        var store = new CountingStore();
        var analysis = new CountingAnalysis();
        for (var i = 0; i < 50; i++)
        {
            var t = AddTrack(library, $"t{i}.flac");
            store.Rows[t.FilePath] = LowConfidence(t);
        }
        var settings = new AppSettings { BpmKeyAnalysisEnabled = true };
        var coordinator = new AudioAnalysisCoordinator(analysis, store, library, () => settings);

        await RunPassAsync(coordinator);
        Assert.Equal(50, store.Gets);
        Assert.Equal(0, analysis.Calls);
        Assert.All(library.TrackList, t => Assert.Equal(0, t.Bpm)); // below threshold: not applied

        await RunPassAsync(coordinator); // the next library change
        Assert.Equal(50, store.Gets);
        Assert.Equal(0, analysis.Calls);
    }

    [Fact]
    public async Task ChangedFile_IsCheckedAgain()
    {
        var library = new FakeLibraryService();
        var store = new CountingStore();
        var analysis = new CountingAnalysis { Result = new AudioAnalysisResult(120, 0.9, "A minor", 0.8) };
        var track = AddTrack(library, "changed.flac");
        store.Rows[track.FilePath] = LowConfidence(track);
        var settings = new AppSettings { BpmKeyAnalysisEnabled = true };
        var coordinator = new AudioAnalysisCoordinator(analysis, store, library, () => settings);

        await RunPassAsync(coordinator);
        Assert.Equal(0, track.Bpm);

        // The file is rewritten and re-imported: the library holds its new size and time.
        File.WriteAllBytes(track.FilePath, new byte[128]);
        File.SetLastWriteTimeUtc(track.FilePath, DateTime.UtcNow.AddMinutes(1));
        var info = new FileInfo(track.FilePath);
        track.FileSize = info.Length;
        track.LastModified = info.LastWriteTimeUtc;

        await RunPassAsync(coordinator);
        Assert.Equal(1, analysis.Calls);
        Assert.Equal(120, track.Bpm);
        Assert.Equal("A minor", track.MusicalKey);
    }

    [Fact]
    public async Task MissingFile_IsNotSettled()
    {
        var library = new FakeLibraryService();
        var store = new CountingStore();
        var analysis = new CountingAnalysis { Result = new AudioAnalysisResult(100, 0.9, "D minor", 0.9) };
        var track = AddTrack(library, "away.flac");
        var bytes = File.ReadAllBytes(track.FilePath);
        var stamp = File.GetLastWriteTimeUtc(track.FilePath);
        File.Delete(track.FilePath); // the drive is unplugged
        var settings = new AppSettings { BpmKeyAnalysisEnabled = true };
        var coordinator = new AudioAnalysisCoordinator(analysis, store, library, () => settings);

        await RunPassAsync(coordinator);
        Assert.Equal(0, analysis.Calls);

        File.WriteAllBytes(track.FilePath, bytes); // back with the same size and time
        File.SetLastWriteTimeUtc(track.FilePath, stamp);
        await RunPassAsync(coordinator);
        Assert.Equal(1, analysis.Calls);
        Assert.Equal(100, track.Bpm);
    }
}
