namespace Noctis.Mobile.Services;

/// <summary>
/// What the exported log needs to tell an audio stutter's cause on a tester's phone (#mobile-beta
/// 12-01, Duckyvictus: "stutter when listening to songs ... whether you are in the app or just
/// listening with the app closed ... more frequently if I scrolled fast"). The player's sink holds
/// up to 500 ms of sound (Media3 1.11's PCM default), so a stutter is one of three things, and the
/// lines this writes tell them apart:
/// <list type="bullet">
/// <item>the output ran dry because nothing fed it in time (an underrun line whose "nothing written
/// for" reaches the buffer's length): the playback thread was held, by a collection (GC counts and
/// the main thread's lateness in the same seconds) or by the CPU (neither);</item>
/// <item>the output ran dry with feeding on time (a short "nothing written for"): the device's own
/// output path;</item>
/// <item>no underrun line at all while the stutter was heard: after the app's output, in the
/// phone's audio path or the Bluetooth link.</item>
/// </list>
/// The main thread's lateness comes from the player's own 250 ms position tick (no timer of its
/// own): a tick that comes much later than asked means the main thread, or the whole process in a
/// collection, was held that long; one line each, at most every <see cref="LateLineEvery"/>.
/// Main thread only.
/// </summary>
public sealed class PlaybackHealth
{
    /// <summary>A tick this much later than asked is written down.</summary>
    public const double LateLineMs = 250;

    /// <summary>The span the GC counts and the lateness are given for.</summary>
    public const double WindowMs = 2000;

    /// <summary>At most one lateness line this often (the next says how many it stands for).</summary>
    public static readonly TimeSpan LateLineEvery = TimeSpan.FromSeconds(10);

    private readonly Func<int, int> _collections;
    private readonly (double At, double Late, int Gen0, int Gen1, int Gen2)[] _ring = new (double, double, int, int, int)[16];
    private int _next, _count;
    private double _lastTick = double.NaN;
    private double _lastLateLine = double.NegativeInfinity;
    private int _lateUnwritten;

    /// <param name="collections">GC.CollectionCount (tests hand their own).</param>
    public PlaybackHealth(Func<int, int>? collections = null) => _collections = collections ?? GC.CollectionCount;

    /// <summary>Underruns reported this session.</summary>
    public int Underruns { get; private set; }

    /// <summary>The tick chain starts again (a resume, a new song): the gap before it is no lateness.</summary>
    public void Restart() => _lastTick = double.NaN;

    /// <summary>
    /// The position tick, asked for <paramref name="intervalMs"/> after the last one, ran at
    /// <paramref name="nowMs"/> (a monotonic clock). Returns a line for the log when it came
    /// <see cref="LateLineMs"/> or more late and no line was written in the last
    /// <see cref="LateLineEvery"/>; else null.
    /// </summary>
    public string? Tick(double nowMs, int intervalMs, Func<bool>? inBackground = null)
    {
        var late = double.IsNaN(_lastTick) ? 0 : Math.Max(0, nowMs - _lastTick - intervalMs);
        _lastTick = nowMs;
        _ring[_next] = (nowMs, late, _collections(0), _collections(1), _collections(2));
        _next = (_next + 1) % _ring.Length;
        _count = Math.Min(_count + 1, _ring.Length);
        if (late < LateLineMs) return null;
        if (nowMs - _lastLateLine < LateLineEvery.TotalMilliseconds)
        {
            _lateUnwritten++;
            return null;
        }
        _lastLateLine = nowMs;
        var more = _lateUnwritten > 0 ? $"; {_lateUnwritten} more since the last such line" : "";
        _lateUnwritten = 0;
        return $"Main thread held {late:0} ms while playing ({Recent(nowMs)}{(inBackground?.Invoke() == true ? ", app in background" : "")}){more}";
    }

    /// <summary>
    /// The output ran dry (Media3's onAudioUnderrun): its buffer held <paramref name="bufferMs"/>
    /// and nothing had been written to it for <paramref name="sinceFeedMs"/>. The line for the log.
    /// </summary>
    public string Underrun(double nowMs, long bufferMs, long sinceFeedMs, string process)
    {
        Underruns++;
        var held = sinceFeedMs >= bufferMs * 0.8
            ? "the playback thread fed it too late"
            : "fed on time: the device's output path";
        return $"Audio underrun {Underruns}: the output ran dry (buffer {bufferMs} ms, nothing written for {sinceFeedMs} ms: {held}); " +
               $"{Recent(nowMs)}; {process}";
    }

    /// <summary>"last 2 s: GC0/1/2 +1/+0/+0, main thread up to 420 ms late".</summary>
    private string Recent(double nowMs)
    {
        int g0 = _collections(0), g1 = _collections(1), g2 = _collections(2);
        int b0 = g0, b1 = g1, b2 = g2;
        double worst = 0;
        for (var k = 0; k < _count; k++)
        {
            var e = _ring[(_next - 1 - k + _ring.Length) % _ring.Length];
            if (nowMs - e.At > WindowMs) break;
            (b0, b1, b2) = (e.Gen0, e.Gen1, e.Gen2);
            worst = Math.Max(worst, e.Late);
        }
        return $"last {WindowMs / 1000:0} s: GC0/1/2 +{g0 - b0}/+{g1 - b1}/+{g2 - b2}, main thread up to {worst:0} ms late";
    }
}
