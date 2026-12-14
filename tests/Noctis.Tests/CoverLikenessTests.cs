using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-14: the automatic animated artwork takes a store album found by name only when it
/// shows the album's own cover (<see cref="CoverLikeness"/>).</summary>
public class CoverLikenessTests
{
    // A cover-like picture: a background, a darker figure, a light patch; "shift" moves it a little.
    private static byte[] Picture(SKColor background, SKColor figure, int size = 600, int shift = 0, int quality = 90,
        SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var bitmap = new SKBitmap(size, size);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.Clear(background);
            paint.Color = figure;
            canvas.DrawOval(size * 0.35f + shift, size * 0.6f, size * 0.25f, size * 0.3f, paint);
            paint.Color = new SKColor(230, 220, 210);
            canvas.DrawRect(size * 0.6f + shift, size * 0.15f, size * 0.2f, size * 0.15f, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    private static readonly SKColor Red = new(225, 10, 10), DarkRed = new(70, 0, 0);
    private static readonly SKColor Pale = new(215, 205, 215), Skin = new(190, 140, 120);

    [Fact]
    public void TheSameCover_AnotherSizeEncodingOrALittleMoved_IsTheSame()
    {
        var own = CoverLikeness.Signature(Picture(Red, DarkRed, size: 3000, format: SKEncodedImageFormat.Png))!;
        var small = CoverLikeness.Signature(Picture(Red, DarkRed, size: 300, quality: 60))!;
        var moved = CoverLikeness.Signature(Picture(Red, DarkRed, size: 1000, shift: 12))!;

        Assert.True(CoverLikeness.Distance(own, small) < 15, $"distance {CoverLikeness.Distance(own, small):F1}");
        Assert.True(CoverLikeness.Distance(own, moved) < 15, $"distance {CoverLikeness.Distance(own, moved):F1}");
        Assert.True(CoverLikeness.MayBeSame(own, small));
        Assert.True(CoverLikeness.MayBeSame(own, moved));
    }

    [Fact]
    public void AnotherPicture_IsAnotherCover()
    {
        var own = CoverLikeness.Signature(Picture(Red, DarkRed))!;
        var other = CoverLikeness.Signature(Picture(Pale, Skin))!;

        Assert.True(CoverLikeness.Distance(own, other) > CoverLikeness.DifferentAbove, $"distance {CoverLikeness.Distance(own, other):F1}");
        Assert.False(CoverLikeness.MayBeSame(own, other));
    }

    [Fact]
    public void APictureThatCannotBeRead_IsNeverAReasonToLeaveALoopOut()
    {
        Assert.Null(CoverLikeness.Signature(new byte[] { 1, 2, 3 }));
        Assert.Null(CoverLikeness.SignatureOfFile(Path.Combine(Path.GetTempPath(), $"noctis-none-{Guid.NewGuid():N}.png")));
        Assert.True(CoverLikeness.MayBeSame(null, CoverLikeness.Signature(Picture(Red, DarkRed))));
        Assert.True(CoverLikeness.MayBeSame(CoverLikeness.Signature(Picture(Red, DarkRed)), null));
    }

    /// <summary>The app's check: the album's cover file against the store's cover and the loop's still.</summary>
    [Fact]
    public async Task TheAlbumsCoverFile_IsComparedWithBothStorePictures()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"noctis-likeness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cover = Path.Combine(dir, "own.jpg");
            File.WriteAllBytes(cover, Picture(Red, DarkRed));
            var pictures = new Dictionary<string, byte[]>
            {
                ["https://example.test/red.jpg"] = Picture(Red, DarkRed, size: 300),
                ["https://example.test/face.jpg"] = Picture(Pale, Skin, size: 300),
            };
            var itunes = new ITunesArtworkService(new HttpClient(new Handler(pictures)));
            var rep = new Noctis.Models.Track { Title = "t", Album = "a", AlbumArtworkPath = cover };
            Task<bool> Check(string? a, string? b) => AnimatedArtworkBulkService.ShowsOwnCoverAsync(itunes, rep, a, b, CancellationToken.None);

            Assert.False(await Check("https://example.test/face.jpg", "https://example.test/face.jpg"));
            Assert.False(await Check("https://example.test/face.jpg", null));
            // The store's cover is the album's and only the loop differs: the store's own motion art.
            Assert.True(await Check("https://example.test/red.jpg", "https://example.test/face.jpg"));
            Assert.True(await Check("https://example.test/face.jpg", "https://example.test/red.jpg"));
            // Nothing to compare with (offline, no pictures): as before.
            Assert.True(await Check(null, null));
            Assert.True(await Check("https://example.test/missing.jpg", null));
            rep.AlbumArtworkPath = null;
            Assert.True(await Check("https://example.test/face.jpg", null));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class Handler(Dictionary<string, byte[]> pictures) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!pictures.TryGetValue(request.RequestUri!.ToString(), out var bytes))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }
}
