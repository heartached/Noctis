using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Statistics › Top Playlists (Discord 12-05, Mistery: "which playlist you've listened to most
/// or what time do you play a specific playlist"): plays and listening time per playlist in the
/// page's period, and for the chosen one the Listening by Hour chart of its plays alone.
///
/// A play knows its playlist from the day the log started recording it
/// (<see cref="PlayHistoryEvent.PlaylistId"/>): plays started from a playlist on this computer,
/// smart playlists included. Older plays, and plays a phone reports, have none; the section
/// says from when it counts instead of guessing.
/// </summary>
public partial class StatisticsViewModel
{
    /// <summary>The library's playlists now (names that changed, covers). Set by the shell; a
    /// playlist not there any more keeps the name its last play logged.</summary>
    public Func<IReadOnlyList<Playlist>>? PlaylistSource { get; set; }

    /// <summary>Top Playlists, as <see cref="StatsTopList"/> rows: plays, and listening time under the name.</summary>
    public BulkObservableCollection<StatsRankRow> TopPlaylists { get; } = new();

    /// <summary>The chosen playlist's plays per hour of the day.</summary>
    public BulkObservableCollection<StatsHourBar> PlaylistHourBars { get; } = new();

    [ObservableProperty] private bool _hasPlaylistPlays;
    /// <summary>From when plays know their playlist, shown when the period reaches back past it.</summary>
    [ObservableProperty] private string _playlistsNote = "";
    [ObservableProperty] private string _playlistHoursTitle = "";
    [ObservableProperty] private string _playlistPeakText = "";

    private List<PlaylistStat> _playlistStats = new();
    private Guid? _selectedPlaylistId;

    /// <summary>The playlist whose hours are shown.</summary>
    public Guid? SelectedPlaylistId => _selectedPlaylistId;

    /// <summary>One Top Playlists row with what its chart shows.</summary>
    internal sealed class PlaylistStat
    {
        public Guid Id;
        public string Name = "";
        public int Plays;
        public long ListenedTicks;
        public int[] Hours = new int[24];
        public StatsRankRow Row = new();
        public List<StatsHourBar> HourBars = new();
        public string PeakText = "";
    }

    internal sealed class PlaylistsResult
    {
        public List<PlaylistStat> Items = new();
        public string Note = "";
    }

    /// <summary>A row of Top Playlists was tapped: show that playlist's hours.</summary>
    [RelayCommand]
    private void SelectPlaylist(StatsRankRow? row)
    {
        if (row == null || _playlistStats.FirstOrDefault(p => ReferenceEquals(p.Row, row)) is not { } stat) return;
        ShowPlaylistHours(stat);
    }

    private void ShowPlaylistHours(PlaylistStat? stat)
    {
        // The picked row is marked: rows are immutable, so a changed one is rebuilt with the mark.
        var changed = false;
        foreach (var p in _playlistStats)
        {
            var row = WithPicked(p.Row, p.Id == stat?.Id);
            if (ReferenceEquals(row, p.Row)) continue;
            p.Row = row;
            changed = true;
        }
        if (changed) TopPlaylists.ReplaceAll(_playlistStats.Select(p => p.Row));
        _selectedPlaylistId = stat?.Id;
        PlaylistHourBars.ReplaceAll(stat?.HourBars ?? new List<StatsHourBar>());
        PlaylistHoursTitle = stat == null ? "" : Loc.T("Stats.PlaylistHours", stat.Name);
        PlaylistPeakText = stat?.PeakText ?? "";
        OnPropertyChanged(nameof(SelectedPlaylistId));
    }

    private static StatsRankRow WithPicked(StatsRankRow r, bool picked) => r.IsPicked == picked ? r : new StatsRankRow
    {
        Rank = r.Rank, Title = r.Title, Subtitle = r.Subtitle, PlaysText = r.PlaysText, Plays = r.Plays,
        ArtworkPath = r.ArtworkPath, Fraction = r.Fraction, AlbumId = r.AlbumId, IsLinked = r.IsLinked, IsPicked = picked,
    };

    private IReadOnlyList<Playlist> PlaylistsNow()
    {
        try { return PlaylistSource?.Invoke() ?? Array.Empty<Playlist>(); }
        catch (Exception) { return Array.Empty<Playlist>(); }
    }

    /// <summary>
    /// Plays per playlist in the period (the report's plays: the 30-second rule, skips counted
    /// as plays and no time, as every figure on the page), most played first, ties to the more
    /// listened. Pure: off the UI thread.
    /// </summary>
    internal static PlaylistsResult ComputePlaylists(IReadOnlyList<PlayHistoryEvent> events, ListeningReport report,
        IReadOnlyList<Playlist>? playlists)
    {
        var result = new PlaylistsResult();
        var byId = new Dictionary<Guid, PlaylistStat>();
        // Newest first: the first name seen is the latest one logged.
        foreach (var play in report.Recent)
        {
            if (play.Event.PlaylistId is not { } id) continue;
            if (!byId.TryGetValue(id, out var stat))
                byId[id] = stat = new PlaylistStat { Id = id, Name = play.Event.PlaylistName ?? "" };
            stat.Plays++;
            stat.ListenedTicks += play.ListenedTicks;
            stat.Hours[play.PlayedLocal.Hour]++;
        }

        var current = new Dictionary<Guid, Playlist>();
        foreach (var p in playlists ?? Array.Empty<Playlist>()) current.TryAdd(p.Id, p);

        var ranked = byId.Values
            .OrderByDescending(s => s.Plays)
            .ThenByDescending(s => s.ListenedTicks)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(ListeningReportBuilder.TopListCount)
            .ToList();
        var max = ranked.Count > 0 ? ranked[0].Plays : 0;
        for (var i = 0; i < ranked.Count; i++)
        {
            var s = ranked[i];
            current.TryGetValue(s.Id, out var playlist);
            if (!string.IsNullOrWhiteSpace(playlist?.Name)) s.Name = playlist!.Name;
            s.Row = new StatsRankRow
            {
                Rank = i + 1,
                Title = s.Name,
                Subtitle = FormatDuration(TimeSpan.FromTicks(s.ListenedTicks)),
                PlaysText = PlaysLabel(s.Plays),
                Plays = s.Plays,
                ArtworkPath = NonEmpty(playlist?.CoverArtPath),
                Fraction = max > 0 ? (double)s.Plays / max : 0,
                // Hover and a hand: a tap shows its hours.
                IsLinked = true,
            };
            (s.HourBars, s.PeakText) = HourChart(s.Hours);
        }
        result.Items = ranked;

        // From when plays know their playlist: the first logged play that does. Said when the
        // period reaches back before it (or nothing has been recorded yet).
        DateTime? since = null;
        foreach (var e in events)
            if (e.PlaylistId != null) { since = e.PlayedAtUtc.ToLocalTime(); break; }
        if (since == null)
            result.Note = report.LoggedPlays > 0 ? Loc.T("Stats.PlaylistsFromNowOn") : "";
        else if (report.StartLocal is not { } start || start < since.Value.Date)
            result.Note = Loc.T("Stats.PlaylistsSince", ShortDate(since.Value));
        return result;
    }

    /// <summary>The section's figures; the chosen playlist stays chosen while it is still listed.</summary>
    private void ApplyPlaylists(PlaylistsResult r)
    {
        var picked = r.Items.FirstOrDefault(p => p.Id == _selectedPlaylistId) ?? r.Items.FirstOrDefault();
        foreach (var p in r.Items) p.Row = WithPicked(p.Row, ReferenceEquals(p, picked));
        _playlistStats = r.Items;
        TopPlaylists.ReplaceAll(r.Items.Select(p => p.Row));
        HasPlaylistPlays = r.Items.Count > 0;
        PlaylistsNote = r.Note;
        ShowPlaylistHours(picked);
    }
}
