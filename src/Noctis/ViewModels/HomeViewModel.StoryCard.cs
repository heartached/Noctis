using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;

namespace Noctis.ViewModels;

/// <summary>
/// What Home's yearly story card shows (owner 12-19, hint V1): the season's year, the top song's
/// cover in front of another of the year's top covers, and the top song's cover colours, taken
/// by the story's own rule (<see cref="RecapAssets.LookOf"/>). Its words follow the UI language.
/// </summary>
public sealed class HomeStoryCard : ObservableObject
{
    internal HomeStoryCard(int year, bool soFar, string? frontCover, string? backCover, RecapLook look, Bitmap? backdrop, int? seasonYear = null)
    {
        Year = year;
        SeasonYear = seasonYear ?? year;
        IsSoFar = soFar;
        Period = RecapSeason.PeriodOf(year);
        FrontCover = frontCover;
        BackCover = backCover;
        Look = look;
        Backdrop = backdrop;
        var deep = ToColor(look.Deep);
        var wash = ToColor(look.Wash);
        Background = new SolidColorBrush(deep);
        AccentBrush = new SolidColorBrush(ToColor(look.Accent));
        // The mockup's wash: the deep tone at the text, the cover colour by 62 %, nearly clear at the end.
        Wash = new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(1, 0, Avalonia.RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF0, deep.R, deep.G, deep.B), 0),
                new GradientStop(Color.FromArgb(0x80, wash.R, wash.G, wash.B), 0.62),
                new GradientStop(Color.FromArgb(0x14, 0, 0, 0), 1),
            },
        };
    }

    private static Color ToColor(SKColor c) => Color.FromRgb(c.Red, c.Green, c.Blue);

    /// <summary>The story's year (<see cref="RecapSeason.StoryYear"/>: December, this year so far;
    /// January, last year, or this year when last year had too little listening).</summary>
    public int Year { get; }
    /// <summary>The season the card belongs to (<see cref="RecapSeason.YearOf"/>): Play and the x end it.</summary>
    public int SeasonYear { get; }
    public bool IsSoFar { get; }
    public WrapPeriod Period { get; }
    public RecapLook Look { get; }

    /// <summary>The top song's cover (front) and one more of the year's top covers behind it.</summary>
    public string? FrontCover { get; }
    public string? BackCover { get; }
    public bool HasBackCover => BackCover != null;

    /// <summary>The top song's cover, blurred (made once with the card).</summary>
    public Bitmap? Backdrop { get; }
    public IBrush Background { get; }
    public IBrush Wash { get; }
    public IBrush AccentBrush { get; }

    public string YearText => Year.ToString(CultureInfo.InvariantCulture);

    /// <summary>The story's name over the title: "2026 Wrapped".</summary>
    public string Label => RecapOffer.NameOf(Year);
    public string Title => Loc.T("Home.Story.Ready", YearText);
    public string Line => Loc.T(IsSoFar ? "Home.Story.LineSoFar" : "Home.Story.Line");
    public string PlayText => Loc.T("Home.Story.Play");
    public string LaterText => Loc.T("Home.Story.Later");
    /// <summary>The x's name and tip.</summary>
    public string HideName => Loc.T("Home.Story.Hide");

    /// <summary>The words read right to left (the app itself is not mirrored: only the text column).</summary>
    public FlowDirection TextFlow => Loc.Instance.Culture.TextInfo.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    internal void RaiseTexts()
    {
        foreach (var name in new[] { nameof(Label), nameof(Title), nameof(Line), nameof(PlayText), nameof(LaterText), nameof(HideName), nameof(TextFlow) })
            OnPropertyChanged(name);
    }
}

public partial class HomeViewModel
{
    /// <summary>The card's height at 100 % (hint V1's 196 px); it grows only when its buttons wrap.</summary>
    internal const double StoryCardHeight = 196;

    private IPersistenceService? _persistence;

    /// <summary>The season rule with its clock (tests set another clock before the first rebuild).</summary>
    internal RecapSeason StorySeason { get; set; } = new(() => DateTime.Now);

    /// <summary>The Wrap's saved years (a finished year's story uses its saved figures, as the
    /// story pop-up does); null: the app's.</summary>
    internal IWrapArchiveService? StoryArchive { get; set; }

    /// <summary>Opens the story pop-up (tests replace it).</summary>
    internal Func<RecapViewModel, Task> ShowStory { get; set; } = vm => Views.RecapDialog.ShowAsync(vm);

