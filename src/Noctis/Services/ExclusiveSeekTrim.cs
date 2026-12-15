namespace Noctis.Services;

/// <summary>
/// Exact seek landing on fixed-block FLAC and ALAC in Exclusive Mode (12-13), the same cut the
/// engine makes (see VlcAudioPlayer.EngineSeekTrimFrames): with the input's dates delayed
/// (VlcAudioPlayer.EngineFlacSeekDesyncMs) LibVLC keeps the block that holds a seek's target
/// instead of dropping it as "buffer too late", so the first block after the seek starts at the
/// block boundary before the target, and the frames ahead of the target are cut here. Without
/// it the audio resumed at the next block (harness with the exclusive callbacks: 31-93 ms late
/// on a 4608-frame FLAC at 44.1 kHz, 133-195 ms with the instance's speex resampler in the way).
/// Called on the seek worker, the playback worker and LibVLC's audio thread.
/// </summary>
internal sealed class ExclusiveSeekTrim
{
    private long _pendingMs = -1; // the seek written to LibVLC, waiting for its flush
    private long _headCutMs = -1; // the position the next block must start at (-1: no cut)
    private volatile int _blockFrames;
    private volatile bool _rateConverted;

    /// <summary>A new input: its fixed block size (0 = not such a file, nothing is cut), whether
    /// LibVLC converts its rate (then the block maths does not hold: nothing is cut), and the
    /// position it opens at (its first block is a head block).</summary>
    public void Open(int blockFrames, bool rateConverted, long startMs)
    {
        _blockFrames = blockFrames;
        _rateConverted = rateConverted;
        Interlocked.Exchange(ref _pendingMs, -1);
        Interlocked.Exchange(ref _headCutMs, startMs > 0 ? startMs : -1);
    }

    /// <summary>Right before a seek is written to LibVLC (its flush arms the cut).</summary>
    public void Seeking(long targetMs) => Interlocked.Exchange(ref _pendingMs, targetMs);

    /// <summary>LibVLC flushed the output: the next block is the seek's head block.</summary>
    public void Flushed() => Interlocked.Exchange(ref _headCutMs, Interlocked.Exchange(ref _pendingMs, -1));

    /// <summary>Frames to cut from the front of the block LibVLC delivers now, at the output rate.</summary>
    public int CutFrames(int sampleRate, uint count)
    {
        var cutMs = Interlocked.Exchange(ref _headCutMs, -1);
        if (cutMs <= 0) return 0;
        var cut = VlcAudioPlayer.EngineSeekTrimFrames(cutMs, sampleRate, (int)count, _blockFrames, _rateConverted);
        return cut < count ? cut : 0;
    }
}
