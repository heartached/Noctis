using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Sync;

namespace Noctis.ViewModels;

// Discord 12-02 (Mistery): "a button to remove part of or the entirety of the play history" (plays
// logged while cleaning up a library). Play History offers it per play (the row's x), per day (the
// day heading's x) and for the whole list (Clear history, with a confirmation): the list is the
// chosen period and device, so All time and All devices clears everything.
//
// A removed play is gone from every figure: the page and the Wrap read only the log. It also comes
// off its song's play count, and "last played" goes back to the song's previous logged play
// (PlaySync.Uncount): the count was raised when the play was logged (PlayerViewModel.CountPlay,
// LibraryServerAdapter.ScrobbleAsync for a phone's), so the history and the counts keep agreeing.
// The removal is remembered (play_history.sync.json) and travels to linked computers, which take
// the play out and off the count too, so it never comes back from them.
public partial class StatisticsViewModel
{
    /// <summary>Asks before Clear history. Tests answer it; the app shows the confirmation dialog.</summary>
    internal Func<Views.ConfirmationRequest, Task<bool>> ConfirmClearHistory { get; set; } =
        async request => (await Views.ConfirmationDialog.ShowAsync(request)).Confirmed;

    [RelayCommand]
    private Task RemovePlay(StatsPlayRow? row) =>
        row?.PlayId is { } id ? RemovePlaysAsync(new[] { id }) : Task.CompletedTask;

    [RelayCommand]
    private Task RemoveDay(StatsDayHeader? day) =>
        day is { PlayIds.Count: > 0 } ? RemovePlaysAsync(day.PlayIds) : Task.CompletedTask;

    /// <summary>Every play in the Play History list: the chosen period's, of the chosen device (All
    /// time and All devices: the whole history). Asks first, with how many plays go.</summary>
    [RelayCommand]
    private async Task ClearHistory()
    {
        var shown = HistoryFeed.OfType<StatsPlayRow>().Count(p => p.PlayId != null);
        // The list's plays and the period's plays cut off within 30 s, which show nowhere: left
        // behind, the last of a burst counted again once its neighbours were gone (12-19).
        var ids = HistoryFeed.OfType<StatsDayHeader>().SelectMany(d => d.PlayIds).Concat(_shortPlayIds).Distinct().ToList();
        if (shown == 0 || ids.Count == 0) return;
        var confirmed = await ConfirmClearHistory(ClearHistoryRequest(shown));
        if (confirmed) await RemovePlaysAsync(ids);
    }

    /// <summary>Clear history's question, with how many plays go (the page's and Settings › Statistics').</summary>
    internal static Views.ConfirmationRequest ClearHistoryRequest(int shown) => new(
        Loc.T("Stats.ClearMessage"),
        Title: Loc.T("Stats.ClearTitle"),
        Details: new[] { PlaysLabel(shown) },
        Note: Loc.T("Stats.ClearNote"),
        ConfirmText: Loc.T("Stats.ClearHistory"));

    /// <summary>
    /// What Clear history takes for a period, from a report built with every play of it (the page's
    /// list): its plays (<c>Shown</c> of them listed) and the period's plays cut off within 30 s.
    /// Settings › Statistics lists only the newest few, so it asks this of a full report.
    /// </summary>
    internal static (int Shown, List<Guid> Ids) HistoryPlays(ListeningReport report)
    {
        var shown = report.Recent.Count(p => p.Event.Id != null);
        var ids = report.Recent.Where(p => p.Event.Id != null).Select(p => p.Event.Id!.Value)
            .Concat(report.ShortRecent.Where(e => e.Id != null).Select(e => e.Id!.Value))
            .Distinct().ToList();
        return (shown, ids);
    }

    /// <summary>The period's plays cut off within 30 s, from the last refresh.</summary>
    private IReadOnlyList<Guid> _shortPlayIds = Array.Empty<Guid>();

    /// <summary>The period's cut-off plays by local day.</summary>
    private static Dictionary<DateTime, List<Guid>> ShortPlayIdsByDay(ListeningReport report)
    {
        var byDay = new Dictionary<DateTime, List<Guid>>();
        foreach (var e in report.ShortRecent)
        {
            if (e.Id is not { } id) continue;
            var day = e.PlayedAtUtc.ToLocalTime().Date;
            if (!byDay.TryGetValue(day, out var ids)) byDay[day] = ids = new List<Guid>();
            ids.Add(id);
        }
        return byDay;
    }

    /// <summary>The ids of the feed's plays <paramref name="from"/> up to <paramref name="to"/> (one
    /// day), and that day's plays cut off within 30 s (<paramref name="cutOff"/>).</summary>
    private static IReadOnlyList<Guid> PlayIdsOf(ListeningReport report, int from, int to, List<Guid>? cutOff = null)
    {
        var ids = new List<Guid>(to - from + (cutOff?.Count ?? 0));
        for (var i = from; i < to; i++)
            if (report.Recent[i].Event.Id is { } id) ids.Add(id);
        if (cutOff != null) ids.AddRange(cutOff);
        return ids;
    }

    /// <summary>Takes the plays out of the log and off their songs' counts, saves the songs, refreshes.</summary>
    internal async Task RemovePlaysAsync(IReadOnlyCollection<Guid> ids)
    {
        if (await RemovePlaysAsync(_playHistory, _library, ids) == 0) return;
        await RefreshAsync();
    }

    /// <summary>The removal itself (the page's and Settings › Statistics' Clear history): out of the
    /// log, off the songs' counts, the songs saved. Returns how many plays went.</summary>
    internal static async Task<int> RemovePlaysAsync(IPlayHistoryService playHistory, ILibraryService library, IReadOnlyCollection<Guid> ids)
    {
        var removed = playHistory.RemovePlays(ids);
        if (removed.Count == 0) return 0;
        var changed = PlaySync.Uncount(library.GetTrackById, removed, playHistory.Events);
        if (changed.Count > 0)
        {
            try { await library.SaveTrackUserStateAsync(changed); }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "Statistics.RemovePlays", ex.Message); }
        }
        DebugLog.Write("Statistics", $"removed {removed.Count} plays, {changed.Count} songs recounted");
        return removed.Count;
    }
}