    /// <summary>The small message Later and the x leave ("Hidden for a week."); the window's notice.</summary>
    public Action<string>? ShowNotice { get; set; }

    /// <summary>The season's card once its story is known to exist; null otherwise.</summary>
    [ObservableProperty] private HomeStoryCard? _storyCard;

    /// <summary>The card is on the page (false while Later, the x or Play put it away).</summary>
    [ObservableProperty] private bool _isStoryCardShown;

    /// <summary>The local day the "is there a story" check last ran: it runs at most once a day.</summary>
    private DateTime? _storyCheckedOn;
    private int _storyGeneration;
    private bool _showStoryCardLocal = true;

    /// <summary>The check in flight (tests await it).</summary>
    internal Task StoryCheck { get; private set; } = Task.CompletedTask;

    /// <summary>The persisted settings once Settings has loaded them (the card's state lives there).</summary>
    private AppSettings? LoadedSettings => _settings is { IsSettingsLoaded: true } s ? s.GetSettings() : null;

    /// <summary>
    /// "Show the yearly story card" (Settings › Home; default on). Off: the card never shows.
    /// Saved with the other Home settings in settings.json.
    /// </summary>
    public bool ShowStoryCard
    {
        get => LoadedSettings?.HomeShowStoryCard ?? _showStoryCardLocal;
        set
        {
            if (value == ShowStoryCard) return;
            _showStoryCardLocal = value;
            SaveStoryState(s => s.HomeShowStoryCard = value);
            OnPropertyChanged();
            if (!value) IsStoryCardShown = false;
            else
            {
                _storyCheckedOn = null;
                CheckStoryCard();
            }
        }
    }

    /// <summary>
    /// Whether the season's card should be on Home: at most once a day, after the first full
    /// rebuild (the library and the play log are loaded) and once Settings is loaded (the card's
    /// Later / x state is there). Outside the season nothing is computed; in it the story is
    /// built once, off the UI thread.
    /// </summary>
    internal void CheckStoryCard()
    {
        var now = StorySeason.Now;
        if (_storyCheckedOn == now.Date) return;
        // The story's name everywhere else ("2026 Wrapped"): its year may need last year's
        // listening, looked at once a day once the library and the log are loaded.
        if (_rowsBuilt && _playHistory != null)
            _ = RecapOffer.Instance.Refresh(_playHistory, _library.Tracks, StoryArchive ?? App.Services?.GetService<IWrapArchiveService>());
        if (RecapSeason.YearOf(now) is not int year)
        {
            _storyCheckedOn = now.Date;
            IsStoryCardShown = false;
            StoryCard = null;
            return;
        }
        if (!_rowsBuilt || _playHistory == null || LoadedSettings is not { } settings) return;
        _storyCheckedOn = now.Date;
        if (!StorySeason.MayShow(settings.HomeShowStoryCard, settings.HomeStoryCardDoneYear, settings.HomeStoryCardLaterUntil))
        {
            IsStoryCardShown = false;
            return;
        }
        StoryCheck = BuildStoryCardAsync(year, now);
    }

    private async Task BuildStoryCardAsync(int year, DateTime now)
    {
        var generation = ++_storyGeneration;
        var history = _playHistory!;
        var tracks = _library.Tracks;
        var archive = StoryArchive ?? App.Services?.GetService<IWrapArchiveService>();
        var accent = RecapViewModel.AppAccent();
        var seasonYear = year;
        (string? Front, string? Back, RecapLook Look, byte[]? Png)? made = null;
        try
        {
            // The year rule (RecapSeason.StoryYear): in January last year, unless it had too
            // little listening for a story; then this year.
            (made, year) = await Task.Run(() =>
            {
                var story = MakeStoryCard(history, tracks, archive, RecapSeason.PeriodOf(seasonYear), now, accent);
                if (story == null && seasonYear != now.Year)
                    return (MakeStoryCard(history, tracks, archive, RecapSeason.PeriodOf(now.Year), now, accent), now.Year);
                return (story, seasonYear);
            });
        }
        catch (Exception ex)
        {
            DebugLog.WriteOnce("Home", "story-card-failed", $"story card check failed: {ex}");
        }
        if (generation != _storyGeneration) return;
        if (made is not { } m)
        {
            StoryCard = null;
            IsStoryCardShown = false;
            return;
        }
        Bitmap? backdrop = null;
        if (m.Png != null)
        {
            try { backdrop = new Bitmap(new MemoryStream(m.Png)); }
            catch { /* the card's own colour stands in */ }
        }
        StoryCard = new HomeStoryCard(year, year == now.Year, m.Front, m.Back, m.Look, backdrop, seasonYear);
        IsStoryCardShown = true;
    }

