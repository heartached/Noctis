using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The story's clock and position, without any UI: which slide is on, how far into it, the change
/// in progress, paused / held, speed. <see cref="Advance"/> takes real elapsed time (the view's
/// frame loop, or a fake clock in tests). A slide that runs out hands over to the next one; the
/// end card stays.
/// </summary>
public sealed class RecapPlayback
{
    private readonly double[] _durations;

    public RecapPlayback(IReadOnlyList<TimeSpan> durations)
    {
        _durations = durations.Select(d => Math.Max(1, d.TotalMilliseconds)).ToArray();
        if (_durations.Length == 0) _durations = new[] { 1.0 };
    }

    public int Count => _durations.Length;
    public int Index { get; private set; }
    /// <summary>Milliseconds into the slide on screen.</summary>
    public double T { get; private set; }
    /// <summary>The slide being left while a change runs (-1: none).</summary>
    public int From { get; private set; } = -1;
    /// <summary>Where the left slide was when it was left.</summary>
    public double FromT { get; private set; }
    public int Direction { get; private set; } = 1;
    public bool Paused { get; private set; }
    /// <summary>Paused by a held pointer (released: plays on, no step).</summary>
    public bool Held { get; private set; }
    public double Speed { get; set; } = 1;

    /// <summary>Raised when another slide comes on (auto-advance, a step, a jump, replay).</summary>
    public event Action<int>? SlideChanged;

    public double Duration(int i) => _durations[Math.Clamp(i, 0, _durations.Length - 1)];
    public bool IsLast => Index == _durations.Length - 1;
    /// <summary>On the end card with all its motion done: nothing moves any more.</summary>
    public bool Finished => IsLast && T >= Duration(Index);
    public bool IsStopped => Paused || Held;

    public RecapFrame Frame => new(Index, T, From, FromT, Direction);

    /// <summary>Per slide 0-1: done, the share of the one on screen, not yet.</summary>
    public IReadOnlyList<double> Fills()
    {
        var fills = new double[_durations.Length];
        for (var i = 0; i < fills.Length; i++)
            fills[i] = i < Index ? 1 : i == Index ? Math.Clamp(T / _durations[i], 0, 1) : 0;
        return fills;
    }

    /// <summary>Moves the clock on by <paramref name="realMs"/> (times the speed) unless paused.</summary>
    public void Advance(double realMs)
    {
        if (IsStopped || realMs <= 0) return;
        T += realMs * Speed;
        while (T >= Duration(Index) && !IsLast)
        {
            var over = T - Duration(Index);
            Go(Index + 1, 1);
            T = Math.Min(over, Duration(Index));
        }
        if (IsLast && T > Duration(Index)) T = Duration(Index);
    }

    public void Next()
    {
        if (!IsLast) Go(Index + 1, 1);
    }

    public void Previous() => Go(Math.Max(0, Index - 1), -1);

    public void Jump(int index) => Go(index, index >= Index ? 1 : -1);

    /// <summary>From the first slide again, playing.</summary>
    public void Replay()
    {
        Paused = false;
        Held = false;
        Go(0, -1);
    }

    public void SetPaused(bool paused) => Paused = paused;

    public void SetHeld(bool held) => Held = held;

    /// <summary>
    /// Where every slide's own motion is over (the painter's longest entrance ends at 3000 ms:
    /// a count from 1500 ms over 1500 ms, a row from 2200 ms over 800 ms). A step taken while paused
    /// lands here, so the still picture shows the slide built.
    /// </summary>
    public const double SettledMs = 3200;

    /// <summary>The moment of slide <paramref name="i"/> a paused step shows (and plays on from).</summary>
    public double Settled(int i) => Math.Min(Duration(i), SettledMs);

    private void Go(int index, int direction)
    {
        index = Math.Clamp(index, 0, _durations.Length - 1);
        // Paused (or held), no frames run: a change animation would freeze on its first frame
        // (the old slide, or the new one still empty). The target shows built instead, no change,
        // and plays on from there when the story goes on.
        var still = IsStopped;
        From = index == Index || still ? -1 : Index;
        FromT = Math.Min(T, Duration(Index));
        Direction = direction;
        Index = index;
        T = still ? Settled(index) : 0;
        SlideChanged?.Invoke(index);
    }
}
