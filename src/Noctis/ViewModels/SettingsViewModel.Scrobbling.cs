using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.ViewModels;

/// <summary>One row of Settings › Integrations › Scrobbling › Not scrobbled: a "don't scrobble"
/// key (<see cref="ScrobbleExclusionKeys"/>) as the user knows it.</summary>
public sealed record NotScrobbledEntry(string Key, string Title, string Subtitle, string Kind)
{
    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
}

/// <summary>
/// GitHub #291, the Scrobbling card both services share (Settings › Integrations, under the
/// Last.fm and ListenBrainz rows): "Scrobble after" (<see cref="AppSettings.ScrobbleThresholdPercent"/>),
/// "Show Now Playing" (<see cref="AppSettings.ScrobbleNowPlaying"/>) and "Not scrobbled", the
/// songs, albums and artists the menus' "Don't Scrobble This …" set, each with a way back.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>One row of the "Scrobble after" picker.</summary>
    public sealed record ScrobbleThresholdOption(int Percent, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>See <see cref="AppSettings.ScrobbleThresholdPercent"/>; MainWindowViewModel reads it
    /// when a song is left.</summary>
    [ObservableProperty] private int _scrobbleThresholdPercent = 50;

    /// <summary>See <see cref="AppSettings.ScrobbleNowPlaying"/>; MainWindowViewModel reads it when a
    /// song starts.</summary>
    [ObservableProperty] private bool _scrobbleNowPlaying = true;

    public IReadOnlyList<ScrobbleThresholdOption> ScrobbleThresholdOptions
    {
        get => _scrobbleThresholdOptions;
        private set => SetProperty(ref _scrobbleThresholdOptions, value);
    }
    private IReadOnlyList<ScrobbleThresholdOption> _scrobbleThresholdOptions = BuildScrobbleThresholdOptions();

    private static IReadOnlyList<ScrobbleThresholdOption> BuildScrobbleThresholdOptions() =>
        AppSettings.ScrobbleThresholdChoices
            .Select(p => new ScrobbleThresholdOption(p, p == ScrobblePlayClock.LastFmPercent
                ? Loc.T("Settings.ScrobbleAfterLastFm")
                : Loc.T("Settings.ScrobbleAfterPercent", p)))
            .ToList();

    public ScrobbleThresholdOption? SelectedScrobbleThresholdOption
    {
        get => ScrobbleThresholdOptions.FirstOrDefault(o => o.Percent == ScrobbleThresholdPercent);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            ScrobbleThresholdPercent = value.Percent;
        }
    }

    partial void OnScrobbleThresholdPercentChanged(int value)
    {
        var snapped = AppSettings.SnapScrobbleThreshold(value);
        if (snapped != value)
        {
            ScrobbleThresholdPercent = snapped;
            return;
        }
        OnPropertyChanged(nameof(SelectedScrobbleThresholdOption));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnScrobbleNowPlayingChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    // ── Settings plumbing (LoadAsync / SyncToSettings / ResetSettingsToDefaults / language) ──

    private void LoadScrobbleRuleSettings(AppSettings s)
    {
        ScrobbleThresholdPercent = AppSettings.SnapScrobbleThreshold(s.ScrobbleThresholdPercent);
        ScrobbleNowPlaying = s.ScrobbleNowPlaying;
        OnScrobbleExclusionsChanged();
    }

    private void SaveScrobbleRuleSettings(AppSettings s)
    {
        s.ScrobbleThresholdPercent = AppSettings.SnapScrobbleThreshold(ScrobbleThresholdPercent);
        s.ScrobbleNowPlaying = ScrobbleNowPlaying;
    }

    private void ResetScrobbleRuleSettings(AppSettings defaults)
    {
        ScrobbleThresholdPercent = defaults.ScrobbleThresholdPercent;
        ScrobbleNowPlaying = defaults.ScrobbleNowPlaying;
        IsNotScrobbledListOpen = false;
        OnScrobbleExclusionsChanged();
        // Integrations design C: the own-server field folds away again, as on a fresh install.
        IsListenBrainzServerFieldShown = false; // the address itself is reset to blank with the account
    }

    private void RelabelScrobbleRules()
    {
        ScrobbleThresholdOptions = BuildScrobbleThresholdOptions();
        OnPropertyChanged(nameof(SelectedScrobbleThresholdOption));
        OnPropertyChanged(nameof(NotScrobbledToggleLabel));
        OnScrobbleExclusionsChanged(raise: false);
        RaiseIntegrationTiles();
        RaiseAccountTiles();
    }

    // ── Not scrobbled ──

    /// <summary>Raised on the UI thread when a "don't scrobble" key was added or removed (a menu,
    /// this list, a load or a reset). Settings' own list follows it; so can anything else.</summary>
    public event EventHandler? ScrobbleExclusionsChanged;

    /// <summary>The list under "Not scrobbled", filled while it is open (resolved once per open and
    /// again after each change, see <see cref="BuildNotScrobbledEntries"/>).</summary>
    public BulkObservableCollection<NotScrobbledEntry> NotScrobbledEntries { get; } = new();

    [ObservableProperty] private bool _isNotScrobbledListOpen;

    public bool HasNotScrobbled => _scrobbleExclusions.Count > 0;

    /// <summary>"2 songs, 1 album, 3 artists", or the line saying there are none.</summary>
    public string NotScrobbledSummary => BuildNotScrobbledSummary(_scrobbleExclusions);

    /// <summary>The Show / Hide label of the row's button.</summary>
    public string NotScrobbledToggleLabel => Loc.T(IsNotScrobbledListOpen ? "Settings.NotScrobbledHide" : "Settings.NotScrobbledShow");

    partial void OnIsNotScrobbledListOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(NotScrobbledToggleLabel));
        if (value) RebuildNotScrobbledEntries();
        else NotScrobbledEntries.ReplaceAll(Array.Empty<NotScrobbledEntry>());
    }

    [RelayCommand]
    private void ToggleNotScrobbledList() => IsNotScrobbledListOpen = !IsNotScrobbledListOpen && HasNotScrobbled;

    /// <summary>The row's button: the same as the menu's "Scrobble This … Again".</summary>
    [RelayCommand]
    private void ResumeScrobbling(NotScrobbledEntry? entry)
    {
        if (entry != null) SetScrobbleExcluded(entry.Key, false);
    }

    private void OnScrobbleExclusionsChanged(bool raise = true)
    {
        OnPropertyChanged(nameof(NotScrobbledSummary));
        OnPropertyChanged(nameof(HasNotScrobbled));
        if (!HasNotScrobbled) IsNotScrobbledListOpen = false;
        else if (IsNotScrobbledListOpen) RebuildNotScrobbledEntries();
        if (raise) ScrobbleExclusionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildNotScrobbledSummary(IReadOnlyCollection<string> keys)
    {
        int songs = 0, albums = 0, artists = 0;
        foreach (var key in keys)
        {
            if (key.StartsWith(ScrobbleExclusionKeys.TrackPrefix, StringComparison.OrdinalIgnoreCase)) songs++;
            else if (key.StartsWith(ScrobbleExclusionKeys.AlbumPrefix, StringComparison.OrdinalIgnoreCase)) albums++;
            else if (key.StartsWith(ScrobbleExclusionKeys.ArtistPrefix, StringComparison.OrdinalIgnoreCase)) artists++;
        }
        var parts = new List<string>(3);
        if (songs > 0) parts.Add(Loc.Plural("Count.Songs", songs));
        if (albums > 0) parts.Add(Loc.Plural("Count.Albums", albums));
        if (artists > 0) parts.Add(Loc.Plural("Settings.NotScrobbledArtists", artists));
        return parts.Count == 0 ? Loc.T("Settings.NotScrobbledNone") : string.Join(Loc.T("Settings.NotScrobbledJoin"), parts);
    }

    private void RebuildNotScrobbledEntries()
    {
        var started = Stopwatch.GetTimestamp();
        NotScrobbledEntries.ReplaceAll(BuildNotScrobbledEntries(_scrobbleExclusions.ToList(), _library, _playHistory));
        Services.UiStallWatchdog.ReportIfSlow("NotScrobbledList", started);
    }

    /// <summary>
    /// Each key as the user knows it: a song by its title and artist, an album by its name and
    /// artist (both through the library's id index), an artist by the name the library spells
    /// it with (the key is lowercased). A song no longer in the library is named from the play
    /// log when it was ever played here, else by a plain line; so is an album (its id hashes the
    /// name, it can't be read back). The lookups are built once per call, never per row, so a
    /// long list over a big library stays cheap (500 keys over 50,000 songs: see
    /// ScrobbleSettingsTests.NotScrobbledList_500Keys_On50000Songs_IsCheap). Songs first, then
    /// albums, then artists, each by title.
    /// </summary>
    internal static List<NotScrobbledEntry> BuildNotScrobbledEntries(IReadOnlyCollection<string> keys,
        Services.ILibraryService library, Services.IPlayHistoryService? playHistory)
    {
        var songs = new List<NotScrobbledEntry>();
        var albums = new List<NotScrobbledEntry>();
        var artists = new List<NotScrobbledEntry>();
        Dictionary<string, string>? artistNames = null;
        Dictionary<Guid, PlayHistoryEvent>? played = null;
        string Kind(string key) => Loc.T(key);

        foreach (var key in keys)
        {
            if (ScrobbleExclusionKeys.TryParseTrack(key, out var trackId))
            {
                if (library.GetTrackById(trackId) is { } track)
                    songs.Add(new NotScrobbledEntry(key, track.Title, track.ArtistCreditDisplay, Kind("Settings.NotScrobbledKindSong")));
                else
                {
                    played ??= LatestPlays(playHistory);
                    songs.Add(played.TryGetValue(trackId, out var e) && !string.IsNullOrWhiteSpace(e.Title)
                        ? new NotScrobbledEntry(key, e.Title, e.Artist, Kind("Settings.NotScrobbledKindSong"))
                        : new NotScrobbledEntry(key, Loc.T("Settings.NotScrobbledSongGone"), string.Empty, Kind("Settings.NotScrobbledKindSong")));
                }
            }
            else if (ScrobbleExclusionKeys.TryParseAlbum(key, out var albumId))
            {
                albums.Add(library.GetAlbumById(albumId) is { } album
                    ? new NotScrobbledEntry(key, album.Name, album.Artist, Kind("Settings.NotScrobbledKindAlbum"))
                    : new NotScrobbledEntry(key, Loc.T("Settings.NotScrobbledAlbumGone"), string.Empty, Kind("Settings.NotScrobbledKindAlbum")));
            }
            else if (key.StartsWith(ScrobbleExclusionKeys.ArtistPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var name = key[ScrobbleExclusionKeys.ArtistPrefix.Length..];
                if (name.Length == 0) continue;
                artistNames ??= ArtistNames(library);
                artists.Add(new NotScrobbledEntry(key, artistNames.TryGetValue(name, out var shown) ? shown : name,
                    string.Empty, Kind("Settings.NotScrobbledKindArtist")));
            }
        }

        var byTitle = StringComparer.CurrentCultureIgnoreCase;
        songs.Sort((a, b) => byTitle.Compare(a.Title, b.Title));
        albums.Sort((a, b) => byTitle.Compare(a.Title, b.Title));
        artists.Sort((a, b) => byTitle.Compare(a.Title, b.Title));
        songs.AddRange(albums);
        songs.AddRange(artists);
        return songs;
    }

    private static Dictionary<string, string> ArtistNames(Services.ILibraryService library)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var artist in library.Artists)
            if (!string.IsNullOrWhiteSpace(artist.Name))
                names.TryAdd(artist.Name.Trim().ToLowerInvariant(), artist.Name.Trim());
        return names;
    }

    private static Dictionary<Guid, PlayHistoryEvent> LatestPlays(Services.IPlayHistoryService? playHistory)
    {
        var plays = new Dictionary<Guid, PlayHistoryEvent>();
        if (playHistory == null) return plays;
        foreach (var e in playHistory.Events) plays[e.TrackId] = e;
        return plays;
    }
}
