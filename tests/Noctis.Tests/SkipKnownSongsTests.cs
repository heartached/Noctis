using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16, Settings › Folders and scanning › "Skip songs you already have"
/// (AppSettings.SkipKnownSongs, LibraryService.SkipKnownSongs.cs): a file found for the first
/// time that is the same song on the same release as one in the library stays out. Real MP3
/// files, a real scan.
/// </summary>
[Collection("MetadataServiceStatics")]
public class SkipKnownSongsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "skipknown-" + Guid.NewGuid().ToString("N"));
    private string Music => Path.Combine(_root, "music");
    private string Data => Path.Combine(_root, "data");
    private PersistenceService? _persistence;

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    /// <summary>An MP3 of <paramref name="frames"/> frames (128 kbps, or 192 with <paramref name="better"/>;
    /// about 26 ms a frame) tagged with the song.</summary>
    private static void WriteMp3(string path, string title, string album = "Fixture Album", int frames = 80,
        bool better = false, string artist = "Tester", uint track = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[better ? 626 : 417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = (byte)(better ? 0xB0 : 0x90); frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < frames; i++) fs.Write(frame, 0, frame.Length);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Title = title; f.Tag.Performers = new[] { artist }; f.Tag.Album = album;
            if (track > 0) f.Tag.Track = track;
            TestTagFiles.Save(f);
        }
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
    }

    private async Task<LibraryService> LibraryAsync(bool skip, params string[] folders)
    {
        _persistence = new PersistenceService(Data);
        await SetSkipAsync(skip, folders.Length == 0 ? new[] { Music } : folders);
        return new LibraryService(new MetadataService(), _persistence, new SqliteLibraryIndexService(_persistence), new NullAudit());
    }

    private async Task SetSkipAsync(bool skip, string[]? folders = null)
    {
        var settings = await _persistence!.LoadSettingsAsync();
        settings.SkipKnownSongs = skip;
        if (folders != null) settings.MusicFolders = folders.ToList();
        await _persistence.SaveSettingsAsync(settings);
    }

    private static List<string> Paths(LibraryService library)
        => library.AllTracks.Select(t => t.FilePath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

    private string Card => Path.Combine(_root, "card");

    /// <summary>A drive come back is scanned alone (Hide Songs on Disconnected Drives): its new songs
    /// go in and a copy of a song on another folder stays out, decided as in a full scan; what
    /// other folders had skipped stays remembered.</summary>
    [Fact]
    public async Task OneFolderScanned_DecidesItsNewFiles_AndRemembersTheOthers()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        WriteMp3(Path.Combine(Music, "B", "01.mp3"), "Hello");
        Directory.CreateDirectory(Card);
        var library = await LibraryAsync(skip: true, Music, Card);
        await library.ScanAsync(new[] { Music, Card });
        Assert.Single(library.AllTracks);

        WriteMp3(Path.Combine(Card, "X", "01.mp3"), "Hello");
        WriteMp3(Path.Combine(Card, "X", "02.mp3"), "Brand New");
        var skipped = 0;
        library.KnownSongsSkipped += (_, n) => skipped += n;
        await library.RescanFolderAsync(new[] { Music, Card }, Card);

        Assert.Equal(new[] { "Brand New", "Hello" }, library.AllTracks.Select(t => t.Title).OrderBy(t => t));
        Assert.Contains(library.AllTracks, t => t.FilePath == Path.Combine(Card, "X", "02.mp3"));
        Assert.Equal(1, skipped);
        var ledger = SkippedSongLedger.Load(Data).Entries.Select(e => e.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { Path.Combine(Card, "X", "01.mp3"), Path.Combine(Music, "B", "01.mp3") }, ledger);
    }

    /// <summary>The only other copy is on a drive that is away: the new file goes in (it would
    /// otherwise show nowhere), and the song on the away drive is kept.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyOnADriveThatIsAway_DoesNotKeepANewFileOut(bool oneFolder)
    {
        WriteMp3(Path.Combine(Card, "A", "01.mp3"), "Hello");
        WriteMp3(Path.Combine(Music, "Z", "01.mp3"), "Other");
        var library = await LibraryAsync(skip: true, Music, Card);
        var settings = await _persistence!.LoadSettingsAsync();
        settings.HideSongsOnDisconnectedDrives = true;
        await _persistence.SaveSettingsAsync(settings);
        await library.ScanAsync(new[] { Music, Card });
        Directory.Move(Card, Card + ".away");
        await library.SetOfflineFoldersAsync(new[] { Card });
        Assert.Single(library.Tracks);

        WriteMp3(Path.Combine(Music, "B", "01.mp3"), "Hello");
        if (oneFolder) await library.RescanFolderAsync(new[] { Music, Card }, Music);
        else await library.ScanAsync(new[] { Music, Card });

        Assert.Equal(new[] { "Hello", "Other" }, library.Tracks.Select(t => t.Title).OrderBy(t => t));
        Assert.Equal(3, library.AllTracks.Count);
    }

    [Fact]
    public void Off_ByDefault()
    {
        Assert.False(new AppSettings().SkipKnownSongs);
    }

    [Fact]
    public async Task Off_TheSecondCopyComesIn()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        WriteMp3(Path.Combine(Music, "B", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: false);
        await library.ScanAsync(new[] { Music });
        Assert.Equal(2, library.AllTracks.Count);
    }

    [Fact]
    public async Task On_ANewCopyOfASongInTheLibrary_StaysOut_FileUntouched_CountReported()
    {
        var kept = Path.Combine(Music, "A", "01.mp3");
        WriteMp3(kept, "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        var copy = Path.Combine(Music, "B", "01.mp3");
        WriteMp3(copy, "Hello");
        var bytes = File.ReadAllBytes(copy);
        var stamp = File.GetLastWriteTimeUtc(copy);
        var skipped = new List<int>();
        library.KnownSongsSkipped += (_, n) => skipped.Add(n);

        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { kept }, Paths(library));
        Assert.Equal(new[] { 1 }, skipped);
        // Never moved, changed or deleted.
        Assert.Equal(bytes, File.ReadAllBytes(copy));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(copy));
        // Remembered, with the copy kept for it.
        var ledger = File.ReadAllText(Path.Combine(Data, "skipped_songs.json"));
        Assert.Contains("01.mp3", ledger);
        Assert.Contains("\"KeptPath\"", ledger);
    }

    [Fact]
    public async Task TurningItOn_NeverTakesOutASongAlreadyInTheLibrary()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        WriteMp3(Path.Combine(Music, "B", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: false);
        await library.ScanAsync(new[] { Music });
        Assert.Equal(2, library.AllTracks.Count);

        await SetSkipAsync(true);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(2, library.AllTracks.Count);
    }

    [Fact]
    public async Task OtherReleasesAndVersions_AreNotDuplicates()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        WriteMp3(Path.Combine(Music, "Single", "01.mp3"), "Hello", album: "Hello - Single");
        WriteMp3(Path.Combine(Music, "Other", "01.mp3"), "Hello", album: "Another Album");
        WriteMp3(Path.Combine(Music, "Live", "01.mp3"), "Hello (Live)");
        WriteMp3(Path.Combine(Music, "Long", "01.mp3"), "Hello", frames: 400);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(5, library.AllTracks.Count);
    }

    [Fact]
    public async Task AMovedFile_IsTheMovedSong_NotSkipped()
    {
        var before = Path.Combine(Music, "A", "01.mp3");
        WriteMp3(before, "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        var after = Path.Combine(Music, "Moved", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Move(before, after);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { after }, Paths(library));
    }

    [Fact]
    public async Task KeptCopyRemoved_TheSkippedOneComesInOnTheNextScan()
    {
        var kept = Path.Combine(Music, "A", "01.mp3");
        WriteMp3(kept, "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });
        var copy = Path.Combine(Music, "B", "01.mp3");
        WriteMp3(copy, "Hello");
        await library.ScanAsync(new[] { Music });
        Assert.Equal(new[] { kept }, Paths(library));

        File.Delete(kept);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { copy }, Paths(library));
    }

    [Fact]
    public async Task TurnedOffAgain_TheNextScanBringsTheSkippedOnesIn()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });
        WriteMp3(Path.Combine(Music, "B", "01.mp3"), "Hello");
        await library.ScanAsync(new[] { Music });
        Assert.Single(library.AllTracks);

        await SetSkipAsync(false);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(2, library.AllTracks.Count);
    }

    [Fact]
    public async Task TwoNewCopiesInOneScan_TheBetterOneGoesIn_WhicheverIsReadFirst()
    {
        // The worse copy sorts first by path, so path order alone would keep it.
        var worse = Path.Combine(Music, "A", "01.mp3");
        var better = Path.Combine(Music, "B", "01.mp3");
        WriteMp3(worse, "Hello");
        WriteMp3(better, "Hello", better: true);
        var library = await LibraryAsync(skip: true);

        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { better }, Paths(library));
    }

    [Fact]
    public async Task ASkippedFile_IsNotOpenedAgain_WhileUnchanged()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });
        var copy = Path.Combine(Music, "B", "01.mp3");
        WriteMp3(copy, "Hello");
        await library.ScanAsync(new[] { Music });

        // Same size and write time, different title inside: a scan that opened the file would
        // read "Jello", another song, and add it.
        var stamp = File.GetLastWriteTimeUtc(copy);
        using (var f = TagLib.File.Create(copy)) { f.Tag.Title = "Jello"; TestTagFiles.Save(f); }
        File.SetLastWriteTimeUtc(copy, stamp);
        Assert.Equal(new FileInfo(copy).Length, new FileInfo(copy).Length);

        var skipped = 0;
        library.KnownSongsSkipped += (_, n) => skipped += n;
        await library.ScanAsync(new[] { Music });

        Assert.Single(library.AllTracks);
        Assert.Equal(1, skipped);
    }

    [Fact]
    public async Task WatcherAndDrops_Skip_ButAnImportTheUserAskedFor_DoesNot()
    {
        var kept = Path.Combine(Music, "A", "01.mp3");
        WriteMp3(kept, "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        var watched = Path.Combine(Music, "B", "01.mp3");
        WriteMp3(watched, "Hello");
        await library.ImportDiscoveredFilesAsync(new[] { watched });
        Assert.Equal(new[] { kept }, Paths(library));

        var dropped = Path.Combine(_root, "Downloads", "01.mp3");
        WriteMp3(dropped, "Hello");
        Assert.Equal(kept, Assert.Single(await library.ImportDroppedFilesAsync(new[] { dropped })).Value, ignoreCase: true);
        Assert.Equal(new[] { kept }, Paths(library));

        // The managed drop asks before moving anything.
        Assert.True((await library.FindSongsYouHaveAsync(new[] { dropped })).ContainsKey(dropped));

        // A conversion or Add back: always in.
        await library.ImportFilesAsync(new[] { dropped });
        Assert.Equal(2, library.AllTracks.Count);
    }

    [Fact]
    public async Task WatcherSeesAMoveBeforeTheDelete_TheMovedFileComesIn()
    {
        var before = Path.Combine(Music, "A", "01.mp3");
        WriteMp3(before, "Hello");
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        var after = Path.Combine(Music, "Moved", "01.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Move(before, after);
        await library.ImportDiscoveredFilesAsync(new[] { after });

        Assert.Contains(after, Paths(library));
    }

    /// <summary>Lead review 12-16: an album with two songs of one title and length ("Interlude"
    /// 3 and 9) keeps both: two files in one folder with different track numbers are two songs.</summary>
    [Fact]
    public async Task SameFolder_Interludes3And9_BothComeIn_NewOrAdded()
    {
        WriteMp3(Path.Combine(Music, "Album", "03.mp3"), "Interlude", track: 3);
        WriteMp3(Path.Combine(Music, "Album", "09.mp3"), "Interlude", track: 9);
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });
        Assert.Equal(2, library.AllTracks.Count);

        // One already in the library, its sibling added later.
        WriteMp3(Path.Combine(Music, "Other", "03.mp3"), "Skit", album: "Other Album", track: 3);
        await library.ScanAsync(new[] { Music });
        WriteMp3(Path.Combine(Music, "Other", "09.mp3"), "Skit", album: "Other Album", track: 9);
        await library.ScanAsync(new[] { Music });
        Assert.Equal(4, library.AllTracks.Count);
    }

    /// <summary>A second copy of that whole album in another folder: both interludes stay out,
    /// each against the copy with its own number.</summary>
    [Fact]
    public async Task SecondCopyOfTheAlbum_BothInterludesSkipped_EachAgainstItsOwnNumber()
    {
        var kept3 = Path.Combine(Music, "A", "03.mp3");
        var kept9 = Path.Combine(Music, "A", "09.mp3");
        WriteMp3(kept3, "Interlude", track: 3);
        WriteMp3(kept9, "Interlude", track: 9);
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        WriteMp3(Path.Combine(Music, "B", "03.mp3"), "Interlude", track: 3);
        WriteMp3(Path.Combine(Music, "B", "09.mp3"), "Interlude", track: 9);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { kept3, kept9 }, Paths(library));
        using var ledger = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Data, "skipped_songs.json")));
        var keptFor = ledger.RootElement.GetProperty("Skipped").EnumerateArray()
            .ToDictionary(e => e.GetProperty("Path").GetString()!, e => e.GetProperty("KeptPath").GetString()!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(kept3, keptFor[Path.Combine(Music, "B", "03.mp3")], ignoreCase: true);
        Assert.Equal(kept9, keptFor[Path.Combine(Music, "B", "09.mp3")], ignoreCase: true);
    }

    /// <summary>A deluxe edition numbers the song differently: still a duplicate when the title is
    /// on one song only on both sides.</summary>
    [Fact]
    public async Task DeluxeRenumbering_StillADuplicate()
    {
        var kept = Path.Combine(Music, "Album", "05.mp3");
        WriteMp3(kept, "Hello", track: 5);
        var library = await LibraryAsync(skip: true);
        await library.ScanAsync(new[] { Music });

        WriteMp3(Path.Combine(Music, "Deluxe", "07.mp3"), "Hello", album: "Fixture Album (Deluxe Edition)", track: 7);
        await library.ScanAsync(new[] { Music });

        Assert.Equal(new[] { kept }, Paths(library));
    }

    [Fact]
    public async Task OverlappingFolders_SameFolderTwice_OtherCase_TrailingSlash_NoDuplicates()
    {
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        var library = await LibraryAsync(skip: false);
        var roots = new[] { Music, Music.ToUpperInvariant(), Music + Path.DirectorySeparatorChar, Path.Combine(Music, "A") };

        await library.ScanAsync(roots);

        Assert.Single(library.AllTracks);
    }

    /// <summary>A junction to a music folder is not resolved (no folder check does), so with the
    /// setting off its songs come in twice; on, the second path of each file stays out.</summary>
    [Fact]
    public async Task AJunctionToAMusicFolder_On_NoDuplicates()
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteMp3(Path.Combine(Music, "A", "01.mp3"), "Hello");
        var junction = Path.Combine(_root, "link");
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{Music}\"")
            { CreateNoWindow = true, UseShellExecute = false })!;
        await mklink.WaitForExitAsync();
        Assert.True(Directory.Exists(Path.Combine(junction, "A")), "junction not made");

        var off = await LibraryAsync(skip: false, Music, junction);
        await off.ScanAsync(new[] { Music, junction });
        Assert.Equal(2, off.AllTracks.Count);

        var on = await LibraryAsync(skip: true, Music, junction);
        await on.ScanAsync(new[] { Music, junction });
        Assert.Single(on.AllTracks);
        Directory.Delete(junction);
    }

    private sealed class NullAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }
}

