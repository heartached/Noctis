using Noctis.Models;
using Noctis.Services.AudioAnalysis;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: BPM/key analysis (Settings ▸ Player) remembers across launches the songs whose analysis found
/// nothing confident. Kept in memory only, every start-up's pass checked each of those files again (File.Exists,
/// FileInfo and a cache lookup per song: 8.7 s of CPU and 200,000 file system calls on a 50,000-song library).
/// </summary>
public class AudioAnalysisSettledTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "bpmsettled-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLibraryService _library = new();
    private readonly AppSettings _settings = new() { BpmKeyAnalysisEnabled = true };

    public AudioAnalysisSettledTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class LowConfidence : IAudioAnalysisService
    {
        public int Analysed;
        public bool IsAvailable => true;
        public Task<AudioAnalysisResult> AnalyzeAsync(string filePath, CancellationToken ct)
        {
            Interlocked.Increment(ref Analysed);
            return Task.FromResult(new AudioAnalysisResult(0, 0, "", 0));
        }
        public void ReleaseBuffers() { }
    }

    private sealed class CountingStore : IAudioAnalysisStore
    {
        public int Lookups;
        private readonly Dictionary<string, TrackAnalysisRecord> _records = new(StringComparer.OrdinalIgnoreCase);
        public Task<TrackAnalysisRecord?> GetAsync(string filePath, CancellationToken ct)
        {
            Interlocked.Increment(ref Lookups);
            lock (_records) return Task.FromResult(_records.GetValueOrDefault(filePath));
        }
        public Task UpsertAsync(TrackAnalysisRecord record, CancellationToken ct)
        {
            lock (_records) _records[record.FilePath] = record;
            return Task.CompletedTask;
        }
    }

    private async Task Launch(IAudioAnalysisService analysis, IAudioAnalysisStore store)
    {
        var coordinator = new AudioAnalysisCoordinator(analysis, store, _library, () => _settings, Path.Combine(_dir, "bpm_key_settled.json"));
        coordinator.StartBackfill();
        if (coordinator.CurrentRun is { } run) await run;
    }

    [Fact]
    public async Task UnresolvedSongs_AreNotCheckedAgainAtTheNextLaunch_UntilTheirFileChanges()
    {
        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(_dir, $"s{i}.flac");
            File.WriteAllText(path, "x");
            _library.TrackList.Add(new Track
            {
                Title = "s" + i, FilePath = path, SourceType = SourceType.Local, FileSize = 1, LastModified = new DateTime(2026, 11, 1),
            });
        }
        var analysis = new LowConfidence();
        var store = new CountingStore();

        await Launch(analysis, store);
        Assert.Equal((3, 3), (analysis.Analysed, store.Lookups));

        // The next launch: a new coordinator. It used to look each file up on disk and in the cache again.
        await Launch(analysis, store);
        Assert.Equal((3, 3), (analysis.Analysed, store.Lookups));

        // A song re-tagged (the library's size and date for it changed): checked again.
        _library.TrackList[1].LastModified = new DateTime(2026, 11, 30);
        await Launch(analysis, store);
        Assert.Equal(4, store.Lookups);
    }
}
