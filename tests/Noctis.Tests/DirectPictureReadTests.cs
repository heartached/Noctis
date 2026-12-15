using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: an MP3's APIC frames and an M4A's covr pictures are read straight from the file, like a
/// FLAC's PICTURE blocks, instead of through TagLib#'s copies (54 MB and 31 MB allocated per read
/// of a 7.7 MB picture). For every shape the picture chosen, its bytes and the rest of the track
/// must be what TagLib# alone gives (<see cref="MetadataService.DirectPictureReads"/> off), and
/// anything unusual must still read (the usual way).
/// </summary>
[Collection("CoverCacheEncoder global")]
public class DirectPictureReadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "direct-pictures-" + Guid.NewGuid().ToString("N"));

    public DirectPictureReadTests()
    {
        Directory.CreateDirectory(_dir);
        MetadataService.UseEmbeddedArtwork = true;
    }

    public void Dispose()
    {
        MetadataService.DirectPictureReads = true;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Bytes(int length, int seed)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    // ── The reference: TagLib# alone ──

    private sealed record Read(Track? Track, byte[]? Art, byte[]? Embedded, byte[]? AlbumArt, string? Fingerprint, byte[]? Pooled);

    private static Read ReadAll(string path)
    {
        var md = new MetadataService();
        IMetadataService scan = md;
        var track = md.ReadTrackMetadata(path, out var art);
        var info = new FileInfo(path);
        var entry = new ScanEntry(path, info.Name, info.Length, info.LastWriteTimeUtc, path, () => File.OpenRead(path));
        scan.ReadTrackMetadata(entry, _ => false, ArrayPool<byte>.Shared, out _, out var fingerprint);
        using var pooled = scan.ExtractAlbumArt(path, new PictureBufferPool(64L * 1024 * 1024));
        return new Read(track, art, md.ExtractEmbeddedArt(path), md.ExtractAlbumArt(path), fingerprint, pooled?.Memory.ToArray());
    }

    /// <summary>Reads <paramref name="path"/> both ways and checks they agree; returns the picture.</summary>
    private static byte[]? AssertSameAsTagLib(string path)
    {
        MetadataService.DirectPictureReads = false;
        var expected = ReadAll(path);
        MetadataService.DirectPictureReads = true;
        var actual = ReadAll(path);

        // Like with like: a broken frame can read differently with lazy pictures (the song read) than
        // without (the cover reads), and does so the same way with TagLib# alone.
        Assert.Equal(expected.Art, actual.Art);
        Assert.Equal(expected.Embedded, actual.Embedded);
        Assert.Equal(expected.AlbumArt, actual.AlbumArt);
        Assert.Equal(expected.AlbumArt, actual.Pooled);
        Assert.Equal(TrackArtwork.Fingerprint(expected.Art), actual.Fingerprint);
        Assert.Equal(expected.Fingerprint, actual.Fingerprint);
        Assert.Equal(expected.Track is null, actual.Track is null);
        if (expected.Track is { } e && actual.Track is { } a)
        {
            Assert.Equal(e.Title, a.Title);
            Assert.Equal(e.Artist, a.Artist);
            Assert.Equal(e.Album, a.Album);
            Assert.Equal(e.AlbumId, a.AlbumId);
            Assert.Equal(e.TrackNumber, a.TrackNumber);
            Assert.Equal(e.Genre, a.Genre);
            Assert.Equal(e.Duration, a.Duration);
            Assert.Equal(e.Bitrate, a.Bitrate);
            Assert.Equal(e.SampleRate, a.SampleRate);
            Assert.Equal(e.BitsPerSample, a.BitsPerSample);
            Assert.Equal(e.Codec, a.Codec);
            Assert.Equal(e.Lyrics, a.Lyrics);
        }
        return actual.Art;
    }

    // ── MP3: ID3v2 tags built byte by byte ──

    private static byte[] Syncsafe(long v) => [(byte)((v >> 21) & 0x7F), (byte)((v >> 14) & 0x7F), (byte)((v >> 7) & 0x7F), (byte)(v & 0x7F)];

    private static byte[] Frame(int major, string id, byte[] content, byte formatFlags = 0)
    {
        var f = new List<byte>(Encoding.ASCII.GetBytes(id));
        if (major == 2)
        {
            f.AddRange([(byte)(content.Length >> 16), (byte)(content.Length >> 8), (byte)content.Length]);
        }
        else
        {
            var size = new byte[4];
            if (major == 3) BinaryPrimitives.WriteInt32BigEndian(size, content.Length);
            else size = Syncsafe(content.Length);
            f.AddRange(size);
            f.AddRange([0, formatFlags]);
        }
        f.AddRange(content);
        return f.ToArray();
    }

    private static byte[] Text(string s) => [0, .. Encoding.Latin1.GetBytes(s)];

    /// <summary>An APIC (or v2.2 PIC) frame's content.</summary>
    private static byte[] Apic(int major, byte encoding, PictureType type, string description, byte[] data, string mime = "image/png")
    {
        var c = new List<byte> { encoding };
        if (major == 2) c.AddRange(Encoding.ASCII.GetBytes(mime.EndsWith("png") ? "PNG" : "JPG"));
        else { c.AddRange(Encoding.Latin1.GetBytes(mime)); c.Add(0); }
        c.Add((byte)type);
        switch (encoding)
        {
            case 1: c.AddRange([0xFF, 0xFE]); c.AddRange(Encoding.Unicode.GetBytes(description)); c.AddRange([0, 0]); break;
            case 2: c.AddRange(Encoding.BigEndianUnicode.GetBytes(description)); c.AddRange([0, 0]); break;
            case 3: c.AddRange(Encoding.UTF8.GetBytes(description)); c.Add(0); break;
            default: c.AddRange(Encoding.Latin1.GetBytes(description)); c.Add(0); break;
        }
        c.AddRange(data);
        return c.ToArray();
    }

    private enum PictureType : byte { Other = 0, FrontCover = 3, BackCover = 4, Artist = 8 }

    private string Mp3(string name, int major, byte flags, byte[]? extendedHeader, params byte[][] frames)
    {
        var body = new List<byte>();
        if (extendedHeader != null) body.AddRange(extendedHeader);
        foreach (var f in frames) body.AddRange(f);
        body.AddRange(new byte[64]);   // padding
        var tag = new List<byte>(Encoding.ASCII.GetBytes("ID3")) { (byte)major, 0, flags };
        tag.AddRange(Syncsafe(body.Count));
        tag.AddRange(body);
        // MPEG-1 Layer III frames, 128 kbit/s, 44.1 kHz.
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        for (var i = 0; i < 60; i++) tag.AddRange(frame);
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, tag.ToArray());
        return path;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Mp3_SeveralPictures_TheFrontCoverWins_SameAsTagLib(int major)
    {
        var other = Bytes(300_000, 1);
        var front = Bytes(200_000, 2);
        var largerFront = Bytes(250_000, 3);
        var path = Mp3($"v{major}.mp3", major, 0, null,
            Frame(major, "TIT2", Text("Title")),
            Frame(major, "APIC", Apic(major, 0, PictureType.Other, "big other", other)),
            Frame(major, "TALB", Text("Album")),
            Frame(major, "APIC", Apic(major, 1, PictureType.FrontCover, "odd", front)),        // UTF-16, odd description
            Frame(major, "APIC", Apic(major, 3, PictureType.FrontCover, "", largerFront)),     // UTF-8, empty description
            Frame(major, "TPE1", Text("Artist")));
        Assert.Equal(largerFront, AssertSameAsTagLib(path));
    }

    [Fact]
    public void Mp3_NoFrontCover_TheLargestPictureWins_AndUtf16BigEndianDescriptions()
    {
        var small = Bytes(120_000, 4);
        var large = Bytes(160_000, 5);
        var path = Mp3("be.mp3", 3, 0, null,
            Frame(3, "APIC", Apic(3, 2, PictureType.Artist, "artist", small)),
            Frame(3, "APIC", Apic(3, 2, PictureType.BackCover, "back", large)),
            Frame(3, "TIT2", Text("After the pictures")));
        Assert.Equal(large, AssertSameAsTagLib(path));
    }

    [Fact]
    public void Mp3_Id3v22_PicFrame()
    {
        var picture = Bytes(150_000, 6);
        var path = Mp3("v2.mp3", 2, 0, null,
            Frame(2, "TT2", Text("Old Tag")),
            Frame(2, "PIC", Apic(2, 0, PictureType.FrontCover, "cover", picture)));
        Assert.Equal(picture, AssertSameAsTagLib(path));
    }

    [Fact]
    public void Mp3_Id3v24_DataLengthIndicator_AndAnExtendedHeader()
    {
        var picture = Bytes(140_000, 7);
        var content = Apic(4, 0, PictureType.FrontCover, "dli", picture);
        var path = Mp3("dli.mp3", 4, 0x40, [.. Syncsafe(6), 1, 0],
            Frame(4, "TIT2", Text("Indicated")),
            Frame(4, "APIC", [.. Syncsafe(content.Length), .. content], formatFlags: 0x01));
        Assert.Equal(picture, AssertSameAsTagLib(path));

        var v3 = Mp3("ext3.mp3", 3, 0x40, [0, 0, 0, 6, 0, 0, 0, 0, 0, 0],
            Frame(3, "TIT2", Text("Extended")),
            Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", picture)));
        Assert.Equal(picture, AssertSameAsTagLib(v3));
    }

    [Fact]
    public void Mp3_UnusualTags_AreReadTheUsualWay_AndNeverFailTheRead()
    {
        var picture = Bytes(100_000, 8);
        // An unsynchronised tag (no 0xFF in it, so its bytes read the same either way).
        var clean = picture.Select(b => (byte)(b & 0x7F)).ToArray();
        AssertSameAsTagLib(Mp3("unsync.mp3", 3, 0x80, null,
            Frame(3, "TIT2", Text("Unsync")), Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", clean))));
        // A compressed picture frame (flag set, bytes not really compressed: TagLib# decides).
        AssertSameAsTagLib(Mp3("compressed.mp3", 3, 0, null,
            Frame(3, "TIT2", Text("Compressed")), Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", picture), formatFlags: 0x80)));
        // A picture frame claiming more bytes than the tag holds.
        var broken = Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", picture));
        broken[4] = 0x7F;
        AssertSameAsTagLib(Mp3("broken.mp3", 3, 0, null, Frame(3, "TIT2", Text("Broken")), broken));
        // No terminator after the description.
        AssertSameAsTagLib(Mp3("noterm.mp3", 3, 0, null,
            Frame(3, "TIT2", Text("No terminator")), Frame(3, "APIC", [0, .. Encoding.Latin1.GetBytes("image/png"), 0, 3, 65, 66, 67])));
        // A GEOB object next to the picture: TagLib# counts it among the pictures.
        AssertSameAsTagLib(Mp3("geob.mp3", 3, 0, null,
            Frame(3, "GEOB", [0, .. Encoding.Latin1.GetBytes("application/x-test"), 0, (byte)'f', 0, (byte)'d', 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20]),
            Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", picture))));
        // No picture at all.
        Assert.Null(AssertSameAsTagLib(Mp3("bare.mp3", 3, 0, null, Frame(3, "TIT2", Text("Bare")))));
    }

    // ── M4A: covers written by TagLib#, then reshaped ──

    private string M4a(string name, params (byte[] Data, string Mime)[] covers)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "alac_96k_tiny.m4a"), path);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = "M4A";
        f.Tag.Album = "Covers";
        f.Tag.Pictures = covers.Select(c => (TagLib.IPicture)new TagLib.Picture(new TagLib.ByteVector(c.Data)) { MimeType = c.Mime, Type = TagLib.PictureType.FrontCover }).ToArray();
        TestTagFiles.Save(f);
        return path;
    }

    [Fact]
    public void M4a_PngCoverWinsOverALargerJpeg_SameAsTagLib()
    {
        // TagLib# types a covr picture from its bytes: PNG, GIF, BMP and a JPEG ending in FF D9 are
        // front covers, anything else "not a picture".
        static byte[] Png(int n, int seed) { var b = Bytes(n, seed); b[0] = 0x89; b[1] = (byte)'P'; b[2] = (byte)'N'; b[3] = (byte)'G'; return b; }
        static byte[] Jpeg(int n, int seed, bool ended) { var b = Bytes(n, seed); b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[^2] = 0xFF; b[^1] = ended ? (byte)0xD9 : (byte)0; return b; }
        var unendedJpeg = Jpeg(300_000, 9, ended: false);
        var png = Png(200_000, 10);
        var largerPng = Png(220_000, 11);
        Assert.Equal(largerPng, AssertSameAsTagLib(M4a("mixed.m4a", (unendedJpeg, "image/jpeg"), (png, "image/png"), (largerPng, "image/png"))));
        var jpeg = Jpeg(250_000, 12, ended: true);
        Assert.Equal(jpeg, AssertSameAsTagLib(M4a("jpeg-front.m4a", (Png(100_000, 13), "image/png"), (jpeg, "image/jpeg"), (unendedJpeg, "image/jpeg"))));
        var noise = Bytes(150_000, 14);
        Assert.Equal(unendedJpeg, AssertSameAsTagLib(M4a("unknown.m4a", (noise, "image/png"), (unendedJpeg, "image/jpeg"))));
        Assert.Null(AssertSameAsTagLib(M4a("bare.m4a")));
    }

    [Fact]
    public void M4a_ACovrAtomWithA64BitSize()
    {
        var png = Bytes(180_000, 13); png[0] = 0x89; png[1] = (byte)'P';
        var path = M4a("large.m4a", (png, "image/png"));
        File.WriteAllBytes(path, WithLargeSize(File.ReadAllBytes(path), "moov", "udta", "meta", "ilst", "covr"));
        Assert.Equal(png, AssertSameAsTagLib(path));
    }

    /// <summary><paramref name="file"/> with the last atom of <paramref name="path"/> written with a 64-bit
    /// size, its parents' sizes grown by the 8 bytes that takes.</summary>
    private static byte[] WithLargeSize(byte[] file, params string[] path)
    {
        var parents = new List<int>();
        int start = 0, end = file.Length, at = -1;
        for (var depth = 0; depth < path.Length; depth++)
        {
            var pos = start;
            at = -1;
            while (pos + 8 <= end)
            {
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
                if (Encoding.ASCII.GetString(file, pos + 4, 4) == path[depth]) { at = pos; break; }
                pos += size;
            }
            Assert.True(at >= 0, $"no {path[depth]}");
            var atomSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at));
            start = at + 8 + (path[depth] == "meta" ? 4 : 0);
            end = at + atomSize;
            if (depth < path.Length - 1) parents.Add(at);
        }
        var oldSize = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at));
        var result = new List<byte>(file.AsSpan(0, at).ToArray());
        result.AddRange([0, 0, 0, 1]);
        result.AddRange(file.AsSpan(at + 4, 4).ToArray());
        var large = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(large, oldSize + 8UL);
        result.AddRange(large);
        result.AddRange(file.AsSpan(at + 8).ToArray());
        var bytes = result.ToArray();
        foreach (var p in parents)
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(p), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(p)) + 8);
        return bytes;
    }

    // ── Allocations ──

    [Fact]
    public void ReadingAnMp3OrM4aSong_AllocatesAboutOneCopyOfItsPicture()
    {
        const int size = 4 * 1024 * 1024;
        var picture = Bytes(size, 14);
        picture[0] = 0x89; picture[1] = (byte)'P';
        var mp3 = Mp3("alloc.mp3", 3, 0, null, Frame(3, "TIT2", Text("Alloc")), Frame(3, "APIC", Apic(3, 0, PictureType.FrontCover, "", picture)));
        var m4a = M4a("alloc.m4a", (picture, "image/png"));
        var md = new MetadataService();
        IMetadataService scan = md;
        var pool = new PictureBufferPool(64L * 1024 * 1024);

        long Allocated(Action read)
        {
            read();
            var before = GC.GetAllocatedBytesForCurrentThread();
            read();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var bareMp3 = Mp3("alloc-bare.mp3", 3, 0, null, Frame(3, "TIT2", Text("Alloc")));
        var bareM4a = M4a("alloc-bare.m4a");
        foreach (var (path, bare) in new[] { (mp3, bareMp3), (m4a, bareM4a) })
        {
            (long Read, long Cover, long Hashed, long Pooled) Costs(string p)
            {
                var info = new FileInfo(p);
                var entry = new ScanEntry(p, info.Name, info.Length, info.LastWriteTimeUtc, p, () => File.OpenRead(p));
                return (Allocated(() => md.ReadTrackMetadata(p, out _)),
                        Allocated(() => md.ExtractAlbumArt(p)),
                        Allocated(() => scan.ReadTrackMetadata(entry, _ => false, pool, out _, out _)),
                        Allocated(() => { using var x = scan.ExtractAlbumArt(p, pool); }));
            }
            // Above what reading the same file without its picture costs (TagLib#'s own parse of the
            // M4A's sample tables is about 1 MB). Before: 54 MB (MP3) and 31 MB (M4A) for a 7.7 MB picture.
            var with = Costs(path);
            var without = Costs(bare);
            var line = $"{Path.GetExtension(path)}: with {with}, without {without}";
            Assert.True(with.Read - without.Read <= size * 3 / 2 && with.Cover - without.Cover <= size * 3 / 2, line);
            Assert.True(with.Hashed - without.Hashed <= size / 4 && with.Pooled - without.Pooled <= size / 4, line);
        }
    }
}
