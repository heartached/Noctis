using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-14: Edit Info on a whole album gets a File page at the bottom of the rail: the
/// album's summary (songs, length, size, formats, lossless or not, sample rate, folder), Show in
/// folder / Copy path, and every song in album order with its file details, in a list that
/// scrolls inside the page and realizes only the rows in view. Built from what the library
/// holds, the first time the page shows; dropped when the window closes.
/// </summary>
public class MetadataAlbumFileTests
{
    private readonly ITestOutputHelper _o;
    public MetadataAlbumFileTests(ITestOutputHelper o) => _o = o;

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\m\Album Files" : "/m/Album Files";

    private static string P(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    private static Track Flac(string title, int track, Guid albumId, int disc = 1, string? folder = null,
        int rate = 48000, int bits = 24, long size = 30_000_000, int seconds = 200) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "Artist", AlbumArtist = "Artist", Album = "Album", AlbumId = albumId,
        TrackNumber = track, DiscNumber = disc, Duration = TimeSpan.FromSeconds(seconds),
        FilePath = P(folder ?? "Album", $"{track:00} {title}.flac"), Codec = "Flac Audio",
        Bitrate = 1411, SampleRate = rate, BitsPerSample = bits, FileSize = size,
    };

    private static Track Mp3(string title, int track, Guid albumId, int disc = 1, string? folder = null) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "Artist", AlbumArtist = "Artist", Album = "Album", AlbumId = albumId,
        TrackNumber = track, DiscNumber = disc, Duration = TimeSpan.FromSeconds(180),
        FilePath = P(folder ?? "Album", $"{track:00} {title}.mp3"), Codec = "MPEG Version 1 Audio, Layer 3",
        Bitrate = 320, SampleRate = 44100, BitsPerSample = 0, FileSize = 7_000_000,
    };

    private static MetadataViewModel AlbumVm(List<Track> tracks, Func<string, bool>? exists = null)
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var vm = new MetadataViewModel(tracks[0], new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), albumScoped: true, albumTracks: tracks,
            metadataSearch: new MetadataSearchPanelTests.FakeSearch());
        vm.AlbumFileExists = exists ?? (_ => true);
        return vm;
    }

    /// <summary>Owner 12-14: a single (an album of one song) shows the song's own File page.</summary>
    [AvaloniaFact]
    public void AnAlbumOfOneSong_ShowsTheSongsFilePage()
    {
        var one = AlbumVm(new List<Track> { new Track { Title = "Only", Album = "Only - Single", Artist = "A", AlbumArtist = "A",
            AlbumId = Guid.NewGuid(), FilePath = Path.Combine(Path.GetTempPath(), "noctis-one", "01 Only.m4a"), Codec = "ALAC" } });
        Assert.True(one.ShowFileTab);
        Assert.False(one.ShowAlbumFileTab);
        Assert.Equal("01 Only.m4a", one.FileName);
        Assert.EndsWith("noctis-one", one.FolderName);
    }

    private static MetadataViewModel SongVm(Track track)
    {
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        return new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), metadataSearch: new MetadataSearchPanelTests.FakeSearch());
    }

    private static async Task ShowAlbumFile(MetadataViewModel vm)
    {
        vm.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
        Assert.NotNull(vm.AlbumFileLoad);
        await vm.AlbumFileLoad!;
        Assert.True(vm.IsAlbumFileLoaded);
    }

    private static List<AlbumFileRow> Rows(MetadataViewModel vm) => vm.AlbumFileItems!.OfType<AlbumFileRow>().ToList();

    [Fact]
    public void AlbumMode_HasTheAlbumFilePage_SongModeKeepsItsOwn()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var album = AlbumVm(new List<Track> { Flac("a", 1, id), Flac("b", 2, id) });
        Assert.True(album.ShowAlbumFileTab);
        Assert.False(album.ShowFileTab);

        var song = SongVm(Flac("a", 1, id));
        Assert.False(song.ShowAlbumFileTab);
        Assert.True(song.ShowFileTab);
        // Song mode never builds album rows, even on the album page's index.
        song.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
        Assert.Null(song.AlbumFileLoad);
        Assert.Null(song.AlbumFileItems);
    }

    [Fact]
    public async Task Rows_AreBuilt_OnlyWhenTheFilePageFirstShows()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var checks = 0;
        var vm = AlbumVm(new List<Track> { Flac("a", 1, id), Flac("b", 2, id) }, _ => { Interlocked.Increment(ref checks); return true; });
        Assert.Null(vm.AlbumFileLoad);
        Assert.Null(vm.AlbumFileItems);
        vm.SelectedTabIndex = MetadataViewModel.ArtworkTabIndex;
        vm.SelectedTabIndex = 7; // Options
        Assert.Null(vm.AlbumFileLoad);
        Assert.Equal(0, checks);

        await ShowAlbumFile(vm);
        Assert.Equal(2, Rows(vm).Count);
        Assert.Equal(2, checks);
        var built = vm.AlbumFileItems;

        // Leaving and coming back keeps the same rows (built once).
        vm.SelectedTabIndex = 0;
        vm.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
        Assert.Same(built, vm.AlbumFileItems);
        Assert.Equal(2, checks);

        // Closing drops them.
        vm.ReleaseAlbumFile();
        Assert.Null(vm.AlbumFileItems);
    }

    [Fact]
    public async Task Summary_AllLossless()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var vm = AlbumVm(new List<Track>
        {
            Flac("a", 1, id, seconds: 1800, size: 300_000_000),
            Flac("b", 2, id, seconds: 1800, size: 300_000_000),
            Flac("c", 3, id, seconds: 125, size: 50_000_000),
        });
        await ShowAlbumFile(vm);
        Assert.Equal("3", vm.AlbumFileSongCount);
        Assert.Equal("1h 2m", vm.AlbumFileDuration);
        Assert.Equal("619.9 MB", vm.AlbumFileSize);
        Assert.Equal("FLAC", vm.AlbumFileFormats);
        Assert.Equal("Lossless", vm.AlbumFileQuality);
        Assert.Equal("48 kHz · 24 bit", vm.AlbumFileSampleInfo);
        Assert.Equal(P("Album"), vm.AlbumFileFolder);
        Assert.Equal(P("Album"), vm.AlbumFolderPath);
        Assert.True(vm.ShowAlbumInFolderCommand.CanExecute(null));
        Assert.DoesNotContain(vm.AlbumFileItems!, i => i is AlbumFileDiscHeader);
    }

    [Fact]
    public async Task Summary_AllLossy()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var vm = AlbumVm(new List<Track> { Mp3("a", 1, id), Mp3("b", 2, id) });
        await ShowAlbumFile(vm);
        Assert.Equal("2", vm.AlbumFileSongCount);
        Assert.Equal("6m 00s", vm.AlbumFileDuration);
        Assert.Equal("MP3", vm.AlbumFileFormats);
        Assert.Equal("Lossy", vm.AlbumFileQuality);
        Assert.Equal("44.1 kHz", vm.AlbumFileSampleInfo);
        Assert.All(Rows(vm), r => { Assert.False(r.IsLossless); Assert.Equal("Lossy", r.QualityText); });
    }

    [Fact]
    public async Task Summary_Mixed()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var tracks = Enumerable.Range(1, 19).Select(i => Flac("f" + i, i, id)).ToList();
        tracks.Add(Mp3("m20", 20, id));
        tracks.Add(Mp3("m21", 21, id));
        var vm = AlbumVm(tracks);
        await ShowAlbumFile(vm);
        Assert.Equal("21", vm.AlbumFileSongCount);
        Assert.Equal("FLAC, MP3", vm.AlbumFileFormats);
        Assert.Equal("Mixed: 19 lossless, 2 lossy", vm.AlbumFileQuality);
        Assert.Equal("Mixed", vm.AlbumFileSampleInfo);
    }

    [Fact]
    public async Task TwoDiscs_GetDiscHeaders_InAlbumOrder()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        // Handed over out of order: the page sorts by disc, then track number.
        var vm = AlbumVm(new List<Track>
        {
            Flac("d2t2", 2, id, disc: 2), Flac("d1t2", 2, id, disc: 1), Flac("d2t1", 1, id, disc: 2), Flac("d1t1", 1, id, disc: 1),
        });
        await ShowAlbumFile(vm);
        var items = vm.AlbumFileItems!;
        var text = items.Select(i => i switch { AlbumFileDiscHeader h => "[" + h.Text + "]", AlbumFileRow r => r.Title, _ => "?" });
        Assert.Equal(new[] { "[Disc 1]", "d1t1", "d1t2", "[Disc 2]", "d2t1", "d2t2" }, text);
    }

    [Fact]
    public async Task TwoFolders_ShowTheCountAndTheCommonParent()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var vm = AlbumVm(new List<Track>
        {
            Flac("a", 1, id, disc: 1, folder: Path.Combine("Box", "CD1")),
            Flac("b", 1, id, disc: 2, folder: Path.Combine("Box", "CD2")),
        });
        await ShowAlbumFile(vm);
        Assert.Equal($"2 folders in {P("Box")}", vm.AlbumFileFolder);
        // Show in folder / Copy path use the first song's folder.
        Assert.Equal(P("Box", "CD1"), vm.AlbumFolderPath);

        var copied = new List<string>();
        vm.SetPathClipboardText = (_, t) => { copied.Add(t); return Task.FromResult(true); };
        vm.PathCopiedHold = _ => Task.CompletedTask;
        await vm.CopyAlbumPathCommand.ExecuteAsync(null);
        Assert.Equal(new[] { P("Box", "CD1") }, copied);
    }

    [Fact]
    public void HeaderBadge_FollowsTheWholeAlbum_NotTheFirstSong()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        // Every song Hi-Res Lossless.
        var hiRes = AlbumVm(new List<Track> { Flac("a", 1, id, rate: 96000), Flac("b", 2, id, rate: 192000) });
        Assert.Equal("Hi-Res Lossless", hiRes.HeaderAudioQualityBadge);
        Assert.Equal(string.Empty, hiRes.HeaderAudioQualityHoverTitle);

        // The first song Hi-Res, the rest CD quality: the album is "Lossless".
        var lossless = AlbumVm(new List<Track> { Flac("a", 1, id, rate: 96000), Flac("b", 2, id, rate: 44100, bits: 16) });
        Assert.Equal("Lossless", lossless.HeaderAudioQualityBadge);
        Assert.Equal(string.Empty, lossless.HeaderAudioQualityDetail); // the songs' lines differ

        // Hi-Res first song on a mixed album (the reported case): "Mixed", never "Hi-Res Lossless".
        var tracks = Enumerable.Range(1, 19).Select(i => Flac("f" + i, i, id, rate: 96000)).ToList();
        tracks.Add(Mp3("m20", 20, id));
        tracks.Add(Mp3("m21", 21, id));
        var mixed = AlbumVm(tracks);
        Assert.Equal("Mixed", mixed.HeaderAudioQualityBadge);
        Assert.Equal("Mixed", mixed.HeaderAudioQualityHoverTitle);
        Assert.Equal("19 lossless · 2 lossy (MP3)", mixed.HeaderAudioQualityDetail);
        Assert.Contains("mixes lossless and compressed", mixed.HeaderAudioQualityDescription);

        // No lossless song: the codec, as for one lossy song; nothing when the codecs differ.
        var mp3 = AlbumVm(new List<Track> { Mp3("a", 1, id), Mp3("b", 2, id) });
        Assert.Equal("MP3", mp3.HeaderAudioQualityBadge);
        var aac = Mp3("c", 3, id);
        aac.Codec = "MPEG-4 Audio (mp4a)";
        aac.FilePath = Path.ChangeExtension(aac.FilePath, ".m4a");
        var lossyMix = AlbumVm(new List<Track> { Mp3("a", 1, id), aac });
        Assert.Equal(string.Empty, lossyMix.HeaderAudioQualityBadge);

        // One song: unchanged, its own badge.
        var one = Flac("a", 1, id, rate: 96000);
        var song = SongVm(one);
        Assert.Equal(one.AudioQualityBadge, song.HeaderAudioQualityBadge);
        Assert.Equal(one.AudioQualityDetailedInfo, song.HeaderAudioQualityDetail);
    }

    [Fact]
    public void CommonParent_HandlesRootsAndDrives()
    {
        Assert.Equal("/music", MetadataViewModel.CommonParent(new[] { "/music/a", "/music/b" }));
        Assert.Equal("/", MetadataViewModel.CommonParent(new[] { "/a/x", "/b/y" }));
        Assert.Equal(@"C:\", MetadataViewModel.CommonParent(new[] { @"C:\A\x", @"C:\B\y" }));
        Assert.Equal(string.Empty, MetadataViewModel.CommonParent(new[] { @"C:\A", @"D:\A" }));
    }

    [Fact]
    public async Task RowValues()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var vm = AlbumVm(new List<Track> { Flac("Monaco", 2, id, rate: 96000, bits: 24, size: 52_428_800, seconds: 267), Mp3("Fina", 3, id) });
        await ShowAlbumFile(vm);
        var rows = Rows(vm);
        var r = rows[0];
        Assert.Equal("2", r.Number);
        Assert.Equal("Monaco", r.Title);
        Assert.Equal("FLAC", r.Format);
        Assert.Equal("96 kHz · 24 bit", r.SampleInfo);
        Assert.Equal("1411 kbps", r.Bitrate);
        Assert.Equal("4:27", r.Duration);
        Assert.Equal("50.0 MB", r.Size);
        Assert.Equal("FLAC · 96 kHz · 24 bit · 1411 kbps · 50.0 MB", r.DetailLine);
        Assert.True(r.IsLossless);
        Assert.Equal("Lossless", r.QualityText);
        Assert.Equal("02 Monaco.flac", r.FileName);
        Assert.Equal(P("Album"), r.Folder);
        Assert.Contains("02 Monaco.flac", r.Tooltip);
        Assert.Contains(P("Album"), r.Tooltip);
        Assert.True(r.CanShowInFolder);
        Assert.True(r.CanCopyPath);

        var m = rows[1];
        Assert.Equal("MP3", m.Format);
        Assert.Equal("44.1 kHz", m.SampleInfo);
        Assert.Equal("320 kbps", m.Bitrate);
        Assert.Equal("3:00", m.Duration);
        Assert.False(m.IsLossless);
        Assert.Equal("MP3 · 44.1 kHz · 320 kbps · 6.7 MB", m.DetailLine);

        // A row's Copy path copies its file's path, and its icon says so for a moment.
        var copied = new List<string>();
        vm.SetPathClipboardText = (_, t) => { copied.Add(t); return Task.FromResult(true); };
        var hold = new TaskCompletionSource();
        vm.PathCopiedHold = ct => hold.Task.WaitAsync(ct);
        var run = vm.CopyAlbumSongPathCommand.ExecuteAsync(r);
        Assert.Equal(new[] { r.FilePath }, copied);
        Assert.True(r.IsCopied);
        hold.SetResult();
        await run;
        Assert.False(r.IsCopied);
    }

    [Fact]
    public async Task MissingAndStreamedSongs_ShowWhatIsKnown_AndCannotBeShownInFolder()
    {
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var missing = Flac("gone", 1, id);
        var streamed = new Track
        {
            Id = Guid.NewGuid(), Title = "remote", Album = "Album", AlbumId = id, TrackNumber = 2, Duration = TimeSpan.FromSeconds(100),
            FilePath = "https://server.example/rest/stream?id=1", SourceType = SourceType.Navidrome, Codec = "FLAC",
        };
        var vm = AlbumVm(new List<Track> { missing, streamed }, _ => false);
        await ShowAlbumFile(vm);
        var rows = Rows(vm);
        Assert.False(rows[0].CanShowInFolder);
        Assert.True(rows[0].IsMissing);
        Assert.True(rows[0].CanCopyPath);
        Assert.Contains("could not be found", rows[0].Tooltip);
        Assert.False(rows[1].CanShowInFolder);
        Assert.False(rows[1].CanCopyPath);
        Assert.False(rows[1].IsMissing);
        Assert.Contains("Streamed", rows[1].Tooltip);
        Assert.Equal("remote", rows[1].Title);
        // Nothing on disk: the album's own buttons are off, and the row commands do nothing.
        Assert.False(vm.ShowAlbumInFolderCommand.CanExecute(null));
        Assert.False(vm.CopyAlbumPathCommand.CanExecute(null));
        vm.ShowAlbumSongInFolderCommand.Execute(rows[1]);
        await vm.CopyAlbumSongPathCommand.ExecuteAsync(rows[1]);
        Assert.False(rows[1].IsCopied);
        Assert.Equal(P("Album"), vm.AlbumFileFolder); // the library's folder is still shown
    }

    [Fact]
    public void EveryNewKey_IsInEveryLanguageFile()
    {
        var keys = new[]
        {
            "Metadata.AlbumSongs", "Metadata.AlbumMixedQuality", "Metadata.AlbumFolders", "Metadata.AlbumFoldersNoParent",
            "Metadata.SecSongs", "Metadata.NoLocalFile",
            // reused on the page
            "Metadata.File", "Metadata.GroupFile", "Metadata.ShowInFolder", "Metadata.CopyPath", "Metadata.Copied",
            "Metadata.Quality", "Statistics.Lossless", "Settings.Lossy", "AlbumDetail.Disc", "Metadata.Mixed",
            "Duration.HoursMinutes", "Duration.MinutesSeconds", "Metadata.FileMissing",
        };
        var dir = FindLocalizationDir();
        var files = Directory.GetFiles(dir, "Strings*.resx");
        Assert.True(files.Length >= 12, $"{files.Length} language files");
        foreach (var file in files)
        {
            // Top-level <data> only: one nested in another is dropped by the resource reader.
            var names = XDocument.Load(file).Root!.Elements("data").Select(d => (string?)d.Attribute("name")).ToHashSet();
            foreach (var key in keys)
                Assert.True(names.Contains(key), $"{Path.GetFileName(file)} lacks {key}");
        }
    }

    private static string FindLocalizationDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "Noctis.UI", "Localization");
    }

    // ── The window ──

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    private static List<Track> BoxSet(int count)
    {
        var id = Guid.NewGuid();
        var tracks = new List<Track>();
        for (var i = 0; i < count; i++)
        {
            var disc = i / 25 + 1;
            var t = i % 7 == 6 ? Mp3("Song number " + (i + 1), i % 25 + 1, id, disc, folder: $"CD{disc}")
                : Flac("A rather long song title number " + (i + 1), i % 25 + 1, id, disc, folder: $"CD{disc}", rate: i % 3 == 0 ? 96000 : 44100, bits: i % 3 == 0 ? 24 : 16);
            tracks.Add(t);
        }
        return tracks;
    }

    private static MetadataWindow OpenWindow(MetadataViewModel vm)
    {
        var win = new MetadataWindow(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 860 };
        win.Show();
        var load = vm.InitializeAsync();
        Assert.True(PumpUntil(() => load.IsCompleted));
        return win;
    }

    private static List<TabItem> VisibleTabs(Window win) =>
        win.GetVisualDescendants().OfType<TabControl>().First(t => t.Name == "MetaTabControl")
            .Items.OfType<TabItem>().Where(t => t.IsVisible).ToList();

    [AvaloniaFact]
    public void Rail_AlbumMode_EndsWithFile_SongModeUnchanged()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var id = Guid.NewGuid();
        var albumVm = AlbumVm(new List<Track> { Flac("a", 1, id), Flac("b", 2, id) });
        var win = OpenWindow(albumVm);
        try
        {
            var tabs = VisibleTabs(win);
            var last = tabs[^1];
            Assert.Equal("File", last.Header);
            Assert.Equal("File", last.Tag);
            Assert.Equal(MetadataViewModel.AlbumFileTabIndex,
                win.GetVisualDescendants().OfType<TabControl>().First(t => t.Name == "MetaTabControl").IndexFromContainer(last));
            Assert.Single(tabs, t => (string?)t.Header == "File");
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }

        var songVm = SongVm(Flac("a", 1, id));
        var songWin = OpenWindow(songVm);
        try
        {
            var tabs = VisibleTabs(songWin);
            var tc = songWin.GetVisualDescendants().OfType<TabControl>().First(t => t.Name == "MetaTabControl");
            Assert.Equal(8, tc.IndexFromContainer(tabs[^1]));
            Assert.Single(tabs, t => (string?)t.Header == "File");
        }
        finally { songWin.Close(); PumpUntil(() => !songWin.IsVisible); }
    }

    [AvaloniaFact]
    public void BoxSet_Of500Songs_RealizesOnlyTheVisibleRows_AndTheCardKeepsItsSize()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var vm = AlbumVm(BoxSet(500));
        var win = OpenWindow(vm);
        try
        {
            var card = win.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "EditorCard");
            Assert.True(PumpUntil(() => card.Bounds.Width > 0));
            var cardBefore = card.Bounds.Size;
            var winBefore = win.Bounds.Size;

            vm.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
            Assert.True(PumpUntil(() => vm.IsAlbumFileLoaded));
            var list = win.GetVisualDescendants().OfType<ItemsControl>().First(i => i.Name == "AlbumFileList");
            Assert.True(PumpUntil(() => list.GetRealizedContainers().Any()));
            PumpUntil(() => false, 150);

            Assert.Equal(520, list.ItemCount); // 500 songs + 20 disc headers
            var realized = list.GetRealizedContainers().Count();
            var rowBorders = win.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("album-file-row"));
            _o.WriteLine($"realized {realized}, row borders {rowBorders}");
            Assert.True(realized <= 60, $"{realized} containers realized");
            Assert.True(rowBorders <= 60, $"{rowBorders} rows realized");
            Assert.True(realized >= 5, $"only {realized} realized: the list has no room");

            var scroll = win.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "AlbumFileScroll");
            Assert.True(scroll.Viewport.Height > 150, $"list viewport {scroll.Viewport.Height}");
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height * 5, $"extent {scroll.Extent.Height}");
            var page = win.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "AlbumFilePage");
            Assert.True(page.Bounds.Bottom <= card.Bounds.Height + 0.5, $"page {page.Bounds} past the card {card.Bounds}");

            // Scrolled to the end: still bounded, and the last song is there.
            scroll.Offset = new Avalonia.Vector(0, scroll.Extent.Height);
            PumpUntil(() => false, 150);
            Assert.True(list.GetRealizedContainers().Count() <= 60);
            Assert.Contains(win.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "A rather long song title number 500" || t.Text == "Song number 500");

            Assert.Equal(cardBefore, card.Bounds.Size);

            // The header badge speaks for the mixed album, not its Hi-Res first song.
            var texts = win.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Equal("Mixed", vm.HeaderAudioQualityBadge);
            Assert.DoesNotContain("Hi-Res Lossless", texts);
            Assert.Equal(winBefore, win.Bounds.Size);

            // Row actions are named for screen readers.
            var actions = win.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("album-file-action")).ToList();
            Assert.NotEmpty(actions);
            Assert.All(actions, b => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(b))));
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
        Assert.Null(vm.AlbumFileItems);
    }

    [AvaloniaFact]
    public void OpeningAndClosing20Times_LeavesNoViewModelAlive()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        Noctis.Localization.Loc.Instance.SetCulture("en");
        var tracks = BoxSet(60);
        var refs = new List<WeakReference>();
        for (var i = 0; i < 20; i++) refs.Add(OpenShowAndClose(tracks));
        for (var i = 0; i < 4 && refs.Any(r => r.IsAlive); i++)
        {
            PumpUntil(() => false, 100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        var alive = refs.Count(r => r.IsAlive);
        _o.WriteLine($"alive after 20 open/close: {alive}");
        Assert.Equal(0, alive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WeakReference OpenShowAndClose(List<Track> tracks)
    {
        var vm = AlbumVm(tracks);
        var win = OpenWindow(vm);
        vm.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
        Assert.True(PumpUntil(() => vm.IsAlbumFileLoaded));
        PumpUntil(() => false, 30);
        win.Close();
        PumpUntil(() => !win.IsVisible);
        PumpUntil(() => false, 30);
        return new WeakReference(vm);
    }

    /// <summary>Under real Skia (NOCTIS_TEST_SKIA=1), pictures of the album File page:
    /// NOCTIS_ALBUMFILE_SHOTS=&lt;folder&gt; (default: the test's output folder).</summary>
    [AvaloniaTheory]
    [InlineData("dark", "en")]
    [InlineData("light", "en")]
    [InlineData("dark", "de")]
    public void Probe_SavesTheAlbumFileShots(string theme, string language)
    {
        if (!HeadlessTestApp.RealRendering)
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        AddToPlaylistDialogTests.EnsureAppStyles();
        Noctis.Localization.Loc.Instance.SetCulture(language);
        try
        {
            var vm = AlbumVm(BoxSet(60));
            var win = new MetadataWindow(vm) { RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, Width = 1000, Height = 860 };
            win.Show();
            var load = vm.InitializeAsync();
            Assert.True(PumpUntil(() => load.IsCompleted));
            vm.SelectedTabIndex = MetadataViewModel.AlbumFileTabIndex;
            Assert.True(PumpUntil(() => vm.IsAlbumFileLoaded));
            PumpUntil(() => false, 800);
            var dir = Environment.GetEnvironmentVariable("NOCTIS_ALBUMFILE_SHOTS");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(AppContext.BaseDirectory, "albumfile-shots");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"album-file-{theme}-{language}.png");
            win.CaptureRenderedFrame()!.Save(path, PngBitmapEncoderOptions.Default);
            _o.WriteLine(path);
            win.Close();
            PumpUntil(() => !win.IsVisible);
        }
        finally { Noctis.Localization.Loc.Instance.SetCulture("en"); }
    }
}
