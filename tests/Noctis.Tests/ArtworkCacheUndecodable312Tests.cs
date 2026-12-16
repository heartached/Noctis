using Avalonia.Headless.XUnit;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #312: a cover file that is there but cannot be decoded is reported once
/// (<see cref="ArtworkCache.Undecodable"/>), so the app can have it written again from its song;
/// a missing file is not (the artwork heal writes those), nor is one that decodes.
/// </summary>
[Collection("ArtworkCache")]
public class ArtworkCacheUndecodable312Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "undecodable312-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _reported = new();

    public ArtworkCacheUndecodable312Tests()
    {
        Directory.CreateDirectory(_dir);
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.Undecodable += Report;
    }

    public void Dispose()
    {
        ArtworkCache.Undecodable -= Report;
        ArtworkCache.ClearForTests();
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Report(string path)
    {
        lock (_reported) _reported.Add(path);
    }

    [AvaloniaFact]
    public void ACoverFileThatCannotBeDecoded_IsReportedOnce_AMissingOrGoodOneIsNot()
    {
        var damaged = Path.Combine(_dir, $"{Guid.NewGuid()}.jpg");
        File.WriteAllBytes(damaged, new byte[4096]);
        var missing = Path.Combine(_dir, $"{Guid.NewGuid()}.jpg");
        var good = Path.Combine(_dir, $"{Guid.NewGuid()}.jpg");
        using (var bmp = new SKBitmap(64, 64))
        {
            bmp.Erase(SKColors.Teal);
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(good, data.ToArray());
        }

        Assert.Null(ArtworkCache.LoadAndCache(damaged, 120));
        Assert.Null(ArtworkCache.LoadAndCache(damaged, 240));
        Assert.Null(ArtworkCache.LoadAndCache(missing, 120));
        Assert.NotNull(ArtworkCache.LoadAndCache(good, 120));

        Assert.Equal([damaged], _reported);
    }
}
