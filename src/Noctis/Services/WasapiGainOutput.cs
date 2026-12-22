using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Noctis.Services;

/// <summary>
/// Windows-only audio sink that delivers click-free, real-time volume.
///
/// Why this exists: both of LibVLC's gain paths (its float_mixer volume and the
/// Windows session volume via ISimpleAudioVolume) apply gain as a STEPPED block
/// multiply at audio-buffer boundaries — not interpolated per sample. A fast
/// slider drag therefore changes the gain faster than those steps can stay
/// inaudible, producing the crackle/zipper. Slowing the ramp removes the crackle
/// but makes the slider laggy. There is no value of "tick/step" that is both
/// instant and silent, because the artifact is the step discontinuity itself.
///
/// The fix is to apply volume as a PER-SAMPLE interpolated gain inside the audio
/// stream (the way Spotify/Apple Music do). LibVLC's only mechanism for that is
/// <c>SetAudioCallbacks</c>, which hands us the decoded PCM and disables LibVLC's
/// own output entirely — so we render the PCM ourselves via WASAPI and apply the
/// gain in the render path. EQ and ReplayGain are applied by LibVLC upstream of
/// the callback, so the PCM we receive already includes them; we apply only the
/// user's volume.
///
/// Two entry points:
///   - <see cref="TryCreate"/> — shared mode at the device mix rate. Used by the
///     experimental NOCTIS_WASAPI=1 volume path, and as the graceful fallback
///     when an exclusive open fails (device busy / format unsupported).
///   - <see cref="TryCreateExclusive"/> — WASAPI exclusive mode at the SOURCE
///     sample rate for bit-perfect output (Settings > Audio > Exclusive Mode).
///     Opens only a format the driver takes as is (24-in-32 → 16 → packed 24 → float32 at the
///     source rate, else at a rate the device takes, which LibVLC then converts to).
///
/// Input is S16N PCM: VLC 3.x's amem output delivers ONLY 16-bit native-endian
/// samples — the dynamic setup callback hard-rejects other formats (strcmp in
/// amem.c) and the fixed-format API's format string is ignored (the
/// "/* TODO: amem-format */" branch reads only the rate/channels vars). At
/// unity gain the int16→float→int16/24 path is bit-exact, so 16-bit sources
/// stay bit-perfect at the source rate; >16-bit content is truncated to
/// 16-bit upstream by VLC — a hard LibVLC 3.x limitation.
///
/// Both return null on non-Windows or device-init failure so the caller can
/// fall back to another output path.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WasapiGainOutput : IDisposable
{
    // AUDCLNT_E_DEVICE_IN_USE: another client holds the endpoint exclusively.
    private const int HrDeviceInUse = unchecked((int)0x8889000A);

    // Render format. Shared mode matches the target device's mix format (sample
    // rate) so WASAPI accepts it without a format-unsupported failure; exclusive
    // mode uses the source rate of the track being started. LibVLC is told this
    // exact rate/channels and downmixes/resamples to it if needed.
    public int SampleRate { get; }
    public int Channels { get; }
    public bool IsExclusive { get; }
    /// <summary>Bit depth handed to the device (16/24 PCM or 32 float; 24 also for 24-in-32).</summary>
    public int BitsPerSample { get; }
    /// <summary>The rate the caller asked for (the source's). Differs from
    /// <see cref="SampleRate"/> when the exclusive device does not take it and LibVLC converts.</summary>
    public int RequestedSampleRate { get; internal set; }
    /// <summary>True when the stream runs at another rate than the source's (see RequestedSampleRate).</summary>
    public bool RateConverted => SampleRate != RequestedSampleRate;
    /// <summary>Exclusive: the device-side sample format opened.</summary>
    internal ExclusiveSampleFormat SampleFormat { get; } = ExclusiveSampleFormat.Float32;
    /// <summary>"16-bit", "24-bit", "32-bit float" — what the device receives.</summary>
    public string FormatLabel => BitsPerSample == 32 ? "32-bit float" : $"{BitsPerSample}-bit";
    /// <summary>The MMDevice endpoint id this sink was opened against. Null when it
    /// follows the Windows default device.</summary>
    public string? DeviceId { get; }

    private readonly BufferedWaveProvider _buffer;
    private readonly GainSampleProvider _gain;
    private readonly WasapiOut _out;
    // The endpoint WasapiOut renders to. NAudio does NOT dispose a caller-supplied
    // MMDevice (its Dispose only releases the audio client), so the sink owns it.
    private readonly MMDevice _device;
    private volatile bool _disposed;
    private long _bytesWritten;
    private int _writeCount;

    /// <summary>
    /// Set when the render thread stops unexpectedly (endpoint removed, device switched,
    /// driver fault). Once faulted the sink drops writes instead of spinning, and
    /// <see cref="Faulted"/> lets the player tear it down and fall back.
    /// </summary>
    private volatile bool _faulted;

    /// <summary>True once the output device has gone away. The sink is unusable.</summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Raised on NAudio's thread when playback stops for any reason other than a normal
    /// Dispose — i.e. the endpoint is gone. The player uses this to drop exclusive mode
    /// and re-open on the current default device instead of going permanently silent.
    /// </summary>
    public event Action<WasapiGainOutput>? Faulted;

    private void HookPlaybackStopped()
    {
        _out.PlaybackStopped += (_, e) =>
        {
            if (_disposed) return;
            _faulted = true;
            Diag($"PlaybackStopped (device lost?): {e.Exception?.Message ?? "no exception"}");
            // Raised on NAudio's render thread: logged off it. Once per sink by nature.
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Warn, "Exclusive.PlaybackStopped",
                $"exclusive={IsExclusive}, {(e.Exception == null ? "no exception" : $"{e.Exception.GetType().Name}: {e.Exception.Message}")}");
            try { Faulted?.Invoke(this); } catch { /* never throw on NAudio's thread */ }
        };
    }

    /// <param name="multichannel">Settings → Audio → Multichannel output (off while Headphone
    /// surround is on): render at a 4–8 channel device's own channel count instead of stereo.</param>
    public static WasapiGainOutput? TryCreate(string? deviceId = null, bool multichannel = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Silent test mode (NOCTIS_AOUT=dummy) opens no device: callers take their fallbacks.
        if (NullWavePlayer.SilentMode) return null;
        try { return new WasapiGainOutput(deviceId, multichannel); }
        catch (Exception ex)
        {
            Diag($"TryCreate FAILED (device={deviceId ?? "default"}): {ex.GetType().Name}: {ex.Message}");
            // A pinned endpoint that no longer exists must not kill the graceful
            // fallback: retry once on the Windows default device.
            if (!string.IsNullOrEmpty(deviceId))
            {
                try { return new WasapiGainOutput(null, multichannel); }
                catch { }
            }
            return null;
        }
    }

    /// <summary>
    /// Open a render device in WASAPI exclusive mode at the given source rate — the
    /// endpoint named by <paramref name="deviceId"/>, or the Windows default when
    /// null/empty. Returns null with a human-readable reason on failure (device held
    /// exclusively elsewhere, rate/format not supported, selected device gone, ...).
    /// </summary>
    public static WasapiGainOutput? TryCreateExclusive(int sampleRate, int channels,
        string? deviceId, out string? failureReason)
    {
        failureReason = null;
        if (!OperatingSystem.IsWindows())
        {
            failureReason = "not supported on this platform";
            return null;
        }
        if (NullWavePlayer.SilentMode)
        {
            failureReason = "silent test mode (NOCTIS_AOUT=dummy)";
            return null;
        }
        if (!string.IsNullOrEmpty(deviceId) && !AudioOutputDeviceCatalog.Exists(deviceId))
        {
            // The pinned endpoint is gone (DAC unplugged, device disabled). The caller
            // falls back to the shared sink, which itself falls back to the default
            // endpoint — say which device was asked for.
            failureReason = "the selected output device is not connected";
            return null;
        }
        try { return new WasapiGainOutput(sampleRate, channels, deviceId); }
        catch (Exception ex)
        {
            failureReason = (ex as System.Runtime.InteropServices.COMException)?.HResult == HrDeviceInUse
                ? "audio device is in use by another app"
                : channels > 2
                    ? $"device rejected {channels}-channel {sampleRate / 1000.0:0.#} kHz exclusive output"
                    : $"device rejected {sampleRate / 1000.0:0.#} kHz exclusive output";
            Diag($"TryCreateExclusive FAILED: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private WasapiGainOutput(string? deviceId, bool multichannel)
    {
        Diag($"=== WasapiGainOutput init (shared, device={(deviceId ?? "default")}) ===");

        int rate = 48000, channels = 2, mask = 0;
        MMDevice device;
        try
        {
            var enumerator = new MMDeviceEnumerator();
            device = ResolveTarget(enumerator, deviceId);
            // The enumerator is only needed for the lookup; NAudio devices stay valid
            // after it goes away.
            enumerator.Dispose();
        }
        catch (Exception ex)
        {
            Diag($"device resolve failed: {ex.Message}");
            throw;
        }

        try
        {
            var mix = device.AudioClient.MixFormat;
            Diag($"device mix format: {mix.Encoding} {mix.SampleRate}Hz {mix.Channels}ch {mix.BitsPerSample}bit");
            // Shared mode converts to the mix rate itself; LibVLC can't deliver above AmemRate.Max.
            rate = AmemRate.Fit(mix.SampleRate);
            // Stereo (or mono), LibVLC downmixing; with Multichannel output on, a 4–8 channel
            // device's own count (5.1/7.1 discrete, stereo on FL/FR, see MultichannelLayout).
            channels = MultichannelLayout.SharedChannels(mix.Channels, multichannel, headphoneSurround: false);
            if (channels > 2) mask = MultichannelLayout.MaskFor(channels, MultichannelLayout.MaskOf(mix));
        }
        catch (Exception ex)
        {
            Diag($"mix-format query failed, defaulting 48k/2ch: {ex.Message}");
        }

        SampleRate = rate;
        RequestedSampleRate = rate;
        Channels = channels;
        IsExclusive = false;
        BitsPerSample = 32;
        DeviceId = string.IsNullOrEmpty(deviceId) ? null : deviceId;

        (_buffer, _gain) = CreateInputChain(SampleRate, Channels);
        _device = device;
        _out = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
        // The engine's session (see SessionVolumeReset): this sink applies the volume itself too.
        SessionVolumeReset.Shared.ApplyTo(device);
        // Post-gain beat tap for the flowing-artwork lyrics background (see BeatMeter).
        // Mono Audio / Balance / sleep fade, like the engine sink (see ChannelMixProvider).
        ISampleProvider chain = new BeatTapProvider(new ChannelMixProvider(_gain, ChannelMixSettings.Shared), 50);
        // Above stereo the stream names its speakers (WAVEFORMATEXTENSIBLE mask) instead of
        // leaving the mapping of a bare WAVEFORMATEX to the driver.
        if (channels > 2) _out.Init(new MultichannelLayout.MaskedWaveProvider(chain, 32, mask));
        else _out.Init(chain);
        HookPlaybackStopped();
        _out.Play();
        Diag($"input S16N {SampleRate}Hz {Channels}ch | WasapiOut state={_out.PlaybackState}");
    }

    private WasapiGainOutput(int sampleRate, int channels, string? deviceId)
    {
        Diag($"=== WasapiGainOutput init (exclusive, {sampleRate}Hz {channels}ch, device={(deviceId ?? "default")}) ===");

        var enumerator = new MMDeviceEnumerator();
        _device = ResolveTarget(enumerator, deviceId);
        enumerator.Dispose();
        DeviceId = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        RequestedSampleRate = sampleRate;
        SampleRate = sampleRate;
        Channels = channels;
        IsExclusive = true;
        (_buffer, _gain) = CreateInputChain(sampleRate, channels);

        // Only a format the driver says it takes AS IS. NAudio's WasapiOut.Init does not fail
        // on an unsupported exclusive format: it opens the device's closest format and hides a
        // DMO resampler behind it (harness 11-29, "25G2S" HDMI, which takes only 48 kHz:
        // 44.1 and 96 kHz requests ran as 48 kHz 16-bit with dmoResamplerNeeded = true while
        // this sink reported "44.1 kHz / 24-bit"). A source rate the device does not take is
        // opened at a rate it does take, and LibVLC converts to it (the caller pins that rate);
        // RateConverted says so, and the status text with it.
        var device = _device;
        Exception? lastError = null;
        foreach (var choice in ExclusiveFormatCandidates(sampleRate, channels,
                     (rate, format) => ExclusiveMasks(channels).Any(mask => IsExclusiveFormatSupported(device, ExclusiveWaveFormat(rate, channels, format, mask)))))
        {
            var mask = ExclusiveMasks(channels).First(m => IsExclusiveFormatSupported(device, ExclusiveWaveFormat(choice.Rate, channels, choice.Format, m)));
            (_buffer, _gain) = CreateInputChain(choice.Rate, channels);
            // Post-gain beat tap for the flowing-artwork lyrics background (see BeatMeter).
            // Bit-perfect: mono/balance are bypassed here (allowChannelMix: false); only the
            // sleep timer's fade applies, and it is a pass-through at unity.
            var tapped = new BeatTapProvider(new ChannelMixProvider(_gain, ChannelMixSettings.Shared, allowChannelMix: false), 100);
            var rendered = new ExclusivePcmProvider(tapped, ExclusiveWaveFormat(choice.Rate, channels, choice.Format, mask), choice.Format);
            var attempt = new WasapiOut(_device, AudioClientShareMode.Exclusive, useEventSync: true, latency: 100);
            try
            {
                attempt.Init(rendered);
                // Belt and braces: had NAudio still swapped the format, it is not this one.
                var opened = attempt.OutputWaveFormat;
                if (opened.SampleRate != choice.Rate || opened.BitsPerSample != rendered.WaveFormat.BitsPerSample ||
                    opened.BlockAlign != rendered.WaveFormat.BlockAlign || opened.Channels != channels)
                {
                    Diag($"exclusive {choice.Format} {choice.Rate}Hz: NAudio opened {opened.SampleRate}Hz {opened.BitsPerSample}-bit instead — rejected");
                    try { attempt.Dispose(); } catch { }
                    lastError ??= new NotSupportedException($"device swapped the format for {choice.Rate} Hz");
                    continue;
                }
                _out = attempt;
                SampleRate = choice.Rate;
                SampleFormat = choice.Format;
                BitsPerSample = choice.Format switch
                {
                    ExclusiveSampleFormat.Int16 => 16,
                    ExclusiveSampleFormat.Float32 => 32,
                    _ => 24,
                };
                HookPlaybackStopped();
                attempt.Play();
                Diag($"exclusive open OK: {choice.Format} {SampleRate}Hz {Channels}ch (requested {sampleRate}Hz) | state={attempt.PlaybackState}");
                return;
            }
            catch (Exception ex)
            {
                Diag($"exclusive {choice.Format} {choice.Rate}Hz init failed: {ex.GetType().Name}: {ex.Message}");
                try { attempt.Dispose(); } catch { }
                lastError = ex;
                // Device held exclusively elsewhere — no format will succeed.
                if ((ex as System.Runtime.InteropServices.COMException)?.HResult == HrDeviceInUse)
                    break;
            }
        }

        try { _device.Dispose(); } catch { }
        throw lastError ?? new NotSupportedException($"device takes no {channels}-channel PCM format exclusively");
    }

    /// <summary>The device-side sample format of an exclusive stream.</summary>
    internal enum ExclusiveSampleFormat
    {
        /// <summary>24 valid bits in a 32-bit container (WAVEFORMATEXTENSIBLE).</summary>
        Int24In32,
        Int16,
        /// <summary>Packed 3-byte samples. Last of the integer formats: the "25G2S" HDMI
        /// endpoint accepted it and then played 4800-frame buffers in 75 ms (x1.33, the
        /// 8/6 byte ratio: frames read as 32-bit), audio skipped and sped up (harness 11-29).</summary>
        Int24Packed,
        Float32,
    }

    internal readonly record struct ExclusiveFormatChoice(int Rate, ExclusiveSampleFormat Format);

    /// <summary>Formats in order of preference at one rate. LibVLC delivers 16-bit PCM, so
    /// 16-bit is bit-exact at unity; 24-in-32 keeps the sub-LSB detail of a gain below unity.</summary>
    private static readonly ExclusiveSampleFormat[] FormatPreference =
        { ExclusiveSampleFormat.Int24In32, ExclusiveSampleFormat.Int16, ExclusiveSampleFormat.Int24Packed, ExclusiveSampleFormat.Float32 };

    /// <summary>
    /// Every (rate, format) to try for a source rate, in order, keeping only what
    /// <paramref name="supported"/> says the device takes as is: the source rate first (any
    /// format), then its own family's multiples (44.1 → 88.2 → 176.4, 48 → 96 → 192), then
    /// the other family from 48 kHz up. Never above <see cref="AmemRate.Max"/>. Pure;
    /// internal for tests.
    /// </summary>
    internal static IEnumerable<ExclusiveFormatChoice> ExclusiveFormatCandidates(
        int sourceRate, int channels, Func<int, ExclusiveSampleFormat, bool> supported)
    {
        var rates = new List<int> { sourceRate };
        for (var r = sourceRate * 2; r <= AmemRate.Max; r *= 2) rates.Add(r);
        foreach (var r in new[] { 48000, 96000, 192000, 44100, 88200, 176400 })
            if (!rates.Contains(r) && r <= AmemRate.Max) rates.Add(r);
        foreach (var rate in rates)
            foreach (var format in FormatPreference)
                if (supported(rate, format))
                    yield return new ExclusiveFormatChoice(rate, format);
    }

    /// <summary>The wave format handed to the driver for a choice: extensible (with the speaker
    /// mask above stereo), the container and valid bits named exactly.</summary>
    internal static WaveFormat ExclusiveWaveFormat(int rate, int channels, ExclusiveSampleFormat format, int mask) =>
        format switch
        {
            ExclusiveSampleFormat.Int16 when channels <= 2 => new WaveFormat(rate, 16, channels),
            ExclusiveSampleFormat.Int24Packed when channels <= 2 => new WaveFormat(rate, 24, channels),
            ExclusiveSampleFormat.Float32 when channels <= 2 => WaveFormat.CreateIeeeFloatWaveFormat(rate, channels),
            ExclusiveSampleFormat.Int16 => new ExtensibleFormat(rate, channels, 16, 16, mask, isFloat: false),
            ExclusiveSampleFormat.Int24Packed => new ExtensibleFormat(rate, channels, 24, 24, mask, isFloat: false),
            ExclusiveSampleFormat.Float32 => new ExtensibleFormat(rate, channels, 32, 32, mask, isFloat: true),
            _ => new ExtensibleFormat(rate, channels, 32, 24, mask == 0 ? MultichannelLayout.StandardMask(channels) : mask, isFloat: false),
        };

    /// <summary>WAVEFORMATEXTENSIBLE with an explicit valid-bit count (NAudio's own sets valid =
    /// container bits, so it cannot say "24 in 32"). Layout as NAudio marshals it.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 2)]
    internal sealed class ExtensibleFormat : WaveFormat
    {
        private readonly short _validBitsPerSample;
        private readonly int _channelMask;
        private readonly Guid _subFormat;

        public ExtensibleFormat(int rate, int channels, int containerBits, int validBits, int mask, bool isFloat)
        {
            waveFormatTag = WaveFormatEncoding.Extensible;
            this.channels = (short)channels;
            sampleRate = rate;
            bitsPerSample = (short)containerBits;
            blockAlign = (short)(channels * containerBits / 8);
            averageBytesPerSecond = rate * blockAlign;
            extraSize = 22;
            _validBitsPerSample = (short)validBits;
            _channelMask = mask == 0 ? MultichannelLayout.StandardMask(channels) : mask;
            _subFormat = isFloat
                ? new Guid("00000003-0000-0010-8000-00aa00389b71")  // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
                : new Guid("00000001-0000-0010-8000-00aa00389b71"); // KSDATAFORMAT_SUBTYPE_PCM
        }

        public int ValidBitsPerSample => _validBitsPerSample;
    }

    /// <summary>
    /// The render chain's floats (LibVLC's S16 / 32768) to the device format, exactly: x 32768
    /// (or x 8388608 for 24 bits) and round, so at unity gain every S16 sample comes out as
    /// itself (shifted left 8 for 24 bits). The NAudio converters scaled by 32767 / 8388607 and
    /// truncated, which moved nearly every sample by one LSB under a "bit-perfect" label.
    /// </summary>
    internal sealed class ExclusivePcmProvider : IWaveProvider
    {
        private readonly ISampleProvider _source;
        private readonly ExclusiveSampleFormat _format;
        private readonly int _bytesPerSample;
        private float[] _scratch = Array.Empty<float>();

        public ExclusivePcmProvider(ISampleProvider source, WaveFormat format, ExclusiveSampleFormat sampleFormat)
        {
            _source = source;
            WaveFormat = format;
            _format = sampleFormat;
            _bytesPerSample = format.BitsPerSample / 8;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = count / _bytesPerSample;
            if (_scratch.Length < samples) _scratch = new float[samples];
            var read = _source.Read(_scratch, 0, samples);
            Convert(_scratch.AsSpan(0, read), buffer.AsSpan(offset), _format);
            return read * _bytesPerSample;
        }

        /// <summary>Pure; internal for tests.</summary>
        internal static void Convert(ReadOnlySpan<float> src, Span<byte> dst, ExclusiveSampleFormat format)
        {
            switch (format)
            {
                case ExclusiveSampleFormat.Float32:
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(src).CopyTo(dst);
                    break;
                case ExclusiveSampleFormat.Int16:
                    for (int i = 0, o = 0; i < src.Length; i++, o += 2)
                    {
                        var v = (int)Math.Clamp(MathF.Round(src[i] * 32768f), -32768f, 32767f);
                        dst[o] = (byte)v;
                        dst[o + 1] = (byte)(v >> 8);
                    }
                    break;
                case ExclusiveSampleFormat.Int24Packed:
                    for (int i = 0, o = 0; i < src.Length; i++, o += 3)
                    {
                        var v = (int)Math.Clamp(Math.Round(src[i] * 8388608.0), -8388608.0, 8388607.0);
                        dst[o] = (byte)v;
                        dst[o + 1] = (byte)(v >> 8);
                        dst[o + 2] = (byte)(v >> 16);
                    }
                    break;
                default: // 24 valid bits, left-justified in 32
                    for (int i = 0, o = 0; i < src.Length; i++, o += 4)
                    {
                        var v = (int)Math.Clamp(Math.Round(src[i] * 8388608.0), -8388608.0, 8388607.0) << 8;
                        dst[o] = (byte)v;
                        dst[o + 1] = (byte)(v >> 8);
                        dst[o + 2] = (byte)(v >> 16);
                        dst[o + 3] = (byte)(v >> 24);
                    }
                    break;
            }
        }
    }

    /// <summary>Speaker masks tried for an exclusive multichannel open: Windows' default layout,
    /// then 5.1 with side instead of rear surrounds (VLC fills the same two slots either way).</summary>
    private static IEnumerable<int> ExclusiveMasks(int channels)
    {
        yield return MultichannelLayout.StandardMask(channels);
        if (channels == 6) yield return 0x60F;
    }

    private static bool IsExclusiveFormatSupported(MMDevice device, WaveFormat format)
    {
        try { return device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, format); }
        catch { return false; }
    }

    /// <summary>The endpoint to open: the pinned device id, or the Windows default.
    /// Throws when the pinned endpoint no longer exists (the caller decides whether
    /// that is fatal or falls back to the default).</summary>
    private static MMDevice ResolveTarget(MMDeviceEnumerator enumerator, string? deviceId) =>
        string.IsNullOrEmpty(deviceId)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            // GetDevice also returns unplugged/disabled endpoints; reject those here.
            : AudioOutputDeviceCatalog.TryGetActive(enumerator, deviceId)
              ?? throw new InvalidOperationException("the selected output device is not connected");

    private static (BufferedWaveProvider buffer, GainSampleProvider gain) CreateInputChain(int sampleRate, int channels)
    {
        // 16-bit PCM in: everything LibVLC 3.x's amem hands us is S16N.
        var format = new WaveFormat(sampleRate, 16, channels);
        var buffer = new BufferedWaveProvider(format)
        {
            // Bounded queue between LibVLC's decode thread and the WASAPI render
            // thread. Large enough to ride out GC/disk jitter, small enough that
            // seek/track-change latency stays low. Write() applies backpressure
            // rather than overflowing.
            BufferDuration = TimeSpan.FromMilliseconds(1000),
            DiscardOnBufferOverflow = false,
            // Short reads when dry, so the gain stage sees an underrun/flush and
            // declicks it; the gain stage pads to full buffers so WasapiOut keeps running.
            ReadFully = false,
        };
        return (buffer, new GainSampleProvider(buffer.ToSampleProvider(), channels, sampleRate));
    }

    /// <summary>
    /// Set the target amplitude (0..1). Applied per-sample at the output with a
    /// short interpolation, so it is click-free at any change speed and audible
    /// within roughly one render quantum (~10ms) — i.e. real-time.
    /// </summary>
    public void SetGainTarget(float target) => _gain.SetTarget(target);

    /// <summary>
    /// Enqueue interleaved S16N PCM from LibVLC's audio play callback. Blocks
    /// briefly when the buffer is full to pace LibVLC's decoder and bound latency.
    /// </summary>
    public void Write(byte[] data, int count)
    {
        if (_disposed || _faulted) return;

        // Backpressure: wait for the render thread to drain space instead of
        // throwing on overflow. Capped so teardown can't deadlock the audio thread.
        //
        // The fault check matters: if the endpoint goes away (USB DAC unplugged,
        // Bluetooth disconnect, default device switched) NAudio's render thread stops
        // and the buffer never drains again. Without it, every LibVLC audio callback
        // then paid the full 2s spin — permanent silence with the transport still
        // running, and _player.Stop() (which joins the aout thread) blocked behind the
        // stalled callback while holding _playbackLock.
        var deadline = Environment.TickCount64 + 2000;
        while (!_disposed && !_faulted &&
               _buffer.BufferLength - _buffer.BufferedBytes < count &&
               Environment.TickCount64 < deadline)
        {
            Thread.Sleep(2);
        }

        if (_disposed || _faulted) return;
        try
        {
            _buffer.AddSamples(data, 0, count);
            _bytesWritten += count;
            // Log the first few writes and then periodically, so we can confirm
            // PCM is actually flowing and WasapiOut is rendering it.
            var n = ++_writeCount;
            if (DiagEnabled && (n <= 3 || n % 200 == 0))
                Diag($"write #{n}: {count}B | buffered={_buffer.BufferedBytes}B | state={_out.PlaybackState} | total={_bytesWritten}B");
        }
        catch (Exception ex)
        {
            Diag($"AddSamples threw: {ex.GetType().Name}: {ex.Message}");
            NoteWriteDropped(count, ex);
        }
    }

    private int _writeDrops;
    private long _lastWriteDropLogTick;

    // A block the buffer refused (still full after the 2 s backpressure wait): that PCM is
    // lost. Mirrored from the opt-in Diag file into DebugLogger; Write runs on libvlc's
    // audio thread, so the line goes off-thread, at most one per 250 ms.
    private void NoteWriteDropped(int bytes, Exception ex)
    {
        var drops = Interlocked.Increment(ref _writeDrops);
        if (!DebugLogger.IsEnabled) return;
        var now = Environment.TickCount64;
        if (now - _lastWriteDropLogTick < 250) return;
        _lastWriteDropLogTick = now;
        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Warn, "Exclusive.WriteDropped",
            $"exclusive={IsExclusive}, bytes={bytes}, drops={drops}, {ex.GetType().Name}");
    }

    // Pause/Resume park the render chain instead of pausing WasapiOut. NAudio's
    // WasapiOut.Pause() only stops FILLING the stream — IAudioClient keeps
    // running. Shared mode then mixes silence, but in exclusive event-driven
    // mode the hardware keeps cycling the client-owned DMA buffer that nobody
    // refills, replaying the last ~100ms of stale PCM as CONSTANT STATIC for
    // the whole pause; resume then re-engaged the fill loop out of phase over
    // stale buffers (crackles/stutters). Parking keeps the stream fed with
    // freshly written silence — no state change, no starvation, and resume
    // continues click-free at the exact held sample.
    public void Pause()
    {
        if (_disposed) return;
        _gain.Park();
    }

    public void Resume()
    {
        if (_disposed) return;
        _gain.Unpark();
    }

    public void Flush()
    {
        if (_disposed) return;
        // Seek/stop cut: the gain stage ramps the last emitted frame down and
        // fades the refill in (see GainSampleProvider.Cut).
        try { _gain.Cut(_buffer.ClearBuffer); } catch { }
    }

    public void Drain()
    {
        if (_disposed) return;
        var deadline = Environment.TickCount64 + 1500;
        while (!_disposed && _buffer.BufferedBytes > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(5);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _out.Stop(); } catch { }
        try { _out.Dispose(); } catch { }
        // WasapiOut never disposes a caller-supplied MMDevice — the sink owns it.
        try { _device.Dispose(); } catch { }
    }

    // ── Diagnostics ─────────────────────────────────────────────────
    // Appends to noctis_wasapi.log on the Desktop (or user profile) so the silent-
    // path failure can be read directly. Best-effort; never throws.
    //
    // OPT-IN ONLY (NOCTIS_WASAPI_LOG=1), matching NOCTIS_VLC_LOG. This used to be
    // unconditional and was called from GainSampleProvider.Read — the WASAPI render
    // callback — and from LibVLC's audio thread, so every user who enabled Exclusive
    // Mode got an unbounded log dropped on their Desktop, and any disk stall (AV scan,
    // OneDrive-redirected Desktop, spinning disk) blocked the render thread inside its
    // buffer-fill deadline. That underrun is exactly what Exclusive Mode exists to avoid.
    private static readonly object _diagGate = new();
    private static string? _diagPath;

    /// <summary>True when NOCTIS_WASAPI_LOG=1. Lets hot paths skip building the message.</summary>
    internal static bool DiagEnabled { get; } =
        Environment.GetEnvironmentVariable("NOCTIS_WASAPI_LOG") == "1";

    internal static void Diag(string msg)
    {
        if (!DiagEnabled) return;
        try
        {
            if (_diagPath == null)
            {
                var dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                _diagPath = Path.Combine(dir, "noctis_wasapi.log");
            }
            lock (_diagGate)
                File.AppendAllText(_diagPath, $"{DateTime.Now:HH:mm:ss.fff}  {msg}{Environment.NewLine}");
        }
        catch { /* diagnostics must never break playback */ }
    }

    /// <summary>
    /// Applies a per-sample interpolated gain in the render path. Each frame nudges
    /// the applied gain toward the target by a fixed slew, so even an instant
    /// 0→1 target jump is rendered as a continuous ~15ms amplitude ramp — no
    /// waveform discontinuity, hence no click, regardless of how fast the slider
    /// moves. Because it runs at the output (not at decode time), the change is
    /// heard within one render quantum, not after the whole queued buffer.
    ///
    /// Also owns pause (<see cref="Park"/>/<see cref="Unpark"/>): parked, it
    /// fades to zero on the same slew, then emits full buffers of true silence
    /// WITHOUT consuming the source, holding the pre-pause tail for a
    /// sample-exact resume. The stream itself never pauses — see the note on
    /// <see cref="WasapiGainOutput.Pause"/> for the exclusive-mode DMA-loop
    /// static this design exists to avoid.
    ///
    /// Also declicks cuts (<see cref="Cut"/>) and underruns (the source
    /// short-reads): a seek/stop flush or a dry queue stops LIVE audio inside a
    /// stream that never stops, and exclusive mode has no OS mixer to soften the
    /// edge. The last emitted frame is ramped to silence and whatever follows is
    /// faded in (~5ms each, the GaplessSpliceProvider pattern). Uninterrupted
    /// audio never ramps, so steady-state output stays bit-exact. Internal for tests.
    /// </summary>
    internal sealed class GainSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _channels;
        private float _current = 1f;
        private volatile float _target = 1f;
        private volatile bool _parked;
        private float _parkGain = 1f; // render-thread only, slews toward _parked ? 0 : 1
        private readonly float _step; // per-frame gain step to reach target in ~15ms
        private long _readCount;
        private long _setCount;

        // Cut/underrun declick. The gate makes a Cut (source clear + mark) atomic
        // against the render read's mark check + source read; the rest is
        // render-thread only.
        private readonly object _readGate = new();
        private bool _cutPending;               // guarded by _readGate
        private readonly int _rampFrames;       // ~5ms
        private readonly float[] _lastFrame;    // last emitted (post-gain) frame
        private int _declickLeft;               // tail-ramp frames still to emit
        private int _fadeLeft;                  // fade-in frames still to apply
        private bool _fadePending;              // fade in the next source audio

        /// <param name="initialGain">The applied gain before any audio flowed. 1 for the main
        /// player's sinks; a recap clip passes 0: the applied gain only moves while frames are
        /// read, so a clip that starts mid-song at 1 let its first milliseconds out at full
        /// level whenever LibVLC's start-up flush had dropped the silence queued ahead of it.</param>
        public GainSampleProvider(ISampleProvider src, int channels, int sampleRate, float initialGain = 1f)
        {
            _src = src;
            _channels = channels;
            _current = _target = Math.Clamp(initialGain, 0f, 1f);
            _step = 1f / (sampleRate * 0.015f);
            _rampFrames = Math.Max(1, sampleRate / 200);
            _lastFrame = new float[channels];
        }

        public WaveFormat WaveFormat => _src.WaveFormat;

        public void SetTarget(float target)
        {
            target = Math.Clamp(target, 0f, 1f);
            _target = target;
            if (++_setCount <= 8 || _setCount % 100 == 0)
                Diag($"SetTarget #{_setCount}: {target:F4}");
        }

        public void Park() => _parked = true;

        public void Unpark() => _parked = false;

        /// <summary>
        /// A seek/stop flush: <paramref name="clearSource"/> drops the queued
        /// source and the cut is marked under the read gate, so a render read
        /// sees either the pre-cut queue or the marked cut — never post-cut audio
        /// butt-joined to the pre-cut tail.
        /// </summary>
        public void Cut(Action clearSource)
        {
            lock (_readGate)
            {
                _cutPending = true;
                clearSource();
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var parked = _parked;
            var park = _parkGain;

            // Fully parked: full buffers of silence, source untouched. The
            // explicit loop (not Array.Clear) matters — the buffer can be a
            // WaveBuffer-punned float[] whose Length lies about its element count.
            if (parked && park == 0f && _declickLeft == 0)
            {
                for (var i = 0; i < count; i++) buffer[offset + i] = 0f;
                return count;
            }

            var written = 0;
            int toConsume, read;
            lock (_readGate)
            {
                // A cut since the last read: what is queued now is unrelated to
                // the last emitted frame.
                if (_cutPending)
                {
                    _cutPending = false;
                    BeginDeclick();
                }
                // Play a pending tail ramp out before any fresh audio.
                if (_declickLeft > 0)
                    written = EmitDeclick(buffer, offset, count);

                // Fading out: consume only the ~15ms the ramp still needs, so the
                // rest of the pre-pause tail stays queued for resume instead of
                // being eaten at zero gain.
                toConsume = count - written;
                if (parked)
                {
                    var rampFramesLeft = (int)MathF.Ceiling(park / _step);
                    toConsume = Math.Min(toConsume, rampFramesLeft * _channels);
                }

                read = toConsume > 0 ? _src.Read(buffer, offset + written, toConsume) : 0;
            }
            var target = _target;
            var cur = _current;
            var parkTarget = parked ? 0f : 1f;
            var step = _step;
            var peak = 0f;
            if (read > 0 && _fadePending)
            {
                _fadePending = false;
                _fadeLeft = _rampFrames;
            }
            var fadeLeft = _fadeLeft;

            for (var i = 0; i + _channels <= read; i += _channels)
            {
                if (cur < target) cur = Math.Min(target, cur + step);
                else if (cur > target) cur = Math.Max(target, cur - step);
                if (park < parkTarget) park = Math.Min(parkTarget, park + step);
                else if (park > parkTarget) park = Math.Max(parkTarget, park - step);
                // Fade-in after a cut/underrun, 0 → 1; exactly 1 otherwise.
                var fade = 1f;
                if (fadeLeft > 0)
                    fade = (float)(_rampFrames - fadeLeft--) / _rampFrames;

                for (var ch = 0; ch < _channels; ch++)
                {
                    var idx = offset + written + i + ch;
                    var s = buffer[idx];
                    var a = s < 0 ? -s : s;
                    if (a > peak) peak = a;
                    buffer[idx] = s * cur * park * fade;
                }
            }

            _current = cur;
            _parkGain = park;
            _fadeLeft = fadeLeft;
            if (read >= _channels)
                for (var ch = 0; ch < _channels; ch++)
                    _lastFrame[ch] = buffer[offset + written + read - _channels + ch];
            written += read;

            // The source ran dry (mid-track underrun, or drained after a stop):
            // ramp the tail down instead of stepping to the pad's zeros.
            if (read < toConsume)
                BeginDeclick();

            // Pad the rest with the tail ramp then silence, and claim the full
            // count, so WasapiOut's render loop keeps running — a starved
            // exclusive stream loops its stale DMA buffer.
            if (written < count && _declickLeft > 0)
                written += EmitDeclick(buffer, offset + written, count - written);
            for (var i = written; i < count; i++) buffer[offset + i] = 0f;
            // Diag() is a no-op unless NOCTIS_WASAPI_LOG=1, but keep the interpolation
            // itself off the render thread's hot path when logging is off.
            if (DiagEnabled && ++_readCount % 400 == 1)
                Diag($"Read #{_readCount}: frames={read / _channels} srcPeak={peak:F4} gain={cur:F4} target={target:F4}");
            return count;
        }

        // Arms the junction: ramp the last emitted frame down (unless a ramp is
        // already running or the output is already silent) and fade in the
        // next source audio.
        private void BeginDeclick()
        {
            _fadePending = true;
            if (_declickLeft > 0) return;
            for (var ch = 0; ch < _channels; ch++)
            {
                if (_lastFrame[ch] != 0f)
                {
                    _declickLeft = _rampFrames;
                    return;
                }
            }
        }

        // Writes the tail ramp (last emitted frame → 0) into at most maxSamples,
        // resuming across reads; returns the samples written. Element stores
        // only — the buffer can be the byte[]-punned render buffer.
        private int EmitDeclick(float[] buffer, int pos, int maxSamples)
        {
            var frames = Math.Min(_declickLeft, maxSamples / _channels);
            for (var f = 0; f < frames; f++, _declickLeft--)
            {
                var g = (float)_declickLeft / _rampFrames;
                for (var ch = 0; ch < _channels; ch++)
                    buffer[pos + f * _channels + ch] = _lastFrame[ch] * g;
            }
            // The emitted tail is now silent: a later cut must not ramp from it again.
            if (_declickLeft == 0)
                for (var ch = 0; ch < _channels; ch++)
                    _lastFrame[ch] = 0f;
            return frames * _channels;
        }
    }
}
