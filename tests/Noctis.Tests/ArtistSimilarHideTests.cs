using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 ("Amen Corner"): Deezer keeps the 60s band and a metal band of that name on one account,
/// and its related list is the 60s band's, so the metal band's page showed the wrong similar
/// artists with nothing in the data to tell them apart. The artist page's menu now hides the list
/// for that artist (section, tab and fetch), persisted beside the cached list in artist_info/
/// (Reset Everything clears that folder; Clear Artwork Cache does not), and shows it again from
/// the same menu.
/// </summary>
public class ArtistSimilarHideTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static void PumpUntil(Func<bool> done, double seconds = 10)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static PlayerViewModel Player(FakeLibraryService lib)
        => new(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());

    private static void SeedCache(PersistenceService persistence, Guid artistId)
    {
        var cache = new SimilarArtistsCache
        {
            Artists = Enumerable.Range(1, 10).Select(i => new SimilarArtist { DeezerId = i, Name = $"Sixties Band {i}" }).ToList(),
            FetchedAtUtc = DateTime.UtcNow,
            Picker = SimilarArtistsService.PickerVersion,
        };
        File.WriteAllText(Path.Combine(persistence.DataDirectory, "artist_info", $"{artistId}.similar.json"), JsonSerializer.Serialize(cache));
    }

    [AvaloniaFact]
    public void Hide_EmptiesTheSectionAndTab_PersistsForThatArtistOnly_AndShowBringsItBack()
    {
        var handler = new CountingHandler();
        var persistence = new PersistenceService(_root);
        var similar = new SimilarArtistsService(new HttpClient(handler), persistence);
        var lib = new FakeLibraryService();
        var player = Player(lib);

        SeedCache(persistence, LibraryService.ComputeArtistId("Amen Corner"));
        var vm = new ArtistDetailViewModel("Amen Corner", lib, player, similar: similar);
        PumpUntil(() => vm.HasOverviewSimilar);
        Assert.True(vm.ShowOverviewSimilar);
        Assert.True(vm.ShowSimilarTab);
        Assert.True(vm.CanHideSimilar);
        Assert.False(vm.CanShowSimilar);

        vm.SelectTabCommand.Execute("similar");
        vm.HideSimilarArtistsCommand.Execute(null);
        Assert.True(vm.IsSimilarHidden);
        Assert.False(vm.ShowOverviewSimilar);
        Assert.False(vm.ShowSimilarTab);
        Assert.Empty(vm.SimilarArtists);
        Assert.True(vm.IsTabOverview); // the tab it was on is gone
        Assert.True(vm.CanShowSimilar);
        Assert.True(similar.IsHidden(vm.Artist.Id));

        // Opened again (a restart): hidden, and nothing is fetched or read.
        var again = new ArtistDetailViewModel("Amen Corner", lib, player, similar: similar);
        PumpUntil(() => again.SimilarLoaded, seconds: 0.5);
        Assert.True(again.IsSimilarHidden);
        Assert.False(again.ShowOverviewSimilar);
        Assert.Empty(again.SimilarArtists);
        Assert.Equal(0, handler.Requests);

        again.ShowSimilarArtistsCommand.Execute(null);
        PumpUntil(() => again.HasOverviewSimilar);
        Assert.False(again.IsSimilarHidden);
        Assert.True(again.ShowOverviewSimilar);
        Assert.True(again.ShowSimilarTab);
        Assert.Equal(10, again.SimilarArtists.Count);
        Assert.False(similar.IsHidden(again.Artist.Id));
        Assert.Equal(0, handler.Requests); // the cached list, no network

        // Another artist is not affected.
        var other = new ArtistDetailViewModel("Someone Else", lib, player, similar: similar);
        Assert.False(other.IsSimilarHidden);
        Assert.True(other.ShowSimilarTab);
    }

    [Fact]
    public void TheChoiceLivesInArtistInfo_WhichResetEverythingClears_AndClearArtworkCacheKeeps()
    {
        var persistence = new PersistenceService(_root);
        var similar = new SimilarArtistsService(new HttpClient(new CountingHandler()), persistence);
        var id = Guid.NewGuid();
        similar.SetHidden(id, true);
        var marker = Directory.GetFiles(Path.Combine(persistence.DataDirectory, "artist_info"), $"{id}*").Single();
        Assert.EndsWith(".similar-hidden", marker);
        Assert.Contains(SettingsViewModel.ResetClearedFolders, f => f.Path == "artist_info");
        Assert.DoesNotContain("artist_info", SettingsViewModel.ArtworkCacheFolders);
        similar.SetHidden(id, false);
        Assert.False(similar.IsHidden(id));
        similar.SetHidden(id, false); // twice: no harm
    }
}
