using Noctis.Services;

namespace Noctis.Tests;

/// <summary>
/// Apple Music for the artist picture tests (owner 12-06: Apple is the only automatic source of
/// artist pictures): an <see cref="ArtistVideoAutoFetcher"/> built from delegates, with no network.
/// Every delegate left out has a default: every artist is on Apple under a number of its own
/// (<see cref="IdOf"/>), with a picture (<see cref="Picture"/>), and a download writes
/// <see cref="Jpeg"/> of the address it was asked for.
/// </summary>
internal static class AppleArtistFake
{
    /// <summary>The Apple artist number the default match gives a name.</summary>
    public static long IdOf(string name)
        => (BitConverter.ToInt64(LibraryService.ComputeArtistId(name.Trim()).ToByteArray(), 0) & 0x0FFFFFFFFFFFFFFF) + 1;

    /// <summary>An artist picture on Apple's image host; <paramref name="tag"/> names it in the address.</summary>
    public static AppleArtistImage Picture(string tag) => new(
        $"https://is1-ssl.mzstatic.com/image/thumb/AMCArtistImages211/v4/{tag}/x_cropped.png/{{w}}x{{h}}{{c}}.{{f}}", "efebf2", 3237, 3237);

    /// <summary>Image bytes that say which address they came from (a JPEG start, then the address
    /// from byte 6000, over the 5 KB placeholder purge).</summary>
    public static byte[] Jpeg(string from)
    {
        var tail = System.Text.Encoding.UTF8.GetBytes(from);
        var bytes = new byte[6000 + tail.Length];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        tail.CopyTo(bytes, 6000);
        return bytes;
    }

    /// <summary>The address a file written by the default download came from.</summary>
    public static string Source(string path) => System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)[6000..]);

    /// <summary>The fetcher, its record files under <paramref name="dir"/>.</summary>
    public static ArtistVideoAutoFetcher Create(
        IPersistenceService persistence, string dir, Func<DateTime>? clock = null,
        ArtistVideoAutoFetcher.LookupFunc? videoLookup = null,
        ArtistVideoAutoFetcher.ArtistIdLookupFunc? idLookup = null,
        ArtistVideoAutoFetcher.PictureLookupFunc? pictureLookup = null,
        ArtistVideoAutoFetcher.PageLookupFunc? pageLookup = null,
        ArtistVideoAutoFetcher.ImageDownloadFunc? imageDownload = null)
    {
        Directory.CreateDirectory(dir);
        clock ??= () => DateTime.UtcNow;
        return new ArtistVideoAutoFetcher(
            videoLookup ?? ((_, _, _, _, _, _) => Task.FromResult(new ArtistVideoLookup(ArtistVideoOutcome.NoVideo))),
            (_, _, _) => Task.FromResult(false),
            new AnimatedArtworkCache(persistence, Path.Combine(dir, ArtistVideoAutoFetcher.BlockListFile), clock),
            null, Path.Combine(dir, ArtistVideoAutoFetcher.IndexFile), new PoliteGate(TimeSpan.Zero), new SemaphoreSlim(1, 1), clock,
            pageLookup: pageLookup ?? ((id, _, _) => Task.FromResult<(bool, AppleArtistPage?)>((true, new AppleArtistPage(null, Picture(id.ToString()), null)))),
            pageIndexPath: Path.Combine(dir, ArtistVideoAutoFetcher.PageIndexFile),
            idLookup: idLookup ?? ((name, _, _, _) => Task.FromResult((ArtistVideoOutcome.Found, IdOf(name)))),
            pictureLookup: pictureLookup ?? ((id, _, _) => Task.FromResult<(bool, AppleArtistImage?)>((true, Picture(id.ToString())))),
            imageDownload: imageDownload ?? (async (url, part, ct) => { await File.WriteAllBytesAsync(part, Jpeg(url), ct); return true; }),
            noMatchPath: Path.Combine(dir, ArtistVideoAutoFetcher.NoMatchFile));
    }

    /// <summary>An HttpClient for a service that must not ask Deezer: every request throws.</summary>
    public static HttpClient NoDeezer() => new(new NoNetworkHandler());

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("Deezer was asked: " + request.RequestUri);
    }

    /// <summary>A fetcher whose record files live in the test's data folder.</summary>
    public static ArtistVideoAutoFetcher Create(TestPersistenceService persistence,
        ArtistVideoAutoFetcher.ArtistIdLookupFunc? idLookup = null,
        ArtistVideoAutoFetcher.PictureLookupFunc? pictureLookup = null,
        ArtistVideoAutoFetcher.ImageDownloadFunc? imageDownload = null)
        => Create(persistence, Path.Combine(persistence.DataDirectory, "apple-fake"),
            idLookup: idLookup, pictureLookup: pictureLookup, imageDownload: imageDownload);
}
