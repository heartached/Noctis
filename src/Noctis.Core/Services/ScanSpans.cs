using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// Where a scan's or a cover pass's time goes, summed per step over every worker (tag reads,
/// picture reads, the wait for a re-encode's turn, the re-encode itself...). For the measurement
/// harness (ScanCoverMemoryProbe); off, it costs one field read per step.
/// </summary>
public static class ScanSpans
{
    public static volatile bool Enabled;

    private static readonly ConcurrentDictionary<string, long[]> Totals = new(StringComparer.Ordinal);

    /// <summary>A start stamp for <see cref="Add"/>; 0 while off.</summary>
    public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Adds the time since <paramref name="start"/> to <paramref name="step"/>.</summary>
    public static void Add(string step, long start)
    {
        if (start == 0) return;
        var total = Totals.GetOrAdd(step, static _ => new long[2]);
        Interlocked.Add(ref total[0], Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref total[1]);
    }

    public static void Reset() => Totals.Clear();

    /// <summary>"step=summed ms/count" for every step seen, summed over all workers.</summary>
    public static string Report()
    {
        var sb = new StringBuilder();
        foreach (var (step, total) in Totals.OrderBy(t => t.Key, StringComparer.Ordinal))
            sb.Append($"{step}={total[0] * 1000.0 / Stopwatch.Frequency:0}ms/{total[1]} ");
        return sb.ToString().TrimEnd();
    }
}
