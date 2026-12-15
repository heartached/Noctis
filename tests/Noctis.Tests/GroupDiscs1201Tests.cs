using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil, after grouping "Rest In Bass" and "Rest In Bass: Encore"): Group into
/// One Album changed only Album and Album Artist, so two albums that each start at track 1
/// interleaved on the grouped album (1, 1, 2, 2, 3: the album page sorts by disc, then track).
/// When the grouped songs collide on (disc, track), each source album now becomes its own disc,
/// in order: the album grouped into (or the first selected) first, an album with several discs
/// keeping them, shifted. Nothing is renumbered when nothing collides (the #178 split album),
/// the album grouped into is left as it is, and Undo Grouping puts the old discs back.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class GroupDiscs1201Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public GroupDiscs1201Tests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Music => Path.Combine(_root, "music");

    private string WriteMp3(string relativePath, string album, string albumArtist, uint track,
        uint trackCount = 0, uint disc = 0, uint discCount = 0)
    {
        var path = Path.Combine(Music, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // One MPEG-1 Layer III frame repeated (see FileSystemSourceScanTests).
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = Path.GetFileNameWithoutExtension(path) + " " + album;
        f.Tag.Performers = new[] { albumArtist };
        f.Tag.AlbumArtists = new[] { albumArtist };
        f.Tag.Album = album;
        f.Tag.Track = track;
        f.Tag.TrackCount = trackCount;
        f.Tag.Disc = disc;
        f.Tag.DiscCount = discCount;
        TestTagFiles.Save(f);
        return path;
    }

    private async Task<(LibraryService Library, PersistenceService Persistence)> NewLibraryAsync(int expected)
    {
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != expected) Assert.Fail(ScanMissReport.Describe(library, Music));
        return (library, persistence);
    }

    private static Track Song(LibraryService library, string path) => library.AllTracks.Single(t => t.FilePath == path);

    private static List<Track> AlbumSongs(LibraryService library, params string[] albums) =>
        albums.SelectMany(a => library.AllTracks.Where(t => t.Album == a).OrderBy(t => t.TrackNumber)).ToList();

    private static (uint Disc, uint DiscCount, uint Track) FileNumbers(string path)
    {
        using var f = TagLib.File.Create(path);
        return (f.Tag.Disc, f.Tag.DiscCount, f.Tag.Track);
    }

    [Fact]
    public async Task Colliding_TheAlbumGroupedIntoStaysDisc1_TheOtherBecomesDisc2()
    {
        var r1 = WriteMp3(Path.Combine("RIB", "01.mp3"), "Rest In Bass", "Che", 1, 3);
        var r2 = WriteMp3(Path.Combine("RIB", "02.mp3"), "Rest In Bass", "Che", 2, 3);
        var r3 = WriteMp3(Path.Combine("RIB", "03.mp3"), "Rest In Bass", "Che", 3, 3);
        var e1 = WriteMp3(Path.Combine("Encore", "01.mp3"), "Rest In Bass: Encore", "Che", 1, 2);
        var e2 = WriteMp3(Path.Combine("Encore", "02.mp3"), "Rest In Bass: Encore", "Che", 2, 2);
        var (library, _) = await NewLibraryAsync(5);

        // Encore selected first: the album grouped into (its name and artist) is still disc 1.
        var result = await library.GroupIntoAlbumAsync(AlbumSongs(library, "Rest In Bass: Encore", "Rest In Bass"), "Rest In Bass", "Che");

        Assert.Equal(2, result.Grouped);
        var album = Assert.Single(library.Albums);
        Assert.Equal(new[] { r1, r2, r3, e1, e2 }, album.Tracks.Select(t => t.FilePath));
        Assert.Equal(new[] { 1, 1, 1, 2, 2 }, album.Tracks.Select(t => Math.Max(1, t.DiscNumber)));
        Assert.Equal((2, 2), (Song(library, e1).DiscNumber, Song(library, e1).DiscCount));
        Assert.Equal((1, 2), (Song(library, e1).TrackNumber, Song(library, e1).TrackCount));
        Assert.Equal((2u, 2u, 1u), FileNumbers(e1));
        Assert.Equal((2u, 2u, 2u), FileNumbers(e2));
        // The album grouped into is left as it is: no record, file untouched.
        Assert.Null(Song(library, r1).GroupUndo);
        Assert.Equal((0u, 0u, 1u), FileNumbers(r1));
    }

    [Fact]
    public async Task Colliding_NewName_DiscsFollowTheSelectionOrder_AndKeepAnAlbumsOwnDiscs()
    {
        var a1 = WriteMp3(Path.Combine("A", "01.mp3"), "A", "X", 1);
        var a2 = WriteMp3(Path.Combine("A", "02.mp3"), "A", "X", 2);
        var b1 = WriteMp3(Path.Combine("B", "11.mp3"), "B", "X", 1, disc: 1, discCount: 2);
        var b2 = WriteMp3(Path.Combine("B", "21.mp3"), "B", "X", 1, disc: 2, discCount: 2);
        var c1 = WriteMp3(Path.Combine("C", "01.mp3"), "C", "X", 1);
        var (library, _) = await NewLibraryAsync(5);

        await library.GroupIntoAlbumAsync(AlbumSongs(library, "C", "B", "A"), "Box", "X");

        var album = Assert.Single(library.Albums);
        Assert.Equal(new[] { c1, b1, b2, a1, a2 }, album.Tracks.Select(t => t.FilePath));
        Assert.Equal(new[] { (1, 4), (2, 4), (3, 4), (4, 4), (4, 4) },
            album.Tracks.Select(t => (t.DiscNumber, t.DiscCount)));
        Assert.Equal((3u, 4u, 1u), FileNumbers(b2));
    }

    [Fact]
    public async Task NoCollision_NothingIsRenumbered()
    {
        // #178: one album split by differing tags, numbered 1..3 across the parts.
        var a1 = WriteMp3(Path.Combine("S", "01.mp3"), "Malik", "Sushin Shyam", 1, 3);
        var a2 = WriteMp3(Path.Combine("S", "02.mp3"), "Malik", "Sushin Shyam", 2, 3);
        var b3 = WriteMp3(Path.Combine("S", "03.mp3"), "Malik", "Anwar Ali", 3, 3);
        var (library, _) = await NewLibraryAsync(3);
        var before = library.AllTracks.ToDictionary(t => t.FilePath, t => (t.TrackNumber, t.TrackCount, t.DiscNumber, t.DiscCount));

        await library.GroupIntoAlbumAsync(library.AllTracks.ToList(), "Malik", "Sushin Shyam");

        var album = Assert.Single(library.Albums);
        Assert.All(album.Tracks, t => Assert.Equal(before[t.FilePath], (t.TrackNumber, t.TrackCount, t.DiscNumber, t.DiscCount)));
        Assert.Equal((0u, 0u, 3u), FileNumbers(b3));
        Assert.Equal(new[] { a1, a2, b3 }, album.Tracks.Select(t => t.FilePath));
        Assert.False(AlbumGrouping.WouldAssignDiscs(library.AllTracks.ToList()));
    }

    [Fact]
    public async Task Undo_PutsTheOldDiscsBack_InTheLibraryAndTheFiles()
    {
        WriteMp3(Path.Combine("RIB", "01.mp3"), "Rest In Bass", "Che", 1, 2);
        WriteMp3(Path.Combine("RIB", "02.mp3"), "Rest In Bass", "Che", 2, 2);
        var e1 = WriteMp3(Path.Combine("Encore", "01.mp3"), "Rest In Bass: Encore", "Che", 1, 2, disc: 1, discCount: 1);
        var e2 = WriteMp3(Path.Combine("Encore", "02.mp3"), "Rest In Bass: Encore", "Che", 2, 2, disc: 1, discCount: 1);
        var (library, persistence) = await NewLibraryAsync(4);
        await library.GroupIntoAlbumAsync(AlbumSongs(library, "Rest In Bass", "Rest In Bass: Encore"), "Rest In Bass", "Che");
        Assert.Equal((2u, 2u, 1u), FileNumbers(e1));

        // After a restart, from what library.json kept.
        var reloaded = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await reloaded.LoadAsync();
        await reloaded.BackgroundInit;
        var undone = await reloaded.UndoAlbumGroupingAsync(reloaded.AllTracks.ToList());

        Assert.Equal(2, undone.Grouped);
        Assert.Empty(undone.UnwrittenFiles);
        var encore = Assert.Single(reloaded.Albums, a => a.Name == "Rest In Bass: Encore");
        Assert.All(encore.Tracks, t => Assert.Equal((1, 1), (t.DiscNumber, t.DiscCount)));
        Assert.Equal((1u, 1u, 1u), FileNumbers(e1));
        Assert.Equal((1u, 1u, 2u), FileNumbers(e2));
    }

    [Fact]
    public async Task AGroupingMadeBeforeDiscs_StillUndoes()
    {
        // A record as v1.7.4 wrote it: album and album artist changed, the numbering untouched
        // (Before and After share their discs), the file's replaced album frames kept. Saved as
        // library.json holds it and read back by a restarted library.
        var a1 = WriteMp3(Path.Combine("A", "01.mp3"), "A", "X", 1, disc: 1, discCount: 1);
        var b2 = WriteMp3(Path.Combine("B", "02.mp3"), "B", "X", 2, disc: 1, discCount: 1);
        var (library, persistence) = await NewLibraryAsync(2);
        await library.GroupIntoAlbumAsync(AlbumSongs(library, "A", "B"), "A", "X");
        var record = Song(library, b2).GroupUndo!;
        Assert.Equal((record.Before.DiscNumber, record.Before.DiscCount), (record.After.DiscNumber, record.After.DiscCount));
        Assert.Equal((1u, 1u, 2u), FileNumbers(b2));

        var reloaded = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await reloaded.LoadAsync();
        await reloaded.BackgroundInit;
        var undone = await reloaded.UndoAlbumGroupingAsync(reloaded.AllTracks.ToList());

        Assert.Equal(1, undone.Grouped);
        Assert.Equal("B", Song(reloaded, b2).Album);
        Assert.Equal("A", Song(reloaded, a1).Album);
        using (var f = TagLib.File.Create(b2)) Assert.Equal("B", f.Tag.Album);
        Assert.Equal((1u, 1u, 2u), FileNumbers(b2));
    }

    [AvaloniaFact]
    public async Task GroupPrompt_SaysDiscsAreAssigned_OnlyWhenTheyAre()
    {
        foreach (var collide in new[] { true, false })
        {
            var lib = new FakeLibraryService();
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            var vm = new LibraryAlbumsViewModel(lib, player, new SidebarViewModel(persistence, lib),
                new SettingsViewModel(persistence, lib, new NoOpPlayHistoryService()));
            Track T(string album, int n)
            {
                var t = new Track { Id = Guid.NewGuid(), Title = album + n, Album = album, AlbumArtist = "X", Artist = "X", TrackNumber = n, AlbumArtistFromTag = true, FilePath = TestPaths.Primary("m", album + n + ".mp3") };
                t.AlbumId = Track.ComputeAlbumId("X", album);
                return t;
            }
            var a = new Album { Id = Track.ComputeAlbumId("X", "A"), Name = "A", Artist = "X", Tracks = new() { T("A", 1), T("A", 2) } };
            var b = new Album { Id = Track.ComputeAlbumId("X", "B"), Name = "B", Artist = "X", Tracks = new() { T("B", collide ? 1 : 3) } };
            string? hint = null;
            vm.PromptGroupTarget = (_, _, _, _, _, h, _) => { hint = h; return Task.FromResult<(string, string)?>(null); };
            vm.CtrlSelectedAlbums = new List<Album> { a, b };

            await vm.GroupIntoOneAlbumCommand.ExecuteAsync(a);

            Assert.NotNull(hint);
            Assert.StartsWith(Loc.T("GroupAlbums.Hint", 2, 3), hint);
            Assert.Equal(collide, hint!.Contains(Loc.T("GroupAlbums.HintDiscs")));
        }
    }

    [Fact]
    public void DiscsHint_ExistsInEveryLanguage_Translated()
    {
        var dir = Path.Combine(FindRepoRoot(), "src", "Noctis.UI", "Localization");
        var english = Value(Path.Combine(dir, "Strings.resx"));
        foreach (var f in Directory.GetFiles(dir, "Strings.*.resx"))
            Assert.NotEqual(english, Value(f));

        static string Value(string file) => (string)System.Xml.Linq.XDocument.Load(file).Root!.Elements("data")
            .Single(d => (string?)d.Attribute("name") == "GroupAlbums.HintDiscs").Element("value")!;
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
