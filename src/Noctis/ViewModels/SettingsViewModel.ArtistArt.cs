using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Artwork, the artist page's options (Discord 12-15): Artist Logos (main source and
/// fallback, like Halil and Duckyvictus asked, with the keys fanart.tv and TheAudioDB need),
/// Artist Picture (circle or full width) and Artist Page Colour. Loaded and saved with the
/// animated artwork settings, so Reset Everything restores them too.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>The main source of the artist page's lettering, one of <see cref="ArtistArtSources.All"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedArtistLogoSourceOption), nameof(ShowsFanartKey), nameof(ShowsTheAudioDbKey))]
    private string _artistLogoSource = ArtistArtSources.DefaultMain;

    /// <summary>The source asked when the main one has nothing; "none" for no fallback.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedArtistLogoFallbackOption), nameof(ShowsFanartKey), nameof(ShowsTheAudioDbKey))]
    private string _artistLogoFallback = ArtistArtSources.DefaultFallback;

    /// <summary>The user's fanart.tv personal API key.</summary>
    [ObservableProperty] private string _fanartApiKey = string.Empty;

    /// <summary>The user's TheAudioDB API key.</summary>
    [ObservableProperty] private string _theAudioDbApiKey = string.Empty;

    /// <summary>Circle or full width, one of <see cref="ArtistPictureStyles.All"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedArtistPictureStyleOption))]
    private string _artistPictureStyle = ArtistPictureStyles.Default;

    /// <summary>The artist page takes on a little of its picture's colour.</summary>
    [ObservableProperty] private bool _artistPageTintEnabled;

    /// <summary>The fanart.tv key row shows while fanart.tv is the main source or the fallback.</summary>
    public bool ShowsFanartKey => ArtistArtSources.Order(ArtistLogoSource, ArtistLogoFallback).Contains(ArtistArtSources.Fanart);

    /// <summary>The TheAudioDB key row shows while TheAudioDB is the main source or the fallback.</summary>
    public bool ShowsTheAudioDbKey => ArtistArtSources.Order(ArtistLogoSource, ArtistLogoFallback).Contains(ArtistArtSources.TheAudioDb);

    /// <summary>The keys the artist page asks fanart.tv and TheAudioDB with: the build's project
    /// keys (Noctis.csproj, NoctisFanartApiKey / NoctisTheAudioDbApiKey; none in the repository)
    /// and the ones typed here. Read on every lookup.</summary>
    internal ArtistLogoKeys ArtistArtKeys()
    {
        var build = BuildArtistArtKeys;
        return new ArtistLogoKeys(
            build.FanartProjectKey,
            string.IsNullOrWhiteSpace(FanartApiKey) ? build.FanartClientKey : FanartApiKey.Trim(),
            string.IsNullOrWhiteSpace(TheAudioDbApiKey) ? build.TheAudioDbKey : TheAudioDbApiKey.Trim());
    }

    private static readonly ArtistLogoKeys BuildArtistArtKeys = ArtistLogoKeys.FromAssembly(typeof(SettingsViewModel).Assembly);

    /// <summary>The fanart.tv key box's hint: the key is needed, or optional when the build
    /// carries the project's own (Noctis.csproj, NoctisFanartApiKey).</summary>
    public string FanartApiKeyHint => Loc.T(string.IsNullOrWhiteSpace(BuildArtistArtKeys.FanartProjectKey)
        ? "Settings.FanartApiKeyDesc" : "Settings.FanartApiKeyOptionalDesc");

    /// <summary>One choice in the source and picture pickers: the setting's value and what the list shows.</summary>
    public sealed record ArtistArtOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<ArtistArtOption> ArtistLogoSourceOptions
    {
        get => _artistLogoSourceOptions;
        private set => SetProperty(ref _artistLogoSourceOptions, value);
    }
    private IReadOnlyList<ArtistArtOption> _artistLogoSourceOptions = BuildArtistLogoSourceOptions(fallback: false);

    public IReadOnlyList<ArtistArtOption> ArtistLogoFallbackOptions
    {
        get => _artistLogoFallbackOptions;
        private set => SetProperty(ref _artistLogoFallbackOptions, value);
    }
    private IReadOnlyList<ArtistArtOption> _artistLogoFallbackOptions = BuildArtistLogoSourceOptions(fallback: true);

    public IReadOnlyList<ArtistArtOption> ArtistPictureStyleOptions
    {
        get => _artistPictureStyleOptions;
        private set => SetProperty(ref _artistPictureStyleOptions, value);
    }
    private IReadOnlyList<ArtistArtOption> _artistPictureStyleOptions = BuildArtistPictureStyleOptions();

    /// <summary>The services by name (not translated); "Off" as the main source, "None" as the fallback.</summary>
    private static IReadOnlyList<ArtistArtOption> BuildArtistLogoSourceOptions(bool fallback)
    {
        var services = new[]
        {
            new ArtistArtOption(ArtistArtSources.Apple, "Apple Music"),
            new ArtistArtOption(ArtistArtSources.Fanart, "fanart.tv"),
            new ArtistArtOption(ArtistArtSources.TheAudioDb, "TheAudioDB"),
        };
        return fallback
            ? new[] { new ArtistArtOption(ArtistArtSources.None, Loc.T("Settings.ArtistLogoFallbackNone")) }.Concat(services).ToList()
            : services.Append(new ArtistArtOption(ArtistArtSources.None, Loc.T("Settings.ArtistLogoSourceOff"))).ToList();
    }

    private static IReadOnlyList<ArtistArtOption> BuildArtistPictureStyleOptions() => new[]
    {
        new ArtistArtOption(ArtistPictureStyles.Circle, Loc.T("Settings.ArtistPictureCircle")),
        new ArtistArtOption(ArtistPictureStyles.FullWidth, Loc.T("Settings.ArtistPictureFullWidth")),
    };

    public ArtistArtOption? SelectedArtistLogoSourceOption
    {
        get => ArtistLogoSourceOptions.FirstOrDefault(o => o.Value == ArtistArtSources.NormalizeMain(ArtistLogoSource));
        // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
        set { if (value is not null) ArtistLogoSource = value.Value; }
    }

    public ArtistArtOption? SelectedArtistLogoFallbackOption
    {
        get => ArtistLogoFallbackOptions.FirstOrDefault(o => o.Value == ArtistArtSources.NormalizeFallback(ArtistLogoFallback));
        set { if (value is not null) ArtistLogoFallback = value.Value; }
    }

    public ArtistArtOption? SelectedArtistPictureStyleOption
    {
        get => ArtistPictureStyleOptions.FirstOrDefault(o => o.Value == ArtistPictureStyles.Normalize(ArtistPictureStyle));
        set { if (value is not null) ArtistPictureStyle = value.Value; }
    }

    /// <summary>A language switch: the pickers' words are built with Loc.T.</summary>
    private void RelabelArtistArtStrings()
    {
        ArtistLogoSourceOptions = BuildArtistLogoSourceOptions(fallback: false);
        ArtistLogoFallbackOptions = BuildArtistLogoSourceOptions(fallback: true);
        ArtistPictureStyleOptions = BuildArtistPictureStyleOptions();
        OnPropertyChanged(nameof(SelectedArtistLogoSourceOption));
        OnPropertyChanged(nameof(SelectedArtistLogoFallbackOption));
        OnPropertyChanged(nameof(SelectedArtistPictureStyleOption));
        OnPropertyChanged(nameof(FanartApiKeyHint));
    }

    // Open artist pages watch this view model's PropertyChanged; each change is saved.
    partial void OnArtistLogoSourceChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistLogoFallbackChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistPictureStyleChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistPageTintEnabledChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    // Typed a key at a time: the write is debounced.
    partial void OnFanartApiKeyChanged(string value) { if (_settingsLoaded) QueueSettingsSave(); }
    partial void OnTheAudioDbApiKeyChanged(string value) { if (_settingsLoaded) QueueSettingsSave(); }

    private void LoadArtistArtSettings()
    {
        ArtistLogoSource = ArtistArtSources.NormalizeMain(_settings.ArtistLogoSource);
        ArtistLogoFallback = ArtistArtSources.NormalizeFallback(_settings.ArtistLogoFallback);
        FanartApiKey = _settings.FanartApiKey ?? string.Empty;
        TheAudioDbApiKey = _settings.TheAudioDbApiKey ?? string.Empty;
        ArtistPictureStyle = ArtistPictureStyles.Normalize(_settings.ArtistPictureStyle);
        ArtistPageTintEnabled = _settings.ArtistPageTintEnabled;
    }

    private void SaveArtistArtSettings()
    {
        _settings.ArtistLogoSource = ArtistArtSources.NormalizeMain(ArtistLogoSource);
        _settings.ArtistLogoFallback = ArtistArtSources.NormalizeFallback(ArtistLogoFallback);
        _settings.FanartApiKey = (FanartApiKey ?? string.Empty).Trim();
        _settings.TheAudioDbApiKey = (TheAudioDbApiKey ?? string.Empty).Trim();
        _settings.ArtistPictureStyle = ArtistPictureStyles.Normalize(ArtistPictureStyle);
        _settings.ArtistPageTintEnabled = ArtistPageTintEnabled;
    }
}
