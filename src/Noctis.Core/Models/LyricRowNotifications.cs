using System.ComponentModel;

namespace Noctis.Models;

/// <summary>
/// Batches the change notifications of lyric rows (<see cref="LyricLine"/>, <see cref="WordTiming"/>)
/// on the current thread while a <see cref="Defer"/> scope is open: the values change at once, and
/// each property that changed is announced once, with its final value, when the outermost scope
/// closes (or, for a scope opened with <c>keep</c>, at the next <see cref="Flush"/>), in the order
/// of its last change.
///
/// Owner 11-30: while the Settings sheet's still copy covers the desktop lyrics, the line engine
/// keeps running on the sync timer's samples but nothing of it can be seen; announced one by one,
/// every sample's sweep and line change reached the bound rows (~50 ms of UI thread for one minute,
/// over a second for ten, headless Debug). Only where the rows end matters to the views, once they
/// can be seen again. Outside a scope, and with nothing kept, notifications go out as they always
/// did.
/// </summary>
public static class LyricRowNotifications
{
    internal interface IDeferredNotifier
    {
        void RaiseDeferred(string? propertyName);
    }

    [ThreadStatic] private static int t_depth;
    [ThreadStatic] private static bool t_keep;
    [ThreadStatic] private static Dictionary<(IDeferredNotifier Row, string? Name), long>? t_pending;
    [ThreadStatic] private static long t_sequence;

    /// <summary>True while kept notifications wait for <see cref="Flush"/>.</summary>
    public static bool HasPending => t_pending is { Count: > 0 };

    /// <summary>Opens a scope; dispose it to announce what changed inside. With
    /// <paramref name="keep"/>, closing the outermost scope keeps them for <see cref="Flush"/> (or
    /// the next scope opened without it).</summary>
    public static IDisposable Defer(bool keep = false)
    {
        t_depth++;
        if (keep) t_keep = true;
        else if (t_depth == 1) t_keep = false;
        return new Scope();
    }

    /// <summary>Announces everything kept, now.</summary>
    public static void Flush()
    {
        t_keep = false;
        if (t_depth > 0 || t_pending is not { Count: > 0 } pending) return;
        var ordered = pending.OrderBy(static p => p.Value).Select(static p => p.Key).ToArray();
        pending.Clear();
        foreach (var (row, name) in ordered) row.RaiseDeferred(name);
    }

    /// <summary>Rows call this from OnPropertyChanged: true when the notification was deferred.</summary>
    internal static bool TryDefer(IDeferredNotifier row, PropertyChangedEventArgs e)
    {
        if (t_depth == 0) return false;
        (t_pending ??= new())[(row, e.PropertyName)] = ++t_sequence;
        return true;
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--t_depth > 0 || t_keep) return;
            Flush();
        }
    }
}
