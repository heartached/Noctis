using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>The layout the mini player window is currently morphed into, derived from its size.</summary>
public enum MiniPlayerForm
{
    /// <summary>Tiny square: artwork only, hover reveals play/pause.</summary>
    Icon,
    /// <summary>Wide + short horizontal bar.</summary>
    Bar,
    /// <summary>Default vertical card (art thumb + info + transport).</summary>
    Card,
    /// <summary>Tall artwork-dominant card with a bottom volume bar.</summary>
    LargeIcon,
    /// <summary>Wide split view: controls left, synced lyrics right.</summary>
    Lyrics,
    /// <summary>Fixed design (Settings ▸ Mini Player Design): round cover over a light card.</summary>
    Pill,
    /// <summary>Fixed design (Settings ▸ Mini Player Design): disc peeking out of a light card.</summary>
    Sleeve,
}

/// <summary>Which bottom-sheet layer is open under the card ("…" menu actions). Volume is
/// not a layer: it swaps into the card's own seek row (<see cref="MiniPlayerViewModel.IsVolumeShown"/>).</summary>
public enum MiniDrawer { None, Search, Queue }

/// <summary>
/// State for the resizable Liqoria-style mini player: exposes the shared player /
/// lyrics / settings ViewModels, derives the window's form factor from its size,
/// and owns the bottom-sheet layers (library search, queue, volume).
/// </summary>
public partial class MiniPlayerViewModel : ViewModelBase, IDisposable
{
    private readonly ILibraryService _library;

    public PlayerViewModel Player { get; }
    public LyricsViewModel Lyrics { get; }
    public SettingsViewModel Settings { get; }

    public MiniPlayerViewModel(PlayerViewModel player, LyricsViewModel lyrics,
        SettingsViewModel settings, ILibraryService library)
    {
        Player = player;
        Lyrics = lyrics;
        Settings = settings;
        _library = library;

        // Every handler below is a named method, released in Dispose: a mini player VM is
        // made per open (MainWindowViewModel.CreateMiniPlayerViewModel), and the player,
        // lyrics, settings and Loc all outlive it. As lambdas they kept every closed mini
        // player's VM alive, and one closed with the Queue open kept rebuilding its rows on
        // every queue edit.
        // Lyrics empty-state for the lyrics form (either tab may hold the lines).
        Lyrics.LyricLines.CollectionChanged += OnLyricLinesChanged;
        Lyrics.UnsyncedLines.CollectionChanged += OnLyricLinesChanged;

        // Queue preview follows live queue edits, but only while its layer is open: Up Next,
        // the played songs (GitHub #124) and the Keep Played Songs setting.
        Player.UpNext.CollectionChanged += OnQueueChanged;
        Player.PlayedTracks.CollectionChanged += OnQueueChanged;
        Player.PropertyChanged += OnPlayerPropertyChanged;

        // The design picker (Settings ▸ Appearance) drives the form while a fixed design
        // is selected; the window follows Form the same way it follows a size change.
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        if (StyleForm is { } styled)
            Form = styled;

        // Where the platform cannot do the stored layer, always on top (MiniPlayerLayers).
        _layer = MiniPlayerLayers.Effective(Settings.MiniPlayerLayerMode);
        // The stored pin stays as it was under another layer: back on top, it applies again.
        _isPinned = MiniPlayerPin.IsSupported && Settings.MiniPlayerPinned;

        // Full Artwork is a mode the user chose, so it comes back with the size it was left at
        // (that size alone would read as the lyrics split or a card).
        _isFullArtworkMode = Settings.MiniPlayerFullArtwork;
        if (IsFullArtworkActive)
            Form = MiniPlayerForm.LargeIcon;
        // Lyrics below comes back the same way (a fixed design opens as itself).
        _isLyricsBelowMode = Settings.MiniPlayerLyricsBelow && !IsStyleLocked && !IsFullArtworkMode;
        if (_isLyricsBelowMode)
            Form = MiniPlayerForm.Lyrics;

        // Code-built labels re-read on a language switch, as the {loc:T} ones do.
        Noctis.Localization.Loc.Instance.CultureChanged += OnCultureChanged;
    }

