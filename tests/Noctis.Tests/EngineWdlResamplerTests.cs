using NAudio.Dsp;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-29: while a 96 kHz track played, the render thread allocated 0.7-1.2 MB/s of float[]:
/// NAudio's WdlResampler.ResamplePrepare calls Array.Resize on every call, and the length it
/// asks for changes from call to call. <see cref="EngineWdlResampler"/> is NAudio's class with an
/// input buffer that keeps its capacity. The engine's audio must not change by a single bit.
/// </summary>
public class EngineWdlResamplerTests
{
    private static float[] Signal(int frames, int channels, int seed)
    {
        var rnd = new Random(seed);
        var x = new float[frames * channels];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++)
                x[i * channels + c] = (float)(0.6 * Math.Sin(i * (0.013 + 0.007 * c)) + 0.3 * (rnd.NextDouble() * 2 - 1));
        return x;
    }

    // The engine's call pattern (GaplessRateStage via EngineResampler.Process): input-driven,
    // a varying number of frames per call, output grown on demand.
    private static float[] Run(Func<int, int, (Func<int, float[], int, int, float[], int> step, object r)> make,
        int inRate, int outRate, int channels, float[] input, int[] chunkPattern)
    {
        var (step, _) = make(inRate, outRate);
        var output = new List<float>();
        var outBuf = new float[1];
        var pos = 0;
        var k = 0;
        while (pos < input.Length / channels)
        {
            var frames = Math.Min(chunkPattern[k++ % chunkPattern.Length], input.Length / channels - pos);
            var chunk = new float[frames * channels];
            Array.Copy(input, pos * channels, chunk, 0, chunk.Length);
            var maxOut = (int)Math.Ceiling(frames * (double)outRate / inRate) + 1024;
            if (outBuf.Length < maxOut * channels) outBuf = new float[maxOut * channels];
            var made = step(frames, chunk, channels, maxOut, outBuf);
            output.AddRange(outBuf.AsSpan(0, made * channels).ToArray());
            pos += frames;
        }
        return output.ToArray();
    }

    private static (Func<int, float[], int, int, float[], int>, object) NAudioResampler(int inRate, int outRate)
    {
        var r = new WdlResampler();
        r.SetMode(true, 0, true, EngineResampler.SincSize(inRate, outRate), 32);
        r.SetFilterParms();
        r.SetFeedMode(true);
        r.SetRates(inRate, outRate);
        return ((frames, chunk, ch, maxOut, outBuf) =>
        {
            r.ResamplePrepare(frames, ch, out var inBuf, out var inOff);
            Array.Copy(chunk, 0, inBuf, inOff, frames * ch);
            return r.ResampleOut(outBuf, 0, frames, maxOut, ch);
        }, r);
    }

    private static (Func<int, float[], int, int, float[], int>, object) EngineResampler_(int inRate, int outRate)
    {
        var r = EngineResampler.Create(inRate, outRate);
        return ((frames, chunk, ch, maxOut, outBuf) =>
        {
            r.ResamplePrepare(frames, ch, out var inBuf, out var inOff);
            Array.Copy(chunk, 0, inBuf, inOff, frames * ch);
            return r.ResampleOut(outBuf, 0, frames, maxOut, ch);
        }, r);
    }

    [Theory]
    [InlineData(96000, 48000, 2)]
    [InlineData(44100, 48000, 2)]
    [InlineData(48000, 44100, 2)]
    [InlineData(88200, 48000, 2)]
    [InlineData(192000, 48000, 2)]
    [InlineData(44100, 48000, 1)]
    [InlineData(96000, 48000, 6)]
    public void Output_IsBitIdenticalToNAudio(int inRate, int outRate, int channels)
    {
        var input = Signal(inRate * 3, channels, inRate + channels); // 3 s
        int[] pattern = [441, 512, 960, 37, 1024, 480, 2048, 1, 733];
        var expected = Run(NAudioResampler, inRate, outRate, channels, input, pattern);
        var actual = Run(EngineResampler_, inRate, outRate, channels, input, pattern);
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            if (BitConverter.SingleToInt32Bits(expected[i]) != BitConverter.SingleToInt32Bits(actual[i]))
                Assert.Fail($"sample {i}: NAudio {expected[i]:R}, engine {actual[i]:R}");
    }

    [Fact]
    public void TheRateStage_At96k_DoesNotAllocatePerRead()
    {
        // The render thread's view: a GaplessRateStage over a 96 kHz segment read in 10 ms
        // periods at 48 kHz. After a warm-up second nothing may be allocated.
        var seg = new GaplessTrackSegment(96000, 2, source: null, capacitySeconds: 20);
        var pcm = Signal(96000 * 4, 2, 5).Select(v => (short)(v * 30000)).ToArray();
        Assert.True(seg.Write(pcm));
        var feed = new GaplessSegmentFeed(seg);
        var stage = new GaplessRateStage(feed, feed, 48000, 2);
        var buffer = new float[480 * 2];
        for (var i = 0; i < 100; i++) stage.Read(buffer, 0, buffer.Length); // 1 s warm-up
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++) stage.Read(buffer, 0, buffer.Length); // 2 s
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated == 0, $"allocated {allocated} bytes in 2 s of 96 kHz reads");
    }
}
