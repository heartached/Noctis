using System.Net;
using System.Security.Cryptography;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The app's own yt-dlp (lyrics background videos, music videos) is a program Noctis downloads
/// and then runs, so it is installed only when its bytes match the SHA-256 yt-dlp publishes for
/// that release (SHA2-256SUMS). One concrete release is resolved first and both files come from
/// it, so a release published between the two requests cannot mix them. Fails closed: no
/// checksum, no install; a copy already installed stays.
/// </summary>
public class YtDlpInstallChecksumTests : IDisposable
{
    private const string Tag = "2026.11.20";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-ytdlp-sums-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>GitHub stand-in: the asset and SHA2-256SUMS under the tag (and the asset under "latest" too).</summary>
    private sealed class Releases : HttpMessageHandler
    {
        public byte[] Binary = Enumerable.Range(0, 150_000).Select(i => (byte)(i * 13 + 5)).ToArray();
        /// <summary>Null = the real hash of <see cref="Binary"/>.</summary>
        public string? Sums;
        public bool SumsMissing;
        /// <summary>The REST API's answer to releases/latest (403 = the 60-an-hour limit).</summary>
        public HttpStatusCode ApiStatus = HttpStatusCode.OK;
        /// <summary>The releases/latest page: a redirect to this tag's page, or null for a 500.</summary>
        public string? PageTag;
        /// <summary>The moving releases/latest/download/ links answer too (the last fallback).</summary>
        public bool ServeLatestLinks = true;
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Urls.Add(url);
            var asset = YtDlpParsing.ReleaseAssetName();
            var tagged = $"https://github.com/yt-dlp/yt-dlp/releases/download/{Tag}/";
            if (url == YtDlpParsing.LatestReleaseApiUrl)
                return Task.FromResult(ApiStatus == HttpStatusCode.OK
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"tag_name\":\"{Tag}\"}}") }
                    : new HttpResponseMessage(ApiStatus));
            if (url == "https://github.com/yt-dlp/yt-dlp/releases/latest")
            {
                if (PageTag is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                var found = new HttpResponseMessage(HttpStatusCode.Found);
                found.Headers.Location = new Uri($"https://github.com/yt-dlp/yt-dlp/releases/tag/{PageTag}");
                return Task.FromResult(found);
            }
            if (url == tagged + "SHA2-256SUMS" || (ServeLatestLinks && url == YtDlpParsing.ReleaseBaseUrl + "SHA2-256SUMS"))
            {
                if (SumsMissing) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                var sums = Sums ?? $"{new string('0', 64)}  yt-dlp.tar.gz\n{Convert.ToHexStringLower(SHA256.HashData(Binary))}  {asset}\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) });
            }
            if (url == tagged + asset || (ServeLatestLinks && url == YtDlpParsing.ReleaseDownloadUrl()))
            {
                var content = new ByteArrayContent(Binary);
                content.Headers.ContentLength = Binary.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private YtDlpTool Tool(Releases server, string? tag = Tag) =>
        new(new HttpClient(server), _root, () => string.Empty)
        {
            LatestVersionFetcher = _ => Task.FromResult(tag),
            DownloadOptions = new Noctis.Services.ResumableDownload.Options { RetryDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromMilliseconds(5) },
        };

    private static string[] Leftovers(YtDlpTool tool) =>
        Directory.Exists(tool.ToolsDirectory) ? Directory.GetFiles(tool.ToolsDirectory).Where(f => f != tool.InstalledPath).ToArray() : Array.Empty<string>();

    [Fact]
    public async Task RightHash_Installs_FromTheResolvedRelease()
    {
        var server = new Releases();
        var tool = Tool(server);

        var installed = await tool.InstallAsync(null, CancellationToken.None);

        Assert.Equal(tool.InstalledPath, installed);
        Assert.Equal(server.Binary, await File.ReadAllBytesAsync(installed));
        Assert.Empty(Leftovers(tool));
        // Both files from the one release, never the moving "latest" link.
        Assert.Contains($"https://github.com/yt-dlp/yt-dlp/releases/download/{Tag}/SHA2-256SUMS", server.Urls);
        Assert.Contains($"https://github.com/yt-dlp/yt-dlp/releases/download/{Tag}/{YtDlpParsing.ReleaseAssetName()}", server.Urls);
        Assert.DoesNotContain(server.Urls, u => u.Contains("/releases/latest/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WrongHash_IsRefused_AndNothingIsInstalled()
    {
        var server = new Releases { Sums = $"{new string('a', 64)}  {YtDlpParsing.ReleaseAssetName()}\n" };
        var tool = Tool(server);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.False(File.Exists(tool.InstalledPath));
        Assert.Empty(Leftovers(tool));
    }

    [Fact]
    public async Task SumsUnavailable_IsRefused_AndNothingIsDownloaded()
    {
        var server = new Releases { SumsMissing = true };
        var tool = Tool(server);

        await Assert.ThrowsAnyAsync<Exception>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.False(File.Exists(tool.InstalledPath));
        Assert.Empty(Leftovers(tool));
        Assert.DoesNotContain(server.Urls, u => u.EndsWith("/" + YtDlpParsing.ReleaseAssetName(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoEntryForThisAsset_IsRefused()
    {
        var server = new Releases { Sums = $"{new string('a', 64)}  some-other-file\n" };
        var tool = Tool(server);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.False(File.Exists(tool.InstalledPath));
    }

    /// <summary>The REST API's own client (the real fetcher), as a rate-limited user has it.</summary>
    private YtDlpTool ApiTool(Releases server) =>
        new(new HttpClient(server), _root, () => string.Empty)
        {
            DownloadOptions = new Noctis.Services.ResumableDownload.Options { RetryDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromMilliseconds(5) },
        };

    [Fact]
    public async Task ApiRateLimited_ResolvesTheReleaseFromThePageRedirect()
    {
        var server = new Releases { ApiStatus = HttpStatusCode.Forbidden, PageTag = Tag, ServeLatestLinks = false };
        var tool = ApiTool(server);

        var installed = await tool.InstallAsync(null, CancellationToken.None);

        Assert.Equal(server.Binary, await File.ReadAllBytesAsync(installed));
        Assert.Contains($"https://github.com/yt-dlp/yt-dlp/releases/download/{Tag}/{YtDlpParsing.ReleaseAssetName()}", server.Urls);
    }

    [Fact]
    public async Task ApiRateLimited_AndNoRedirect_UsesTheLatestLinks_WhenTheHashMatches()
    {
        var server = new Releases { ApiStatus = HttpStatusCode.Forbidden };
        var tool = ApiTool(server);

        var installed = await tool.InstallAsync(null, CancellationToken.None);

        Assert.Equal(server.Binary, await File.ReadAllBytesAsync(installed));
        Assert.Contains(YtDlpParsing.ReleaseBaseUrl + "SHA2-256SUMS", server.Urls);
        Assert.Contains(YtDlpParsing.ReleaseDownloadUrl(), server.Urls);
        Assert.Empty(Leftovers(tool));
    }

    [Fact]
    public async Task ApiRateLimited_AndWrongHash_InstallsNothing_AndKeepsTheOldCopy()
    {
        var server = new Releases { ApiStatus = HttpStatusCode.Forbidden, Sums = $"{new string('a', 64)}  {YtDlpParsing.ReleaseAssetName()}\n" };
        var tool = ApiTool(server);
        Directory.CreateDirectory(tool.ToolsDirectory);
        await File.WriteAllTextAsync(tool.InstalledPath, "working copy");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.Contains("Try again in a minute", ex.Message);
        Assert.Equal("working copy", await File.ReadAllTextAsync(tool.InstalledPath));
        Assert.Empty(Leftovers(tool));
    }

    [Fact]
    public async Task NothingResolvable_AndNoChecksumList_InstallsNothing()
    {
        var server = new Releases { ApiStatus = HttpStatusCode.Forbidden, ServeLatestLinks = false };
        var tool = ApiTool(server);

        await Assert.ThrowsAnyAsync<Exception>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.False(File.Exists(tool.InstalledPath));
        Assert.Empty(Leftovers(tool));
    }

    /// <summary>The update check still asks the API only, and a 403 there replaces nothing.</summary>
    [Fact]
    public async Task UpdateCheck_ApiRateLimited_LeavesTheCopyAlone()
    {
        var server = new Releases { ApiStatus = HttpStatusCode.Forbidden, PageTag = "2099.01.01" };
        var tool = ApiTool(server);
        tool.Runner = (_, _, _, _) => Task.FromResult((0, "2026.01.01\n", string.Empty));
        Directory.CreateDirectory(tool.ToolsDirectory);
        await File.WriteAllTextAsync(tool.InstalledPath, "working copy");

        var status = await tool.CheckForUpdateAsync(force: true, CancellationToken.None);

        Assert.False(status.Updated);
        Assert.Equal("working copy", await File.ReadAllTextAsync(tool.InstalledPath));
        Assert.DoesNotContain(server.Urls, u => u.StartsWith("https://github.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnInstalledCopy_SurvivesARefusedUpdate()
    {
        var server = new Releases { Sums = $"{new string('a', 64)}  {YtDlpParsing.ReleaseAssetName()}\n" };
        var tool = Tool(server);
        Directory.CreateDirectory(tool.ToolsDirectory);
        await File.WriteAllTextAsync(tool.InstalledPath, "working copy");

        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.InstallAsync(null, CancellationToken.None));

        Assert.Equal("working copy", await File.ReadAllTextAsync(tool.InstalledPath));
        Assert.Empty(Leftovers(tool));
    }
}
