using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The name every way into the story shows, "2026 Wrapped" (owner 12-20): the Settings ›
/// Statistics row, the Statistics page button and the Wrap's button. The year follows
/// <see cref="RecapSeason.StoryYear"/>; until the listening has been looked at (once a day, off
/// the UI thread) it is the clock's guess, which only the "too little listening last year" case
/// changes. The words follow the UI language.
/// </summary>
public sealed partial class RecapOffer : ObservableObject
{
    public static RecapOffer Instance { get; } = new(() => DateTime.Now);

    private readonly Func<DateTime> _now;
    private DateTime? _checkedOn;
    private int _generation;

    internal RecapOffer(Func<DateTime> now)
    {
        _now = now;
        _year = RecapSeason.StoryYear(now(), _ => true);
        Loc.Instance.CultureChanged += (_, _) => OnPropertyChanged(nameof(Name));
    }

    /// <summary>The year the story opens on.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name))] private int _year;

    /// <summary>"2026 Wrapped".</summary>
    public string Name => NameOf(Year);

    /// <summary>The story's name for <paramref name="year"/>, as its label reads.</summary>
    public static string NameOf(int year) =>
        Loc.T("Recap.LabelFormat", Loc.T("Recap.Name"), RecapSeason.PeriodOf(year).Label(Loc.Instance.Culture));

    /// <summary>
    /// Whether <paramref name="year"/> has enough listening for a story, read as the story reads
    /// it: a finished year from the Wrap's saved figures when it has them, otherwise from the log.
    /// Off the UI thread.
    /// </summary>
    internal static bool HasEnough(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyDictionary<Guid, Track> tracksById,
        IWrapArchiveService? archive, IReadOnlyList<WrapDay>? savedDays, int year, DateTime nowLocal)
    {
        var period = RecapSeason.PeriodOf(year);
        var saved = period.End <= new DateTime(nowLocal.Year, 1, 1) ? archive?.GetPeriod(period) : null;
        var stats = saved ?? WrapStatsBuilder.Build(events, tracksById, period, nowLocal, savedDays);
        return RecapSeason.IsEnough(stats);
    }

    /// <summary>Looks at the listening (at most once a day; <paramref name="force"/> again).</summary>
    public Task Refresh(IPlayHistoryService history, IReadOnlyList<Track> tracks, IWrapArchiveService? archive, bool force = false)
    {
        var now = _now();
        if (!force && _checkedOn == now.Date) return Task.CompletedTask;
        _checkedOn = now.Date;
        var generation = ++_generation;
        var events = history.Events;
        var snapshot = tracks.ToArray();
        return RefreshAsync(generation, events, snapshot, archive, now);
    }

    private async Task RefreshAsync(int generation, IReadOnlyList<PlayHistoryEvent> events, Track[] tracks,
        IWrapArchiveService? archive, DateTime now)
    {
        int year;
        try
        {
            year = await Task.Run(() =>
            {
                var byId = new Dictionary<Guid, Track>(tracks.Length);
                foreach (var t in tracks) byId[t.Id] = t;
                return RecapSeason.StoryYear(now, y => HasEnough(events, byId, archive, archive?.Days, y, now));
            });
        }
        catch (Exception ex)
        {
            DebugLogger.Log(DebugLogger.Category.UI, DebugLogger.Level.Warn, "Wrapped year check failed", ex.Message);
            return;
        }
        if (generation == _generation) Year = year;
    }
}
