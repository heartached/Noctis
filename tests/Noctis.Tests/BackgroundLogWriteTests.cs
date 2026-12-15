using System.Diagnostics;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-29: the session log (CrashJournal) and the frame log wrote each line synchronously,
/// and a flushed append on a busy hard disk blocked for up to 2.7 s, on whatever thread
/// logged: the UI thread froze for 0.3-5 s per line in traces. Lines now go through
/// <see cref="BackgroundLineWriter"/>: the caller only queues, a thread of its own writes.
/// </summary>
public class BackgroundLogWriteTests
{
    /// <summary>A stream whose writes wait for <see cref="Gate"/>: a disk that does not answer.</summary>
    private sealed class SlowStream : MemoryStream
    {
        public readonly ManualResetEventSlim Gate = new(false);
        public bool FailWrites;

        public override void Write(byte[] buffer, int offset, int count)
        {
            Gate.Wait();
            if (FailWrites) throw new IOException("disk gone");
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Gate.Wait();
            if (FailWrites) throw new IOException("disk gone");
            base.Write(buffer);
        }

        public string Text => Encoding.UTF8.GetString(ToArray());

        // The writer closes the stream at Close(); keep the bytes readable afterwards.
        protected override void Dispose(bool disposing) { }
    }

    [Fact]
    public void Enqueue_DoesNotWaitForTheDisk()
    {
        var stream = new SlowStream();
        var writer = new BackgroundLineWriter(stream, new UTF8Encoding(false), "test");

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++) writer.Enqueue("line " + i);
        sw.Stop();

        // Before: each line waited for the write (here: forever).
        Assert.True(sw.ElapsedMilliseconds < 500, $"queueing 200 lines took {sw.ElapsedMilliseconds} ms");
        Assert.False(writer.Drain(TimeSpan.FromMilliseconds(100)));

        stream.Gate.Set();
        Assert.True(writer.Drain(TimeSpan.FromSeconds(5)));
        var lines = stream.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
        Assert.Equal(Enumerable.Range(0, 200).Select(i => "line " + i), lines);
    }

    [Fact]
    public void Truncate_RunsInOrderWithTheLines()
    {
        var stream = new SlowStream();
        stream.Gate.Set();
        var writer = new BackgroundLineWriter(stream, new UTF8Encoding(false), "test");
        writer.Enqueue("old 1");
        writer.Enqueue("old 2");
        writer.EnqueueTruncate();
        writer.Enqueue("new");

        Assert.True(writer.Drain(TimeSpan.FromSeconds(5)));
        Assert.Equal("new", stream.Text.Trim());
    }

    [Fact]
    public void WriteFailure_DropsLaterLinesWithoutThrowing()
    {
        var stream = new SlowStream { FailWrites = true };
        stream.Gate.Set();
        var writer = new BackgroundLineWriter(stream, new UTF8Encoding(false), "test");
        writer.Enqueue("a");
        Assert.True(writer.Drain(TimeSpan.FromSeconds(5)));
        Assert.True(writer.Failed);

        writer.Enqueue("b"); // memory-only from here, as the synchronous writer was
        Assert.True(writer.Drain(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Close_WritesWhatIsQueued()
    {
        var stream = new SlowStream();
        stream.Gate.Set();
        var writer = new BackgroundLineWriter(stream, new UTF8Encoding(false), "test");
        writer.Enqueue("last line");
        writer.Enqueue("=== clean shutdown ===");

        Assert.True(writer.Close(TimeSpan.FromSeconds(5)));
        Assert.EndsWith("=== clean shutdown ===", stream.Text.TrimEnd());
        writer.Enqueue("after close"); // ignored
        Assert.DoesNotContain("after close", stream.Text);
    }

    [Fact]
    public void Close_GivesUpOnAStalledDisk()
    {
        var stream = new SlowStream();
        var writer = new BackgroundLineWriter(stream, new UTF8Encoding(false), "test");
        writer.Enqueue("stuck");

        var sw = Stopwatch.StartNew();
        Assert.False(writer.Close(TimeSpan.FromMilliseconds(200)));
        Assert.True(sw.ElapsedMilliseconds < 3000);
        stream.Gate.Set();
    }

    [Fact]
    public void StallLine_SaysHowMuchWasGc()
    {
        Assert.Equal("blockedMs=840, gcPauseMs=12", UiStallWatchdog.StallMeta(840.4, 12.2, 0));
        Assert.Equal("blockedMs=150, gcPauseMs=0, suppressed=3", UiStallWatchdog.StallMeta(150, 0, 3));
    }

    private sealed class BlockingDisposable : IDisposable
    {
        public readonly ManualResetEventSlim Release = new(false);
        public void Dispose() => Release.Wait();
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void ServiceDispose_IsBoundedAtExit()
    {
        var stuck = new BlockingDisposable();
        var sw = Stopwatch.StartNew();
        Assert.False(global::Noctis.Program.DisposeWithDeadline(stuck, TimeSpan.FromMilliseconds(200)));
        Assert.True(sw.ElapsedMilliseconds < 3000);
        stuck.Release.Set();

        var quick = new MemoryStream();
        Assert.True(global::Noctis.Program.DisposeWithDeadline(quick, TimeSpan.FromSeconds(5)));
        Assert.False(quick.CanRead);
    }

    [Fact]
    public void ServiceDispose_StillReportsAFailure()
        => Assert.Throws<InvalidOperationException>(() =>
            global::Noctis.Program.DisposeWithDeadline(new ThrowingDisposable(), TimeSpan.FromSeconds(5)));
}
