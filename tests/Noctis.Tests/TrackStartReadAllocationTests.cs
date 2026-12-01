using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270 follow-up: two reads at every track start put large objects on the heap
/// (allocation trace 11-30, 20 song changes): the ALAC frame-length probe read the whole moov,
/// cover included (29.8 MB), and the file warmer allocated a fresh 1 MB read buffer per song
/// (20 MB). The probe now reads the moov without its cover (Mp4Moov, as the gapless and
/// ReplayGain reads do) and finds the same frame length; the warmer reuses one pooled buffer.
/// </summary>
public class TrackStartReadAllocationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-trackstart").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Box(string type, byte[] body)
    {
        var b = new byte[8 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
        System.Text.Encoding.Latin1.GetBytes(type).CopyTo(b, 4);
        body.CopyTo(b, 8);
        return b;
    }

    /// <summary>An ALAC MP4 skeleton (frame length 4096) with an iTunes cover of <paramref name="coverBytes"/>.</summary>
    private static byte[] AlacWithCover(int coverBytes)
    {
        var cookie = new byte[28];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(4), 4096);
        var entry = Box("alac", new byte[28].Concat(Box("alac", cookie)).ToArray());
        var data = Box("data", new byte[8 + coverBytes]); // type/locale, then the picture
        var ilst = Box("ilst", Box("covr", data));
        var meta = Box("meta", new byte[4].Concat(Box("hdlr", new byte[25])).Concat(ilst).ToArray());
        var moov = Box("moov", Box("trak", entry).Concat(Box("udta", meta)).ToArray());
        return Box("ftyp", new byte[8]).Concat(moov).Concat(Box("mdat", new byte[64])).ToArray();
    }

    [Fact]
    public void AlacFrameLength_IsFoundWithoutReadingTheCover()
    {
        const int cover = 12 * 1024 * 1024;
        var path = Path.Combine(_dir, "a.m4a");
        File.WriteAllBytes(path, AlacWithCover(cover));
        using (var warm = File.OpenRead(path)) VlcAudioPlayer.Mp4AlacFrameLength(warm);

        using var fs = File.OpenRead(path);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var frames = VlcAudioPlayer.Mp4AlacFrameLength(fs);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(4096, frames);
        Assert.True(allocated < cover / 4, $"the probe allocated {allocated / 1048576.0:F1} MB");
    }

    [Fact]
    public async Task TheWarmer_ReusesItsReadBuffer()
    {
        var files = Enumerable.Range(0, 6).Select(i =>
        {
            var p = Path.Combine(_dir, $"w{i}.flac");
            File.WriteAllBytes(p, new byte[3 * 1024 * 1024]);
            return p;
        }).ToArray();
        using var warmer = new PlaybackFileWarmer(startDelayMs: 0);
        warmer.Warm(files[0]);
        await warmer.Current.WaitAsync(TimeSpan.FromSeconds(10));

        var before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (var f in files.Skip(1))
        {
            warmer.Warm(f);
            await warmer.Current.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3 * 1024 * 1024, warmer.BytesRead);
        }
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        // Five songs: a fresh 1 MB buffer each was 5 MB.
        Assert.True(allocated < 2 * 1024 * 1024, $"warming five songs allocated {allocated / 1048576.0:F1} MB");
    }
}