/// <summary>The same-song rule behind Skip songs you already have (<see cref="DuplicateMatcher.IsSameSong"/>)
/// and its index.</summary>
public class SameSongRuleTests
{
    private static Track T(string path, string title = "Hello", string album = "Album", int seconds = 200,
        int disc = 1, bool isExplicit = false, int bitrate = 320, string codec = "mp3")
        => new()
        {
            Id = Guid.NewGuid(), FilePath = Local(path), Artist = "Adele", Title = title, Album = album,
            Duration = TimeSpan.FromSeconds(seconds), DiscNumber = disc, IsExplicit = isExplicit,
            Bitrate = bitrate, SampleRate = 44100, Codec = codec, FileSize = 1000,
        };

    // The tests name files the Windows way; elsewhere "C:\A\a.mp3" is one file name with no
    // folder, and the rules that judge by folder saw every song in the same one.
    private static string Local(string path) =>
        OperatingSystem.IsWindows() ? path : "/" + path.Replace(":", "").Replace('\\', '/');

    [Fact]
    public void SameSong_SameRelease_AnotherEditionName_Matches()
    {
        Assert.True(DuplicateMatcher.IsSameSong(T(@"C:\a.mp3"), T(@"C:\b.mp3", seconds: 201)));
        Assert.True(DuplicateMatcher.IsSameSong(T(@"C:\a.mp3"), T(@"C:\b.mp3", album: "Album (Deluxe Edition)")));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("album")]
    [InlineData("single")]
    [InlineData("length")]
    [InlineData("unknownLength")]
    [InlineData("disc")]
    [InlineData("explicit")]
    [InlineData("clean")]
    public void NotTheSameSong(string what)
    {
        var a = T(@"C:\a.mp3");
        var b = what switch
        {
            "title" => T(@"C:\b.mp3", title: "Hello (Live)"),
            "album" => T(@"C:\b.mp3", album: "Greatest Hits"),
            "single" => T(@"C:\b.mp3", album: "Album - Single"),
            "length" => T(@"C:\b.mp3", seconds: 230),
            "unknownLength" => T(@"C:\b.mp3", seconds: 0),
            "disc" => T(@"C:\b.mp3", disc: 2),
            "explicit" => T(@"C:\b.mp3", isExplicit: true),
            _ => T(@"C:\b.mp3", album: "Album (Clean)"),
        };
        if (what == "unknownLength") a.Duration = TimeSpan.Zero;
        Assert.False(DuplicateMatcher.IsSameSong(a, b));
    }

