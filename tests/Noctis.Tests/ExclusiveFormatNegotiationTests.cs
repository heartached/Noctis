using Noctis.Services;
using Xunit;
using F = Noctis.Services.WasapiGainOutput.ExclusiveSampleFormat;

namespace Noctis.Tests;

/// <summary>
/// Exclusive Mode format negotiation (lead task 11-29). NAudio's WasapiOut.Init opened the
/// device's closest format behind a hidden DMO resampler when the requested one was not
/// supported, so a 44.1 kHz source on a 48 kHz-only HDMI endpoint ran resampled under a
/// "44.1 kHz / 24-bit" status. The sink now only opens what the driver takes as is.
/// </summary>
public class ExclusiveFormatNegotiationTests
{
    // The "25G2S (NVIDIA HDA)" endpoint as probed: 48 kHz only, 16-bit and packed 24-bit.
    private static bool HdmiProbe(int rate, F format) => rate == 48000 && format is F.Int16 or F.Int24Packed;

    [Fact]
    public void SupportedSourceRate_OpensAtItsOwnRate()
    {
        var first = WasapiGainOutput.ExclusiveFormatCandidates(48000, 2, HdmiProbe).First();
        Assert.Equal(new WasapiGainOutput.ExclusiveFormatChoice(48000, F.Int16), first);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(96000)]
    [InlineData(88200)]
    public void UnsupportedSourceRate_GoesToARateTheDeviceTakes_NeverToAHiddenResampler(int source)
    {
        var all = WasapiGainOutput.ExclusiveFormatCandidates(source, 2, HdmiProbe).ToList();
        Assert.NotEmpty(all);
        Assert.All(all, c => Assert.True(HdmiProbe(c.Rate, c.Format), $"{c} is not a supported format"));
        Assert.Equal(new WasapiGainOutput.ExclusiveFormatChoice(48000, F.Int16), all[0]);
    }

    [Fact]
    public void PackedTwentyFour_ComesAfterSixteenBit()
    {
        // Packed 24-bit sped up and skipped on the HDMI endpoint (4800-frame buffers played in
        // 75 ms); 16-bit is bit-exact for LibVLC's 16-bit output anyway.
        var order = WasapiGainOutput.ExclusiveFormatCandidates(48000, 2, (r, _) => r == 48000).Select(c => c.Format).ToList();
        Assert.Equal(new[] { F.Int24In32, F.Int16, F.Int24Packed, F.Float32 }, order);
    }

    [Fact]
    public void SameFamilyMultiples_ArePreferredOverTheOtherFamily()
    {
        var rates = WasapiGainOutput.ExclusiveFormatCandidates(44100, 2, (_, f) => f == F.Int16).Select(c => c.Rate).ToList();
        Assert.Equal(new[] { 44100, 88200, 176400, 48000, 96000, 192000 }, rates);
    }

    [Fact]
    public void DeviceThatTakesNothing_YieldsNoCandidate()
    {
        Assert.Empty(WasapiGainOutput.ExclusiveFormatCandidates(44100, 2, (_, _) => false));
    }

    [Fact]
    public void TwentyFourInThirtyTwo_SaysTwentyFourValidBits()
    {
        var wf = WasapiGainOutput.ExclusiveWaveFormat(48000, 2, F.Int24In32, 0x3);
        var ext = Assert.IsType<WasapiGainOutput.ExtensibleFormat>(wf);
        Assert.Equal(32, ext.BitsPerSample);
        Assert.Equal(24, ext.ValidBitsPerSample);
        Assert.Equal(8, ext.BlockAlign);
        Assert.Equal(48000 * 8, ext.AverageBytesPerSecond);
    }

    [Theory]
    [InlineData((int)F.Int16)]
    [InlineData((int)F.Int24Packed)]
    [InlineData((int)F.Int24In32)]
    public void UnityGain_EverySixteenBitSampleComesOutAsItself(int formatValue)
    {
        var format = (F)formatValue;
        // The render chain's floats are LibVLC's S16 / 32768.
        var values = new short[] { short.MinValue, -12345, -1, 0, 1, 12345, short.MaxValue };
        var src = values.Select(v => v / 32768f).ToArray();
        var bytesPer = format == F.Int16 ? 2 : format == F.Int24Packed ? 3 : 4;
        var dst = new byte[src.Length * bytesPer];
        WasapiGainOutput.ExclusivePcmProvider.Convert(src, dst, format);
        for (var i = 0; i < values.Length; i++)
        {
            int got = format switch
            {
                F.Int16 => BitConverter.ToInt16(dst, i * 2),
                F.Int24Packed => (dst[i * 3] | dst[i * 3 + 1] << 8 | (sbyte)dst[i * 3 + 2] << 16) >> 8,
                _ => BitConverter.ToInt32(dst, i * 4) >> 16,
            };
            Assert.Equal(values[i], got);
        }
    }

    /// <summary>Why the converters were replaced: NAudio's scaled by 32767 and truncated.</summary>
    [Fact]
    public void NAudioSixteenBitConverter_MovedSamplesByOneLsb()
    {
        var values = new short[] { -12345, 12345, short.MaxValue };
        var src = new FloatSource(values.Select(v => v / 32768f).ToArray());
        var conv = new NAudio.Wave.SampleProviders.SampleToWaveProvider16(src);
        var dst = new byte[values.Length * 2];
        conv.Read(dst, 0, dst.Length);
        var got = Enumerable.Range(0, values.Length).Select(i => (int)BitConverter.ToInt16(dst, i * 2)).ToArray();
        Assert.Equal(new[] { -12344, 12344, 32766 }, got);
    }

    private sealed class FloatSource(float[] data) : NAudio.Wave.ISampleProvider
    {
        private int _pos;
        public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
    }
}
