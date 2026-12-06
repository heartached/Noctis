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
        var ids = HistoryFeed.OfType<StatsDayHeader>().SelectMany(d => d.PlayIds).Distinct().ToList();
        if (ids.Count == 0) return;
        var confirmed = await ConfirmClearHistory(new Views.ConfirmationRequest(
            Loc.T("Stats.ClearMessage"),
            Title: Loc.T("Stats.ClearTitle"),
            Details: new[] { PlaysLabel(ids.Count) },
            Note: Loc.T("Stats.ClearNote"),
            ConfirmText: Loc.T("Stats.ClearHistory")));
        if (confirmed) await RemovePlaysAsync(ids);
    }

    /// <summary>The ids of the feed's plays <paramref name="from"/> up to <paramref name="to"/> (one day).</summary>
    private static IReadOnlyList<Guid> PlayIdsOf(ListeningReport report, int from, int to)
    {
        var ids = new List<Guid>(to - from);
        for (var i = from; i < to; i++)
            if (report.Recent[i].Event.Id is { } id) ids.Add(id);
        return ids;
    }

    /// <summary>Takes the plays out of the log and off their songs' counts, saves the songs, refreshes.</summary>
    internal async Task RemovePlaysAsync(IReadOnlyCollection<Guid> ids)
    {
        var removed = _playHistory.RemovePlays(ids);
        if (removed.Count == 0) return;
        var changed = PlaySync.Uncount(_library.GetTrackById, removed, _playHistory.Events);
        if (changed.Count > 0)
        {
            try { await _library.SaveTrackUserStateAsync(changed); }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "Statistics.RemovePlays", ex.Message); }
        }
        DebugLog.Write("Statistics", $"removed {removed.Count} plays, {changed.Count} songs recounted");
        await RefreshAsync();
    }
}
