using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: at a song change the player's cover decode, the accent colour the player takes from the
/// cover and the window's "accent follows album art" each read the cover file (the accent colour at
/// full size, outside the image cache). The new song's cover is read once now and shared; the
/// colour comes from the same bytes, so it is the colour it was.
/// </summary>
[Collection("ArtworkCache")]
public class SongChangeCoverReadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-songchange-reads").FullName;
    private readonly ConcurrentDictionary<string, int> _reads = new(StringComparer.OrdinalIgnoreCase);

    public SongChangeCoverReadTests()
    {
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        SkiaArtworkDecoder.ForgetRecentForTests();
        SkiaArtworkDecoder.FileOpened = p => _reads.AddOrUpdate(p, 1, (_, n) => n + 1);
    }

    public void Dispose()
    {
        SkiaArtworkDecoder.FileOpened = null;
        SkiaArtworkDecoder.ForgetRecentForTests();
        ArtworkVibrantColor.ForgetUnder(_dir);
        ArtworkCache.ClearForTests();
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A cover with a colourful region on a noisy ground, as JPEG or PNG.</summary>
    private string Cover(int i, SKEncodedImageFormat format)
    {
        const int size = 1200;
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var rng = new Random(i);
        var hue = i * 47 % 360;
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColor.FromHsl(hue, 40, 30));
            using var paint = new SKPaint { Color = SKColor.FromHsl((hue + 120) % 360, 80, 50) };
            canvas.DrawCircle(size / 3f, size / 2f, size / 4f, paint);
            using var dots = new SKPaint();
            for (var d = 0; d < 4000; d++)
            {
                dots.Color = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
                canvas.DrawRect(rng.Next(size), rng.Next(size), 4, 4, dots);
            }
        }
        using var data = bitmap.Encode(format, 90);
        var path = Path.Combine(_dir, $"cover{i}.{(format == SKEncodedImageFormat.Png ? "png" : "jpg")}");
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static readonly MethodInfo LoadAlbumArt =
        typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [AvaloniaFact]
    public async Task SongChange_ReadsTheCoverFileOnce_AndTheAccentColourIsTheSame()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        for (var i = 0; i < 6; i++)
        {
            var path = Cover(i, i % 2 == 0 ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png);

            // The colour as it was: the cover read and analysed on its own.
            var expected = ArtworkVibrantColor.GetAccentSourceHex(path);
            Assert.NotNull(expected);
            ArtworkVibrantColor.ForgetUnder(_dir);
            _reads.Clear();

            // The song change: the player's decode and accent, and the window's accent at the same time.
            var track = new Track { Title = $"Song {i}", AlbumId = Guid.NewGuid(), AlbumArtworkPath = path, FilePath = Path.Combine(_dir, $"t{i}.mp3") };
            LoadAlbumArt.Invoke(player, [track]);
            var window = Task.Run(() => ArtworkVibrantColor.GetAccentSourceHex(path));
            var deadline = DateTime.UtcNow.AddSeconds(20);
            // The previous song's colour stays until this one's lands: wait for this cover's colour.
            while (DateTime.UtcNow < deadline && (player.ArtworkAccentColor != Color.Parse(expected!)
                   || player.AlbumArt is null || player.AlbumArt != ArtworkCache.TryGet(path, 512) || !window.IsCompleted))
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(Color.Parse(expected!), player.ArtworkAccentColor);
            Assert.Equal(expected, await window);
            Assert.NotNull(player.AlbumArt);
            Assert.Equal(1, _reads.GetValueOrDefault(path));
        }
    }
}
