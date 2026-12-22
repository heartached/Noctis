using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// One Home section's state for its heading (Home design E, owner 12-18): whether the page
/// shows it, and its ⌄ menu (Move up, Move down, Hide). The page order lives on
/// <see cref="HomeViewModel.SectionOrder"/>.
/// </summary>
public sealed partial class HomeSection : ObservableObject
{
    private readonly HomeViewModel _owner;
    private readonly Func<string> _title;

    internal HomeSection(HomeViewModel owner, string key, Func<string> title)
    {
        _owner = owner;
        Key = key;
        _title = title;
    }

    /// <summary>The section's key (<see cref="HomeSections"/>).</summary>
    public string Key { get; }

    /// <summary>The heading, in the app language.</summary>
    public string Title => _title();

    /// <summary>The menu's Hide item: "Hide Most Played".</summary>
    public string HideLabel => string.Format(Loc.Instance.Culture, Loc.T("Home.HideSection"), Title);

    /// <summary>The ⌄ button's screen-reader name: "Most Played options".</summary>
    public string OptionsName => string.Format(Loc.Instance.Culture, Loc.T("Home.SectionOptions"), Title);

    /// <summary>Hidden with its menu's Hide (Settings › Home shows it again).</summary>
    [ObservableProperty] private bool _isHidden;

    /// <summary>The section has something to show.</summary>
    [ObservableProperty] private bool _hasContent;

    /// <summary>On the page: something to show and not hidden.</summary>
    [ObservableProperty] private bool _isShown;

    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;

    [RelayCommand]
    private void MoveUp() => _owner.MoveSection(Key, -1);

    [RelayCommand]
    private void MoveDown() => _owner.MoveSection(Key, 1);

    [RelayCommand]
    private void Hide() => _owner.HideSection(Key);

    /// <summary>The language or a title changed.</summary>
    internal void RaiseTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HideLabel));
        OnPropertyChanged(nameof(OptionsName));
    }
}

public partial class HomeViewModel
{
    private List<string> _sectionOrder = HomeSections.DefaultOrder.ToList();
    private HashSet<string> _hiddenSections = new(StringComparer.Ordinal);
    private Dictionary<string, HomeSection> _sections = new();
    private System.ComponentModel.PropertyChangedEventHandler? _languageChangedHandler;

    public HomeSection HighlightsSection { get; private set; } = null!;
    public HomeSection LastPlayedSection { get; private set; } = null!;
    public HomeSection MostPlayedSection { get; private set; } = null!;
    public HomeSection TopArtistsSection { get; private set; } = null!;
    public HomeSection TimeRotationSection { get; private set; } = null!;
    public HomeSection HeavyRotationSection { get; private set; } = null!;
    public HomeSection RediscoveredSection { get; private set; } = null!;
    public HomeSection LastFmSection { get; private set; } = null!;
    public HomeSection LastFmDiscoverSection { get; private set; } = null!;

    /// <summary>The page's sections top to bottom (keys of <see cref="HomeSections"/>); the view
    /// stacks them in this order.</summary>
    public IReadOnlyList<string> SectionOrder => _sectionOrder;

    /// <summary>The section with this key, or null.</summary>
    public HomeSection? Section(string key) => _sections.GetValueOrDefault(key);

    private void InitSections()
    {
        HomeSection Make(string key, Func<string> title) => _sections[key] = new HomeSection(this, key, title);
        HighlightsSection = Make(HomeSections.Highlights, () => Loc.T("Home.Highlights"));
        LastPlayedSection = Make(HomeSections.LastPlayed, () => Loc.T("Home.LastPlayed"));
        MostPlayedSection = Make(HomeSections.MostPlayed, () => Loc.T("Home.MostPlayed"));
        TopArtistsSection = Make(HomeSections.TopArtists, () => Loc.T("Home.TopArtists"));
        TimeRotationSection = Make(HomeSections.TimeRotation, () => TimeRotationTitle);
        HeavyRotationSection = Make(HomeSections.HeavyRotation, () => Loc.T("Home.HeavyRotation"));
        RediscoveredSection = Make(HomeSections.Rediscovered, () => Loc.T("Home.RecentlyRediscovered"));
        LastFmSection = Make(HomeSections.LastFm, () => Loc.T("Home.LastFm.Title"));
        LastFmDiscoverSection = Make(HomeSections.LastFmDiscover, () => Loc.T("Home.LastFm.Discover"));
        // The headings, menus and lines built here follow a live language switch ("Item": the
        // culture or its language pack changed; Loc's binding sweeps are not a change).
        _languageChangedHandler = (_, e) =>
        {
            if (e.PropertyName is "Item" or "" or null) OnLanguageChanged();
        };
        Loc.Instance.PropertyChanged += _languageChangedHandler;
        AdoptSectionSettings();
    }

