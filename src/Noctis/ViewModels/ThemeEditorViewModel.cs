using System;
using System.Collections.Generic;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

public partial class ThemeEditorViewModel : ObservableObject
{
    private readonly System.Collections.Generic.IReadOnlyCollection<string> _existingNames;
    private readonly bool _isEdit;

    // The page and second colour each mode was last left with: the Dark / Light pills swap
    // between them, so trying the other mode never loses the colours already picked.
    private (string Main, string Sidebar) _darkColors = (ThemeDerivation.DarkMainDefault, ThemeDerivation.DarkSidebarDefault);
    private (string Main, string Sidebar) _lightColors = (ThemeDerivation.LightMainDefault, ThemeDerivation.LightSidebarDefault);
    /// <summary>Several colours are being set as one step: the handlers wait for the last.</summary>
    private bool _settingColors;

    public ThemeEditorViewModel(
        CustomThemeDefinition? existing,
        IEnumerable<string> existingNamesExcludingThis)
    {
        _existingNames = new HashSet<string>(existingNamesExcludingThis, StringComparer.OrdinalIgnoreCase);
        _isEdit = existing != null;

        var def = existing ?? new CustomThemeDefinition();
        Id = def.Id;
        _settingColors = true;
        try
        {
            Name = def.Name;
            MainHex = def.MainBackgroundHex;
            SidebarHex = def.SidebarBackgroundHex;
            AccentHex = def.AccentHex;
            // The mode is the page's, whatever was stored: a theme saved as Light on the dark
            // default colours (the old Light pill) opens as the dark theme it is.
            IsDarkMode = IsDarkPage(MainHex, fallback: def.BaseMode != "Light");
        }
        finally { _settingColors = false; }
        RebuildPreview();
    }

    public string Id { get; }
    public bool IsEdit => _isEdit;
    public string DialogTitle => Loc.T(_isEdit ? "ThemeEditor.EditTitle" : "ThemeEditor.NewTitle");

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _mainHex = ThemeDerivation.DarkMainDefault;
    [ObservableProperty] private string _sidebarHex = ThemeDerivation.DarkSidebarDefault;
    [ObservableProperty] private string _accentHex = "#E74856";

    private bool _isDarkMode = true;
    /// <summary>The base mode, always the one the page colour belongs to. Set through
    /// <see cref="SetBaseModeCommand"/> (which brings that mode's colours) or by picking a
    /// page colour of the other brightness.</summary>
    public bool IsDarkMode
    {
        get => _isDarkMode;
        private set => SetProperty(ref _isDarkMode, value);
    }

    // ── Preview brushes consumed by the dialog: the final resources the app would show,
    //    the derived theme with the accent overlay on top (App.ApplyThemeParts). ──
    [ObservableProperty] private IBrush? _previewMain;
    [ObservableProperty] private IBrush? _previewCard;
    [ObservableProperty] private IBrush? _previewMenu;
    [ObservableProperty] private IBrush? _previewAccent;
    [ObservableProperty] private IBrush? _previewAccentFg;
    [ObservableProperty] private IBrush? _previewPrimaryText;
    [ObservableProperty] private IBrush? _previewSecondaryText;
    [ObservableProperty] private IBrush? _previewNowPlayingRow;
    [ObservableProperty] private IBrush? _previewNowPlayingRowFg;
    [ObservableProperty] private IBrush? _previewIslandBg;
    [ObservableProperty] private IBrush? _previewIslandFg;
    [ObservableProperty] private IBrush? _previewIslandFgSecondary;
    [ObservableProperty] private IBrush? _previewSidebarHover;
    [ObservableProperty] private IBrush? _previewOutline;
    [ObservableProperty] private IBrush? _previewStripe;

    // ── Validation ──
    public bool HasDuplicateName => !string.IsNullOrWhiteSpace(Name) && _existingNames.Contains(Name.Trim());
    public bool CanSave => !HasDuplicateName;

