using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: at a song change the play bar's small cover (32 px) and the player's own cover (the
/// 512 px <see cref="PlayerViewModel.AlbumArt"/> for the lyrics page, mini player and media
/// controls) were asked for at the same moment, before either decode had finished, so the same
/// cover file was read and decoded once per size. The smaller one is made from the larger decode
/// in memory instead: one file decode per song change.
/// </summary>
[Collection("ArtworkCache")]
public class PlayBarCoverDecodeCountTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-playbar-decodes").FullName;
    private readonly ConcurrentDictionary<string, int> _decodes = new(StringComparer.OrdinalIgnoreCase);

    public PlayBarCoverDecodeCountTests()
    {
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = (path, width) =>
        {
            _decodes.AddOrUpdate(path, 1, (_, n) => n + 1);
            // A file decode takes a moment: long enough for the other size to be asked for meanwhile.
            Thread.Sleep(80);
            return new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        };
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Track MakeTrack(string name)
    {
        var cover = Path.Combine(_dir, name + ".jpg");
        File.WriteAllBytes(cover, new byte[16]);
        return new Track { Title = name, AlbumId = Guid.NewGuid(), AlbumArtworkPath = cover, FilePath = Path.Combine(_dir, name + ".mp3") };
    }

    private static readonly MethodInfo LoadAlbumArt =
        typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static async Task Settle(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (done() && CachedImage.PendingLoads == 0) break;
            await Task.Delay(10);
        }
        // Anything still to come (a late second request) gets its chance too.
        for (var i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    [AvaloniaFact]
    public async Task SongChange_DecodesThePlayBarCoverFileOnce()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var bar = new PlaybackBarView { DataContext = player };
        var window = new Window { Width = 1200, Height = 200, Content = bar };
        window.Show();
        try
        {
            var first = MakeTrack("first");
            LoadAlbumArt.Invoke(player, [first]);
            var thumb = bar.FindControl<Border>("AlbumArtThumb")!;
            var image = thumb.GetVisualDescendantsOfType<CachedImage>().Single();
            await Settle(() => image.Source != null && player.AlbumArt != null);

            foreach (var name in new[] { "second", "third", "fourth" })
            {
                var next = MakeTrack(name);
                LoadAlbumArt.Invoke(player, [next]);
                await Settle(() => image.Source is Bitmap b && image.SourcePath == next.AlbumArtworkPath
                                   && player.AlbumArt != null && ArtworkCache.TryGet(next.AlbumArtworkPath!, 512) != null);

                Assert.Equal(next.AlbumArtworkPath, image.SourcePath);
                Assert.NotNull(image.Source);
                Assert.Equal(1, _decodes.GetValueOrDefault(next.AlbumArtworkPath!));
            }
        }
        finally
        {
            window.Close();
        }
    }
}
