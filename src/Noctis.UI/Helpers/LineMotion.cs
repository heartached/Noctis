using System;

namespace Noctis.Helpers;

/// <summary>
/// The one motion curve every lyric line change uses — the scroll glide that brings
/// the new line to the anchor AND the line's own scale transition (XAML
/// <see cref="LineMotionEase"/>) share it, so size and position arrive together
/// instead of the line popping to full size before the list has started to move.
///
/// Spring step response fitted to both reference players (2026-10-24 captures, 60 fps,
/// every window below the active line tracked by cross-correlation): Apple Music over 521
/// window curves fits ζ 0.83 / ωn 9.4 rad/s, Joy Tunes over 266 fits ζ 0.88 / ωn 9.9; both
/// reach 10/50/90/99% at ~30/150/300/450 ms from the start of the motion with a median
/// overshoot of 0.34% / 0.09%. The 10-18 fit (ζ 0.77, ωn 8.25) came from one song and
/// overshot 2.3% — a visible stop-then-drift-back the new captures don't show. The base
/// curve is ζ <see cref="Zeta"/> = 0.86, ωn <see cref="NaturalFrequency"/> = 9.4
/// (0.5% overshoot). It runs in real time and is normalized to end exactly at 1 at
/// <see cref="DurationMs"/>. The scroll glide itself picks a spring by the room before
/// the line (<see cref="ForRoom"/>) and carries velocity across interruptions (<see cref="LineGlide"/>).
/// Pinned by LyricsMotionTests.
/// </summary>
public static class LineMotion
{
    /// <summary>Length of a line-change motion — long enough for the spring's overshoot
    /// to settle back. The XAML line transitions carry the same value ("0:0:1") — pinned
    /// by LyricsMotionTests.</summary>
    public const int DurationMs = 1000;

    /// <summary>Damping ratio of the base curve. 1 = critically damped, lower = bouncier.</summary>
    public const double Zeta = 0.86;

    /// <summary>Natural frequency of the base curve in rad/s.</summary>
    public const double NaturalFrequency = 9.4;

    /// <summary>The base curve as a spring: a line with room before it (the soft glide).</summary>
    public static readonly LineSpring BaseSpring = new(Zeta, NaturalFrequency);

    /// <summary>A line with this little room before it (or less) glides on <see cref="QuickSpring"/>.</summary>
    public const double CloseRoomMs = 650;

    /// <summary>A line with this much room before it (or more) glides on <see cref="BaseSpring"/>.</summary>
    public const double WideRoomMs = 1050;

    /// <summary>A line that follows closely on the one before. Measured 12-07 on Apple Music
    /// (iPhone, five 60 fps screen recordings: Rap God, Die With A Smile, Thriller, Timeless,
    /// El Mundo Es Mío), every 96 px strip of the lyric column followed on its own by
    /// template matching, so one line's curve is not mixed with its neighbours' stagger:
    /// when the next line's first word follows within about 650 ms of the list setting off,
    /// each line moves on ζ 0.90 / ωn 13.25 (10/50/90/99% at 40/120/257/387 ms; 16 line
    /// changes fitted, error 0.2%). With 1050 ms or more it is softer, ζ 0.82 / ωn 9.0 (10 to
    /// 90% in 286 ms against 218): the same 10 to 90% time as <see cref="BaseSpring"/>, which
    /// has half the overshoot. In between it blends.
    ///
    /// The earlier fits were taken on windows that mixed staggered lines (the whole column of
    /// the 12-07 recordings fits ζ 0.85 / ωn 10.1 the same way), so an ordinary line ran on
    /// Apple's soft curve with the stagger added again on top, and a long one on a slower
    /// curve (ζ 0.88 / ωn 8.2) than Apple uses at all.</summary>
    public static readonly LineSpring QuickSpring = new(0.90, 13.25);

    /// <summary>
    /// The spring for a glide to a line that has <paramref name="roomMs"/> before it: from
    /// where the line before it stops being sung to this line's start (LyricsTimeline.RoomMs).
    /// <see cref="QuickSpring"/> up to <see cref="CloseRoomMs"/>, <see cref="BaseSpring"/> from
    /// <see cref="WideRoomMs"/>, blended in between. Unknown (NaN: the first line, line-timed
    /// lyrics, where each line lasts until the next) is the quick spring.
    /// </summary>
    public static LineSpring ForRoom(double roomMs)
    {
        if (double.IsNaN(roomMs) || roomMs <= CloseRoomMs) return QuickSpring;
        if (roomMs >= WideRoomMs) return BaseSpring;
        var f = (roomMs - CloseRoomMs) / (WideRoomMs - CloseRoomMs);
        return new LineSpring(
            QuickSpring.Zeta + (BaseSpring.Zeta - QuickSpring.Zeta) * f,
            QuickSpring.NaturalFrequency + (BaseSpring.NaturalFrequency - QuickSpring.NaturalFrequency) * f);
    }