    /// <summary>The name the theme is saved under: the typed one, or, for an empty box, the
    /// default the box shows as its hint ("My Theme", then "My Theme 2", ...).</summary>
    public string EffectiveName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Name)) return Name.Trim();
            var baseName = Loc.T("ThemeEditor.MyTheme");
            if (!_existingNames.Contains(baseName)) return baseName;
            for (var n = 2; ; n++)
            {
                var candidate = $"{baseName} {n}";
                if (!_existingNames.Contains(candidate)) return candidate;
            }
        }
    }

    public event Action<CustomThemeDefinition>? Saved;
    public event Action? Cancelled;

    partial void OnNameChanged(string value)        { OnPropertyChanged(nameof(HasDuplicateName)); OnPropertyChanged(nameof(CanSave)); SaveCommand.NotifyCanExecuteChanged(); }
    partial void OnSidebarHexChanged(string value)  { if (!_settingColors) RebuildPreview(); }
    partial void OnAccentHexChanged(string value)   { if (!_settingColors) RebuildPreview(); }

    partial void OnMainHexChanged(string value)
    {
        if (_settingColors) return;

        // The page crossed to the other brightness: the mode follows it (Fluent's own text
        // takes the mode's colour, so a mode against the page is unreadable text), and a
        // second colour still at the old mode's default follows too.
        var dark = IsDarkPage(value, fallback: IsDarkMode);
        if (dark != IsDarkMode)
        {
            var (oldDefault, newDefault) = dark
                ? (ThemeDerivation.LightSidebarDefault, ThemeDerivation.DarkSidebarDefault)
                : (ThemeDerivation.DarkSidebarDefault, ThemeDerivation.LightSidebarDefault);
            _settingColors = true;
            try
            {
                if (string.Equals(SidebarHex?.Trim(), oldDefault, StringComparison.OrdinalIgnoreCase))
                    SidebarHex = newDefault;
                IsDarkMode = dark;
            }
            finally { _settingColors = false; }
        }
        RebuildPreview();
    }

    private static bool IsDarkPage(string? hex, bool fallback)
    {
        try { return ThemeDerivation.IsDarkSurface(Color.Parse((hex ?? "").Trim())); }
        catch { return fallback; }
    }

    private void RebuildPreview()
    {
        var derived = ThemeDerivation.Derive(ToDefinition());
        var isLight = derived.TryGetValue("__BaseVariant", out var variant) && (string)variant == "Light";
        // The accent overlay the app lays over a custom theme: the real accent text, now-playing
        // row and slider colours (black on a pale accent), which Derive only stubs.
        var accent = Noctis.Helpers.AccentPalette.Build(
            ThemeDerivation.ParseHex(AccentHex, Color.Parse("#E74856")), isLight);
        IBrush Final(string key) =>
            accent.TryGetValue(key, out var over) && over is IBrush brush ? brush : (IBrush)derived[key];

        PreviewMain               = Final("AppMainBackground");
        // The second colour: Home / Settings cards (BaseLow) and menus, tooltips, the folder
        // panel (AppSidebarBackground). The selected sidebar item is the accent, not this.
        PreviewCard               = Final("SystemControlBackgroundBaseLowBrush");
        PreviewMenu               = Final("AppSidebarBackground");
        PreviewAccent             = Final("AccentColorBrush");
        PreviewAccentFg           = Final("AccentForegroundBrush");
        PreviewPrimaryText        = Final("PrimaryTextBrush");
        PreviewSecondaryText      = Final("SecondaryTextBrush");
        PreviewNowPlayingRow      = Final("NowPlayingRowBrush");
        PreviewNowPlayingRowFg    = Final("NowPlayingRowForegroundBrush");
        // The sidebar rail and the player bar both paint IslandBackground (see SidebarView).
        PreviewIslandBg           = Final("IslandBackground");
        PreviewIslandFg           = Final("IslandForeground");
        PreviewIslandFgSecondary  = Final("IslandForegroundSecondary");
        PreviewSidebarHover       = Final("SidebarHoverBrush");
        PreviewStripe             = Final("TrackListStripeBrush");
        PreviewOutline            = new SolidColorBrush(Color.Parse(isLight ? "#26000000" : "#1FFFFFFF"));
    }

    private CustomThemeDefinition ToDefinition() => new()
    {
        Id = Id,
        Name = EffectiveName,
        BaseMode = IsDarkMode ? "Dark" : "Light",
        MainBackgroundHex = MainHex,
        SidebarBackgroundHex = SidebarHex,
        AccentHex = AccentHex,
    };

    /// <summary>Switches to the mode's own page and second colour ("Dark"/"Light"): the ones it
    /// was left with, or its defaults. The accent stays. Clicking the active pill is a no-op.</summary>
    [RelayCommand]
    private void SetBaseMode(string mode)
    {
        var dark = string.Equals(mode, "Dark", StringComparison.OrdinalIgnoreCase);
        if (dark == IsDarkMode) return;

        if (IsDarkMode) _darkColors = (MainHex, SidebarHex);
        else _lightColors = (MainHex, SidebarHex);
        var (main, sidebar) = dark ? _darkColors : _lightColors;

        _settingColors = true;
        try
        {
            MainHex = main;
            SidebarHex = sidebar;
            IsDarkMode = dark;
        }
        finally { _settingColors = false; }
        RebuildPreview();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save() => Saved?.Invoke(ToDefinition());

    [RelayCommand]
    private void Cancel() => Cancelled?.Invoke();
}
