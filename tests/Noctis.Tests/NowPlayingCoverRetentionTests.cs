using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270: memory climbed with every song change while the lyrics page was open. The
/// now-playing surfaces (the lyrics page's cover, the player's cover behind the blurred
/// backdrop and the fallbacks) each decode the new song's cover, and when the song moved on
/// the old decode stayed in the shared cache as an ordinary entry until the 128 MB byte
/// budget pushed it out: measured live (11-30, 64 song changes, 3000 px covers) the cache
/// grew from 22 to 128 MB of covers of songs already played, one exact-size cover (1.3 MB
/// at a 586 px slot, 3.5 MB at 945 px on a 4K screen) plus a 1 MB player cover per song.
/// A song's cover on these surfaces is shown once; when the next song replaces it, it goes.
/// </summary>
[Collection("ArtworkCache")]
public class NowPlayingCoverRetentionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-np-covers").FullName;

    public NowPlayingCoverRetentionTests()
    {
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = (_, width) =>
            new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        ArtworkCache.MaxCacheBytes = 128L * 1024 * 1024;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Cover(int i)
    {
        var path = Path.Combine(_dir, $"cover{i}.jpg");
        if (!File.Exists(path)) File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 60000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static CachedImage ShownCover(MediaArtwork art) =>
        art.GetVisualDescendants().OfType<CachedImage>().First(c => c.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task LyricsPageCover_DropsThePreviousSongsDecode()
    {
        // The lyrics page's cover: MediaArtwork in a fixed slot (LyricsView sizes AlbumArtBorder).
        var art = new MediaArtwork { Width = 300, Height = 300 };
        var window = new Window { Width = 600, Height = 600, Content = art };
        window.Show();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var path = Cover(i);
                art.SourcePath = path;
                await PumpUntil(() => ShownCover(art).Source is Bitmap b && ArtworkCache.TryGet(path, b.PixelSize.Width, exact: true) == b);
                Assert.NotNull(ShownCover(art).Source);
            }

            // Only the song on screen keeps a decode; the seven before it are gone from memory.
            Assert.Equal(1, ArtworkCache.Count);
            Assert.Equal(1, ArtworkCache.LiveBitmapCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LyricsPageCover_KeepsACoverAnotherSurfaceStillShows()
    {
        var art = new MediaArtwork { Width = 300, Height = 300 };
        var window = new Window { Width = 600, Height = 600, Content = art };
        window.Show();
        try
        {
            var first = Cover(0);
            art.SourcePath = first;
            await PumpUntil(() => ShownCover(art).Source is Bitmap);
            var shown = (Bitmap)ShownCover(art).Source!;
            ArtworkCache.Acquire(shown); // another surface holds the same decode

            art.SourcePath = Cover(1);
            await PumpUntil(() => ShownCover(art).Source is Bitmap b && !ReferenceEquals(b, shown));

            Assert.Same(shown, ArtworkCache.TryGet(first, shown.PixelSize.Width, exact: true));
            ArtworkCache.Release(shown);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PlayerCover_DropsThePreviousSongsDecode()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var load = typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;

        for (var i = 0; i < 8; i++)
        {
            var path = Cover(i);
            var track = new Track { Title = $"t{i}", AlbumId = Guid.NewGuid(), AlbumArtworkPath = path, FilePath = Path.Combine(_dir, $"t{i}.mp3") };
            load.Invoke(player, [track]);
            await PumpUntil(() => player.AlbumArt is { } b && ArtworkCache.TryGet(path, 512) == b);
        }

        Assert.Equal(1, ArtworkCache.Count);
        Assert.Equal(1, ArtworkCache.LiveBitmapCount);
    }
}