    /// <summary>Re-words every text the view model builds, from what the last build found: no
    /// library read, no new rows. (The view's {loc:T} texts follow on their own.)</summary>
    private void OnLanguageChanged()
    {
        TimeRotationTitle = Loc.T(HomeRowsBuilder.DaypartKey(_timeRotationHour));
        foreach (var section in _sections.Values) section.RaiseTexts();
        UpdateHighlightTexts();
        RewordLastFm();
        StoryCard?.RaiseTexts();
    }

    partial void OnTimeRotationTitleChanged(string value) => TimeRotationSection?.RaiseTexts();

    /// <summary>Takes the order and the hidden list from Settings (at start, and when Settings
    /// changes them: Show again, Reset everything).</summary>
    private void AdoptSectionSettings()
    {
        if (_settings != null)
        {
            var order = HomeSections.NormalizeOrder(_settings.HomeSectionOrder);
            if (!order.SequenceEqual(_sectionOrder))
            {
                _sectionOrder = order;
                OnPropertyChanged(nameof(SectionOrder));
            }
            _hiddenSections = new HashSet<string>(HomeSections.NormalizeHidden(_settings.HomeHiddenSections), StringComparer.Ordinal);
        }
        UpdateSectionVisibility();
    }

    /// <summary>Whether a section has anything to show (hidden or not).</summary>
    private bool SectionHasContent(string key) => key switch
    {
        // The Recently added and Favorites cards show without a play; on the "Start listening"
        // page they would sit on top of its prompt.
        HomeSections.Highlights => HasHighlights && !ShowNothingPlayed,
        HomeSections.LastPlayed => LastPlayedRows.Count > 0,
        HomeSections.MostPlayed => TopSongRows.Count > 0,
        HomeSections.TopArtists => TopArtists.Count > 0,
        HomeSections.TimeRotation => TimeRotationTracks.Count > 0,
        HomeSections.HeavyRotation => IsHeavyRotationVisible,
        HomeSections.Rediscovered => RediscoveredTracks.Count > 0,
        HomeSections.LastFm => IsLastFmSectionVisible,
        HomeSections.LastFmDiscover => IsLastFmDiscoverVisible,
        _ => false,
    };

    /// <summary>Re-reads every section's content and hidden state, then what its menu can do.</summary>
    private void UpdateSectionVisibility()
    {
        if (_sections.Count == 0) return;
        foreach (var section in _sections.Values)
        {
            section.HasContent = SectionHasContent(section.Key);
            section.IsHidden = _hiddenSections.Contains(section.Key);
            section.IsShown = section.HasContent && !section.IsHidden;
        }
        bool Shown(string key) => _sections.TryGetValue(key, out var s) && s.IsShown;
        foreach (var section in _sections.Values)
        {
            section.CanMoveUp = HomeSections.CanMove(_sectionOrder, section.Key, -1, Shown);
            section.CanMoveDown = HomeSections.CanMove(_sectionOrder, section.Key, 1, Shown);
        }
    }

    /// <summary>Move up / Move down: past the next section the page shows (saved in Settings).</summary>
    internal void MoveSection(string key, int direction)
    {
        var order = HomeSections.Move(_sectionOrder, key, direction,
            k => _sections.TryGetValue(k, out var s) && s.IsShown);
        if (order.SequenceEqual(_sectionOrder)) return;
        _sectionOrder = order;
        OnPropertyChanged(nameof(SectionOrder));
        if (_settings != null) _settings.HomeSectionOrder = order;
        UpdateSectionVisibility();
    }

    /// <summary>Hide: the section leaves Home until Settings › Home shows it again.</summary>
    internal void HideSection(string key)
    {
        if (!HomeSections.IsKnown(key) || !_hiddenSections.Add(key)) return;
        if (_settings != null) _settings.HomeHiddenSections = HomeSections.NormalizeHidden(_hiddenSections);
        UpdateSectionVisibility();
    }

    /// <summary>Shows every hidden section again (Settings › Home's "Show again" without a
    /// settings page: tests).</summary>
    internal void ShowHiddenSections()
    {
        _hiddenSections.Clear();
        if (_settings != null) _settings.HomeHiddenSections = Array.Empty<string>();
        UpdateSectionVisibility();
    }
}
