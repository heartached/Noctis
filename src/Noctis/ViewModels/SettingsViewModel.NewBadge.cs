using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Playlist page › NEW badge: how many days a track added to a playlist keeps its
/// NEW badge (11-23; it was always 7). The playlist rows read <see cref="PlaylistNewBadgeDays"/>
/// through one more binding on the badge's converter, so a change shows at once.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>One of <see cref="AppSettings.PlaylistNewBadgeDayChoices"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPlaylistNewBadgeDaysOption))]
    [NotifyPropertyChangedFor(nameof(PlaylistNewBadgeTip))]
    private int _playlistNewBadgeDays = 7;

    /// <summary>One length in the picker: "7 days".</summary>
    public sealed record NewBadgeDaysOption(int Days, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<NewBadgeDaysOption> PlaylistNewBadgeDayOptions
    {
        get => _playlistNewBadgeDayOptions;
        private set => SetProperty(ref _playlistNewBadgeDayOptions, value);
    }
    private IReadOnlyList<NewBadgeDaysOption> _playlistNewBadgeDayOptions = BuildPlaylistNewBadgeDayOptions();

    private static IReadOnlyList<NewBadgeDaysOption> BuildPlaylistNewBadgeDayOptions() =>
        AppSettings.PlaylistNewBadgeDayChoices
            .Select(d => new NewBadgeDaysOption(d, Loc.T($"Settings.NewBadgeDays{d}")))
            .ToList();

    public NewBadgeDaysOption? SelectedPlaylistNewBadgeDaysOption
    {
        get => _reselectingRebuiltPicker ? null : PlaylistNewBadgeDayOptions.FirstOrDefault(o => o.Days == PlaylistNewBadgeDays);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            PlaylistNewBadgeDays = value.Days;
        }
    }

    /// <summary>The badge's tooltip: "Added in the last 7 days".</summary>
    public string PlaylistNewBadgeTip => Loc.T("Playlist.AddedInLastTip",
        SelectedPlaylistNewBadgeDaysOption?.Label ?? Loc.T("Settings.NewBadgeDays7"));

    partial void OnPlaylistNewBadgeDaysChanged(int value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The UI language changed: the lengths and the tooltip read in it.</summary>
    private void RelabelPlaylistNewBadgeDays()
    {
        PlaylistNewBadgeDayOptions = BuildPlaylistNewBadgeDayOptions();
        ReselectRebuiltPicker(nameof(SelectedPlaylistNewBadgeDaysOption));
        OnPropertyChanged(nameof(PlaylistNewBadgeTip));
    }

    /// <summary>True while <see cref="ReselectRebuiltPicker"/> blanks a picker's selection.</summary>
    private bool _reselectingRebuiltPicker;

    /// <summary>
    /// Shows a picker's choice again after its options were rebuilt (a language switch). The
    /// ComboBox drops its selection with the old list, and its two-way binding reads the new
    /// choice back while the old list is still in place, so it is not selected, and raising the
    /// choice once more changed nothing: the picker stayed blank (seen headless, 12-19). Raised
    /// once as nothing and then as the choice, the ComboBox takes it. The getter returns null
    /// while <see cref="_reselectingRebuiltPicker"/> is set.
    /// </summary>
    private void ReselectRebuiltPicker(string selectedProperty)
    {
        _reselectingRebuiltPicker = true;
        try { OnPropertyChanged(selectedProperty); }
        finally { _reselectingRebuiltPicker = false; }
        OnPropertyChanged(selectedProperty);
    }
}