    /// <summary>The story by its own rule (<see cref="RecapStoryBuilder"/>; null when there is not
    /// enough listening), then the card's covers, colours and blurred backdrop. Off the UI thread.</summary>
    internal static (string? Front, string? Back, RecapLook Look, byte[]? Png)? MakeStoryCard(
        IPlayHistoryService history, IReadOnlyList<Track> tracks, IWrapArchiveService? archive,
        WrapPeriod period, DateTime now, SKColor accent)
    {
        var events = history.Events;
        var byId = new Dictionary<Guid, Track>(tracks.Count);
        foreach (var t in tracks) byId[t.Id] = t;
        // A finished year: the Wrap's saved figures, as the story pop-up reads them.
        WrapStats? saved = null;
        IReadOnlyList<WrapDay>? days = null;
        if (archive != null)
        {
            if (period.End <= new DateTime(now.Year, 1, 1)) saved = archive.GetPeriod(period);
            days = archive.Days;
        }
        var story = RecapStoryBuilder.Build(events, byId, period, now, saved, days);
        if (!story.IsEnough) return null;

        var front = story.Songs.Count > 0 ? story.Songs[0].ArtworkPath : null;
        front ??= story.Wall.Count > 0 ? story.Wall[0] : null;
        string? back = null;
        foreach (var path in new[] { story.Album?.ArtworkPath }.Concat(story.Wall))
        {
            if (string.IsNullOrEmpty(path) || string.Equals(path, front, StringComparison.OrdinalIgnoreCase)) continue;
            back = path;
            break;
        }

        using var small = front != null ? RecapAssets.LoadForLook(front) : null;
        var look = RecapAssets.LookOf(small, front, accent);
        byte[]? png = null;
        if (small != null)
        {
            // 3 px a unit of the 196 px card is plenty for a blur; drawn stretched.
            using var image = RecapAssets.CardBackdrop(small, 600, 98, (float)StoryCardHeight);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            png = data?.ToArray();
        }
        return (front, back, look, png);
    }

    /// <summary>Play the story: the season's story opens, and the card is done for this season.</summary>
    [RelayCommand]
    private async Task PlayStory()
    {
        if (StoryCard is not { } card || _playHistory == null) return;
        var year = card.SeasonYear;
        SaveStoryState(s => s.HomeStoryCardDoneYear = Math.Max(s.HomeStoryCardDoneYear, year));
        IsStoryCardShown = false;
        await RecapMusicApp.LoadMutedAsync();
        var vm = new RecapViewModel(_playHistory, _library, StoryArchive ?? App.Services?.GetService<IWrapArchiveService>(),
            start: card.Period, audio: RecapMusicApp.Create(), fileExists: File.Exists);
        await ShowStory(vm);
    }

    /// <summary>Later: the card folds away and comes back in a week (if still in season).</summary>
    [RelayCommand]
    private void StoryLater()
    {
        var until = StorySeason.LaterUntil();
        SaveStoryState(s => s.HomeStoryCardLaterUntil = until);
        IsStoryCardShown = false;
        ShowNotice?.Invoke(Loc.T("Home.Story.LaterNotice"));
    }

    /// <summary>The x: gone until next December.</summary>
    [RelayCommand]
    private void HideStoryCard()
    {
        if (StoryCard is not { } card) return;
        var year = card.SeasonYear;
        SaveStoryState(s => s.HomeStoryCardDoneYear = Math.Max(s.HomeStoryCardDoneYear, year));
        IsStoryCardShown = false;
        ShowNotice?.Invoke(Loc.T("Home.Story.HideNotice"));
    }

    /// <summary>
    /// Writes the card's state onto the loaded settings (so a save from Settings carries it) and
    /// into settings.json on its own (Settings' save merges the file first, so neither undoes the
    /// other).
    /// </summary>
    private void SaveStoryState(Action<AppSettings> change)
    {
        if (LoadedSettings is { } live) change(live);
        if (_persistence is not { } persistence) return;
        var previous = StorySave;
        StorySave = Task.Run(async () =>
        {
            await previous;
            try { await persistence.UpdateSettingsAsync(change); }
            catch (Exception ex) { DebugLog.WriteOnce("Home", "story-card-save-failed", $"story card state not saved: {ex.Message}"); }
        });
    }

    /// <summary>The last state write (one after another; tests await it).</summary>
    internal Task StorySave { get; private set; } = Task.CompletedTask;
}
