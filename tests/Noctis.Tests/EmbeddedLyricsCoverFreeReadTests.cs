using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270: every song change on the lyrics page read the song's embedded lyrics through
/// TagLib#, which loads every FLAC metadata block, the embedded cover included (10-17 MB in a
/// hi-res FLAC), whatever the ReadStyle. Measured live (11-30, allocation trace, 20 song
/// changes): 223 MB of large-object garbage from EmbeddedLyrics.ReadFile, the biggest single
/// source of the GC heap growing while songs change. A plain FLAC's lyrics now come from its
/// comment block alone (the reader the label and genre passes already use); other formats open
/// with PictureLazy. The lyrics read are the same.
/// </summary>
public class EmbeddedLyricsCoverFreeReadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-lyrics-cover").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static void BigCover(TagLib.File f, int bytes) =>
        f.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(new byte[bytes])) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }];

    private const string Lrc = "[00:01.00]First line\n[00:02.50]Second line";

    [Theory]
    [InlineData("flac")]
    [InlineData("mp3")]
    [InlineData("m4a")]
    public void ReadingLyrics_DoesNotReadTheCover(string ext)
    {
        const int cover = 12 * 1024 * 1024;
        var path = EmbeddedLyricsTagTests.Copy(_dir, ext, f =>
        {
            f.Tag.Lyrics = Lrc;
            BigCover(f, cover);
        });
        EmbeddedLyrics.ReadFile(path); // warm-up: JIT, TagLib's statics

        var before = GC.GetAllocatedBytesForCurrentThread();
        var lyrics = EmbeddedLyrics.ReadFile(path);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(Lrc, lyrics.Text.Replace("\r\n", "\n"));
        Assert.True(allocated < cover / 4, $"{ext}: reading the lyrics allocated {allocated / 1048576.0:F1} MB");
    }

    /// <summary>The MP4 moov reader gives what TagLib gives: the ©lyr text, or nothing.</summary>
    [Theory]
    [InlineData("[00:01.00]First line\nSecond line")]
    [InlineData("Plain words, one line")]
    [InlineData(null)]
    public void Mp4_ReadsWhatTagLibReads(string? lyrics)
    {
        var path = EmbeddedLyricsTagTests.Copy(_dir, "m4a", f =>
        {
            f.Tag.Lyrics = lyrics;
            f.Tag.Comment = "a comment";
            BigCover(f, 64 * 1024);
        });

        EmbeddedLyricsText viaTagLib;
        using (var file = TagLib.File.Create(path))
            viaTagLib = EmbeddedLyrics.Read(file);

        Assert.Equal(viaTagLib, EmbeddedLyrics.ReadFile(path));
    }

    /// <summary>The comment-block reader gives exactly what TagLib gives for FLAC lyrics fields:
    /// several LYRICS comments, the untimed and timed aliases other taggers write, blanks.</summary>
    [Theory]
    [InlineData("LYRICS", "one|two", null, null)]
    [InlineData("UNSYNCEDLYRICS", "plain words", "SYNCEDLYRICS", "[00:01.00]timed")]
    [InlineData("UNSYNCED LYRICS", "plain words", null, null)]
    [InlineData("SYNCEDLYRICS", "no stamps here", null, null)]
    [InlineData("LYRICS", "[00:03.00]lrc in the text field", "SYNCEDLYRICS", "[00:01.00]timed")]
    [InlineData("COMMENT", "not lyrics", null, null)]
    public void PlainFlac_ReadsWhatTagLibReads(string key1, string values1, string? key2, string? value2)
    {
        var path = EmbeddedLyricsTagTests.Copy(_dir, "flac", f =>
        {
            var xiph = (TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph, true);
            xiph.SetField(key1, values1.Split('|'));
            if (key2 != null) xiph.SetField(key2, value2!);
            BigCover(f, 64 * 1024);
        });

        EmbeddedLyricsText viaTagLib;
        using (var file = TagLib.File.Create(path))
            viaTagLib = EmbeddedLyrics.Read(file);

        Assert.Equal(viaTagLib, EmbeddedLyrics.ReadFile(path));
    }
}
