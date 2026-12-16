using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-16: with the genre separators at "," a FLAC tagged "Hip-Hop/Rap" showed one genre and
/// MP3s with the same ID3v2.3 TCON showed two, "Hip-Hop" and "Rap": TagLib# splits an ID3v2.2/2.3
/// genre frame at every "/" (and ";"). A genre splits only at the user's separators now, whatever
/// the format; several values a file truly holds stay several, and rows stored split heal once.
/// </summary>
[Collection("GenreSeparators global configuration")]
public class Id3GenreSlash1216Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "id3genre-" + Guid.NewGuid().ToString("N"));

    public Id3GenreSlash1216Tests() => GenreSeparators.ResetToDefaults();

    public void Dispose()
    {
        GenreSeparators.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A one-second silent MP3 tagged by ffmpeg's own writer (the genre text as given).</summary>
    private string Mp3(string name, int id3Version, string genre)
    {
        var ffmpeg = FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name + ".mp3");
        var psi = new ProcessStartInfo(ffmpeg!) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "1",
                     "-id3v2_version", id3Version.ToString(), "-metadata", "title=" + name, "-metadata", "genre=" + genre, path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, err);
        return path;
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

    private static string Genre(string path) => new MetadataService().ReadTrackMetadata(path)!.Genre;

    /// <summary>The TCON text as the file holds it, read past TagLib#.</summary>
    private static string RawTcon(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf("TCON"u8);
        Assert.True(at >= 0, "no TCON frame");
        var size = (bytes[at + 4] << 24) | (bytes[at + 5] << 16) | (bytes[at + 6] << 8) | bytes[at + 7];
        var field = new TagLib.ByteVector(bytes[(at + 10)..(at + 10 + size)]);
        return field.ToString((TagLib.StringType)field[0], 1, field.Count - 1).TrimEnd('\0');
    }

    [Theory]
    [InlineData("Hip-Hop/Rap", "Hip-Hop/Rap")]
    [InlineData("Folk/Country", "Folk/Country")]
    [InlineData("(17)", "Rock")]                    // a numeric reference still names its genre
    [InlineData("(21)(17)", "Ska; Rock")]
    [InlineData("17", "Rock")]
    [InlineData("(17)Rock", "Rock")]                // the reference's name repeated is one genre
    [InlineData("(7)Hip-Hop/Rap", "Hip-Hop; Hip-Hop/Rap")]
    [InlineData("Rock; Pop", "Rock; Pop")]          // ';' always splits (the stored join)
    public void Id3v23_GenreSplitsOnlyAtTheSeparators(string tcon, string stored)
    {
        var path = Mp3("g", 3, tcon);
        Assert.Equal(stored, Genre(path));
        Assert.Equal(stored, new MetadataService().ReadGenres(path));
    }

    [Fact]
    public void HipHopRap_IsOneGenre_InMp3V23V24AndFlac_WithTheDefaultSeparators()
    {
        Assert.Equal(new[] { "Hip-Hop/Rap" }, Track.SplitGenres(Genre(Mp3("v3", 3, "Hip-Hop/Rap"))));
        Assert.Equal(new[] { "Hip-Hop/Rap" }, Track.SplitGenres(Genre(Mp3("v4", 4, "Hip-Hop/Rap"))));
        // A user who adds "/" gets two, from the same stored value.
        GenreSeparators.Configure(new[] { ",", "/" });
        Assert.Equal(new[] { "Hip-Hop", "Rap" }, Track.SplitGenres(Genre(Mp3("v3b", 3, "Hip-Hop/Rap"))));
    }

    [Fact]
    public void SeveralValues_StaySeveral_Id3v24AndTagLibsOwnId3v23()
    {
        foreach (var version in new byte[] { 3, 4 })
        {
            var path = Mp3("multi" + version, version, "x");
            using (var f = TagLib.File.Create(path))
            {
                f.Tag.Genres = new[] { "Hip-Hop/Rap", "Trap", "Rock" };
                TestTagFiles.Save(f);
            }
            Assert.Equal("Hip-Hop/Rap; Trap; Rock", Genre(path));
        }
    }

    [Fact]
    public void SeveralVorbisGenreFields_StaySeveral()
    {
        var dir = Path.Combine(_root, "flac");
        Directory.CreateDirectory(dir);
        var path = ReplayGainWriteTests.CreateFlac(dir);
        using (var f = TagLib.File.Create(path))
        {
            ((TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph, true)).SetField("GENRE", new[] { "Hip-Hop/Rap", "Trap" });
            TestTagFiles.Save(f);
        }
        Assert.Equal("Hip-Hop/Rap; Trap", Genre(path));
    }

    /// <summary>TagLib# wrote its split back with any save ("Hip-Hop;Rap": two genres in every
    /// player): a save that leaves the genres alone keeps the frame as it was.</summary>
    [Fact]
    public void ASaveThatLeavesTheGenresAlone_KeepsTheFramesText()
    {
        var path = Mp3("keep", 3, "Hip-Hop/Rap");
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Title = "Lucid Dreams"; // a lyrics or rating save: TagLib# re-renders every frame
            // A cover makes the tag big: read with ReadStyle.PictureLazy (the scan), TagLib# then
            // hands the frame creators a frame's header alone.
            f.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(new byte[64 * 1024])) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" } };
            TestTagFiles.Save(f);
        }
        Assert.Equal("Hip-Hop/Rap", RawTcon(path));
        Assert.Equal("Hip-Hop/Rap", Genre(path));
        Assert.Equal("Hip-Hop/Rap", new MetadataService().ReadGenres(path));

        var track = new MetadataService().ReadTrackMetadata(path)!;
        track.Title = "Robbery";
        Assert.True(new MetadataService().WriteTrackMetadata(track));
        Assert.Equal("Hip-Hop/Rap", RawTcon(path));
        Assert.Equal("Hip-Hop/Rap", Genre(path));
    }

    [Fact]
    public void WritingGenres_ToAnId3v23File_ReadsBackTheSame()
    {
        var path = Mp3("write", 3, "Pop");
        var track = new MetadataService().ReadTrackMetadata(path)!;
        track.Genre = "Hip-Hop/Rap";
        Assert.True(new MetadataService().WriteTrackMetadata(track, genreEdited: true));
        Assert.Equal("Hip-Hop/Rap", RawTcon(path));
        Assert.Equal("Hip-Hop/Rap", Genre(path));

        track.Genre = "Hip-Hop/Rap; Trap";
        Assert.True(new MetadataService().WriteTrackMetadata(track, genreEdited: true));
        Assert.Equal("Hip-Hop/Rap; Trap", Genre(path));
    }

    // ── Rows stored split heal once ──

    [Theory]
    [InlineData("Hip-Hop; Rap", "Hip-Hop/Rap", "Hip-Hop/Rap")]
    [InlineData("Hip-Hop; Rap; Trap", "Hip-Hop/Rap; Trap", "Hip-Hop/Rap; Trap")]
    [InlineData("Hip-Hop; Rap", "Hip-Hop; Hip-Hop/Rap", "Hip-Hop; Hip-Hop/Rap")] // "(7)Hip-Hop/Rap"
    [InlineData("Jazz; Soul", "Hip-Hop/Rap", "Jazz; Soul")]                       // typed in Noctis since: kept
    [InlineData("Ska; Rock", "Ska; Rock", "Ska; Rock")]                           // truly two
    public void ApplyId3Genres_TakesTheReadOnlyOverItsOldSplit(string stored, string read, string expected)
    {
        var track = new Track { FilePath = @"C:\Music\a.mp3", Genre = stored };
        LibraryService.ApplyId3Genres(track, read);
        Assert.Equal(expected, track.Genre);
    }

    [Fact]
    public void NeedsId3GenreCheck_OnlyId3FilesStoredWithSeveralGenres()
    {
        Assert.True(LibraryService.NeedsId3GenreCheck(new Track { FilePath = @"C:\Music\a.mp3", Genre = "Hip-Hop; Rap" }));
        Assert.True(LibraryService.NeedsId3GenreCheck(new Track { FilePath = @"C:\Music\a.AIFF", Genre = "Hip-Hop; Rap" }));
        Assert.False(LibraryService.NeedsId3GenreCheck(new Track { FilePath = @"C:\Music\a.mp3", Genre = "Hip-Hop/Rap" }));
        Assert.False(LibraryService.NeedsId3GenreCheck(new Track { FilePath = @"C:\Music\a.flac", Genre = "Hip-Hop; Rap" }));
        Assert.False(LibraryService.NeedsId3GenreCheck(new Track { FilePath = "content://x/a.mp3", Genre = "Hip-Hop; Rap" }));
    }

    [Fact]
    public async Task Load_V15Library_HealsSplitRowsOnce()
    {
        var persistence = new FolderMetadataBackfillTests.BackfillTestPersistence();
        try
        {
            var split = Mp3("split", 3, "Hip-Hop/Rap");
            var two = Mp3("two", 3, "(21)(17)");
            Track Row(string path, string genre) => new()
            {
                Id = Guid.NewGuid(), FilePath = path, Title = Path.GetFileNameWithoutExtension(path),
                Artist = "Juice WRLD", AlbumArtist = "Juice WRLD", Album = "Goodbye & Good Riddance",
                AlbumId = Track.ComputeAlbumId("Juice WRLD", "Goodbye & Good Riddance"), Genre = genre,
                Duration = TimeSpan.FromMinutes(4), FileSize = 1000, SourceType = SourceType.Local,
                LastModified = DateTime.UtcNow, DateAdded = DateTime.UtcNow,
            };
            var a = Row(split, "Hip-Hop; Rap");
            var b = Row(two, "Ska; Rock");
            persistence.LibraryTracks.AddRange(new[] { a, b });
            persistence.Settings.MetadataSchemaVersion = 15;

            var metadata = new CountingMetadata();
            var library = new LibraryService(metadata, persistence, new SqliteLibraryIndexService(persistence),
                new FolderMetadataBackfillTests.FakeAuditTrail());
            await library.LoadAsync();
            await library.BackgroundInit;
            await library.LabelBackfill;

            Assert.Equal("Hip-Hop/Rap", a.Genre);
            Assert.Equal("Ska; Rock", b.Genre);
            Assert.Equal(2, metadata.GenreReads.Count);
            Assert.Equal(16, persistence.Settings.MetadataSchemaVersion);

            // The next start reads no file.
            var again = new CountingMetadata();
            var next = new LibraryService(again, persistence, new SqliteLibraryIndexService(persistence),
                new FolderMetadataBackfillTests.FakeAuditTrail());
            await next.LoadAsync();
            await next.BackgroundInit;
            await next.LabelBackfill;
            Assert.Empty(again.GenreReads);
        }
        finally
        {
            persistence.Dispose();
        }
    }

    private sealed class CountingMetadata : MetadataService, IMetadataService
    {
        public readonly List<string> GenreReads = new();

        string IMetadataService.ReadGenres(string filePath)
        {
            lock (GenreReads) GenreReads.Add(Path.GetFileName(filePath));
            return ReadGenres(filePath);
        }
    }
}