    [Fact]
    public void ATaggedSingle_IsNotTheAlbumCopy()
    {
        var single = T(@"C:\b.mp3");
        single.ReleaseType = ReleaseType.Single;
        single.ReleaseTypeFromTag = true;
        Assert.False(DuplicateMatcher.IsSameSong(T(@"C:\a.mp3"), single));
    }

    [Fact]
    public void Index_KeptSongStays_NewSongGivesWayToABetterCopy_InAnyOrder()
    {
        var lossless = T(@"C:\B\z.flac", codec: "flac", bitrate: 900);
        var mp3 = T(@"C:\A\a.mp3");
        foreach (var order in new[] { new[] { mp3, lossless }, new[] { lossless, mp3 } })
        {
            var index = new KnownSongIndex();
            var kept = new List<Track>();
            foreach (var t in order)
            {
                if (index.Offer(t, out var replaced) == null) kept.Add(t);
                if (replaced != null) kept.Remove(replaced);
            }
            Assert.Equal(new[] { lossless }, kept);
        }

        var library = new KnownSongIndex();
        library.AddKept(mp3);
        Assert.Same(mp3, library.Offer(lossless, out var none));
        Assert.Null(none);
        // A kept copy whose file is gone does not count.
        Assert.Null(library.Offer(T(@"C:\C\c.flac", codec: "flac"), out _, isPresent: _ => false));
    }

