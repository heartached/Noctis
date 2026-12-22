using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Riri, 12-15, 1.8.0): "Leo/need" in "Keep these names together" still showed the
/// artist "Leo" (3 albums, 35 songs). TagLib# splits an ID3v2.2/2.3 artist frame (TPE1, TPE2)
/// at every "/" before Noctis sees it — the 2.3 spec's own multi-value separator — so the
/// credit was stored as "Leo, need" and the protected name, matched as written, never applied.
/// The same held for the default "AC/DC". Values that together make up a kept-together name
/// are now joined back as the name reads, and songs indexed before (or before the name was
/// added) are re-read once.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class KeepNamesTogether1216Tests : IDisposable
{
    private static readonly string[] RiriNames = { "Leo/need", "Wonderlands x Showtime", "COOL&CREATE" };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public KeepNamesTogether1216Tests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void KeepRiriNames() => ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators,
        ArtistCredit.DefaultProtectedNames.Concat(RiriNames));

    private string Music => Path.Combine(_root, "music");

    /// <summary>A one-second silent file made by ffmpeg with its own tag writer.</summary>
    private string Encode(string name, params string[] args)
    {
        var ffmpeg = FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        Directory.CreateDirectory(Music);
        var path = Path.Combine(Music, name);
        var psi = new ProcessStartInfo(ffmpeg!) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "1" })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(path);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, err);
        return path;
    }

    private string Mp3(string name, int id3Version, string artist, string? albumArtist, string album = "Album")
    {
        var args = new List<string> { "-id3v2_version", id3Version.ToString(), "-metadata", "artist=" + artist, "-metadata", "album=" + album, "-metadata", "title=" + name };
        if (albumArtist != null) { args.Add("-metadata"); args.Add("album_artist=" + albumArtist); }
        return Encode(name + ".mp3", args.ToArray());
    }

    private static string? FindFfmpeg()
    {
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), exe);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    // ── The joining rule ──

    [Fact]
    public void MergeProtectedNames_JoinsTheSplitPiecesOfAKeptName()
    {
        KeepRiriNames();
        Assert.Equal(new[] { "Leo/need" }, ArtistCredit.MergeProtectedNames(new[] { "Leo", "need" }));
        Assert.Equal(new[] { "Leo/need", "Hatsune Miku" }, ArtistCredit.MergeProtectedNames(new[] { "Leo", "need", "Hatsune Miku" }));
        Assert.Equal(new[] { "Hatsune Miku", "Leo/need" }, ArtistCredit.MergeProtectedNames(new[] { "Hatsune Miku", "Leo", " need " }));
        Assert.Equal(new[] { "LEO/NEED" }, ArtistCredit.MergeProtectedNames(new[] { "LEO", "NEED" }));   // the tag's own case
        Assert.Equal(new[] { "AC/DC" }, ArtistCredit.MergeProtectedNames(new[] { "AC", "DC" }));
        Assert.Equal(new[] { "Tyler, The Creator", "Kali Uchis" }, ArtistCredit.MergeProtectedNames(new[] { "Tyler", "The Creator", "Kali Uchis" }));
        // Not in a row, or only a part: left alone.
        Assert.Equal(new[] { "need", "Leo" }, ArtistCredit.MergeProtectedNames(new[] { "need", "Leo" }));
        Assert.Equal(new[] { "Leo" }, ArtistCredit.MergeProtectedNames(new[] { "Leo" }));
        Assert.Equal(new[] { "Leo/need" }, ArtistCredit.MergeProtectedNames(new[] { "Leo/need" }));
        // Names with no separator in them ("Wonderlands x Showtime", "COOL&CREATE" under the
        // defaults) are never split, so there is nothing to join back.
        Assert.Equal(new[] { "Wonderlands x Showtime", "COOL&CREATE" },
            ArtistCredit.MergeProtectedNames(new[] { "Wonderlands x Showtime", "COOL&CREATE" }));
    }

    /// <summary>TagLib# splits an ID3v2.3 frame at "/" whatever the user's separators are: with "/"
    /// taken off the list a kept "Leo/need" must be joined back all the same.</summary>
    [Fact]
    public void SlashName_IsJoinedBack_WhenSlashIsNotASeparator()
    {
        ArtistCredit.Configure(ArtistGroupMode.Artist, new[] { ",", ";" }, new[] { "Leo/need", "Tyler, The Creator" });
        Assert.Equal(new[] { "Leo/need", "Hatsune Miku" }, ArtistCredit.MergeProtectedNames(new[] { "Leo", "need", "Hatsune Miku" }));
        Assert.Equal(new[] { "Tyler, The Creator" }, ArtistCredit.MergeProtectedNames(new[] { "Tyler", "The Creator" }));
        Assert.True(ArtistCredit.HasSplitProtectedName("Leo, need"));
        Assert.Equal("Leo/need", new MetadataService().ReadTrackMetadata(Mp3("slash", 3, "Leo/need", null))!.Artist);
    }

    [Fact]
    public void MergeProtectedNames_NamesInsideOneAnother_TheLongestInARowWins()
    {
        ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators, new[] { "A/B", "A/B/C" });
        Assert.Equal(new[] { "A/B/C" }, ArtistCredit.MergeProtectedNames(new[] { "A", "B", "C" }));
        Assert.Equal(new[] { "A/B", "D" }, ArtistCredit.MergeProtectedNames(new[] { "A", "B", "D" }));
        Assert.Equal(new[] { "X", "A/B/C" }, ArtistCredit.MergeProtectedNames(new[] { "X", "A", "B", "C" }));
    }

    [Fact]
    public void MergeProtectedNames_UserSeparators_SplitNamesTheDefaultsKeep()
    {
        ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators.Append("x").Append("&"), RiriNames);
        Assert.Equal(new[] { "Wonderlands x Showtime" }, ArtistCredit.MergeProtectedNames(new[] { "Wonderlands", "Showtime" }));
        Assert.Equal(new[] { "COOL&CREATE" }, ArtistCredit.MergeProtectedNames(new[] { "COOL", "CREATE" }));
    }

    [Fact]
    public void MergeProtectedNames_NoNamesKept_ChangesNothing()
    {
        ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators, Array.Empty<string>());
        Assert.Equal(new[] { "AC", "DC" }, ArtistCredit.MergeProtectedNames(new[] { "AC", "DC" }));
    }

    // ── Reading real files ──

    [Fact]
    public void Id3v23_SlashInTheArtistFrames_ComesBackAsTheKeptName()
    {
        KeepRiriNames();
        var path = Mp3("v23", 3, "Leo/need", "Leo/need");
        using (var f = TagLib.File.Create(path))
            Assert.Equal(new[] { "Leo", "need" }, f.Tag.Performers); // what TagLib# hands over

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal("Leo/need", track.Artist);
        Assert.Equal("Leo/need", track.AlbumArtist);
        Assert.Equal("Leo/need", track.PrimaryArtist);
        Assert.Equal(new[] { "Leo/need" }, ArtistCredit.Split(track.Artist));
        Assert.Equal(Track.ComputeAlbumId("Leo/need", "Album"), track.AlbumId);
    }

    [Fact]
    public void Id3v23_DefaultAcDc_NoAlbumArtistFrame_FilesTheAlbumUnderAcDc()
    {
        var path = Mp3("acdc", 3, "AC/DC", null);

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal("AC/DC", track.Artist);
        Assert.Equal("AC/DC", track.AlbumArtist);
        Assert.Equal(new[] { "AC/DC" }, ArtistCredit.Split(track.Artist));
    }

    [Fact]
    public void Id3v23_KeptNameBesideAnotherArtist_StaysWholeAndTheOtherSplitsOff()
    {
        KeepRiriNames();
        var path = Mp3("collab", 3, "Leo/need/Hatsune Miku", null);

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal(new[] { "Leo/need", "Hatsune Miku" }, ArtistCredit.Split(track.Artist));
        Assert.Equal("Leo/need", track.AlbumArtist);
    }

    [Fact]
    public void Id3v23_NameNotKept_StillSplitsAsBefore()
    {
        var path = Mp3("v23", 3, "Leo/need", "Leo/need");

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal("Leo, need", track.Artist);
        Assert.Equal(new[] { "Leo", "need" }, ArtistCredit.Split(track.Artist));
    }

    [Theory]
    [InlineData("v24.mp3", "-id3v2_version", "4")]
    [InlineData("f.flac")]
    [InlineData("f.m4a", "-c:a", "aac")]
    public void OtherFormats_SingleValue_AlreadyKeptTheName(string name, params string[] codec)
    {
        KeepRiriNames();
        var path = Encode(name, codec.Concat(new[] { "-metadata", "artist=Leo/need", "-metadata", "album_artist=Leo/need", "-metadata", "album=A" }).ToArray());

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal("Leo/need", track.Artist);
        Assert.Equal("Leo/need", track.AlbumArtist);
        Assert.Equal(new[] { "Leo/need" }, ArtistCredit.Split(track.Artist));
    }

    [Theory]
    [InlineData("multi.flac")]
    [InlineData("multi24.mp3")]
    public void MultiValueTag_PiecesOfAKeptName_AreJoinedBack(string name)
    {
        KeepRiriNames();
        var path = Encode(name, name.EndsWith(".mp3") ? new[] { "-id3v2_version", "4" } : Array.Empty<string>());
        using (var f = TagLib.File.Create(path))
        {
            if (f.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3) id3.Version = 4;
            f.Tag.Performers = new[] { "Leo", "need", "Hatsune Miku" };
            f.Tag.AlbumArtists = new[] { "Leo", "need" };
            f.Tag.Album = "A";
            TestTagFiles.Save(f);
        }
        using (var f = TagLib.File.Create(path))
            Assert.Equal(new[] { "Leo", "need", "Hatsune Miku" }, f.Tag.Performers);

        var track = new MetadataService().ReadTrackMetadata(path)!;

        Assert.Equal(new[] { "Leo/need", "Hatsune Miku" }, ArtistCredit.Split(track.Artist));
        Assert.Equal("Leo/need", track.AlbumArtist);
    }

    [Fact]
    public void Id3v23_TagWrite_KeepsTheNameOneValue()
    {
        KeepRiriNames();
        var path = Mp3("v23", 3, "Leo/need", "Leo/need");
        var metadata = new MetadataService();
        var track = metadata.ReadTrackMetadata(path)!;

        Assert.True(metadata.WriteTrackMetadata(track));

        Assert.Equal("Leo/need", metadata.ReadTrackMetadata(path)!.Artist);
    }

    // ── An indexed library: adding / removing the name ──

    private async Task<LibraryService> ScanAsync(PersistenceService persistence, int expected)
    {
        await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != expected) Assert.Fail(ScanMissReport.Describe(library, Music));
        return library;
    }

    private static async Task RegroupAsync(LibraryService library)
    {
        var done = new TaskCompletionSource();
        void OnUpdated(object? s, EventArgs e) => done.TrySetResult();
        library.LibraryUpdated += OnUpdated;
        library.NotifyMetadataChanged();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        library.LibraryUpdated -= OnUpdated;
    }

    [Fact]
    public async Task IndexedLibrary_AddingTheName_RereadsTheSplitSongs_RemovingItSplitsWithoutAReread()
    {
        Mp3("one", 3, "Leo/need", "Leo/need", "Album 1");
        Mp3("two", 3, "Leo/need", "Leo/need", "Album 2");
        Mp3("three", 3, "Leo/need/Hatsune Miku", "Leo/need", "Album 2");
        Encode("four.flac", "-metadata", "artist=Leo/need", "-metadata", "album_artist=Leo/need", "-metadata", "album=Album 3");
        var persistence = new PersistenceService(Path.Combine(_root, "data"));

        // Indexed under 1.8.0's rules with the name not kept: the MP3s read "Leo, need".
        var library = await ScanAsync(persistence, 4);
        var one = library.AllTracks.Single(t => t.Title == "one");
        Assert.Equal("Leo, need", one.Artist);
        Assert.Equal(4, Assert.Single(library.Artists, a => a.Name == "Leo").TrackCount); // Riri's "Leo" card
        one.IsFavorite = true;
        one.PlayCount = 7;
        await library.SaveTrackUserStateAsync(new[] { one });
        var oldAlbumId = one.AlbumId;

        // The name is added (what Settings does): the split songs are re-read once.
        KeepRiriNames();
        Assert.Equal(3, await library.RejoinProtectedNamesAsync());

        Assert.Equal("Leo/need", one.Artist);
        Assert.Equal("Leo/need", one.AlbumArtist);
        Assert.NotEqual(oldAlbumId, one.AlbumId);
        Assert.True(one.IsFavorite);
        Assert.Equal(7, one.PlayCount);
        var leoNeed = Assert.Single(library.Artists, a => a.Name.Equals("Leo/need", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, leoNeed.TrackCount);
        Assert.Equal(3, leoNeed.AlbumCount);
        Assert.DoesNotContain(library.Artists, a => a.Name == "Leo");
        Assert.Equal(3, library.Albums.Count(a => a.Artist.Equals("Leo/need", StringComparison.OrdinalIgnoreCase)));

        // Nothing left to do: the next start's pass reads no file.
        Assert.Equal(0, await library.RejoinProtectedNamesAsync());

        // Saved: a fresh start keeps the joined credits.
        var reloaded = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await reloaded.LoadAsync();
        Assert.Equal("Leo/need", reloaded.AllTracks.Single(t => t.Title == "one").Artist);

        // Removed: the stored "Leo/need" splits at "/" again with no file read.
        ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators, ArtistCredit.DefaultProtectedNames);
        await RegroupAsync(library);
        Assert.Equal(4, Assert.Single(library.Artists, a => a.Name == "Leo").TrackCount);
        Assert.DoesNotContain(library.Artists, a => a.Name.Equals("Leo/need", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, await library.RejoinProtectedNamesAsync());

        // Added again: already joined in the store, so the regroup alone keeps it whole.
        KeepRiriNames();
        await RegroupAsync(library);
        Assert.Equal(4, Assert.Single(library.Artists, a => a.Name.Equals("Leo/need", StringComparison.OrdinalIgnoreCase)).TrackCount);
        Assert.Equal(0, await library.RejoinProtectedNamesAsync());
    }

    [Fact]
    public async Task IndexedLibrary_DefaultAcDc_StoredSplit_IsJoinedOnTheStartPass()
    {
        Mp3("acdc", 3, "AC/DC", null);
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        ArtistCredit.Configure(ArtistGroupMode.Artist, ArtistCredit.DefaultSeparators, Array.Empty<string>());
        var library = await ScanAsync(persistence, 1);
        Assert.Equal("AC, DC", library.AllTracks[0].Artist); // what every 1.8.0 library holds

        ArtistCredit.ResetToDefaults();
        Assert.Equal(1, await library.RejoinProtectedNamesAsync());

        Assert.Equal("AC/DC", library.AllTracks[0].Artist);
        Assert.Equal("AC/DC", library.AllTracks[0].AlbumArtist);
        Assert.Contains(library.Artists, a => a.Name == "AC/DC");
        Assert.DoesNotContain(library.Artists, a => a.Name == "AC");
    }
}
