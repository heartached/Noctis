using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>The colours an edited theme was saved with: what Reset puts back.</summary>
    private readonly (string Main, string Sidebar, string Accent)? _savedColors;

    /// <summary>The accent a new theme starts with (and Reset puts back).</summary>
    public const string DefaultAccentHex = "#E74856";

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
        if (existing != null) _savedColors = (def.MainBackgroundHex, def.SidebarBackgroundHex, def.AccentHex);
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
    [ObservableProperty] private string _accentHex = DefaultAccentHex;

    // ── The editable hex fields under each colour. Each shows its colour; typing a valid
    //    #RGB / #RRGGBB (with or without #, any case) sets the colour at once, invalid text
    //    leaves the colour and marks the field, and leaving the field snaps it back. ──
    [ObservableProperty] private string _mainHexText = ThemeDerivation.DarkMainDefault;
    [ObservableProperty] private string _sidebarHexText = ThemeDerivation.DarkSidebarDefault;
    [ObservableProperty] private string _accentHexText = DefaultAccentHex;
    [ObservableProperty] private bool _isMainHexInvalid;
    [ObservableProperty] private bool _isSidebarHexInvalid;
    [ObservableProperty] private bool _isAccentHexInvalid;

    /// <summary>A hex field's text is being written from its colour: not a typed change.</summary>
    private bool _syncingHexText;
    /// <summary>The field whose typing is setting its colour: its text is left as typed.</summary>
    private string? _typingField;

    /// <summary>"#RRGGBB" (upper case) for a #RGB / #RRGGBB text, with or without the #, any
    /// case, spaces around ignored; null for anything else.</summary>
    public static string? NormalizeHex(string? text)
    {
        var v = (text ?? "").Trim();
        if (v.StartsWith('#')) v = v[1..];
        if (v.Length == 0 || !v.All(Uri.IsHexDigit)) return null;
        if (v.Length == 3) v = string.Concat(v.Select(c => new string(c, 2)));
        return v.Length == 6 ? "#" + v.ToUpperInvariant() : null;
    }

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

    /// <summary>The preview's heading: the name the theme is saved under.</summary>
    public string PreviewTitle => EffectiveName;

    public event Action<CustomThemeDefinition>? Saved;
    public event Action? Cancelled;

    partial void OnNameChanged(string value)        { OnPropertyChanged(nameof(HasDuplicateName)); OnPropertyChanged(nameof(CanSave)); OnPropertyChanged(nameof(PreviewTitle)); SaveCommand.NotifyCanExecuteChanged(); }
    partial void OnSidebarHexChanged(string value)  { ShowHex(Sidebar, value); if (!_settingColors) RebuildPreview(); }
    partial void OnAccentHexChanged(string value)   { ShowHex(Accent, value); if (!_settingColors) RebuildPreview(); }

    partial void OnMainHexTextChanged(string value)    => TypeHex(Main, value);
    partial void OnSidebarHexTextChanged(string value) => TypeHex(Sidebar, value);
    partial void OnAccentHexTextChanged(string value)  => TypeHex(Accent, value);

    /// <summary>The hex fields, by name (the view's commit calls pass these).</summary>
    public const string Main = "Main", Sidebar = "Sidebar", Accent = "Accent";

    /// <summary>A colour changed: its field shows it, unless that field is the one being typed in.</summary>
    private void ShowHex(string field, string hex)
    {
        if (_typingField == field) return;
        SetHexText(field, NormalizeHex(hex) ?? hex);
    }

    private void SetHexText(string field, string text)
    {
        _syncingHexText = true;
        try
        {
            switch (field)
            {
                case Main: MainHexText = text; IsMainHexInvalid = false; break;
                case Sidebar: SidebarHexText = text; IsSidebarHexInvalid = false; break;
                default: AccentHexText = text; IsAccentHexInvalid = false; break;
            }
        }
        finally { _syncingHexText = false; }
    }

    private void TypeHex(string field, string text)
    {
        if (_syncingHexText) return;
        var hex = NormalizeHex(text);
        switch (field)
        {
            case Main: IsMainHexInvalid = hex is null; break;
            case Sidebar: IsSidebarHexInvalid = hex is null; break;
            default: IsAccentHexInvalid = hex is null; break;
        }
        if (hex is null) return;
        _typingField = field;
        try
        {
            switch (field)
            {
                case Main: MainHex = hex; break;
                case Sidebar: SidebarHex = hex; break;
                default: AccentHex = hex; break;
            }
        }
        finally { _typingField = null; }
    }

    /// <summary>The field was left (or Enter pressed in it): it shows its colour again, so
    /// invalid text snaps back and valid text takes the colour's own spelling.</summary>
    public void CommitHexText(string field)
    {
        var hex = field switch { Main => MainHex, Sidebar => SidebarHex, _ => AccentHex };
        SetHexText(field, NormalizeHex(hex) ?? hex);
    }

    partial void OnMainHexChanged(string value)
    {
        ShowHex(Main, value);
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

    /// <summary>Puts the three colours back: an edited theme's saved colours, or for a new one
    /// the defaults of the chosen base mode. The mode follows the page, as everywhere.</summary>
    [RelayCommand]
    private void Reset()
    {
        var (main, sidebar, accent) = _savedColors ?? (IsDarkMode
            ? (ThemeDerivation.DarkMainDefault, ThemeDerivation.DarkSidebarDefault, DefaultAccentHex)
            : (ThemeDerivation.LightMainDefault, ThemeDerivation.LightSidebarDefault, DefaultAccentHex));

        _settingColors = true;
        try
        {
            MainHex = main;
            SidebarHex = sidebar;
            AccentHex = accent;
            IsDarkMode = IsDarkPage(main, fallback: IsDarkMode);
        }
        finally { _settingColors = false; }
        RebuildPreview();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private void Save() => Saved?.Invoke(ToDefinition());

    [RelayCommand]
    private void Cancel() => Cancelled?.Invoke();
}