    private static Track N(string path, int number, string title = "Interlude")
    {
        var t = T(path, title: title);
        t.TrackNumber = number;
        return t;
    }

    /// <summary>Lead review 12-16: a new album folder with two songs of one title, a library copy of
    /// that album, in every order: each new song against the copy with its own number, never
    /// against its sibling; a renumbered single song still matches.</summary>
    [Fact]
    public void Index_SameFolderNumbers_AndFolderCounts_InAnyOrder()
    {
        var a3 = N(@"C:\A\03.mp3", 3);
        var a9 = N(@"C:\A\09.mp3", 9);
        var b3 = N(@"C:\B\03.mp3", 3);
        var b9 = N(@"C:\B\09.mp3", 9);
        var c3 = N(@"C:\C\03.mp3", 3);
        var c9 = N(@"C:\C\09.mp3", 9);

        // Same folder, numbers differ: two songs, both new or one kept.
        Assert.False(new KnownSongIndex().SameSong(a3, a9));
        var lib = new KnownSongIndex();
        lib.AddKept(a3);
        Assert.Null(lib.Offer(a9, out _));

        foreach (var order in new[] { new[] { b3, b9, c3, c9 }, new[] { c9, b9, c3, b3 }, new[] { b9, c3, b3, c9 } })
        {
            var index = new KnownSongIndex();
            index.AddKept(a3);
            index.AddKept(a9);
            foreach (var t in order) index.CountPending(t);
            var skippedFor = new Dictionary<Track, Track>();
            foreach (var t in order)
                if (index.Offer(t, out _) is { } keptFor) skippedFor[t] = keptFor;
            Assert.Same(a3, skippedFor[b3]);
            Assert.Same(a9, skippedFor[b9]);
            Assert.Same(a3, skippedFor[c3]);
            Assert.Same(a9, skippedFor[c9]);
        }

        // Two new copies of the album, no library copy: one of each number goes in, the same in any order.
        foreach (var order in new[] { new[] { b3, b9, c3, c9 }, new[] { c9, c3, b9, b3 } })
        {
            var index = new KnownSongIndex();
            foreach (var t in order) index.CountPending(t);
            var kept = new List<Track>();
            foreach (var t in order.OrderBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                if (index.Offer(t, out var replaced) == null) kept.Add(t);
                if (replaced != null) kept.Remove(replaced);
            }
            Assert.Equal(new[] { b3, b9 }, kept.OrderBy(t => t.FilePath).ToArray());
        }

        // Renumbered (deluxe), one song of that title on each side: a duplicate.
        var deluxeLib = new KnownSongIndex();
        deluxeLib.AddKept(N(@"C:\A\05.mp3", 5, "Hello"));
        var deluxe = N(@"C:\D\07.mp3", 7, "Hello");
        deluxeLib.CountPending(deluxe);
        Assert.NotNull(deluxeLib.Offer(deluxe, out _));
    }

    [Fact]
    public void Index_TheSameFileTwice_IsNotACopy()
    {
        var a = T(@"C:\a.mp3");
        var index = new KnownSongIndex();
        index.AddKept(a);
        var again = T(@"C:\A.MP3");
        again.Id = a.Id;
        Assert.Null(index.Match(again));
    }
}
