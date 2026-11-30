using System.Buffers.Binary;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-29: three readers copied an iTunes file's whole moov, cover included, at every track start
/// (gapless trims, chapters, ReplayGain through TagLib): about 30-50 MB of large objects per
/// track change on the owner's ALAC files. <see cref="Mp4Moov"/> reads the moov into a pooled
/// buffer and leaves the cover out. Every other byte must be the file's, at the same offset, or
/// the gapless patches would land in the wrong place.
/// </summary>
public class Mp4MoovTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public Mp4MoovTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", name);

    /// <summary>The plain read the readers used to do: the whole first top-level moov box.</summary>
    private static (byte[] Box, long Offset)? RawMoov(Stream stream)
    {
        long pos = 0, len = stream.Length;
        var hdr = new byte[16];
        while (pos + 8 <= len)
        {
            stream.Position = pos;
            if (stream.ReadAtLeast(hdr, 16, throwOnEndOfStream: false) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            if (size == 1) size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8));
            else if (size == 0) size = len - pos;
            if (size < 8 || pos + size > len) return null;
            if (hdr.AsSpan(4, 4).SequenceEqual("moov"u8))
            {
                var box = new byte[size];
                stream.Position = pos;
                stream.ReadExactly(box);
                return (box, pos);
            }
            pos += size;
        }
        return null;
    }

    /// <summary>A copy of a fixture with a cover of <paramref name="coverBytes"/> and ReplayGain atoms.</summary>
    private string TaggedCopy(string fixture, int coverBytes, bool lowerCaseNames = false, bool itunNormOnly = false)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + Path.GetExtension(fixture));
        File.Copy(fixture, path);
        using (var f = TagLib.File.Create(path))
        {
            var apple = (TagLib.Mpeg4.AppleTag)f.GetTag(TagLib.TagTypes.Apple, true);
            if (itunNormOnly)
            {
                apple.SetDashBox("com.apple.iTunes", "iTunNORM",
                    " 000007D0 00000708 00001388 00001194 00024CA8 00024CA8 00007FFF 00007FFF 00024CA8 00024CA8");
            }
            else
            {
                string N(string n) => lowerCaseNames ? n.ToLowerInvariant() : n;
                apple.SetDashBox("com.apple.iTunes", N("REPLAYGAIN_TRACK_GAIN"), "-7.84 dB");
                apple.SetDashBox("com.apple.iTunes", N("REPLAYGAIN_TRACK_PEAK"), "0.988123");
                apple.SetDashBox("com.apple.iTunes", N("REPLAYGAIN_ALBUM_GAIN"), "-6.10 dB");
            }
            if (coverBytes > 0)
            {
                var png = new byte[coverBytes];
                new Random(7).NextBytes(png);
                f.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(png)) { MimeType = "image/png" }];
            }
            f.Save();
        }
        return path;
    }

    /// <summary>The bytes outside the left-out cover are the file's, at the same offsets; the
    /// cover bytes are zeros and counted.</summary>
    private static void AssertSameAsRawExceptCover(string path, long expectedSkipAtLeast)
    {
        using var stream = File.OpenRead(path);
        var raw = RawMoov(stream);
        Assert.NotNull(raw);
        using var moov = Mp4Moov.Read(stream, 64L << 20);
        Assert.NotNull(moov);
        Assert.Equal(raw.Value.Offset, moov.FileOffset);
        Assert.Equal(raw.Value.Box.Length, moov.Length);
        var differing = 0L;
        var box = moov.Box;
        for (var i = 0; i < box.Length; i++)
        {
            if (box[i] == raw.Value.Box[i]) continue;
            Assert.Equal(0, box[i]); // only left-out (zeroed) bytes may differ
            differing++;
        }
        Assert.True(differing <= moov.SkippedBytes);
        Assert.True(moov.SkippedBytes >= expectedSkipAtLeast, $"skipped {moov.SkippedBytes}");
    }

    [Theory]
    [InlineData("Silence/silence.m4a")]
    [InlineData("aac_chapters_tiny.m4b")]
    [InlineData("alac_96k_tiny.m4a")]
    public void Fixtures_ReadByteForByte(string fixture) => AssertSameAsRawExceptCover(Fixture(fixture), 0);

    [Fact]
    public void AFiveMegabyteCover_IsLeftOut_AndNothingElse()
    {
        var path = TaggedCopy(Fixture("Silence/silence.m4a"), 5 << 20);
        AssertSameAsRawExceptCover(path, 5 << 20);
    }

    [Fact]
    public void GaplessTrims_AreIdenticalToTheWholeMoovParse()
    {
        // The AAC fixture with a cover added: the trims and every patch (offset and bytes) the
        // pooled read gives must be what the whole-box parse gives.
        var path = TaggedCopy(Fixture("aac_chapters_tiny.m4b"), 3 << 20);
        using var stream = File.OpenRead(path);
        var raw = RawMoov(stream)!.Value;
        var oldOk = ContainerGaplessInfo.TryParseMoov(raw.Box, raw.Offset, out var expected);
        var newOk = ContainerGaplessInfo.TryParseMp4(stream, out var actual);
        Assert.Equal(oldOk, newOk);
        if (!oldOk) return;
        Assert.Equal(expected!.Kind, actual!.Kind);
        Assert.Equal(expected.Timescale, actual.Timescale);
        Assert.Equal(expected.LeadSamples, actual.LeadSamples);
        Assert.Equal(expected.TailSamples, actual.TailSamples);
        Assert.Equal(expected.Patches.Count, actual.Patches.Count);
        for (var i = 0; i < expected.Patches.Count; i++)
        {
            Assert.Equal(expected.Patches[i].Offset, actual.Patches[i].Offset);
            Assert.Equal(expected.Patches[i].Bytes, actual.Patches[i].Bytes);
        }
    }

    [Fact]
    public void Chapters_AreReadWithACoverInTheFile()
    {
        var path = TaggedCopy(Fixture("aac_chapters_tiny.m4b"), 3 << 20);
        var withCover = Mp4ChapterReader.Read(path);
        var original = Mp4ChapterReader.Read(Fixture("aac_chapters_tiny.m4b"));
        Assert.NotEmpty(original);
        Assert.Equal(original, withCover);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]  // foobar2000 writes the names lower-case; TagLib matches them ignoring case
    [InlineData(false, true)]  // Sound Check only
    public void ReplayGain_MatchesTheTagLibRead(bool lowerCaseNames, bool itunNormOnly)
    {
        var path = TaggedCopy(Fixture("Silence/silence.m4a"), 2 << 20, lowerCaseNames, itunNormOnly);
        ReplayGainValues expected;
        using (var f = TagLib.File.Create(path, TagLib.ReadStyle.None | TagLib.ReadStyle.PictureLazy))
            expected = ReplayGainTags.Read(f);
        using var stream = File.OpenRead(path);
        Assert.True(ReplayGainTags.TryReadMp4(stream, out var actual));
        Assert.Equal(expected, actual);
        Assert.NotNull(actual.TrackGainDb);
        Assert.Equal(expected, ReplayGainTags.ReadFile(path));
        Assert.Equal((expected.TrackGainDb, expected.AlbumGainDb), VlcAudioPlayer.ReadReplayGainTags(path));
    }

    [Fact]
    public void ReplayGainRead_DoesNotMaterialiseTheCover()
    {
        var path = TaggedCopy(Fixture("Silence/silence.m4a"), 8 << 20);
        VlcAudioPlayer.ReadReplayGainTags(path); // warm up: JIT, the spare buffer's first rental
        // The least of a few reads: test classes run in parallel, and another class's MP4 read
        // can hold the spare buffers at the moment one of these reads asks for one.
        var allocated = long.MaxValue;
        (double? track, double? album) rg = default;
        for (var i = 0; i < 5; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            rg = VlcAudioPlayer.ReadReplayGainTags(path);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(-7.84, rg.track);
        // The cover alone is 8 MB; TagLib's read allocated more than that per call.
        Assert.True(allocated < 256 * 1024, $"allocated {allocated} bytes");
    }

    [Fact]
    public async Task TheSpareBuffer_IsReused_AcrossThreads()
    {
        // The readers run on whichever pool thread is free; ArrayPool.Shared kept arrays this
        // large in the returning thread's slot, so another thread's rental missed.
        Mp4Moov.ReleaseSpare();
        var first = Mp4Moov.RentBuffer(7_500_000);
        Mp4Moov.ReturnBuffer(first);
        var second = await Task.Run(() => Mp4Moov.RentBuffer(7_000_000));
        Assert.Same(first, second);
        Mp4Moov.ReturnBuffer(second);
        Mp4Moov.ReleaseSpare();
        Assert.Equal(0, Mp4Moov.SpareBytes);
    }

    /// <summary>
    /// Real files, read only: set NOCTIS_MP4_CORPUS to folders (";"-separated, searched recursively) to compare
    /// the pooled read with the whole-box read on every MP4 in it: same bytes outside the cover,
    /// same gapless trims and patches, same ReplayGain as TagLib.
    /// </summary>
    [Fact]
    public void Corpus_MatchesTheWholeMoovRead()
    {
        var roots = (Environment.GetEnvironmentVariable("NOCTIS_MP4_CORPUS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Directory.Exists).ToList();
        if (roots.Count == 0)
            Assert.Skip("NOCTIS_MP4_CORPUS not set");
        var files = roots.SelectMany(root => Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            .Where(p => Path.GetExtension(p).ToLowerInvariant() is ".m4a" or ".m4b" or ".mp4").ToList();
        int compared = 0, withGapless = 0, withRg = 0;
        long skipped = 0;
        foreach (var path in files)
        {
            AssertSameAsRawExceptCover(path, 0);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var raw = RawMoov(stream)!.Value;
            var oldOk = ContainerGaplessInfo.TryParseMoov(raw.Box, raw.Offset, out var expected);
            Assert.Equal(oldOk, ContainerGaplessInfo.TryParseMp4(stream, out var actual));
            if (oldOk)
            {
                withGapless++;
                Assert.Equal(expected!.LeadSamples, actual!.LeadSamples);
                Assert.Equal(expected.TailSamples, actual.TailSamples);
                Assert.Equal(expected.Patches.Select(p => (p.Offset, Convert.ToHexString(p.Bytes))),
                    actual.Patches.Select(p => (p.Offset, Convert.ToHexString(p.Bytes))));
            }
            using (var moov = Mp4Moov.Read(stream, 64L << 20)) skipped += moov?.SkippedBytes ?? 0;
            ReplayGainValues tagLib;
            try
            {
                using var f = TagLib.File.Create(path, TagLib.ReadStyle.None | TagLib.ReadStyle.PictureLazy);
                tagLib = ReplayGainTags.Read(f);
            }
            catch (TagLib.CorruptFileException) { continue; }
            Assert.True(ReplayGainTags.TryReadMp4(stream, out var light));
            Assert.Equal(tagLib, light);
            if (light.TrackGainDb != null) withRg++;
            compared++;
        }
        TestContext.Current.SendDiagnosticMessage(
            $"corpus: {compared} files, {withGapless} with gapless trims, {withRg} with ReplayGain, {skipped / 1048576} MB of covers left out");
        Assert.True(compared > 0);
    }
}
