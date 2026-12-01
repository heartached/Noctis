using System.Reflection;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The splice engine's PCM rings are reused (GaplessRingPool, GitHub #270). What must hold for
/// that to change nothing that is heard: a ring goes back only from a segment that can never
/// sound again; such a segment never touches it afterwards; a ring is in one place at a time;
/// a reused ring holds no earlier audio; an idle app keeps none.
/// </summary>
[Collection("GaplessRingPool")]
public class GaplessRingPoolTests : IDisposable
{
    public GaplessRingPoolTests() => GaplessRingPool.Clear();
    public void Dispose() => GaplessRingPool.Clear();

    private static float[] RingOf(GaplessTrackSegment s) =>
        (float[])typeof(GaplessTrackSegment).GetField("_ring", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!;

    private static short[] Block(int frames, short level)
    {
        var pcm = new short[frames * 2];
        Array.Fill(pcm, level);
        return pcm;
    }

    [Fact]
    public void ARing_GoesBackOnlyWhenTheSegmentCanNeverSoundAgain()
    {
        var s = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        Assert.False(s.RetireIfFinished()); // fresh: may still be written
        Assert.True(s.Write(Block(4800, 1000)));
        s.MarkEndOfStream();
        Assert.False(s.RetireIfFinished()); // ended, but its tail is still to play
        var buf = new float[9600];
        Assert.Equal(9600, s.Read(buf, 0, buf.Length));
        Assert.True(s.RetireIfFinished());  // ended and played out
        Assert.False(s.RetireIfFinished()); // once
        Assert.Equal(1, GaplessRingPool.KeptCount);

        var a = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        Assert.True(a.Write(Block(4800, 1000)));
        a.Abandon(); // a skip: nothing left
        Assert.True(a.RetireIfFinished());
    }

    [Fact]
    public void ARetiredSegment_NeverTouchesItsOldRing()
    {
        var s = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        Assert.True(s.Write(Block(4800, 1000)));
        s.Abandon();
        var ring = RingOf(s);
        Assert.True(s.RetireIfFinished());
        Array.Fill(ring, 0.5f); // the next owner's audio
        var copy = (float[])ring.Clone();

        // Everything the engine and the decoder threads can still call on a dead segment.
        Assert.False(s.Write(Block(4800, 2000), timeoutMs: 50));
        s.MarkEndOfStream();
        s.DropBlock(64);
        s.EndWithFade(64);
        Assert.Equal(-1, s.TrimDamagedTail(64, 64, 64));
        s.Flush(1000, 32);
        Assert.False(s.Write(Block(4800, 2000), timeoutMs: 50));
        var buf = new float[9600];
        Assert.Equal(0, s.Read(buf, 0, buf.Length));
        Assert.False(s.TryReformat(44100)); // as before: it had audio

        Assert.Equal(copy, ring);
        Assert.NotSame(ring, RingOf(s));
    }

    [Fact]
    public void AReusedRing_HoldsNoEarlierAudio_AndIsNeverShared()
    {
        var old = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        while (old.BufferedSamples < 2 * 48000 * 2) Assert.True(old.Write(Block(4800, 30000), timeoutMs: 50));
        var ring = RingOf(old);
        old.Abandon();
        Assert.True(old.RetireIfFinished());

        var next = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        Assert.Same(ring, RingOf(next));               // reused, no new allocation
        Assert.All(RingOf(next), v => Assert.Equal(0f, v)); // cleared
        var other = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        Assert.NotSame(ring, RingOf(other));           // in one place at a time

        // What the new segment plays is exactly what it was given.
        Assert.True(next.Write(Block(480, 1234)));
        var buf = new float[2000];
        var n = next.Read(buf, 0, buf.Length);
        Assert.Equal(960, n);
        Assert.All(buf.Take(n), v => Assert.Equal(1234 / 32768f, v));
    }

    [Fact]
    public void ADifferentRate_GetsARingOfItsOwnSize()
    {
        var a = new GaplessTrackSegment(48000, 2, null, capacitySeconds: 2);
        a.Abandon();
        a.RetireIfFinished();
        var b = new GaplessTrackSegment(44100, 2, null, capacitySeconds: 2);
        Assert.Equal(44100 * 2 * 2, RingOf(b).Length);
        Assert.Equal(1, GaplessRingPool.KeptCount); // the 48 kHz one waits for a 48 kHz track
    }

    [Fact]
    public void ThePool_KeepsAFew_AndLetsThemGoWhenPlaybackIsLongIdle()
    {
        for (var i = 0; i < 5; i++)
        {
            var s = new GaplessTrackSegment(8000 + i * 1000, 2, null, capacitySeconds: 2);
            s.Abandon();
            s.RetireIfFinished();
        }
        Assert.Equal(GaplessRingPool.MaxKept, GaplessRingPool.KeptCount);

        var raise = (Action?)typeof(MemoryTrim).GetField("PlaybackLongIdle", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        Assert.NotNull(raise);
        raise!();
        Assert.Equal(0, GaplessRingPool.KeptCount);
    }
}
