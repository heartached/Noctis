using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Plugins.YouTubeImport;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Add from YouTube 1.0.5: a playlist link lists its songs and "Download all" downloads them.
/// Before, <c>youtube.com/playlist?list=…</c> matched no link rule and was run as a text search,
/// and a song link with <c>&amp;list=…</c> gave its one song with no way to the rest. The JSON
/// lines are yt-dlp 2026.10.26's own for a public playlist (12-13), cut to the fields read.
/// No network: yt-dlp and the importer are fakes.
/// </summary>
public class YouTubePlaylistTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-ytplaylist-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;
    public YouTubePlaylistTests(ITestOutputHelper o) => _o = o;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private const string ListId = "PLRBp0Fe2Gpgmdybd_lCTM_lqLihVncsHT";
    private const string AlbumId = "OLAK5uy_kBhBvU3bX0aGvTGrPWvRNvUJbhsNnG1Ag";

    private static string Entry(string id, string title, int index, string listId = ListId, string listTitle = "NCS: Witch House", int count = 27) =>
        $$"""{"_type":"url","id":"{{id}}","title":"{{title}}","url":"https://www.youtube.com/watch?v={{id}}","channel":"NoCopyrightSounds","duration":164,"playlist_title":"{{listTitle}}","playlist_id":"{{listId}}","playlist_count":{{count}},"playlist_index":{{index}},"playlist_uploader":"NoCopyrightSounds"}""";

    // ── Links ──

    [Theory]
    [InlineData("https://www.youtube.com/playlist?list=" + ListId, true)]
    [InlineData("youtube.com/playlist?list=" + ListId, true)]
    [InlineData("https://music.youtube.com/playlist?list=" + AlbumId, true)]
    [InlineData("https://m.youtube.com/playlist?si=abc&list=" + ListId, true)]
    [InlineData("https://www.youtube.com/watch?v=AUQQQ-_4oNs&list=" + ListId, false)]
    [InlineData("https://www.youtube.com/watch?v=AUQQQ-_4oNs", false)]
    [InlineData("playlist of sad songs", false)]
    [InlineData("https://example.com/playlist?list=" + ListId, false)]
    public void PlaylistPage_IsRecognised(string text, bool expected)
    {
        Assert.Equal(expected, YtDlpParsing.LooksLikePlaylistUrl(text));
        // A playlist page was never a video link: before 1.0.5 it fell through to a text search.
        if (expected) Assert.False(YtDlpParsing.LooksLikeYouTubeUrl(text));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=AUQQQ-_4oNs&list=" + ListId + "&index=2", ListId)]
    [InlineData("https://youtu.be/AUQQQ-_4oNs?list=" + ListId, ListId)]
    [InlineData("https://music.youtube.com/watch?v=AUQQQ-_4oNs&list=" + AlbumId, AlbumId)]
    // A mix is endless and made up by YouTube: the link stays its one song.
    [InlineData("https://www.youtube.com/watch?v=AUQQQ-_4oNs&list=RDAUQQQ-_4oNs&start_radio=1", null)]
    [InlineData("https://www.youtube.com/watch?v=AUQQQ-_4oNs", null)]
    [InlineData("https://www.youtube.com/playlist?list=" + ListId, null)]
    public void SongLinkFromAPlaylist_GivesThePlaylist_ButNeverAMix(string url, string? expected)
        => Assert.Equal(expected, YtDlpParsing.PlaylistOfVideoLink(url));

    [Fact]
    public void MixAndAlbumIds()
    {
        Assert.True(YtDlpParsing.IsMixPlaylistId("RDAUQQQ-_4oNs"));
        Assert.True(YtDlpParsing.IsMixPlaylistId("RDMMAUQQQ-_4oNs"));
        Assert.False(YtDlpParsing.IsMixPlaylistId("RDCLAK5uy_kmPRjHDECIcuVwnKsx2Ng7fyNgFKWNJFs"));
        Assert.False(YtDlpParsing.IsMixPlaylistId(ListId));
        Assert.True(YtDlpParsing.IsAlbumPlaylistId(AlbumId));
        Assert.False(YtDlpParsing.IsAlbumPlaylistId(ListId));
        Assert.Equal(ListId, YtDlpParsing.ExtractPlaylistId("https://www.youtube.com/playlist?list=" + ListId));
    }

    [Fact]
    public void PlaylistArgs_ListEveryVideo_WithoutOpeningEach_UpToTheCap()
    {
        var url = "https://www.youtube.com/playlist?list=" + ListId;
        var args = YtDlpParsing.PlaylistArgs(url, 5000, "node");
        Assert.Contains("--flat-playlist", args);
        Assert.Contains("--yes-playlist", args);
        Assert.DoesNotContain("--no-playlist", args);
        var end = args.ToList().IndexOf("--playlist-end");
        Assert.Equal(YtDlpParsing.MaxPlaylistEntries.ToString(), args[end + 1]);
        Assert.Equal(url, args[^1]);
        Assert.Equal("node", args[args.ToList().IndexOf("--js-runtimes") + 1]);
        // The single-song calls still keep to their one video.
        Assert.Contains("--no-playlist", YtDlpParsing.InfoArgs(url));
        Assert.Contains("--no-playlist", YtDlpParsing.DownloadArgs(url, "o", null));
    }

    // ── Parsing ──

    [Fact]
    public void ParsePlaylist_ReadsNameSizeAndSongs_SkipsRemovedAndRepeated()
    {
        var text = string.Join("\n",
            "WARNING: something yt-dlp printed",
            Entry("AUQQQ-_4oNs", "angelrot - Permanente | Witch House | NCS - Copyright Free Music", 1),
            Entry("RPnbkp39XqU", "TWISTED, hxrtly - can't help myself", 2),
            Entry("zzzzzzzzzzz", "[Private video]", 3),
            Entry("yyyyyyyyyyy", "[Deleted video]", 4),
            Entry("AUQQQ-_4oNs", "angelrot - Permanente | Witch House | NCS - Copyright Free Music", 5),
            Entry("4nEOHTYcPi0", "angelrot, skrta - brb", 6),
            "{ not json");

        var list = YtDlpParsing.ParsePlaylist(text)!;

        Assert.Equal((ListId, "NCS: Witch House", "NoCopyrightSounds", 27), (list.Id, list.Title, list.Uploader, list.TotalCount));
        Assert.Equal(new[] { "AUQQQ-_4oNs", "RPnbkp39XqU", "4nEOHTYcPi0" }, list.Entries.Select(e => e.Id));
        Assert.Equal("https://www.youtube.com/watch?v=RPnbkp39XqU", list.Entries[1].Url);
        Assert.Equal(TimeSpan.FromSeconds(164), list.Entries[0].Duration);
        // A playlist somebody made numbers nothing.
        Assert.All(list.Entries, e => Assert.Null(e.TrackNumber));
        Assert.False(list.IsCut);
    }

    [Fact]
    public void ParsePlaylist_AnAlbum_KeepsItsTrackOrder()
    {
        var text = string.Join("\n",
            Entry("aaaaaaaaaaa", "Intro", 1, AlbumId, "Album - Night Drive", 3),
            Entry("bbbbbbbbbbb", "Second", 2, AlbumId, "Album - Night Drive", 3),
            Entry("ccccccccccc", "Third", 3, AlbumId, "Album - Night Drive", 3));
        var list = YtDlpParsing.ParsePlaylist(text)!;
        Assert.Equal(new int?[] { 1, 2, 3 }, list.Entries.Select(e => e.TrackNumber));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ERROR: The playlist does not exist.")]
    public void ParsePlaylist_NothingListed_IsNull(string text) => Assert.Null(YtDlpParsing.ParsePlaylist(text));

    [Fact]
    public void ParsePlaylist_CutAtTheCap_SaysSo()
    {
        var lines = Enumerable.Range(1, YtDlpParsing.MaxPlaylistEntries).Select(i => Entry("v" + i.ToString("D10"), "Song " + i, i, count: 2345));
        var list = YtDlpParsing.ParsePlaylist(string.Join("\n", lines))!;
        Assert.True(list.IsCut);
        Assert.Equal("First 1,000 of 2,345 songs", YouTubeImportViewModel.PlaylistCount(list));
        Assert.Equal("1 song", YouTubeImportViewModel.PlaylistCount(new YouTubePlaylist("x", "t", "", 1, new[] { Info("a", "A") })));
        Assert.Equal("27 songs", YouTubeImportViewModel.PlaylistCount(new YouTubePlaylist("x", "t", "", 27, Enumerable.Range(0, 27).Select(i => Info("i" + i, "S")).ToList())));
    }

    [Fact]
    public async Task Tool_ListsAPlaylist_WithThePlaylistArgs()
    {
        var runs = new List<IReadOnlyList<string>>();
        var tool = MakeTool();
        tool.Runner = (_, args, _, _) =>
        {
            if (args.Count == 1 && args[0] == "--version") return Task.FromResult((0, "2026.10.26\n", string.Empty));
            runs.Add(args);
            return Task.FromResult((0, Entry("AUQQQ-_4oNs", "One", 1) + "\n" + Entry("RPnbkp39XqU", "Two", 2) + "\n", string.Empty));
        };
        var list = await tool.ListPlaylistAsync("https://www.youtube.com/playlist?list=" + ListId, 1000, CancellationToken.None);
        Assert.Equal(2, list!.Entries.Count);
        Assert.Contains("--yes-playlist", Assert.Single(runs));
    }

    [Fact]
    public async Task Tool_APlaylistThatCannotBeRead_GivesYtDlpsReason()
    {
        var tool = MakeTool();
        tool.Runner = (_, args, _, _) => Task.FromResult(args.Count == 1 && args[0] == "--version"
            ? (0, "2026.10.26\n", string.Empty)
            : (1, string.Empty, "ERROR: [youtube:tab] PLx: The playlist does not exist."));
        var ex = await Assert.ThrowsAsync<YtDlpRunException>(() => tool.ListPlaylistAsync("https://www.youtube.com/playlist?list=" + ListId, 1000, CancellationToken.None));
        Assert.Contains("does not exist", ex.Message);
    }

    /// <summary>The place on the album reaches the file's tag, and stays 0 for any other download.</summary>
    [Theory]
    [InlineData(7, 7u)]
    [InlineData(0, 0u)]
    public void TagWriter_WritesTheTrackNumber_OnlyWhenGiven(int track, uint expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(path, SilentWav());
        TagWriter.WriteTags(path, "Second", "Artist", "Night Drive", 2024, "https://www.youtube.com/watch?v=bbbbbbbbbbb", track);
        using var file = TagLib.File.Create(path);
        Assert.Equal(expected, file.Tag.Track);
        Assert.Equal("Second", file.Tag.Title);
    }

    private static byte[] SilentWav()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        const int samples = 800;
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2); w.Write(new byte[samples * 2]);
        return ms.ToArray();
    }

    // ── The window's model ──

    private YtDlpTool MakeTool()
    {
        var tool = new YtDlpTool(new HttpClient(new Refuse()), Path.Combine(_root, "tools"), () => string.Empty);
        Directory.CreateDirectory(tool.ToolsDirectory);
        File.WriteAllText(tool.InstalledPath, "fake");
        tool.JsRuntimes = (true, false);
        tool.LatestVersionFetcher = _ => Task.FromResult<string?>("2026.10.26");
        tool.Updater = _ => Task.CompletedTask;
        tool.Runner = (_, args, _, _) => Task.FromResult(args.Count == 1 && args[0] == "--version"
            ? (0, "2026.10.26\n", string.Empty)
            : (1, string.Empty, "not in tests"));
        return tool;
    }

    private sealed class Refuse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("no network in these tests");
    }

    private static YouTubeTrackInfo Info(string id, string title) =>
        new(id, "https://www.youtube.com/watch?v=" + id, title, "Channel", TimeSpan.FromSeconds(200), null, null, null, null, null, null);

    private static YouTubePlaylist Playlist(int n, string title = "Night Drive") =>
        new(ListId, title, "Somebody", n, Enumerable.Range(1, n).Select(i => Info("v" + i.ToString("D10"), "Song " + i)).ToList());

    private sealed class PlaylistImporter(YtDlpTool tool) : IYouTubeImporter
    {
        public YtDlpTool Tool { get; } = tool;
        public bool HasFfmpeg => false;
        public string ResolveDownloadFolder() => "C:/Music/YouTube";
        public YouTubePlaylist? Playlist;
        public YouTubeTrackInfo? Single;
        public readonly List<string> Listed = new();
        public readonly List<string> Searched = new();
        /// <summary>Ids in the order their downloads started.</summary>
        public readonly List<string> Started = new();
        public readonly HashSet<string> Fail = new();
        public int Running, MaxRunning;
        /// <summary>When set, every download waits here until released (or its token ends).</summary>
        public TaskCompletionSource? Gate;
        /// <summary>A download of one of these ids waits for its own release.</summary>
        public readonly Dictionary<string, TaskCompletionSource> Holds = new();

        public Task<List<YouTubeTrackInfo>> SearchAsync(string query, CancellationToken ct)
        {
            Searched.Add(query);
            return Task.FromResult(new List<YouTubeTrackInfo>());
        }
        public Task<YouTubeTrackInfo?> ResolveAsync(string urlOrId, CancellationToken ct) => Task.FromResult(Single);
        public Task<YouTubePlaylist?> ListPlaylistAsync(string url, CancellationToken ct)
        {
            Listed.Add(url);
            return Task.FromResult(Playlist);
        }
        public async Task<YouTubeImportResult> ImportAsync(YouTubeTrackInfo info, AudioFormat format, IProgress<YouTubeImportProgress>? progress, CancellationToken ct)
        {
            lock (Started)
            {
                Started.Add(info.Id);
                MaxRunning = Math.Max(MaxRunning, ++Running);
            }
            try
            {
                if (Holds.TryGetValue(info.Id, out var hold)) await hold.Task.WaitAsync(ct);
                else if (Gate is { } gate) await gate.Task.WaitAsync(ct);
                else await Task.Delay(5, ct);
                if (Fail.Contains(info.Id)) throw new InvalidOperationException("YouTube said no.");
                return new YouTubeImportResult($"C:/Music/YouTube/{info.Id}.m4a", "Artist", info.Title, true) { TrackId = "t-" + info.Id };
            }
            finally { lock (Started) Running--; }
        }
    }

    private (YouTubeImportViewModel vm, PlaylistImporter importer) NewModel()
    {
        var importer = new PlaylistImporter(MakeTool());
        return (new YouTubeImportViewModel(importer, new HttpClient(new Refuse()), new ImportState(Path.Combine(_root, "data"))), importer);
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [AvaloniaFact]
    public async Task PlaylistLink_ListsItsSongs_NotASearch()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(27);
        vm.Query = "  https://www.youtube.com/playlist?list=" + ListId + " ";

        await vm.SearchCommand.ExecuteAsync(null);

        Assert.Equal("https://www.youtube.com/playlist?list=" + ListId, Assert.Single(importer.Listed));
        Assert.Empty(importer.Searched);
        Assert.Equal(27, vm.Results.Count);
        Assert.Equal(("Night Drive", "27 songs"), (vm.PlaylistTitle, vm.PlaylistCountText));
        Assert.True(vm.IsPlaylist && vm.ShowPlaylistBar && vm.ShowDownloadAll);
        Assert.False(vm.HasPlaylistOffer);
        Assert.Equal(string.Empty, vm.StatusMessage);
    }

    [AvaloniaFact]
    public async Task PlaylistLink_WithNothingInIt_SaysSo()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = null;
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Empty(vm.Results);
        Assert.False(vm.ShowPlaylistBar);
        Assert.Equal(YouTubeImportViewModel.EmptyPlaylistMessage, vm.StatusMessage);
    }

    [AvaloniaFact]
    public async Task SongLinkFromAPlaylist_GivesTheSong_AndOffersThePlaylist()
    {
        var (vm, importer) = NewModel();
        importer.Single = Info("AUQQQ-_4oNs", "Artist - Song");
        importer.Playlist = Playlist(4);
        vm.Query = "https://www.youtube.com/watch?v=AUQQQ-_4oNs&list=" + ListId;

        await vm.SearchCommand.ExecuteAsync(null);

        Assert.Single(vm.Results);
        Assert.Empty(importer.Listed);
        Assert.False(vm.IsPlaylist);
        Assert.True(vm.HasPlaylistOffer && vm.ShowPlaylistBar);
        Assert.False(vm.ShowDownloadAll);

        await vm.ShowPlaylistCommand.ExecuteAsync(null);

        Assert.Equal("https://www.youtube.com/playlist?list=" + ListId, Assert.Single(importer.Listed));
        Assert.Equal(4, vm.Results.Count);
        Assert.True(vm.IsPlaylist);
        Assert.False(vm.HasPlaylistOffer);

        // A plain search afterwards is a search again: no strip.
        vm.Query = "some song";
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.False(vm.IsPlaylist || vm.HasPlaylistOffer || vm.ShowPlaylistBar);
    }

    [AvaloniaFact]
    public async Task DownloadAll_DownloadsEverySongNotThereYet_InOrder_TwoAtATime()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(9);
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        // One is in the library already.
        vm.Results[2].IsDone = true;

        await vm.DownloadAllCommand.ExecuteAsync(null);

        var expected = vm.Results.Where((_, i) => i != 2).Select(r => r.Info.Id).ToList();
        Assert.Equal(expected.OrderBy(x => x), importer.Started.OrderBy(x => x));
        // Two workers: a song starts no later than one place after its turn.
        for (var i = 0; i < expected.Count; i++)
            Assert.True(Math.Abs(importer.Started.IndexOf(expected[i]) - i) <= 1, $"{expected[i]} started at {importer.Started.IndexOf(expected[i])}, expected about {i}");
        Assert.Equal(YouTubeImportViewModel.BatchConcurrency, importer.MaxRunning);
        Assert.All(vm.Results, r => Assert.True(r.IsDone));
        Assert.False(vm.IsDownloadingAll);
        Assert.Equal("Downloaded all 8 songs.", vm.StatusMessage);

        // Nothing left: pressing it again downloads nothing.
        await vm.DownloadAllCommand.ExecuteAsync(null);
        Assert.Equal(8, importer.Started.Count);
        Assert.Equal("Every song here is already downloaded.", vm.StatusMessage);
    }

    [AvaloniaFact]
    public async Task DownloadAll_PassesOverASongThatFails_AndCountsIt()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(6);
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        importer.Fail.Add(vm.Results[1].Info.Id);
        importer.Fail.Add(vm.Results[4].Info.Id);

        await vm.DownloadAllCommand.ExecuteAsync(null);

        Assert.Equal(6, importer.Started.Count);
        Assert.Equal(4, vm.Results.Count(r => r.IsDone));
        Assert.True(vm.Results[1].Failed && vm.Results[1].ShowDownload, "a failed song can be tried again by its own button");
        Assert.Equal("Downloaded 4 of 6 songs. 2 failed.", vm.StatusMessage);
    }

    /// <summary>A song the user starts by its own button while the run is on is that button's
    /// download: the run passes it by, and does not call it failed.</summary>
    [AvaloniaFact]
    public async Task DownloadAll_ASongStartedByItsOwnButtonMeanwhile_IsNotCountedAsFailed()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(4);
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        foreach (var r in vm.Results) importer.Holds[r.Info.Id] = new TaskCompletionSource();

        var run = vm.DownloadAllCommand.ExecuteAsync(null);
        Assert.True(await WaitFor(() => importer.Running == 2));
        var own = vm.Results[3].DownloadCommand.ExecuteAsync(null);
        Assert.True(await WaitFor(() => importer.Running == 3));

        importer.Holds[vm.Results[0].Info.Id].SetResult();
        importer.Holds[vm.Results[1].Info.Id].SetResult();
        Assert.True(await WaitFor(() => importer.Started.Contains(vm.Results[2].Info.Id)));
        importer.Holds[vm.Results[2].Info.Id].SetResult();
        await run;

        Assert.True(vm.Results[3].IsBusy);
        Assert.False(vm.Results[3].Failed);
        Assert.Equal("Downloaded 3 of 4 songs.", vm.StatusMessage);
        Assert.Equal(1, importer.Started.Count(id => id == vm.Results[3].Info.Id));

        importer.Holds[vm.Results[3].Info.Id].SetResult();
        await own;
        Assert.All(vm.Results, r => Assert.True(r.IsDone));
    }

    [AvaloniaFact]
    public async Task DownloadAll_StopsWhenEverySongIsRefused()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(40);
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        foreach (var r in vm.Results) importer.Fail.Add(r.Info.Id);

        await vm.DownloadAllCommand.ExecuteAsync(null);

        Assert.InRange(importer.Started.Count, YouTubeImportViewModel.BatchMaxFailuresInARow, YouTubeImportViewModel.BatchMaxFailuresInARow + YouTubeImportViewModel.BatchConcurrency);
        Assert.StartsWith("Stopped after 3 songs in a row failed.", vm.StatusMessage);
        Assert.False(vm.IsDownloadingAll);
    }

    [AvaloniaFact]
    public async Task Stop_EndsTheRun_AndTheSongsInFlight_AndASearchWaitsMeanwhile()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(10);
        importer.Gate = new TaskCompletionSource();
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);

        var run = vm.DownloadAllCommand.ExecuteAsync(null);
        Assert.True(await WaitFor(() => importer.Running == YouTubeImportViewModel.BatchConcurrency), "the first two never started");
        Assert.True(vm.IsDownloadingAll);
        Assert.False(vm.ShowDownloadAll);
        Assert.Equal("Downloading 2 of 10", vm.BatchText);

        // The rows on screen are the run's: a search would swap them out from under it.
        vm.Query = "another song";
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.Equal(10, vm.Results.Count);
        Assert.Equal(YouTubeImportViewModel.BatchBusyMessage, vm.StatusMessage);

        vm.StopAllCommand.Execute(null);
        await run;

        Assert.Equal(2, importer.Started.Count);
        Assert.Equal(0, importer.Running);
        Assert.False(vm.IsDownloadingAll);
        Assert.Equal("Stopped. Downloaded 0 of 10 songs.", vm.StatusMessage);
        Assert.Equal("Stopped.", vm.Results[0].StatusText);
        Assert.True(vm.Results[0].ShowDownload, "a stopped song can be downloaded again");
    }

    // ── The window ──

    private static void Pump(int ms = 60)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        } while (sw.ElapsedMilliseconds < ms);
    }

    [AvaloniaFact]
    public async Task Window_ShowsThePlaylistStrip_AndBuildsOnlyTheRowsOnScreen()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(1000, "A Very Long Playlist");
        var view = new YouTubeImportView(vm);
        var win = new Window { RequestedThemeVariant = ThemeVariant.Dark, Width = 840, Height = 680, Content = view };
        win.Show();
        Pump();
        try
        {
            Assert.False(view.PlaylistBar.IsVisible);

            vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
            var sw = Stopwatch.StartNew();
            await vm.SearchCommand.ExecuteAsync(null);
            Pump();
            win.UpdateLayout();
            _o.WriteLine($"1000 rows listed and laid out in {sw.ElapsedMilliseconds} ms");

            Assert.True(view.PlaylistBar.IsVisible);
            var texts = view.PlaylistBar.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains("A Very Long Playlist", texts);
            Assert.Contains("1,000 songs", texts);
            var buttons = view.PlaylistBar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name).ToList();
            Assert.Equal(new[] { "DownloadAllButton" }, buttons);

            var cards = view.ResultsList.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("yt-row"));
            _o.WriteLine($"row cards built: {cards}");
            Assert.InRange(cards, 3, 40);

            // The rows scroll: the last song can be reached.
            var scroll = view.ResultsList.GetVisualAncestors().OfType<ScrollViewer>().First();
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height * 20, $"extent {scroll.Extent.Height}, viewport {scroll.Viewport.Height}");
            scroll.Offset = new Avalonia.Vector(0, scroll.Extent.Height);
            Pump();
            win.UpdateLayout();
            var titles = view.ResultsList.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("Song 1000", titles);

            // While it runs: the count and Stop instead of Download all.
            importer.Gate = new TaskCompletionSource();
            var run = vm.DownloadAllCommand.ExecuteAsync(null);
            Assert.True(await WaitFor(() => importer.Running == YouTubeImportViewModel.BatchConcurrency));
            Pump();
            buttons = view.PlaylistBar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name).ToList();
            Assert.Equal(new[] { "StopAllButton" }, buttons);
            vm.StopAllCommand.Execute(null);
            await run;
        }
        finally
        {
            win.Close();
            Pump(20);
        }
    }

    [AvaloniaFact]
    public async Task SongFromAPlaylist_TheStripOffersShowPlaylist()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (vm, importer) = NewModel();
        importer.Single = Info("AUQQQ-_4oNs", "Artist - Song");
        var view = new YouTubeImportView(vm);
        var win = new Window { RequestedThemeVariant = ThemeVariant.Dark, Width = 840, Height = 680, Content = view };
        win.Show();
        Pump();
        try
        {
            vm.Query = "https://www.youtube.com/watch?v=AUQQQ-_4oNs&list=" + ListId;
            await vm.SearchCommand.ExecuteAsync(null);
            Pump();
            Assert.True(view.PlaylistBar.IsVisible);
            var buttons = view.PlaylistBar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Name).ToList();
            Assert.Equal(new[] { "ShowPlaylistButton" }, buttons);
            Assert.Contains("This song is in a playlist.", view.PlaylistBar.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
        }
        finally
        {
            win.Close();
            Pump(20);
        }
    }

    /// <summary>
    /// Seen live 12-13 in the plugin's page in Settings (a short window): with recent downloads
    /// listed, the rows' minimum height was pushed out over the strip above and the list below,
    /// and a row lay over Stop, which then could not be clicked. The recent list now takes only
    /// the room the rows leave, and steps aside for a playlist.
    /// </summary>
    [AvaloniaFact]
    public async Task ShortWindow_TheRowsNeverCoverTheStripOrTheRecentList_AndStopCanBeClicked()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var state = new ImportState(Path.Combine(_root, "data"));
        for (var i = 0; i < 8; i++)
            state.AddRecent(new RecentDownload("Recent " + i, "Artist", $"C:/Music/r{i}.m4a", DateTimeOffset.Now, true));
        var importer = new PlaylistImporter(MakeTool()) { Single = Info("AUQQQ-_4oNs", "Artist - Song") };
        var vm = new YouTubeImportViewModel(importer, new HttpClient(new Refuse()), state);
        var view = new YouTubeImportView(vm);
        // The room the plugin's page has in Settings at the default window size.
        var win = new Window { RequestedThemeVariant = ThemeVariant.Dark, Width = 700, Height = 590, Content = view };
        win.Show();
        Pump();
        try
        {
            double Top(Control c) => c.TranslatePoint(new Avalonia.Point(0, 0), view)!.Value.Y;
            double Bottom(Control c) => Top(c) + c.Bounds.Height;

            // A song (not a playlist): the recent list shows, shrunk to the room there is.
            vm.Query = "https://www.youtube.com/watch?v=AUQQQ-_4oNs";
            await vm.SearchCommand.ExecuteAsync(null);
            Pump();
            win.UpdateLayout();
            var rows = view.ResultsList.GetVisualAncestors().OfType<ScrollViewer>().First();
            var body = (Control)rows.Parent!;
            Assert.True(vm.ShowRecent);
            Assert.True(view.RecentHost.IsVisible);
            Assert.True(body.Bounds.Height >= YouTubeImportView.BodyMinHeight - 0.5, $"the rows have {body.Bounds.Height}");
            Assert.True(Top(body) >= Bottom(view.QueryBox) - 0.5, "the rows overlap the search row");
            Assert.True(Bottom(body) <= Top(view.RecentHost) + 0.5, $"the rows end at {Bottom(body)}, the recent list starts at {Top(view.RecentHost)}");
            Assert.True(Bottom(view.RecentHost) <= view.Bounds.Height + 0.5, "the recent list runs out of the window");
            var recentScroll = view.RecentList.GetVisualAncestors().OfType<ScrollViewer>().First();
            Assert.InRange(recentScroll.Bounds.Height, YouTubeImportView.RecentMinHeight, YouTubeImportView.RecentMaxHeight);

            // A playlist: the recent list steps aside, the strip and the rows have the room.
            importer.Playlist = Playlist(27);
            importer.Gate = new TaskCompletionSource();
            vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
            await vm.SearchCommand.ExecuteAsync(null);
            var run = vm.DownloadAllCommand.ExecuteAsync(null);
            Assert.True(await WaitFor(() => importer.Running == YouTubeImportViewModel.BatchConcurrency));
            Pump();
            win.UpdateLayout();
            Assert.False(vm.ShowRecent);
            Assert.True(Top(body) >= Bottom(view.PlaylistBar) - 0.5, $"the rows start at {Top(body)}, the strip ends at {Bottom(view.PlaylistBar)}");
            Assert.True(body.Bounds.Height >= 3 * 86, $"under three rows of room: {body.Bounds.Height}");

            var stop = view.PlaylistBar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StopAllButton");
            var centre = stop.TranslatePoint(new Avalonia.Point(stop.Bounds.Width / 2, stop.Bounds.Height / 2), win)!.Value;
            var hit = win.InputHitTest(centre) as Avalonia.Visual;
            Assert.True(hit is not null && (ReferenceEquals(hit, stop) || hit.GetVisualAncestors().Contains(stop)), $"a click on Stop lands on {hit}");

            vm.StopAllCommand.Execute(null);
            await run;
        }
        finally
        {
            win.Close();
            Pump(20);
        }
    }

    /// <summary>A stopped yt-dlp still holds its file for an instant: the temp folder goes once it lets go
    /// (one failed delete left the folder, and its cut-off song, in the music folder).</summary>
    [Fact]
    public async Task StoppedDownload_ItsTempFolderGoes_OnceTheFileIsLetGo()
    {
        var scratch = Path.Combine(_root, "YouTube", ".noctis-download-abcd1234");
        Directory.CreateDirectory(scratch);
        var file = Path.Combine(scratch, "vid.m4a");
        var held = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
        held.Write(new byte[] { 1, 2, 3 });

        var delete = YtDlpTool.DeleteScratchAsync(scratch);
        await Task.Delay(350);
        if (OperatingSystem.IsWindows()) Assert.True(Directory.Exists(scratch), "deleted while the file was held?");
        held.Dispose();
        await delete;

        Assert.False(Directory.Exists(scratch));
    }

    [Fact]
    public void TempFoldersOfAnEarlierRun_AreSweptWhenOld_AndNothingElse()
    {
        var folder = Path.Combine(_root, "YouTube");
        var old = Path.Combine(folder, ".noctis-download-00000001");
        var fresh = Path.Combine(folder, ".noctis-download-00000002");
        var other = Path.Combine(folder, "An Album");
        foreach (var d in new[] { old, fresh, other }) Directory.CreateDirectory(d);
        File.WriteAllBytes(Path.Combine(old, "cut.m4a"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(folder, "Artist - Song.m4a"), new byte[] { 1 });
        var now = DateTime.UtcNow;
        Directory.SetLastWriteTimeUtc(old, now - YtDlpTool.StaleScratchAge - TimeSpan.FromMinutes(1));
        Directory.SetLastWriteTimeUtc(other, now - TimeSpan.FromDays(30));

        YtDlpTool.SweepStaleScratch(folder, now);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(other));
        Assert.True(File.Exists(Path.Combine(folder, "Artist - Song.m4a")));
        // A folder that is not there yet is no error.
        YtDlpTool.SweepStaleScratch(Path.Combine(_root, "nowhere"), now);
    }

    /// <summary>"Download all" outlives its window: the next window shows the same run, and a
    /// window opened when none runs starts fresh.</summary>
    [AvaloniaFact]
    public async Task ARunningDownloadAll_IsShownAgainByTheNextWindow()
    {
        var (vm, importer) = NewModel();
        importer.Playlist = Playlist(5);
        importer.Gate = new TaskCompletionSource();
        vm.Query = "https://www.youtube.com/playlist?list=" + ListId;
        await vm.SearchCommand.ExecuteAsync(null);
        var run = vm.DownloadAllCommand.ExecuteAsync(null);
        Assert.True(await WaitFor(() => importer.Running == YouTubeImportViewModel.BatchConcurrency));

        // The window closes (Detach), another opens (Attach): the run and its rows are still there.
        vm.Detach();
        Assert.True(vm.IsDownloadingAll);
        vm.Attach();
        Assert.Equal(5, vm.Results.Count);

        importer.Gate.SetResult();
        await run;
        Assert.Equal("Downloaded all 5 songs.", vm.StatusMessage);
    }
}
