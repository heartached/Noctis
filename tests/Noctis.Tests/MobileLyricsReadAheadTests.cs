using System.Diagnostics;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>Phone lyrics: the next song's lyrics are read while this one plays, so a song change
/// on the lyrics page shows them at once (Duckyvictus 11-26).</summary>
public class MobileLyricsReadAheadTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    public MobileLyricsReadAheadTests(ITestOutputHelper o) => _o = o;
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private static Track NewTrack(string name) =>
        new() { Id = Guid.NewGuid(), Title = name, FilePath = $"content://x/{name}", Duration = TimeSpan.FromSeconds(60) };

    private (LyricsPageViewModel Vm, NowPlayingViewModel Np) Make(ITrackFileAccess files)
    {
        var player = new FakeAudioPlayer();
        var persistence = new PersistenceService(_root);
        var np = new NowPlayingViewModel(player, new FakeLibraryService(), persistence, marshal: a => a());
        var vm = new LyricsPageViewModel(player, np, files, persistence, work => Task.Run(work));
        return (vm, np);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(15);
        Assert.True(condition());
    }

    /// <summary>
    /// Duckyvictus (11-26): on the lyrics page, a new song's lyrics took a moment to appear.
    /// Measured with a file source as slow as a phone's (each sidecar read 250 ms, as a SAF
    /// folder query and read can be, or a desktop song's round trip): the change waited for the
    /// read with the page blank. Now the next song's lyrics are read while this one plays, and
    /// the change shows them in the same turn.
    /// </summary>
    [Fact]
    public async Task TheNextSongsLyrics_AreReadAhead_AndShowAtTheChange()
    {
        var files = new SlowFiles(TimeSpan.FromMilliseconds(250))
        {
            Sidecars = { ["content://x/a"] = "[00:01.00]from a", ["content://x/b"] = "[00:01.00]from b", ["content://x/c"] = "[00:01.00]from c" },
        };
        var (vm, np) = Make(files);
        var a = NewTrack("a");
        var b = NewTrack("b");
        np.PlayTracks(new[] { a, b }, 0);
        await WaitForAsync(() => vm.HasLyrics);
        Assert.Equal("from a", vm.Lines[0].Text);
        // The read-ahead starts a few lines after HasLyrics is set, on the loading thread.
        await WaitForAsync(() => ReferenceEquals(b, vm.PrefetchedTrack));
        await vm.PrefetchResult!;

        var clock = Stopwatch.StartNew();
        np.NextCommand.Execute(null);
        // Same turn: no await between the change and the lines.
        Assert.True(vm.HasLyrics);
        Assert.False(vm.IsLoading);
        Assert.Equal("from b", vm.Lines[0].Text);
        var readAhead = clock.Elapsed.TotalMilliseconds;

        // A song that was not next (picked by hand) still reads at the change, as before.
        var c = NewTrack("c");
        clock.Restart();
        np.PlayTracks(new[] { c }, 0);
        Assert.False(vm.HasLyrics);
        await WaitForAsync(() => vm.HasLyrics);
        var cold = clock.Elapsed.TotalMilliseconds;
        Assert.Equal("from c", vm.Lines[0].Text);
        _o.WriteLine($"lyrics on the page after the change: {readAhead:0.0} ms read ahead, {cold:0} ms read at the change (250 ms a read)");
        Assert.True(cold >= 200, $"the cold read took {cold:0} ms");
        Assert.True(readAhead < 100, $"the read-ahead change took {readAhead:0} ms");
    }

    /// <summary>A file source that takes <c>delay</c> per sidecar read, with lyrics per song path.</summary>
    private sealed class SlowFiles(TimeSpan delay) : ITrackFileAccess
    {
        public Dictionary<string, string> Sidecars { get; } = new(StringComparer.Ordinal);

        public SidecarFile? ReadSidecar(string trackPath, IReadOnlyList<string> extensions)
        {
            Thread.Sleep(delay);
            return Sidecars.TryGetValue(trackPath, out var text) && extensions.Contains(".lrc")
                ? new SidecarFile(".lrc", System.Text.Encoding.UTF8.GetBytes(text))
                : null;
        }

        public Stream? OpenAudio(string trackPath) => null;
    }
}
