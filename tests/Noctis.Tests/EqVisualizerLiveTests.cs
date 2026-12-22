using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The player bar's EQ bars (<see cref="EqVisualizer"/>) on their own tick, fed sound through a
/// beat meter and a spectrum meter on a fake clock: up on each kick and down between kicks
/// (with a mid-flight value on the way up), still on a held tone, resting while no audio has
/// come yet and only then the old free-running motion, flat and idle on pause or off the tree.
/// </summary>
public class EqVisualizerLiveTests
{
    private const int Rate = 48000;
    private const int StepMs = 30;   // one control tick (EqVisualizer.FrameInterval)

    private sealed class Rig
    {
        public double ClockMs;
        public readonly BeatMeter Beat;
        public readonly SpectrumMeter Spectrum;
        private readonly float[] _buffer = new float[Rate / 100 * 2];
        private long _frame;

        public Rig()
        {
            Beat = new BeatMeter(() => ClockMs);
            Spectrum = new SpectrumMeter(() => ClockMs);
        }

        /// <summary>Feeds one tick's worth (30 ms) of audio in 10 ms buffers, 100 ms output depth.</summary>
        public void Feed(Func<double, float> sampleAt)
        {
            for (var n = 0; n < StepMs / 10; n++)
            {
                for (var f = 0; f < _buffer.Length / 2; f++)
                {
                    var s = sampleAt((_frame + f) / (double)Rate);
                    _buffer[2 * f] = s;
                    _buffer[2 * f + 1] = s;
                }
                _frame += _buffer.Length / 2;
                Beat.Feed(_buffer, 0, _buffer.Length, 2, Rate, 100);
                Spectrum.Feed(_buffer, 0, _buffer.Length, 2, Rate, 100);
                ClockMs += 10;
            }
        }
    }

    private static float Kicks(double t)
    {
        var inBeat = t % 0.5;
        return inBeat > 0.08 ? 0f : (float)(0.8 * Math.Exp(-inBeat / 0.03) * Math.Sin(2 * Math.PI * 60 * t));
    }

