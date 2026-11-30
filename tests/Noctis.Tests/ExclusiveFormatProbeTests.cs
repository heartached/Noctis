using System.Diagnostics;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Exclusive sink on a REAL endpoint, without LibVLC (lead task 11-29): what NAudio actually
/// opened for a requested rate, and how fast the sink consumes the PCM it is given. Explicit
/// only: NOCTIS_EXCL_DEVICE names a muted spare endpoint (checked); the sink's gain is 0.
/// </summary>
public class ExclusiveFormatProbeTests
{
    private readonly ITestOutputHelper _o;
    private readonly string? _out = Environment.GetEnvironmentVariable("NOCTIS_EOT_OUT");
    public ExclusiveFormatProbeTests(ITestOutputHelper o) => _o = o;

    private void W(string line)
    {
        _o.WriteLine(line);
        if (!string.IsNullOrEmpty(_out)) lock (typeof(ExclusiveFormatProbeTests)) File.AppendAllText(_out, line + Environment.NewLine);
    }

    private static string CheckedDevice()
    {
        var id = Environment.GetEnvironmentVariable("NOCTIS_EXCL_DEVICE");
        Assert.SkipWhen(string.IsNullOrEmpty(id), "set NOCTIS_EXCL_DEVICE (a muted spare endpoint)");
        Assert.SkipWhen(NullWavePlayer.SilentMode, "needs a real device");
        using var en = new MMDeviceEnumerator();
        var dev = en.GetDevice(id);
        var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        Assert.True(dev.State == DeviceState.Active, "endpoint not active");
        Assert.True(dev.ID != def.ID, "the endpoint is the Windows default device: refusing");
        Assert.True(dev.AudioEndpointVolume.Mute, "the endpoint is not muted: refusing");
        return id!;
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void Exclusive_NegotiatedFormat_AndConsumptionRate(int rate)
    {
        var id = CheckedDevice();
        var sink = WasapiGainOutput.TryCreateExclusive(rate, 2, id, out var reason);
        if (sink == null) { W($"{rate} Hz: no exclusive sink ({reason})"); return; }
        try
        {
            sink.SetGainTarget(0f);
            var t = typeof(WasapiGainOutput);
            var wout = (WasapiOut)t.GetField("_out", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
            var buffer = (BufferedWaveProvider)t.GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
            var wt = typeof(WasapiOut);
            var client = (AudioClient?)wt.GetField("audioClient", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wout);
            var dmo = wt.GetField("dmoResamplerNeeded", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wout);
            var of = wout.OutputWaveFormat;
            W($"{rate} Hz requested: sink reports {sink.SampleRate} Hz {sink.FormatLabel} ({sink.SampleFormat}) exclusive={sink.IsExclusive} rateConverted={sink.RateConverted}; " +
              $"NAudio opened {of.Encoding} {of.SampleRate} Hz {of.BitsPerSample}-bit {of.Channels}ch blockAlign={of.BlockAlign} ({of.GetType().Name}), dmoResampler={dmo}, " +
              $"bufferFrames={client?.BufferSize}, defaultPeriod={client?.DefaultDevicePeriod / 10000.0} ms, minPeriod={client?.MinimumDevicePeriod / 10000.0} ms");

            // Feed 6 s of PCM (at the rate the sink runs: the player pins LibVLC to it) as fast
            // as the sink takes it; sample the queue.
            var bytesPerSec = sink.SampleRate * 4;
            var chunk = new byte[bytesPerSec / 100];
            var fed = 0L;
            var sw = Stopwatch.StartNew();
            var feedUntil = 6L * bytesPerSec;
            var pulls = new List<(double Ms, long Bytes)>();
            var lastBuffered = 0; var lastFed = 0L;
            long firstConsumedMs = -1, consumedAt3s = -1;
            while (fed < feedUntil || buffer.BufferedBytes > 0)
            {
                if (fed < feedUntil && buffer.BufferLength - buffer.BufferedBytes >= chunk.Length)
                {
                    sink.Write(chunk, chunk.Length);
                    fed += chunk.Length;
                }
                var b = buffer.BufferedBytes;
                var consumed = (lastBuffered + (fed - lastFed)) - b;
                if (consumed > 0)
                {
                    pulls.Add((sw.Elapsed.TotalMilliseconds, consumed));
                    if (firstConsumedMs < 0) firstConsumedMs = (long)sw.Elapsed.TotalMilliseconds;
                }
                lastBuffered = b; lastFed = fed;
                if (sw.ElapsedMilliseconds > 20000) break;
                Thread.SpinWait(200);
            }
            var totalMs = sw.Elapsed.TotalMilliseconds;
            var steady = pulls.Where(p => p.Ms > 1500 && p.Ms < 4500).ToList();
            var steadyBytes = steady.Sum(p => p.Bytes);
            var steadySpan = steady.Count > 1 ? steady[^1].Ms - steady[0].Ms : double.NaN;
            var intervals = steady.Zip(steady.Skip(1), (a, c) => c.Ms - a.Ms).ToList();
            W($"{rate} Hz: fed {fed * 1000.0 / bytesPerSec:F0} ms of PCM, all consumed after {totalMs:F0} ms (first pull at {firstConsumedMs} ms); " +
              $"steady consumption {steadyBytes * 1000.0 / bytesPerSec / steadySpan:F3}x real time; pull size median {steady.Select(p => p.Bytes).OrderBy(x => x).ElementAtOrDefault(steady.Count / 2) * 1000.0 / bytesPerSec:F1} ms, " +
              $"pull interval median {intervals.OrderBy(x => x).ElementAtOrDefault(intervals.Count / 2):F1} ms");
        }
        finally
        {
            sink.Dispose();
        }
    }

    /// <summary>Which formats the endpoint says it takes exclusively, including the extensible
    /// forms the sink builds (also proves those marshal: the driver needs their sub-format).</summary>
    [Fact]
    public void Exclusive_SupportMatrix()
    {
        var id = CheckedDevice();
        using var en = new MMDeviceEnumerator();
        using var dev = en.GetDevice(id);
        var client = dev.AudioClient;
        foreach (var rate in new[] { 44100, 48000, 88200, 96000, 192000 })
        {
            var row = new List<string>();
            foreach (var f in Enum.GetValues<WasapiGainOutput.ExclusiveSampleFormat>())
            {
                var wf = WasapiGainOutput.ExclusiveWaveFormat(rate, 2, f, 0x3);
                bool ok; try { ok = client.IsFormatSupported(AudioClientShareMode.Exclusive, wf); } catch { ok = false; }
                row.Add($"{f}={(ok ? "yes" : "no")}");
            }
            bool ext16; try { ext16 = client.IsFormatSupported(AudioClientShareMode.Exclusive, new WasapiGainOutput.ExtensibleFormat(rate, 2, 16, 16, 0x3, false)); } catch { ext16 = false; }
            bool naExt16; try { naExt16 = client.IsFormatSupported(AudioClientShareMode.Exclusive, new WaveFormatExtensible(rate, 16, 2)); } catch { naExt16 = false; }
            W($"{rate} Hz: {string.Join(", ", row)}, Extensible16(ours)={(ext16 ? "yes" : "no")}, Extensible16(NAudio)={(naExt16 ? "yes" : "no")}");
        }
    }
}
