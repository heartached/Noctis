using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-14, "Baby Be Mine": on a start-tag-only LRC with adlibs in brackets, words
/// jumped to sung in one frame instead of sweeping, (a) when the next line started while
/// this line's adlib (or last words) were still to come, and (b) when the other voice's
/// tag cut a word to a few hundredths or ended it before it began. The lines are the
/// song's own, from its sidecar file.
/// </summary>
public class LyricsAdlibSnapTests
{
    private const string Lrc =
        "[03:12.59]<03:12.59>There's <03:13.06>no <03:13.32>more <03:13.45>I <03:13.61>can <03:13.87>say\n" +
        "[03:14.29]<03:14.29>So <03:14.53>baby, <03:14.84>be <03:15.03>mine <03:16.17>(Baby, <03:16.52>you <03:16.79>got <03:17.22>to <03:17.32>be <03:17.42>mine)\n" +
        "[03:16.77]<03:16.77>Ow! <03:17.15>(Tell <03:17.64>me <03:17.91>that <03:18.19>you <03:18.47>love <03:18.87>me <03:19.49>all <03:19.85>the <03:20.16>time)\n" +
        "[03:19.17]<03:19.17>And <03:19.41>girl, <03:19.79>I'll <03:20.04>give <03:20.31>you <03:20.57>all <03:20.76>I <03:21.01>got <03:21.24>to <03:21.41>give <03:21.47>(Say <03:21.92>you're <03:22.20>thinking <03:22.73>of <03:23.13>me)\n" +
        "[03:22.93]<03:22.93>So <03:23.33>baby, <03:23.96>be <03:24.17>mine <03:25.06>(All <03:25.47>the <03:26.00>time)\n" +
        "[03:25.90]<03:25.90>Show <03:26.42>me <03:26.68>how <03:26.99>it <03:27.15>should <03:27.82>be, <03:28.17>hold <03:28.64>me <03:28.78>tight\n" +
        "[03:27.81]<03:27.81>You're <03:28.53>everything <03:29.10>this <03:29.35>world <03:29.60>could <03:29.85>be <03:30.32>(Every <03:30.93>night)\n" +
        "[03:30.20]<03:30.20>The <03:30.42>reason <03:30.69>that <03:30.93>I <03:31.09>live <03:31.43>(It's <03:31.83>alright, <03:32.51>every <03:33.06>night)\n" +
        "[03:43.37]<03:43.37>(Show <03:43.95>me <03:44.23>how <03:44.53>it <03:44.68>should <03:45.35>be, <03:45.64>hold <03:45.99>me <03:46.25>tight) <03:45.35>You're <03:45.88>everything <03:46.44>this <03:46.68>world <03:46.99>could <03:47.25>be <03:47.49>to <03:47.66>me\n" +
        "[03:50.00]<03:50.00>End <03:51.00>";

    [Fact]
    public void NoWordJumpsToSung_WhileItIsStillToBeSung()
    {
        var path = Environment.GetEnvironmentVariable("NOCTIS_PROBE_LRC");
        var lines = LrcParser.Parse(!string.IsNullOrEmpty(path) && File.Exists(path) ? File.ReadAllText(path) : Lrc);
        var t = new LyricsTimeline(lines, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(280));
        var prev = new Dictionary<WordTiming, double>();
        var snaps = new List<string>();
        var last = lines[^1].Timestamp!.Value.TotalMilliseconds + 3000;
        for (double ms = 0; ms < last; ms += 10)
        {
            var pos = TimeSpan.FromMilliseconds(ms);
            t.Update(pos);
            t.Lead(pos, TimeSpan.FromMilliseconds(700));
            for (int li = 0; li < lines.Count; li++)
            {
                var l = lines[li];
                foreach (var (words, tag) in new[] { (l.Words, "main"), (l.BackgroundWords, "adlib") })
                {
                    if (words == null) continue;
                    foreach (var w in words)
                    {
                        var p = Math.Clamp(w.Progress, 0, 1);
                        prev.TryGetValue(w, out var was);
                        if (p - was > 0.4)
                            snaps.Add($"t={ms / 1000:F2} line {li} {tag} '{w.Text.Trim()}' start={w.Start.TotalSeconds:F2} end={w.End?.TotalSeconds:F2} {was:F2}->{w.Progress:F2} active={l.IsActive}");
                        prev[w] = p;
                    }
                }
            }
        }
        if (!string.IsNullOrEmpty(path)) File.WriteAllLines(path + ".probe.txt", snaps);
        Assert.True(snaps.Count == 0, string.Join("\n", snaps));
    }

    [Fact]
    public void AWordCutShortByTheOtherVoice_IsNotEndedByThatTag()
    {
        var lines = LrcParser.Parse(Lrc);
        // "give <03:21.47>(Say": 60 ms, the adlib's tag.
        var give = lines[3].Words![^1];
        Assert.Equal("give", give.Text.Trim());
        Assert.Null(give.End);
        // "tight) <03:45.35>You're": the main row resumes before the adlib word began.
        var tight = lines[8].BackgroundWords![^1];
        Assert.Equal(TimeSpan.FromMilliseconds(226250), tight.Start);
        Assert.Null(tight.End);
        // A word the adlib follows after a real length keeps that tag as its end.
        Assert.Equal(TimeSpan.FromMilliseconds(196170), lines[1].Words![^1].End);
    }
}
