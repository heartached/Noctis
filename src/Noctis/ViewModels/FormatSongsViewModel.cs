using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// What a Statistics song list shows (GitHub #281): the songs of one Formats row (the label
/// the row shows, <see cref="StatisticsViewModel.FormatLabel"/>), or every lossy song
/// (<see cref="Track.IsLossless"/> false). The rows and the lists use the same test, so a song
/// counted under a row is in that row's list and in no other.
/// </summary>
public sealed record FormatSongsScope
{
    /// <summary>The Formats row's label; null for the lossy list.</summary>
    public string? Format { get; private init; }

    public bool IsLossy => Format == null;

    public static FormatSongsScope Lossy { get; } = new();

    public static FormatSongsScope ForFormat(string label) => new() { Format = label };

    public bool Contains(Track track) =>
        IsLossy ? !track.IsLossless : string.Equals(StatisticsViewModel.FormatLabel(track), Format, StringComparison.Ordinal);
}

/// <summary>
/// GitHub #281: the songs of one format, or every lossy song, opened from the Statistics
/// page's Formats rows. The Songs list narrowed to the scope (same rows, columns, menus,
/// selection, double-click to play), with the Format and Bitrate columns shown. It follows
/// library changes while shown, as the Songs page does. Read-only: it only lists the songs.
/// </summary>
public sealed partial class FormatSongsViewModel : LibrarySongsViewModel, Helpers.LibraryColumns.IOwnColumns
{
    private readonly PlayerViewModel _player;

    /// <summary>The columns these lists show, whatever the Songs page shows. The header menu
    /// hides or shows them for this list only.</summary>
    public static IReadOnlyList<string> ShownColumns { get; } = ["Format", "Bitrate"];

    private readonly HashSet<string> _hiddenColumns = new(StringComparer.Ordinal);

    public bool Owns(string key) => ShownColumns.Contains(key);

    public bool IsShown(string key) => !_hiddenColumns.Contains(key);

    public void SetShown(string key, bool shown)
    {
        if (shown) _hiddenColumns.Remove(key);
        else _hiddenColumns.Add(key);
    }

    public FormatSongsScope ScopeInfo { get; }

    /// <summary>"MP3" or "Lossy songs".</summary>
    public string ScopeName => ScopeInfo.Format ?? Loc.T("Stats.LossySongs");

    /// <summary>"MP3 · 1,204 songs": the top bar's title beside Back.</summary>
    [ObservableProperty] private string _headerText;

    /// <param name="expectedCount">The row's count, shown until the list has loaded.</param>
    public FormatSongsViewModel(FormatSongsScope scope, ILibraryService library, PlayerViewModel player,
        SidebarViewModel sidebar, IPersistenceService persistence, int expectedCount = -1)
        // No settings: the Songs page's saved sort stays its own.
        : base(library, player, sidebar, persistence, settings: null)
    {
        ScopeInfo = scope;
        _player = player;
        Scope = scope.Contains;
        _headerText = expectedCount >= 0 ? Header(expectedCount) : ScopeName;
        // The lossy list is for finding songs to replace: lowest bitrate first.
        if (scope.IsLossy)
        {
            SortColumn = "Bitrate";
            SortAscending = true;
        }
        FilteredTracks.CollectionChanged += (_, _) => HeaderText = Header(AllTracks.Count);
    }

    private string Header(int count) =>
        $"{ScopeName} · {(count == 1 ? Loc.T("LibrarySongs.SummarySong") : Loc.Plural("LibrarySongs.SummarySongs", count))}";

    [RelayCommand]
    private void PlayAll()
    {
        var tracks = FilteredTracks.ToList();
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.Section(PlaySourceKind.Songs)).PlayAll(tracks);
    }
}
