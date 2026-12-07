using System.Collections.Specialized;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #137 on the Artists grid: every portrait is on disk, but the first one in name
/// order was checked a month ago, so the sweep asks Apple Music again and the request hangs.
/// The tiles must still paint every cached portrait, also across scan publishes (every 1.5 s
/// each one hands the grid fresh Artist objects and queues another sweep behind the first).
/// </summary>
public class ArtistsGridPortraitsTests
{
    private readonly ITestOutputHelper _out;
    public ArtistsGridPortraitsTests(ITestOutputHelper output) => _out = output;

    /// <summary>Apple Music whose every request waits until the test releases it (then answers
    /// as if it were offline, which changes nothing).</summary>
    private static (ArtistVideoAutoFetcher Apple, Action Release) HungApple(TestPersistenceService persistence)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var apple = AppleArtistFake.Create(persistence, idLookup: async (_, _, _, _) =>
        {
            await release.Task;
            return (ArtistVideoOutcome.Failed, 0L);
        });
        return (apple, () => release.TrySetResult());
    }

    private static byte[] Jpeg()
    {
        var bytes = new byte[6 * 1024];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        return bytes;
    }

    private static List<Artist> Instances(IEnumerable<string> names)
        => names.Select(n => new Artist { Id = LibraryService.ComputeArtistId(n), Name = n, TrackCount = 1, AlbumCount = 1 }).ToList();

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task CachedPortraitsPaint_WhileTheSweepWaitsOnTheNetwork_AndAcrossScanPublishes()
    {
        using var persistence = new TestPersistenceService();
        var (apple, release) = HungApple(persistence);
        var images = new ArtistImageService(AppleArtistFake.NoDeezer(), persistence) { AppleProvider = () => apple };
        var dir = Path.Combine(persistence.DataDirectory, "artwork", "artists");
        var names = Enumerable.Range(0, 300).Select(i => $"Artist {i:D3}").ToList();
        var jpeg = Jpeg();
        foreach (var a in Instances(names))
        {
            File.WriteAllBytes(images.GetCachedImagePath(a.Id), jpeg);
            // Apple's picture, checked today.
            var marker = Path.Combine(dir, $"{a.Id}.apple");
            File.WriteAllText(marker, "a2\nhttps://is1-ssl.mzstatic.com/image/thumb/AMCArtistImages/v4/a.jpg/1800x1800bb.jpg\n");
            if (a.Name == names[0]) // a month old: checked again, and that request hangs
                File.SetLastWriteTimeUtc(marker, DateTime.UtcNow - ArtistImageService.AppleCheckInterval - TimeSpan.FromDays(1));
        }

        var lib = new FakeLibraryService();
        lib.ArtistList.AddRange(Instances(names));
        var vm = new LibraryArtistsViewModel(lib);
        vm.SetArtistImageService(images);

        // What every Reset hands the tiles: how many shown artists have no portrait.
        var blanksPerReset = new List<int>();
        vm.ArtistRows.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
                blanksPerReset.Add(vm.ArtistRows.SelectMany(r => r.Artists).Count(a => a.ImagePath == null));
        };

        try
        {
            vm.IsActive = true;
            await PumpUntil(() => blanksPerReset.Count > 0 && blanksPerReset[^1] == 0, 6000);
            _out.WriteLine("first sweep: " + string.Join(", ", blanksPerReset));
            Assert.Equal(0, blanksPerReset[^1]);

            // Three scan publishes, 1.5 s apart: fresh Artist objects for the same artists.
            var settled = blanksPerReset.Count;
            for (var publish = 0; publish < 3; publish++)
            {
                lib.ArtistList.Clear();
                lib.ArtistList.AddRange(Instances(names));
                lib.RaiseLibraryUpdated();
                await PumpUntil(() => false, 1500);
            }
            await PumpUntil(() => false, 2500);
            var afterPublishes = blanksPerReset.Skip(settled).ToList();
            _out.WriteLine("after publishes: " + string.Join(", ", afterPublishes));
            Assert.NotEmpty(afterPublishes);
            Assert.All(afterPublishes, blanks => Assert.Equal(0, blanks)); // no tile ever blanked
            Assert.All(vm.ArtistRows.SelectMany(r => r.Artists), a => Assert.NotNull(a.ImagePath));
        }
        finally
        {
            release();
        }
    }

    [AvaloniaFact]
    public async Task FirstDownloads_ReachTheGridWhileTheSweepIsStillRunning()
    {
        // A first sweep downloads a picture every ~150 ms (paced; Apple's turns are 2 s apart).
        // The grid's 2 s batch was restarted by every one of them, so no tile repainted until
        // the whole sweep was over: minutes on a real library.
        using var persistence = new TestPersistenceService();
        var names = Enumerable.Range(0, 40).Select(i => $"Singer {i:D2}").ToList();
        // Apple Music with every artist on it, a picture each.
        var apple = AppleArtistFake.Create(persistence, imageDownload: async (url, part, ct) =>
        {
            await Task.Delay(150, ct);
            await File.WriteAllBytesAsync(part, AppleArtistFake.Jpeg(url), ct);
            return true;
        });
        var images = new ArtistImageService(AppleArtistFake.NoDeezer(), persistence) { AppleProvider = () => apple };
        var lib = new FakeLibraryService();
        lib.ArtistList.AddRange(Instances(names));
        var vm = new LibraryArtistsViewModel(lib);
        vm.SetArtistImageService(images);

        // Per Reset: tiles painted with a portrait, and whether the sweep had finished.
        var resets = new List<(int Painted, bool SweepDone)>();
        vm.ArtistRows.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Reset) return;
            resets.Add((vm.ArtistRows.SelectMany(r => r.Artists).Count(a => a.ImagePath != null),
                lib.ArtistList.All(a => a.ImagePath != null)));
        };

        vm.IsActive = true;
        await PumpUntil(() => resets.Any(r => r.SweepDone && r.Painted == names.Count), 20000);
        _out.WriteLine("resets: " + string.Join(", ", resets.Select(r => $"{r.Painted}{(r.SweepDone ? " (done)" : "")}")));

        Assert.Contains(resets, r => r.SweepDone && r.Painted == names.Count);
        Assert.Contains(resets, r => !r.SweepDone && r.Painted > 0);
    }

    [AvaloniaFact]
    public async Task ScanPublish_RowsKeepThePortraitsAlreadyShown_BeforeAnySweepRuns()
    {
        // Without the carry-over the test above caught a race: a publish's rebuild landed
        // before its sweep had surfaced anything and every tile blanked (a Reset with 300
        // of 300 empty). With no image service at all, the rebuild alone must keep them.
        using var persistence = new TestPersistenceService();
        string PortraitOf(Artist a) => Path.Combine(persistence.DataDirectory, $"{a.Id}.jpg");
        var names = new[] { "Abba", "Coldplay", "The Beatles" };
        var lib = new FakeLibraryService();
        lib.ArtistList.AddRange(Instances(names));
        foreach (var a in lib.ArtistList)
        {
            a.ImagePath = PortraitOf(a);
            File.WriteAllBytes(a.ImagePath, Jpeg()); // on disk, so the missing-file sweep keeps it
        }
        var vm = new LibraryArtistsViewModel(lib) { IsActive = true };
        await PumpUntil(() => vm.ArtistRows.Count > 0);

        var fresh = Instances(names);
        lib.ArtistList.Clear();
        lib.ArtistList.AddRange(fresh);
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => vm.ArtistRows.SelectMany(r => r.Artists).Any(a => fresh.Contains(a)));

        var shown = vm.ArtistRows.SelectMany(r => r.Artists).ToList();
        Assert.All(shown, a => Assert.Contains(a, fresh));
        Assert.All(shown, a => Assert.Equal(PortraitOf(a), a.ImagePath));
    }
}
