using System.Diagnostics;

namespace Noctis.Services.MetadataSearch;

/// <summary>
/// One provider's search time budget (<see cref="IMetadataProvider.Timeout"/>), counting only
/// the time the provider works, not the time its requests queue for a slot of the service's
/// <see cref="RequestPacer"/>. Lead review 11-30: Apple is paced at ~20 requests a minute
/// (<see cref="RequestPacer.AppleMusic"/>); the pacer queues a burst, but the 12 s budget ran
/// on while a search waited its turn, so a few quick searches in a row ended "Apple Music
/// timed out". Flows to the provider's requests through an async-local.
/// </summary>
internal sealed class ProviderBudget
{
    private static readonly AsyncLocal<ProviderBudget?> s_current = new();

    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts;
    private TimeSpan _left;
    private long _since;
    private int _paused;

    private ProviderBudget(CancellationTokenSource cts, TimeSpan budget)
    {
        _cts = cts;
        _left = budget;
        _since = Stopwatch.GetTimestamp();
        cts.CancelAfter(budget);
    }

    /// <summary>The budget of the provider search this code runs in, if any.</summary>
    public static ProviderBudget? Current => s_current.Value;

    /// <summary>Starts <paramref name="budget"/> on <paramref name="cts"/> for the calling
    /// flow (and what it starts from here on).</summary>
    public static ProviderBudget Start(CancellationTokenSource cts, TimeSpan budget)
        => s_current.Value = new ProviderBudget(cts, budget);

    /// <summary>Stops the clock until the returned handle is disposed (nested pauses count).</summary>
    public IDisposable Pause()
    {
        lock (_gate)
        {
            if (_paused++ == 0)
            {
                _left -= Stopwatch.GetElapsedTime(_since);
                Set(Timeout.InfiniteTimeSpan);
            }
        }
        return new Resume(this);
    }

    private void Unpause()
    {
        lock (_gate)
        {
            if (--_paused != 0) return;
            _since = Stopwatch.GetTimestamp();
            Set(_left > TimeSpan.Zero ? _left : TimeSpan.Zero);
        }
    }

    private void Set(TimeSpan delay)
    {
        try { _cts.CancelAfter(delay); }
        catch (ObjectDisposedException) { /* the provider's search is over */ }
    }

    private sealed class Resume(ProviderBudget owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Unpause();
        }
    }
}
