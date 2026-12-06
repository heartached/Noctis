using CommunityToolkit.Mvvm.Input;

namespace Noctis.ViewModels;

/// <summary>
/// GitHub #281: the Library card's Formats rows and its Lossy songs row open the songs they
/// count (<see cref="FormatSongsViewModel"/>). Only a list: nothing here changes a file.
/// </summary>
public partial class StatisticsViewModel
{
    /// <summary>A Formats row or the Lossy songs row was clicked; the shell opens the list.
    /// The count is the row's, shown until the list has loaded.</summary>
    public event EventHandler<(FormatSongsScope Scope, int Count)>? SongListOpened;

    [RelayCommand]
    private void OpenFormat(StatsFormatRow? row)
    {
        if (row != null) SongListOpened?.Invoke(this, (FormatSongsScope.ForFormat(row.Label), row.Count));
    }

    [RelayCommand]
    private void OpenLossySongs() =>
        SongListOpened?.Invoke(this, (FormatSongsScope.Lossy, LibrarySummary.Quality.Lossy));
}