    private static T Field<T>(object o, string name) =>
        (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;

    private static (EqVisualizer Eq, Window Win) Host(Rig? rig)
    {
        var eq = new EqVisualizer { Width = 22, Height = 18, Foreground = Brushes.White };
        if (rig != null)
        {
            eq.BeatSource = rig.Beat;
            eq.SpectrumSource = rig.Spectrum;
        }
        else
        {
            // Never fed: no live audio.
            eq.BeatSource = new BeatMeter(() => 0);
            eq.SpectrumSource = new SpectrumMeter(() => 0);
        }
        var win = new Window { Width = 120, Height = 60, Content = eq };
        win.Styles.Add(new StyleInclude(new Uri("avares://Noctis/"))
        {
            Source = new Uri("avares://Noctis/Controls/EqVisualizer.axaml"),
        });
        win.Show();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (eq, win);
    }

    /// <summary>One control tick, after a real tick's worth of time (its easing runs on the wall clock).</summary>
    private static double[] Tick(EqVisualizer eq)
    {
        Thread.Sleep(StepMs);
        typeof(EqVisualizer).GetMethod("OnAnimTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(eq, new object?[] { null, EventArgs.Empty });
        return eq.BarHeights;
    }

    private static readonly double RestHeight = EqVisualizer.HeightForLevel(RowEqMotion.Rest);

    [AvaloniaFact]
    public void Kicks_LiftTheBars_OnEachBeat_AndLetThemFallBetween()
    {
        var rig = new Rig();
        var (eq, win) = Host(rig);
        try
        {
            eq.IsPlaying = true;
            Assert.True(eq.IsAnimating);
            var rows = new (double Ms, double[] Heights)[90];   // 2.7 s
            for (var i = 0; i < rows.Length; i++)
            {
                rig.Feed(Kicks);
                rows[i] = (rig.ClockMs, Tick(eq));
            }

            // Each kick at n·500 ms is heard at n·500 + 100: the row is tall just after, low before.
            for (var n = 1; n <= 4; n++)
            {
                var heard = n * 500 + 100;
                var up = rows.Where(r => r.Ms >= heard - 40 && r.Ms <= heard + 60).Max(r => r.Heights.Average());
                var low = rows.Where(r => r.Ms >= heard - 140 && r.Ms <= heard - 70).Min(r => r.Heights.Average());
                Assert.True(up > low + 2.5, $"kick {n}: up {up:0.00} px vs before {low:0.00} px");
                Assert.True(low < RestHeight + 1, $"kick {n}: did not fall back between kicks ({low:0.00} px)");
            }

            // Mid-flight: the tick that first sees a kick is on its way up, between rest and the peak.
            var climbs = rows.Zip(rows.Skip(1), (a, b) => (From: a.Heights.Average(), To: b.Heights.Average(), b.Ms))
                .Where(s => s.To > s.From + 1).ToList();
            Assert.NotEmpty(climbs);
            var peak = rows.Max(r => r.Heights.Average());
            Assert.Contains(climbs, c => c.To < peak - 0.3);
            Assert.All(eq.BarHeights, h => Assert.InRange(h, EqVisualizer.HeightForLevel(0), EqVisualizer.HeightForLevel(1)));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void HeldTone_KeepsTheBarsStill()
    {
        var rig = new Rig();
        var (eq, win) = Host(rig);
        try
        {
            eq.IsPlaying = true;
            float Chord(double t) => (float)(0.3 * Math.Sin(2 * Math.PI * 60 * t) + 0.2 * Math.Sin(2 * Math.PI * 440 * t));
            for (var i = 0; i < 50; i++) { rig.Feed(Chord); Tick(eq); }   // 1.5 s to settle
            var heights = Enumerable.Range(0, 50).Select(_ => { rig.Feed(Chord); return Tick(eq); }).ToArray();
            for (var b = 0; b < 5; b++)
            {
                var range = heights.Max(h => h[b]) - heights.Min(h => h[b]);
                Assert.True(range < 0.3, $"bar {b} moved {range:0.00} px on a held chord");
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void NoAudioYet_Rests_ThenFallsBackToTheOldMotion()
    {
        var (eq, win) = Host(null);
        try
        {
            eq.IsPlaying = true;
            var start = DateTime.UtcNow;
            double[] last = eq.BarHeights;
            while (DateTime.UtcNow - start < EqVisualizer.FallbackDelay - TimeSpan.FromMilliseconds(150))
            {
                last = Tick(eq);
                // One calm row: every bar the same height, at most the resting height.
                Assert.All(last, h => Assert.Equal(last[0], h, 6));
                Assert.InRange(last[0], 1.75, RestHeight + 1e-6);
            }
            Assert.InRange(last[0], RestHeight - 0.2, RestHeight + 1e-6);

            Thread.Sleep(250);
            var free = Tick(eq);
            Assert.True(free.Distinct().Count() > 1, $"no fallback motion: {string.Join(", ", free)}");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pause_FlattensAndStops_AndLeavingTheTreeStopsTheTimer()
    {
        var rig = new Rig();
        var (eq, win) = Host(rig);
        try
        {
            eq.IsPlaying = true;
            for (var i = 0; i < 25; i++) { rig.Feed(Kicks); Tick(eq); }
            eq.IsPlaying = false;
            Assert.True(Field<bool>(eq, "_flattening"));
            Thread.Sleep(450);
            Tick(eq);
            Assert.All(eq.BarHeights, h => Assert.Equal(1.75, h, 6));
            Assert.False(eq.IsAnimating);

            eq.IsPlaying = true;
            Assert.True(eq.IsAnimating);
            win.Content = null;   // the row leaves the tree
            Assert.False(eq.IsAnimating);
        }
        finally { win.Close(); }
    }
}
