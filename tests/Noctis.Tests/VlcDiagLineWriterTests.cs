using System.Diagnostics;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The VLC diagnostic log is written off the logging thread (lead review R4, 11-29): its
/// callers include LibVLC's decoder and input threads, and a flushed write blocked for up to
/// 2.7 s on a busy disk.
/// </summary>
public class VlcDiagLineWriterTests
{
    /// <summary>A sink whose writes block until released (a stalled disk).</summary>
    private sealed class BlockingSink : TextWriter
    {
        public readonly ManualResetEventSlim Gate = new(false);
        public readonly StringBuilder Text = new();
        public int Flushes;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { Gate.Wait(); lock (Text) Text.Append(value); }
        public override void Write(string? value) { Gate.Wait(); lock (Text) Text.Append(value); }
        public override void WriteLine(string? value) { Gate.Wait(); lock (Text) Text.Append(value).Append('\n'); }
        public override void Flush() => Interlocked.Increment(ref Flushes);
        public string[] Lines() { lock (Text) return Text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries); }
    }

    [Fact]
    public void BlockedSink_NeverBlocksTheCaller_AndKeepsOrderAndFormat()
    {
        var sink = new BlockingSink();
        var w = new VlcDiagLineWriter(sink, "test-diag");
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++) w.Enqueue(i, $"[APP] line {i}");
        Assert.True(sw.ElapsedMilliseconds < 200, $"enqueue blocked for {sw.ElapsedMilliseconds} ms");

        sink.Gate.Set();
        w.Dispose();
        var lines = sink.Lines();
        Assert.Equal(1000, lines.Length);
        for (var i = 0; i < 1000; i++)
            Assert.Equal($"{i,8} ms  [APP] line {i}", lines[i]); // the stamp taken at enqueue
        Assert.True(sink.Flushes > 0);
    }

    [Fact]
    public void FullQueue_DropsWithACountedMarker_InsteadOfGrowing()
    {
        var sink = new BlockingSink();
        var w = new VlcDiagLineWriter(sink, "test-diag", capacity: 10);
        Thread.Sleep(50);
        for (var i = 0; i < 100; i++) w.Enqueue(i, $"line {i}");
        // The writer thread holds at most one dequeued line while blocked: about 89 dropped.
        Assert.InRange(w.Dropped, 85, 90);

        sink.Gate.Set();
        w.Dispose();
        var lines = sink.Lines();
        // One marker, or several when the writer thread got going only after the first drops
        // (a loaded machine: the full suite showed "lines=61" then "lines=28"): each counts the
        // drops since the one before, so together they count them all.
        var counted = lines
            .Select(l => System.Text.RegularExpressions.Regex.Match(l, @"\[APP\] Diag\.LinesDropped \| lines=(\d+), reason=queueFull"))
            .Where(m => m.Success)
            .Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(w.Dropped, counted);
        Assert.Equal(100 - w.Dropped, lines.Count(l => l.Contains(" ms  line ")));
    }

    [Fact]
    public void Dispose_WritesOutEverythingQueued()
    {
        var path = Path.Combine(Path.GetTempPath(), "noctis-blw-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var w = new VlcDiagLineWriter(new StreamWriter(path, append: false), "test-diag");
            for (var i = 0; i < 5000; i++) w.Enqueue(i, "x" + i);
            w.Dispose();
            var lines = File.ReadAllLines(path);
            Assert.Equal(5000, lines.Length);
            Assert.EndsWith("ms  x4999", lines[^1]);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Dispose_IsBoundedWhenTheDiskNeverReturns()
    {
        var sink = new BlockingSink();
        var w = new VlcDiagLineWriter(sink, "test-diag");
        w.Enqueue(0, "stuck");
        var sw = Stopwatch.StartNew();
        w.Dispose(300);
        Assert.InRange(sw.ElapsedMilliseconds, 250, 1500);
        sink.Gate.Set(); // let the background thread finish
    }
}