    private void OnLyricLinesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(HasNoLyrics));

    private void OnQueueChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => ScheduleQueueRefresh();

    private void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.ShowPlayedInQueue):
                ScheduleQueueRefresh();
                break;
            // A level change (slider, wheel, keys, the main window) keeps the volume row up.
            case nameof(PlayerViewModel.Volume):
            case nameof(PlayerViewModel.IsMuted):
                KeepVolumeShown();
                break;
        }
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.MiniPlayerStyle))
            ApplyStyle(resizeWindow: true);
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(LyricsMenuLabel));
        OnPropertyChanged(nameof(LyricsShapeMenuLabel));
        OnPropertyChanged(nameof(PinMenuLabel));
    }

    private bool _disposed;

    /// <summary>Releases the long-lived sources' handlers and stops the timers (the window
    /// is closed; MainWindow calls this from its Closed handler).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Lyrics.LyricLines.CollectionChanged -= OnLyricLinesChanged;
        Lyrics.UnsyncedLines.CollectionChanged -= OnLyricLinesChanged;
        Player.UpNext.CollectionChanged -= OnQueueChanged;
        Player.PlayedTracks.CollectionChanged -= OnQueueChanged;
        Player.PropertyChanged -= OnPlayerPropertyChanged;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Noctis.Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        _searchDebounce?.Stop();
        _searchDebounce = null;
        _volumeHide?.Stop();
        _volumeHide = null;
        FormResizeRequested = null;
        FullArtworkResizeRequested = null;
        LyricsBelowResizeRequested = null;
    }

    // ── Pin (Windows): survive Show desktop / Minimize all, stay above games ──

    /// <summary>The pin exists only where it does something (see <see cref="MiniPlayerPin"/>),
    /// and only always on top: it is what keeps the window on top.</summary>
    public bool CanPin => MiniPlayerPin.IsSupported && Layer == MiniPlayerLayer.OnTop;

    /// <summary>Pinned and on top: what the window applies.</summary>
    public bool IsPinActive => IsPinned && CanPin;

    /// <summary>Pinned: the window drops its minimize box and re-asserts always-on-top on
    /// every foreground change (the window applies it). Persisted like the placement.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinMenuLabel), nameof(IsPinActive))]
    private bool _isPinned;

    partial void OnIsPinnedChanged(bool value) => Settings.SetMiniPlayerPinned(value);

    /// <summary>The pin row's name for screen readers; the row shows one of two labels.</summary>
    public string PinMenuLabel => Noctis.Localization.Loc.T(IsPinned ? "MiniPlayer.Unpin" : "MiniPlayer.PinOnTop");

    [RelayCommand]
    private void TogglePin()
    {
        if (CanPin) IsPinned = !IsPinned;
    }

    // ── Window layer (GitHub #272): always on top, a normal window, or on the desktop ──

    /// <summary>Where the window sits among the others; the window applies it
    /// (<see cref="MiniPlayerLayers"/>). Persisted like the pin.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPin), nameof(IsPinActive), nameof(IsLayerOnTop),
        nameof(IsLayerNormal), nameof(IsLayerDesktop))]
    private MiniPlayerLayer _layer;

    partial void OnLayerChanged(MiniPlayerLayer value) => Settings.SetMiniPlayerLayer(value);

    public bool IsLayerOnTop => Layer == MiniPlayerLayer.OnTop;
    public bool IsLayerNormal => Layer == MiniPlayerLayer.Normal;
    public bool IsLayerDesktop => Layer == MiniPlayerLayer.Desktop;

    /// <summary>The Desktop choice is offered only where it works (not on macOS).</summary>
    public bool CanUseDesktopLayer => MiniPlayerLayers.IsSupported(MiniPlayerLayer.Desktop);

    /// <summary>"…" menu ▸ the layer segment.</summary>
    [RelayCommand]
    private void SetLayer(string name)
    {
        var layer = MiniPlayerLayerSettings.Parse(name);
        if (!MiniPlayerLayers.IsSupported(layer)) return;
        Layer = layer;
    }

    // ── Fixed designs (Settings ▸ Mini Player Design) ──

    /// <summary>The selected design; Classic is the size-driven card.</summary>
    public MiniPlayerStyle Style => Settings.MiniPlayerStyleMode;

    /// <summary>True while a fixed design owns the form (window size no longer picks it).</summary>
    public bool IsStyleLocked => StyleForm != null;

    private MiniPlayerForm? StyleForm => Style switch
    {
        MiniPlayerStyle.Pill => MiniPlayerForm.Pill,
        MiniPlayerStyle.Sleeve => MiniPlayerForm.Sleeve,
        _ => null,
    };

    private double _lastWidth = double.NaN, _lastHeight = double.NaN;

    /// <summary>"…" menu ▸ Design segment: same setting the Settings picker writes.</summary>
    [RelayCommand]
    private void SetDesign(string name)
    {
        var style = MiniPlayerStyles.Parse(name);
        if (Settings.MiniPlayerStyleMode == style) return;
        Settings.MiniPlayerStyle = style.ToString();
    }

    /// <summary>Mouse wheel over a design card nudges the volume (5 per notch, like the
    /// playback bar's flyout).</summary>
    public void NudgeVolume(int notches)
    {
        if (notches == 0) return;
        // As the bar: adjusting while muted unmutes (it changed the level silently, 10-08).
        Player.UnmuteForAdjust();
        Player.Volume = Math.Clamp(Player.Volume + notches * 5, 0, 100);
    }

    /// <summary>The classic form in use when a fixed design was picked, so Classic comes
    /// back as THAT form (the window restores its exact size too — see the window's
    /// pre-design capture). Running the design's own size through the thresholds
    /// turned every Card into a Bar on the way back.</summary>
    private MiniPlayerForm? _formBeforeDesign;

    private void ApplyStyle(bool resizeWindow)
    {
        OnPropertyChanged(nameof(Style));
        OnPropertyChanged(nameof(IsStyleLocked));
        OnPropertyChanged(nameof(ShowFullArtworkMenuItem));
        // Before the resize below: the window's size limits follow it (a design keeps the
        // classic ones, Full Artwork coming back opens them again).
        OnPropertyChanged(nameof(IsFullArtworkActive));
        if (Drawer != MiniDrawer.None) Drawer = MiniDrawer.None;
        if (StyleForm is { } styled)
        {
            if (!IsDesignForm && !IsLyricsForm) _formBeforeDesign = Form;
            // Resize first, while Form still names the form being left: the window
            // captures the outgoing size from it (same order as the Lyrics toggle).
            if (resizeWindow) FormResizeRequested?.Invoke(styled);
            Form = styled;
            return;
        }
        // Back to Classic: the form the design replaced, else whatever the size says
        // (Full Artwork, a mode, says itself).
        var classic = IsFullArtworkMode
            ? MiniPlayerForm.LargeIcon
            : _formBeforeDesign ?? ComputeForm(_lastWidth, _lastHeight);
        _formBeforeDesign = null;
        if (resizeWindow) FormResizeRequested?.Invoke(classic);
        Form = classic;
    }

    /// <summary>True when neither synced nor plain lyrics exist for the current track.</summary>
    public bool HasNoLyrics => Lyrics.LyricLines.Count == 0 && Lyrics.UnsyncedLines.Count == 0;

    // ── Form factor (driven by window size) ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIconForm), nameof(IsBarForm), nameof(IsCardForm),
        nameof(IsLargeIconForm), nameof(IsLyricsForm), nameof(IsPillForm), nameof(IsSleeveForm),
        nameof(IsDesignForm), nameof(SupportsDrawer), nameof(ShowVolumeMenuItem), nameof(LyricsMenuLabel),
        nameof(ShowFullArtworkMenuItem), nameof(IsLyricsBelow), nameof(LyricsShapeMenuLabel))]
    private MiniPlayerForm _form = MiniPlayerForm.Bar;

    public bool IsIconForm => Form == MiniPlayerForm.Icon;
    public bool IsBarForm => Form == MiniPlayerForm.Bar;
    public bool IsCardForm => Form == MiniPlayerForm.Card;
    public bool IsLargeIconForm => Form == MiniPlayerForm.LargeIcon;
    public bool IsLyricsForm => Form == MiniPlayerForm.Lyrics;
    public bool IsPillForm => Form == MiniPlayerForm.Pill;
    public bool IsSleeveForm => Form == MiniPlayerForm.Sleeve;
    /// <summary>One of the fixed designs: their "…" menu carries the heart the classic
    /// forms show as a button.</summary>
    public bool IsDesignForm => Form is MiniPlayerForm.Pill or MiniPlayerForm.Sleeve;

    // Full Artwork has its own bar and the icon has no row: the swap ends there.
    partial void OnFormChanged(MiniPlayerForm value)
    {
        if (!ShowVolumeMenuItem) IsVolumeShown = false;
        // Lyrics below lives only in the lyrics form (a design or Full Artwork took over).
        if (value != MiniPlayerForm.Lyrics && IsLyricsBelowMode) IsLyricsBelowMode = false;
    }

    /// <summary>Bottom-sheet layers exist on every form with a "…" menu (not the tiny icon).
    /// Under a fixed design the sheet paints its own dark ground (see SyncChrome).</summary>
    public bool SupportsDrawer => Form is not MiniPlayerForm.Icon;

    /// <summary>The "…" menu's Volume item: needs a drawer, and the large icon has its own bar.</summary>
    public bool ShowVolumeMenuItem => SupportsDrawer && !IsLargeIconForm;

    /// <summary>Dead-band applied to the current form's thresholds during a live resize, in
    /// pixels and in aspect ratio. Without it a drag creeping along a boundary re-crosses it
    /// every few pixels and the cross-fade restarts on each crossing.</summary>
    private const double FormHysteresisPx = 10;
    private const double FormHysteresisRatio = 0.06;

    /// <summary>
    /// Maps a window size to a form factor. Order matters: the tiny square wins first,
    /// then the short-and-wide bar, then the big split lyrics view, then tall cards.
    /// </summary>
    public static MiniPlayerForm ComputeForm(double width, double height)
        => ComputeForm(width, height, null, 0, 0);

    /// <summary>
    /// Hysteresis overload. Every threshold moves in whichever direction KEEPS
    /// <paramref name="current"/>: its own region grows by the band, every other region
    /// shrinks by it. Pass a null current (or zero bands) for the raw thresholds.
    /// </summary>
    public static MiniPlayerForm ComputeForm(
        double width, double height, MiniPlayerForm? current, double band, double ratioBand)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return MiniPlayerForm.Card;

        var iconW = current == MiniPlayerForm.Icon ? 230 + band : 230 - band;
        var iconH = current == MiniPlayerForm.Icon ? 260 + band : 260 - band;
        var barH = current == MiniPlayerForm.Bar ? 210 + band : 210 - band;
        var lyricsW = current == MiniPlayerForm.Lyrics ? 540 - band : 540 + band;
        var lyricsH = current == MiniPlayerForm.Lyrics ? 320 - band : 320 + band;
        var tallRatio = current == MiniPlayerForm.LargeIcon ? 1.30 - ratioBand : 1.30 + ratioBand;

        if (width <= iconW && height <= iconH) return MiniPlayerForm.Icon;
        if (height <= barH) return MiniPlayerForm.Bar;
        if (width >= lyricsW && height >= lyricsH) return MiniPlayerForm.Lyrics;
        if (height / width >= tallRatio) return MiniPlayerForm.LargeIcon;
        return MiniPlayerForm.Card;
    }

    /// <summary>Called by the window on every resize with the current client size.</summary>
    public void UpdateFromSize(double width, double height)
    {
        _lastWidth = width;
        _lastHeight = height;
        // A fixed design keeps its form whatever the window does; Lyrics opened from a
        // design is handed back explicitly by ToggleLyricsForm.
        if (IsStyleLocked) return;
        // Lyrics below keeps its form at any size too (the window's limits keep it usable).
        if (IsLyricsBelowMode)
        {
            Form = MiniPlayerForm.Lyrics;
            return;
        }
        // Full Artwork keeps its form at any size: growing the window was what turned the
        // cover into the lyrics split (Discord 12-04, Mantis), and a tiling window manager
        // sizes the window itself.
        if (IsFullArtworkMode)
        {
            Form = MiniPlayerForm.LargeIcon;
            return;
        }

        var next = ComputeForm(width, height, Form, FormHysteresisPx, FormHysteresisRatio);
        if (next == Form) return;

        Form = next;
        // A layer left open in a form that can't host it would linger invisibly
        // and swallow the first toggle back.
        if (!SupportsDrawer && Drawer != MiniDrawer.None)
            Drawer = MiniDrawer.None;
    }

    /// <summary>Canonical size for a form, used when a menu action jumps straight to it.
    /// Proportions follow the iOS Live-Activity references: the Bar is chunkier than a
    /// strip (~2.2:1) and the Lyrics split is closer to 1.55:1 so the flow gets more
    /// vertical room. Each size must still land in its own form through ComputeForm.</summary>
    public static (double Width, double Height) CanonicalSize(MiniPlayerForm form) => form switch
    {
        MiniPlayerForm.Icon => (176, 176),
        MiniPlayerForm.Bar => (420, 188),
        MiniPlayerForm.LargeIcon => (340, 520),
        MiniPlayerForm.Lyrics => (640, 412),
        MiniPlayerForm.Pill => (360, 140),
        MiniPlayerForm.Sleeve => (340, 372),
        _ => (340, 432),
    };

    /// <summary>Size Full Artwork opens at the first time in a session: the cover square, its
    /// controls over the lower part on hover. Any size from there is the user's.</summary>
    public static (double Width, double Height) FullArtworkSize => (400, 400);

    /// <summary>Least size in Full Artwork: the controls row still fits (the transport
    /// drops shuffle / repeat below ~194 px, as on every form).</summary>
    public const double FullArtworkMinSize = 240;

    /// <summary>Least size of the lyrics split opened from a fixed design (where the size no
    /// longer picks the form): the smallest the classic split reaches, ComputeForm's lyrics
    /// region less its dead-band. Below it the art column (190 wide at least) took the whole
    /// window: the lyrics column went to nothing and "…" / the time left fell off the edge.</summary>
    public const double LyricsSplitMinWidth = 540 - FormHysteresisPx, LyricsSplitMinHeight = 320 - FormHysteresisPx;

    /// <summary>Bounds of the controls' scale with Settings ▸ "Scale Controls With Window Size":
    /// 0.8 keeps the 30 px round buttons at 24 px, 1.6 is the lyric text's own cap.</summary>
    public const double ChromeScaleMin = 0.8, ChromeScaleMax = 1.6;

    /// <summary>
    /// Scale of the controls (title, buttons, seek and volume bars) in Full Artwork and the
    /// lyrics forms (Discord 12-08: "the text and other ui elements also scale proportionally").
    /// 1 at the mode's own default size (Full Artwork 400x400, the split 640x412, Lyrics below
    /// 420x740), following the window's tighter side from there like the lyric text does, within
    /// <see cref="ChromeScaleMin"/>..<see cref="ChromeScaleMax"/>, in 0.05 steps (a drag does not
    /// re-lay the controls on every pixel). 1 with the setting off and on every other form.
    /// </summary>
    public static double ChromeScale(MiniPlayerForm form, bool fullArtwork, bool lyricsBelow,
        double width, double height, bool scaleWithWindow)
    {
        if (!scaleWithWindow || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return 1;
        (double W, double H) reference;
        if (form == MiniPlayerForm.Lyrics) reference = lyricsBelow ? LyricsBelowSize : CanonicalSize(MiniPlayerForm.Lyrics);
        else if (form == MiniPlayerForm.LargeIcon && fullArtwork) reference = FullArtworkSize;
        else return 1;
        var scale = Math.Clamp(Math.Min(width / reference.W, height / reference.H), ChromeScaleMin, ChromeScaleMax);
        return Math.Round(scale * 20) / 20;
    }

    /// <summary>Raised when a menu action wants the window resized into a specific form.</summary>
    public event Action<MiniPlayerForm>? FormResizeRequested;

    /// <summary>Form to return to when lyrics are dismissed. Only ever written on the way
    /// in, so the split view always hands back the layout the user actually came from.</summary>
    private MiniPlayerForm _formBeforeLyrics = MiniPlayerForm.Card;

    /// <summary>The "…" menu keeps this item in the list while lyrics are open — it is the
    /// only way back out — so its label has to say which direction it goes.</summary>
    public string LyricsMenuLabel => Noctis.Localization.Loc.T(IsLyricsForm ? "MiniPlayer.HideLyrics" : "PlaybackBar.LyricsTip");

    [RelayCommand]
    private void ToggleLyricsForm()
    {
        if (IsLyricsForm)
        {
            // Lyrics opened from Full Artwork hand the full cover back, not a small card
            // (Discord 11-24, Mantis).
            if (_fullArtworkBeforeLyrics && !IsStyleLocked)
            {
                _fullArtworkBeforeLyrics = false;
                EnterFullArtwork();
                return;
            }
            // Icon has no "…" menu, so it can't be the form we came from; Lyrics itself
            // would be a no-op. Card is the neutral fallback either way — unless a fixed
            // design is selected, which always takes the window back.
            var back = StyleForm ?? (_formBeforeLyrics is MiniPlayerForm.Lyrics or MiniPlayerForm.Icon
                ? MiniPlayerForm.Card
                : _formBeforeLyrics);
            FormResizeRequested?.Invoke(back);
            // Size no longer drives the form under a design: hand it back explicitly.
            if (IsStyleLocked) Form = back;
            return;
        }

        _formBeforeLyrics = Form;
        _fullArtworkBeforeLyrics = IsFullArtworkActive;
        // Resize first (the window captures the size being left), then let the size decide again.
        FormResizeRequested?.Invoke(MiniPlayerForm.Lyrics);
        if (_fullArtworkBeforeLyrics)
        {
            IsFullArtworkMode = false;
            if (double.IsFinite(_lastWidth) && double.IsFinite(_lastHeight))
                UpdateFromSize(_lastWidth, _lastHeight);
        }
        if (IsStyleLocked) Form = MiniPlayerForm.Lyrics;
    }

    // ── Lyrics below (GitHub #272) ──
    // The lyrics split with its columns stacked: the controls on top, the synced lyrics in a tall
    // panel below (the same lyric list, scroller and empty state as the split; the window only
    // rearranges LyricsFormRoot). A mode like Full Artwork: resizing never picks another form,
    // the window has its own size limits and its own remembered size, and it comes back after
    // a restart. "…" ▸ Lyrics below / Lyrics beside switches shape; Hide Lyrics leaves it.

    /// <summary>Lyrics below is on (persisted per computer with its size). Held through the glide
    /// out of it, so the window never passes through the forms in between.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsBelow), nameof(LyricsShapeMenuLabel))]
    private bool _isLyricsBelowMode;

    partial void OnIsLyricsBelowModeChanged(bool value) => Settings.SetMiniPlayerLyricsBelow(value);

    /// <summary>The lyrics form is showing in its stacked layout.</summary>
    public bool IsLyricsBelow => IsLyricsBelowMode && IsLyricsForm;

    /// <summary>The second lyrics row of the "…" menu names the other shape.</summary>
    public string LyricsShapeMenuLabel => Noctis.Localization.Loc.T(IsLyricsBelow ? "MiniPlayer.LyricsBeside" : "MiniPlayer.LyricsBelow");

    /// <summary>Size Lyrics below opens at the first time: the bar's width with the lyrics about
    /// four of its heights below it (the issue's reference picture). Any size from there is the user's.</summary>
    public static (double Width, double Height) LyricsBelowSize => (420, 740);

    /// <summary>Least size in Lyrics below: the controls row keeps shuffle / repeat, and a few
    /// lyric lines fit under the header.</summary>
    public const double LyricsBelowMinWidth = 260, LyricsBelowMinHeight = 380;

    /// <summary>Raised to glide into Lyrics below (true, the window captures the size being left)
    /// or from it to the lyrics split (false; the window ends the mode when it lands).</summary>
    public event Action<bool>? LyricsBelowResizeRequested;

    [RelayCommand]
    private void ToggleLyricsShape()
    {
        if (IsLyricsBelow)
        {
            if (LyricsBelowResizeRequested is { } beside) beside(false);
            else EndLyricsBelow();
            return;
        }

        // From the split the way back stays what the split was opened from.
        if (!IsLyricsForm)
        {
            _formBeforeLyrics = Form;
            _fullArtworkBeforeLyrics = IsFullArtworkActive;
        }
        // Resize first, while Form still names the form being left.
        LyricsBelowResizeRequested?.Invoke(true);
        // On before Full Artwork goes off: the window's limits follow the mode that is on.
        IsLyricsBelowMode = true;
        if (IsFullArtworkActive) IsFullArtworkMode = false;
        Form = MiniPlayerForm.Lyrics;
        if (!SupportsDrawer && Drawer != MiniDrawer.None) Drawer = MiniDrawer.None;
    }

    /// <summary>Turns Lyrics below off (the window settles the form where its glide landed).</summary>
    public void EndLyricsBelow() => IsLyricsBelowMode = false;

    // ── Full Artwork ──
    // A mode, not a size: the "…" item turns it on and off. While on, the window shows the
    // whole cover at any size (the controls come up on hover), its size limits open up, and
    // resizing never picks another form (Discord 12-04, Mantis: "make Full Artwork actually
    // full artwork"; growing the window brought the lyrics split back). The tall card reached
    // by dragging the window tall is still a size-driven form of its own, as before.

    /// <summary>Full Artwork is on (persisted per computer with the mini player's size).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullArtworkActive))]
    private bool _isFullArtworkMode;

    partial void OnIsFullArtworkModeChanged(bool value) => Settings.SetMiniPlayerFullArtwork(value);

    /// <summary>The mode is on and showing: a fixed design keeps it for when Classic comes back.</summary>
    public bool IsFullArtworkActive => IsFullArtworkMode && !IsStyleLocked;

    /// <summary>Set when Lyrics was opened from Full Artwork, so Hide Lyrics returns to it.</summary>
    private bool _fullArtworkBeforeLyrics;

    /// <summary>"…" menu ▸ Full Artwork, in every classic form (the item shows its state).
    /// A fixed design keeps its own form.</summary>
    public bool ShowFullArtworkMenuItem => !IsStyleLocked;

    /// <summary>Raised to enter (true) or leave (false) Full Artwork. Entering: the window
    /// captures the size being left, opens its size limits and glides to the full cover.
    /// Leaving: it glides back to that size and calls <see cref="EndFullArtwork"/> when it lands,
    /// so the glide never passes through the forms in between.</summary>
    public event Action<bool>? FullArtworkResizeRequested;

    [RelayCommand]
    private void ToggleFullArtwork()
    {
        if (IsStyleLocked) return;
        if (!IsFullArtworkMode)
        {
            _fullArtworkBeforeLyrics = false;
            EnterFullArtwork();
            return;
        }
        if (FullArtworkResizeRequested is { } leave) leave(false);
        else EndFullArtwork();
    }

    private void EnterFullArtwork()
    {
        // Resize first, while Form still names the form being left (the window keeps it with
        // the size it hands back).
        FullArtworkResizeRequested?.Invoke(true);
        IsFullArtworkMode = true;
        // Full Artwork takes the place of the lyrics (Form below ends Lyrics below too).
        IsLyricsBelowMode = false;
        Form = MiniPlayerForm.LargeIcon;
        if (!SupportsDrawer && Drawer != MiniDrawer.None) Drawer = MiniDrawer.None;
    }

    /// <summary>Turns the mode off and lets the window's size pick the form again.</summary>
    public void EndFullArtwork() => EndFullArtwork(_lastWidth, _lastHeight, null);

    /// <summary>As <see cref="EndFullArtwork()"/>, at the size the window's glide landed on (the
    /// last Resized can still carry the frame before it: a platform resize lands a frame late,
    /// and from a large window that frame read as the lyrics split), settled with the resize band
    /// of <paramref name="form"/>, the form that size was left in (a tall card at 549 wide is
    /// still one, while the raw thresholds call it the lyrics split). Null: the raw thresholds.</summary>
    public void EndFullArtwork(double width, double height, MiniPlayerForm? form)
    {
        if (!IsFullArtworkMode) return;
        if (double.IsFinite(width) && double.IsFinite(height))
        {
            _lastWidth = width;
            _lastHeight = height;
        }
        IsFullArtworkMode = false;
        SettleForm(form ?? ComputeForm(_lastWidth, _lastHeight), _lastWidth, _lastHeight);
    }

    /// <summary>
    /// A glide into <paramref name="form"/> landed at its size: that form's own resize band
    /// decides (it is where the user left it). Per frame the form follows the size with the band
    /// of the form being LEFT, and the lyrics split's reaches down to 530 wide: a card or tall
    /// card left at 530-549 wide (its own band keeps it short of the split) came back from Hide
    /// Lyrics at its size and stayed the lyrics split.
    /// </summary>
    public void SettleForm(MiniPlayerForm form, double width, double height)
    {
        if (double.IsFinite(width) && double.IsFinite(height))
        {
            _lastWidth = width;
            _lastHeight = height;
        }
        if (IsStyleLocked || IsFullArtworkMode || IsLyricsBelowMode) return;
        var next = ComputeForm(_lastWidth, _lastHeight, form, FormHysteresisPx, FormHysteresisRatio);
        if (next == Form) return;
        Form = next;
        if (!SupportsDrawer && Drawer != MiniDrawer.None) Drawer = MiniDrawer.None;
    }

    // ── Bottom-sheet layers ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDrawerOpen), nameof(IsSearchDrawer),
        nameof(IsQueueDrawer))]
    private MiniDrawer _drawer = MiniDrawer.None;

    public bool IsDrawerOpen => Drawer != MiniDrawer.None;
    public bool IsSearchDrawer => Drawer == MiniDrawer.Search;
    public bool IsQueueDrawer => Drawer == MiniDrawer.Queue;

    [RelayCommand]
    private void ToggleSearchDrawer() => Drawer = Drawer == MiniDrawer.Search ? MiniDrawer.None : MiniDrawer.Search;

    [RelayCommand]
    private void ToggleQueueDrawer() => Drawer = Drawer == MiniDrawer.Queue ? MiniDrawer.None : MiniDrawer.Queue;

    // ── Volume row ──
    // "…" ▸ Volume swaps the card's seek row for a volume row of the same look, in every form
    // and design (the Full Artwork card keeps its own permanent bar). It hands back to the
    // seek bar VolumeAutoHide after the last change or hover (the window reports hovers).

    /// <summary>How long the volume row stays without a change or a hover.</summary>
    internal static TimeSpan VolumeAutoHide { get; set; } = TimeSpan.FromSeconds(4);

    [ObservableProperty] private bool _isVolumeShown;

    private DispatcherTimer? _volumeHide;

    /// <summary>True while the auto-hide countdown runs (tests).</summary>
    internal bool IsVolumeHideTimerRunning => _volumeHide?.IsEnabled == true;

    [RelayCommand]
    private void ToggleVolume() => IsVolumeShown = !IsVolumeShown && ShowVolumeMenuItem;

    partial void OnIsVolumeShownChanged(bool value)
    {
        if (value) RestartVolumeHide();
        else _volumeHide?.Stop();
    }

    /// <summary>Restarts the countdown while the row is up (a change, a hover over it).</summary>
    public void KeepVolumeShown()
    {
        if (IsVolumeShown) RestartVolumeHide();
    }

    private void RestartVolumeHide()
    {
        if (_disposed) return;
        if (_volumeHide == null)
        {
            _volumeHide = new DispatcherTimer { Interval = VolumeAutoHide };
            _volumeHide.Tick += (_, _) =>
            {
                _volumeHide?.Stop();
                IsVolumeShown = false;
            };
        }
        _volumeHide.Stop();
        _volumeHide.Interval = VolumeAutoHide;
        _volumeHide.Start();
    }

    [RelayCommand]
    private void CloseDrawer() => Drawer = MiniDrawer.None;

    // ── Library search (Search layer) ──

    private DispatcherTimer? _searchDebounce;
    // Bumped per fill so an in-flight streamed fill (StreamingFill) yields to a newer one.
    private int _searchFillGeneration;

    /// <summary>True while the window is sliding the drawer open/closed (set by the window).
    /// Row streaming waits for it: rows inflated mid-slide are re-laid-out on every resize
    /// tick, which is what the "Search lags for a second" hitch was made of.</summary>
    public bool IsDrawerAnimating { get; set; }

    /// <summary>Rows the drawer shows, for both a query's hits and the empty-query shuffle.</summary>
    private const int SearchResultCap = 30;

    [ObservableProperty] private string _searchQuery = string.Empty;

    public BulkObservableCollection<Track> SearchResults { get; } = new();

    partial void OnSearchQueryChanged(string value)
    {
        _searchDebounce?.Stop();

        // Cleared back to empty: no filtering to debounce, and leaving the previous
        // query's hits on screen for another 150ms reads as a stuck list. Drop
        // straight back to a fresh shuffle.
        if (string.IsNullOrWhiteSpace(value))
        {
            _searchDebounce = null;
            ShowShuffledSuggestions();
            return;
        }

        // Debounce so per-keystroke filtering of a large library doesn't churn the UI.
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce?.Stop();
            _searchDebounce = null;
            StreamingFill.Into(SearchResults, FilterTracks(_library.Tracks, SearchQuery, SearchResultCap),
                ++_searchFillGeneration, () => _searchFillGeneration, gate: () => !IsDrawerAnimating);
        };
        _searchDebounce.Start();
    }

    /// <summary>
    /// Empty-query state: a random slice of the library so the drawer always opens
    /// onto something tappable instead of a blank sheet.
    /// </summary>
    private void ShowShuffledSuggestions()
        => StreamingFill.Into(SearchResults, ShuffleSample(_library.Tracks, SearchResultCap, Random.Shared),
            ++_searchFillGeneration, () => _searchFillGeneration, gate: () => !IsDrawerAnimating);

    /// <summary>
    /// <paramref name="limit"/> tracks drawn at random from <paramref name="tracks"/>, or all
    /// of them when the library is smaller. Partial Fisher–Yates over an index array: draws are
    /// distinct, every track is equally likely, and the caller's collection — which is the live
    /// <see cref="ILibraryService.Tracks"/> backing the Songs list — is never reordered.
    /// </summary>
    public static List<Track> ShuffleSample(IReadOnlyList<Track> tracks, int limit, Random rng)
    {
        var take = Math.Min(limit, tracks.Count);
        if (take <= 0) return new List<Track>();

        var indices = new int[tracks.Count];
        for (var i = 0; i < indices.Length; i++)
            indices[i] = i;

        var sample = new List<Track>(take);
        for (var i = 0; i < take; i++)
        {
            var pick = rng.Next(i, indices.Length);
            (indices[i], indices[pick]) = (indices[pick], indices[i]);
            sample.Add(tracks[indices[i]]);
        }

        return sample;
    }

    /// <summary>
    /// Title/artist/album match over the tracks' cached normalized search keys (same
    /// normalization as app-wide search); prefix matches on title, then artist, rank
    /// above plain substring hits so the expected row lands on top.
    /// </summary>
    public static List<Track> FilterTracks(IReadOnlyList<Track> tracks, string query, int limit)
    {
        var q = SearchText.Normalize(query.Trim());
        if (q.Length == 0) return new List<Track>();

        var ranked = new List<(int Rank, Track Track)>();
        foreach (var t in tracks)
        {
            int rank;
            if (t.SearchTitleKey.StartsWith(q, StringComparison.Ordinal)) rank = 0;
            else if (t.SearchArtistKey.StartsWith(q, StringComparison.Ordinal)) rank = 1;
            else if (t.SearchTitleKey.Contains(q, StringComparison.Ordinal) ||
                     t.SearchArtistKey.Contains(q, StringComparison.Ordinal) ||
                     t.SearchAlbumKey.Contains(q, StringComparison.Ordinal)) rank = 2;
            else continue;

            ranked.Add((rank, t));
        }

        return ranked
            .OrderBy(r => r.Rank)
            .ThenBy(r => r.Track.Title, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(r => r.Track)
            .ToList();
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    /// <summary>Play a search hit immediately (front of queue + skip), keeping the rest of the queue.</summary>
    [RelayCommand]
    private void PlaySearchResult(Track track)
    {
        // Plays now, so no "Playing Next" pill (it would also land in the hidden main window).
        Player.AddNext(track, announce: false);
        Player.NextCommand.Execute(null);
    }

    // ── Queue layer ──

    /// <summary>
    /// The queue can hold tens of thousands of tracks, so the layer shows a capped
    /// preview of Up Next.
    /// </summary>
    private const int QueuePreviewCap = 100;

    /// <summary>
    /// The drawer's rows: <see cref="MiniQueueRow"/>s, plus — while played songs are kept
    /// (<see cref="PlayerViewModel.ShowPlayedInQueue"/>, GitHub #124) — a "Played" header,
    /// the played rows oldest first, then an "Up Next" <see cref="MiniQueueHeader"/> ahead of
    /// the Up Next rows. One list rather than two so the drawer keeps its single
    /// virtualized panel (two lists stacked in the ScrollViewer would both inflate every row).
    /// </summary>
    public BulkObservableCollection<object> QueuePreview { get; } = new();

    [ObservableProperty] private bool _queuePreviewTruncated;

    /// <summary>The list carries its own Played / Up Next headers, so the fixed Up Next
    /// header above it steps aside.</summary>
    [ObservableProperty] private bool _queuePreviewHasPlayed;

    /// <summary>Index in <see cref="QueuePreview"/> of the last played row (the boundary the
    /// drawer opens on), or -1 when no played rows are listed.</summary>
    public int QueueBoundaryIndex { get; private set; } = -1;

    private bool _queueRefreshPosted;

    /// <summary>Live edits arrive in bursts (a track end touches Up Next AND History; a jump
    /// back N songs is ~2N single edits), so they rebuild the rows once, on the next turn.</summary>
    private void ScheduleQueueRefresh()
    {
        if (Drawer != MiniDrawer.Queue || _queueRefreshPosted) return;
        _queueRefreshPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queueRefreshPosted = false;
            if (Drawer == MiniDrawer.Queue) RefreshQueuePreview();
        }, DispatcherPriority.Normal);
    }

    private void RefreshQueuePreview()
    {
        // Filled in one go, not streamed: the list's panel is virtualized (see
        // MiniPlayerWindow.axaml), so only the handful of rows in the viewport are ever
        // inflated and the whole fill measured 13-24 ms. Streaming it in ten-row slices
        // was what the non-virtualized list needed, and it left the drawer's scrollbar
        // growing under the user's thumb for the first second of scrolling.
        var upNext = Player.UpNext;
        var truncated = upNext.Count > QueuePreviewCap;
        var showPlayed = Player.ShowPlayedInQueue && Player.PlayedTracks.Count > 0;
        var played = Player.PlayedTracks;
        var rows = new List<object>((showPlayed ? played.Count + 2 : 0) + Math.Min(upNext.Count, QueuePreviewCap));
        if (showPlayed)
        {
            rows.Add(new MiniQueueHeader(isPlayed: true, showTruncated: false));
            for (var i = 0; i < played.Count; i++)
                rows.Add(new MiniQueueRow(played[i], i, isPlayed: true));
            rows.Add(new MiniQueueHeader(isPlayed: false, showTruncated: truncated));
        }
        var take = Math.Min(upNext.Count, QueuePreviewCap);
        for (var i = 0; i < take; i++)
            rows.Add(new MiniQueueRow(upNext[i], i, isPlayed: false));

        QueueBoundaryIndex = showPlayed ? played.Count : -1;
        QueuePreview.ReplaceAll(rows);
        QueuePreviewTruncated = truncated;
        QueuePreviewHasPlayed = showPlayed;
    }

    partial void OnDrawerChanged(MiniDrawer value)
    {
        if (value == MiniDrawer.Queue)
            RefreshQueuePreview();
        // Reshuffle per open so the sheet isn't the same thirty rows every time.
        // A live query survives a close/reopen, so only refill the empty state.
        else if (value == MiniDrawer.Search && string.IsNullOrWhiteSpace(SearchQuery))
            ShowShuffledSuggestions();
    }

    /// <summary>Plays a drawer row by its own position, so the second copy of a song queued
    /// twice plays that copy (IndexOf found the first one). A row from before a refresh
    /// that has not landed yet falls back to the song's first position, as before.</summary>
    [RelayCommand]
    private void PlayFromQueue(MiniQueueRow row)
    {
        if (row.IsPlayed)
        {
            var played = Player.PlayedTracks;
            var at = row.Index < played.Count && ReferenceEquals(played[row.Index], row.Track)
                ? row.Index
                : played.IndexOf(row.Track);
            if (at >= 0) Player.PlayPlayedAt(at);
            return;
        }

        var index = UpNextIndexOf(row);
        if (index >= 0)
            Player.PlayFromUpNextAt(index);
    }

    /// <summary>The Up Next index a row stands for, by its own position (see
    /// <see cref="PlayFromQueue"/>), or -1 for a played row or one no longer queued.</summary>
    private int UpNextIndexOf(MiniQueueRow row)
    {
        if (row.IsPlayed) return -1;
        var upNext = Player.UpNext;
        return row.Index < upNext.Count && ReferenceEquals(upNext[row.Index], row.Track)
            ? row.Index
            : upNext.IndexOf(row.Track);
    }

    /// <summary>Index in <see cref="QueuePreview"/> of the first Up Next row.</summary>
    public int QueueUpNextStart => QueuePreviewHasPlayed ? QueueBoundaryIndex + 2 : 0;

    /// <summary>
    /// Row menu ▸ Remove from Queue / Delete on a focused row: the same removal the main Queue
    /// panel makes. An Up Next row leaves Up Next (and Repeat All's cycle, RemoveFromQueue); a
    /// played row leaves the played list — it is played row i of the panel's rows too, since
    /// the drawer lists played songs only while Keep Played Songs is on.
    /// </summary>
    [RelayCommand]
    private void RemoveFromQueue(MiniQueueRow row)
    {
        if (row.IsPlayed)
        {
            var played = Player.PlayedTracks;
            var at = row.Index < played.Count && ReferenceEquals(played[row.Index], row.Track)
                ? row.Index
                : played.IndexOf(row.Track);
            if (at < 0 || !Player.KeepPlayedInQueue) return;
            Player.RemoveQueueRows(new[] { at });
        }
        else
        {
            var index = UpNextIndexOf(row);
            if (index < 0) return;
            Player.RemoveFromQueue(index);
        }
        // Rebuilt now, not on the next turn: the row's Index values below it moved.
        if (Drawer == MiniDrawer.Queue) RefreshQueuePreview();
    }

    /// <summary>
    /// Drag to reorder: moves an Up Next row to Up Next slot <paramref name="toUpNextIndex"/>
    /// (ObservableCollection.Move semantics), as the main Queue panel's drag does. Played rows
    /// stay put. Returns false when nothing moved.
    /// </summary>
    public bool MoveQueueRow(MiniQueueRow row, int toUpNextIndex)
    {
        var from = UpNextIndexOf(row);
        if (from < 0) return false;
        var to = Math.Clamp(toUpNextIndex, 0, Math.Min(Player.UpNext.Count, QueuePreviewCap) - 1);
        if (to == from) return false;
        Player.MoveInQueue(from, to);
        // Synchronously, so the rows the drag's glide just snapped home already show the move.
        if (Drawer == MiniDrawer.Queue) RefreshQueuePreview();
        return true;
    }
}

/// <summary>A section label in the mini player's Queue drawer ("Played" / "Up Next").</summary>
public sealed class MiniQueueHeader
{
    public MiniQueueHeader(bool isPlayed, bool showTruncated)
    {
        IsPlayed = isPlayed;
        ShowTruncated = showTruncated;
    }

    public bool IsPlayed { get; }
    public bool IsUpNext => !IsPlayed;
    /// <summary>"Showing first 100" beside the Up Next label.</summary>
    public bool ShowTruncated { get; }
}

/// <summary>A song in the mini player's Queue drawer: a played song (<see cref="Index"/> into
/// <see cref="PlayerViewModel.PlayedTracks"/>) or an Up Next one (into
/// <see cref="PlayerViewModel.UpNext"/>).</summary>
public sealed class MiniQueueRow
{
    public MiniQueueRow(Track track, int index, bool isPlayed)
    {
        Track = track;
        Index = index;
        IsPlayed = isPlayed;
    }

    public Track Track { get; }
    public int Index { get; }
    public bool IsPlayed { get; }
}