    /// <summary>
    /// How far ahead of the next word-timed line's first word the list sets off toward it
    /// (when the lit lines have finished by then — see LyricsTimeline.ScrollIndex). Measured:
    /// Apple Music starts the glide within 0-180 ms of the outgoing line's last word, and
    /// when that line ended long before, 680-750 ms ahead of the next line's first word
    /// (Godzilla, Love Me); Joy Tunes ~750 ms. The line has settled (99% at ~450-590 ms)
    /// before the voice instead of still travelling when it starts — the old lead was the
    /// curve's 90% time (349 ms).
    /// </summary>
    public const double ScrollLeadMs = 700;

    /// <summary>Per-line stagger of the cascade: each line below the active one starts
    /// its glide this much later than the line above it. Measured on Apple Music (iOS,
    /// 120 fps capture, "Die With A Smile"): four consecutive lines below the active one
    /// started at exactly +50, +100, +150, +200 ms, each on the same curve — 35 ms read
    /// as the stack moving nearly as one slab. Shared by the lyrics page and side panel.</summary>
    public const double CascadeDelayPerLineMs = 50;

    // Natural frequency per unit of normalized progress (p = 1 at DurationMs).
    private static readonly double Wn = NaturalFrequency * DurationMs / 1000.0;
    private static readonly double Wd = Wn * Math.Sqrt(1 - Zeta * Zeta);
    private static readonly double Norm = Raw(1);

    private static double Raw(double p)
    {
        var env = Math.Exp(-Zeta * Wn * p);
        return 1 - env * (Math.Cos(Wd * p) + Zeta / Math.Sqrt(1 - Zeta * Zeta) * Math.Sin(Wd * p));
    }

    /// <summary>Normalized progress → eased fraction; 0 at 0, exactly 1 at 1, clamped outside.</summary>
    public static double Ease(double p)
    {
        if (p <= 0) return 0;
        if (p >= 1) return 1;
        return Raw(p) / Norm;
    }

    /// <summary>Time at which the motion has covered half its travel — the moment the
    /// eye reads the line as "arrived". The line-only lyric lead is derived from it.</summary>
    public static readonly double HalfTravelMs = SolveTravel(0.5);

    /// <summary>Time at which the motion has covered 90% of its travel. The scroll leads
    /// a word-timed line by this much, so the list has all but arrived when its first
    /// word starts (see LyricsTimeline.ScrollIndex).</summary>
    public static readonly double NinetyTravelMs = SolveTravel(0.9);

    /// <summary>
    /// Limits one cascade line's lag relative to the line above it. Lines below the
    /// active one lag the base glide by a per-line delay; the raw lag difference
    /// between neighbours peaks at this curve's steepest slope × the per-line delay
    /// (~21% of the travel at 50 ms), which exceeds a 16px hard clamp on an ordinary
    /// line change. A hard clamp is a velocity kink — the line rides the one above for a few
    /// frames, then snaps back to its own curve — right at peak speed.
    ///
    /// A <em>negative</em> step means the lower line is displaced toward the one above
    /// (the cascade is closing: a backward glide). That is the only direction lines can
    /// cross, so it keeps the hard bound. A positive step means the lines are spreading
    /// (forward advance): identity up to <paramref name="hardStepPx"/>, then a smooth
    /// saturation that never exceeds twice it — no kink, no fly-apart on multi-line skips.
    /// </summary>
    public static double CascadeStep(double rawLag, double prevLag, double hardStepPx)
    {
        var step = rawLag - prevLag;
        if (step <= hardStepPx)
            return prevLag + Math.Max(step, -hardStepPx);
        var excess = step - hardStepPx;
        return prevLag + hardStepPx + hardStepPx * Math.Tanh(excess / hardStepPx);
    }

    /// <summary>
    /// <see cref="CascadeStep"/> for the desktop lyric surfaces: a closing step keeps the
    /// hard bound (lines never cross), an opening one is left alone. On Apple Music every
    /// line keeps its own delayed course whatever the distance (12-07: each line fits the
    /// same spring with a pure 50 ms delay, up to a two-line move), so the stack opens like
    /// an accordion and closes again; the 16 px limit held the lower lines back from it.
    /// </summary>
    public static double CascadeStepOpen(double rawLag, double prevLag, double hardStepPx) =>
        rawLag - prevLag < -hardStepPx ? prevLag - hardStepPx : rawLag;

    private static double SolveTravel(double fraction)
    {
        double lo = 0, hi = 1;
        for (var i = 0; i < 60; i++)
        {
            var mid = (lo + hi) / 2;
            if (Ease(mid) < fraction) lo = mid; else hi = mid;
        }
        return (lo + hi) / 2 * DurationMs;
    }
}

/// <summary>XAML-usable easing over <see cref="LineMotion.Ease"/>.</summary>
public sealed class LineMotionEase : Avalonia.Animation.Easings.Easing
{
    public override double Ease(double progress) => LineMotion.Ease(progress);
}
