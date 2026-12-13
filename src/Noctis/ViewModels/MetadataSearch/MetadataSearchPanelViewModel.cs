using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Services;
using Noctis.Services.MetadataSearch;

namespace Noctis.ViewModels.MetadataSearch;

public enum MetadataSearchState { Idle, Unavailable, WaitingForLoad, Searching, Results, Empty, Failed }

/// <summary>
/// The metadata editor's "Find Metadata" panel (owner 10-08: Search metadata revamp — "it is not
/// good … I want the user to be able to see the changes before and after"). The old button ran
/// one silent best guess and listed "old → new" strings. This panel lets the user edit the
/// query, pick sources, choose between ranked candidates, compare every field and the cover
/// side by side, and (album scope) see exactly which local track each release track lands on.
///
/// Apply only writes into the editor's edit fields (and stages the cover / per-track values):
/// nothing reaches a file until the user presses Save, as before. The editor owns the field
/// mapping (<see cref="MetadataViewModel.GetSearchFieldState"/>) and the undo.
/// </summary>
public sealed partial class MetadataSearchPanelViewModel : ObservableObject, IDisposable
{
    private readonly MetadataViewModel _owner;
    private readonly IMetadataSearchService? _service;
    private readonly Func<Uri, CancellationToken, Task<byte[]?>>? _thumbLoader;

    // One token per concern: a re-search must not kill the cover the user is previewing, and
    // picking another result must not kill the search's thumbnails.
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _artworkCts;
    private readonly Dictionary<MetadataCandidate, byte[]> _artworkCache = new(ReferenceEqualityComparer.Instance);
    private bool _prefilled;
    private bool _searchWhenLoaded;
    // Partial results (owner 11-30: a slow source held the whole list back): which display
    // pass is current, and whether the user picked a row themselves (then it stays picked).
    private int _showSeq;
    private bool _searchDone = true;
    private bool _settingSelection;
    private bool _userPicked;
    // Thumbnails of one search: one download per URL and at most four at once, across the
    // partial lists of that search.
    private Dictionary<Uri, Task<byte[]?>> _thumbDownloads = new();
    private SemaphoreSlim _thumbGate = new(4);
    private bool _ownsNewArtwork;
    private bool _suppressArtworkDownload;

    public MetadataSearchPanelViewModel(MetadataViewModel owner, IMetadataSearchService? service,
        Func<Uri, CancellationToken, Task<byte[]?>>? thumbLoader)
    {
        _owner = owner;
        _service = service;
        _thumbLoader = thumbLoader;
        AlbumScope = owner.IsAlbumScopeForSearch;
        if (service != null)
        {
            foreach (var name in service.Providers)
            {
                var chip = new ProviderChip(name);
                chip.PropertyChanged += OnProviderChipChanged;
                Providers.Add(chip);
            }
        }
        _owner.PropertyChanged += OnOwnerPropertyChanged;
    }

    /// <summary>Album editor: candidates are releases, matched track by track.</summary>
    public bool AlbumScope { get; }
    public bool TrackScope => !AlbumScope;
    public bool IsAvailable => _service != null;

    [ObservableProperty] private bool _isOpen;

    // ── Query ──
    [ObservableProperty] private string _queryTitle = string.Empty;
    [ObservableProperty] private string _queryArtist = string.Empty;
    [ObservableProperty] private string _queryAlbum = string.Empty;
    [ObservableProperty] private string _queryAlbumArtist = string.Empty;

    public ObservableCollection<ProviderChip> Providers { get; } = new();
    public bool HasProviderChoice => Providers.Count > 1;

    // ── Search state ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(HasResults), nameof(IsEmpty), nameof(IsUnavailable),
        nameof(IsWaitingForLoad), nameof(IsFailed), nameof(ShowMessage), nameof(MessageTitle), nameof(MessageBody),
        nameof(HasMessageBody), nameof(ShowProviderProblem), nameof(IsStillSearching))]
    private MetadataSearchState _state;

    public bool IsSearching => State == MetadataSearchState.Searching;
    public bool HasResults => State == MetadataSearchState.Results;
    public bool IsEmpty => State == MetadataSearchState.Empty;
    public bool IsUnavailable => State == MetadataSearchState.Unavailable;
    public bool IsWaitingForLoad => State == MetadataSearchState.WaitingForLoad;
    public bool IsFailed => State == MetadataSearchState.Failed;
    /// <summary>The centred message in place of results (empty, unavailable, failed, waiting).</summary>
    public bool ShowMessage => State is MetadataSearchState.Empty or MetadataSearchState.Unavailable
        or MetadataSearchState.Failed or MetadataSearchState.WaitingForLoad or MetadataSearchState.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MessageBody), nameof(HasMessageBody))]
    private string _errorText = string.Empty;

    public string MessageTitle => Localization.Loc.T(State switch
    {
        MetadataSearchState.Unavailable => "MetadataSearch.UnavailableTitle",
        MetadataSearchState.Empty => "MetadataSearch.EmptyTitle",
        MetadataSearchState.Failed => "MetadataSearch.FailedTitle",
        MetadataSearchState.WaitingForLoad => "MetadataSearch.WaitingTitle",
        _ => "MetadataSearch.IdleTitle",
    });

    // Owner 10-08: declutter Find Metadata — the states say what happened in a few words;
    // only "no matches" (what to try) and a failure (what went down) get a second line.
    // Owner 11-30: only results with the searched title and artist are listed, so "no matches"
    // says that and points at the fields, not at looser results.
    public string MessageBody => State switch
    {
        MetadataSearchState.Empty => Localization.Loc.T(AlbumScope ? "MetadataSearch.EmptyAlbumMatchBody" : "MetadataSearch.EmptyMatchBody"),
        MetadataSearchState.Failed => ErrorText,
        _ => string.Empty,
    };

    public bool HasMessageBody => MessageBody.Length > 0;

    /// <summary>Per-provider outcome of the last search: "Deezer 5 · MusicBrainz 3 · Apple Music offline".</summary>
    public ObservableCollection<ProviderStatusItem> ProviderStatuses { get; } = new();
    public bool HasProviderStatuses => ProviderStatuses.Count > 0;
    public string ProviderStatusLine => string.Join(" · ", ProviderStatuses.Select(s => s.Text));

    // The per-source counts live in the Sources menu; only a source that let the user down
    // surfaces under the search bar ("Apple Music offline"). A search where every source
    // failed already says so in the middle of the panel.
    public bool HasProviderProblem => ProviderStatuses.Any(s => s.IsProblem);
    public bool ShowProviderProblem => HasProviderProblem && !IsFailed;
    public string ProviderProblemText => string.Join(" · ", ProviderStatuses.Where(s => s.IsProblem).Select(s => s.Text));

    /// <summary>Sources still searching while the others' results already show.</summary>
    public bool IsStillSearching => HasResults && ProviderStatuses.Any(s => s.IsPending);
    public string StillSearchingText => Localization.Loc.T("MetadataSearch.StillSearching",
        string.Join(", ", ProviderStatuses.Where(s => s.IsPending).Select(s => s.Provider)));
    public int SelectedSourceCount => Providers.Count(p => p.IsSelected);
    public string SourcesTip => HasProviderStatuses ? ProviderStatusLine : Localization.Loc.T("MetadataSearch.Sources");

    public ObservableCollection<CandidateItem> Candidates { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private CandidateItem? _selectedCandidate;

    public bool HasSelection => SelectedCandidate != null;

    // ── Before / after ──
    /// <summary>Every field the selected candidate knows, changed or not.</summary>
    public ObservableCollection<CompareRow> Rows { get; } = new();
    /// <summary>What the table shows: changed rows, plus unchanged ones when asked.</summary>
    public ObservableCollection<CompareRow> VisibleRows { get; } = new();

    [ObservableProperty] private bool _showUnchanged;
    [ObservableProperty] private bool _onlyFillEmpty;

    public int ChangedFieldCount => Rows.Count(r => r.IsChanged);
    /// <summary>Changes this editor can actually take (a blocked row differs but can't be saved).</summary>
    public int ChangeableFieldCount => Rows.Count(r => r.CanToggle);
    /// <summary>What the fields pane offers: the storable field changes plus the cover — the
    /// same set the master tick and Apply count from.</summary>
    public int OfferedChangeCount => ChangeableFieldCount + (HasNewArtwork ? 1 : 0);
    public string FieldSummary => OfferedChangeCount switch
    {
        0 => Localization.Loc.T("MetadataSearch.NoFieldChanges"),
        1 => Localization.Loc.T("MetadataSearch.FieldsDifferOne"),
        var n => Localization.Loc.T("MetadataSearch.FieldsDiffer", n),
    };

    /// <summary>An option in the ⋯ menu is on (its button carries the accent then).</summary>
    public bool HasActiveOptions => OnlyFillEmpty || ShowUnchanged;

    // Artwork: the editor's current cover beside the candidate's.
    public Bitmap? CurrentArtwork => _owner.ArtworkPreview;
    public bool HasCurrentArtwork => _owner.HasArtwork && _owner.ArtworkPreview != null;
    public string CurrentArtworkSize => HasCurrentArtwork ? _owner.ArtworkDimensions : Localization.Loc.T("MetadataSearch.NoCover");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewArtworkPreview))]
    private Bitmap? _newArtwork;

    public bool HasNewArtworkPreview => NewArtwork != null;

    [ObservableProperty] private bool _hasNewArtwork;
    [ObservableProperty] private string _newArtworkSize = string.Empty;
    [ObservableProperty] private bool _useArtwork;
    [ObservableProperty] private bool _isDownloadingArtwork;
    [ObservableProperty] private string _artworkNote = string.Empty;

    // Album scope: the release's tracks laid onto the local ones.
    public ObservableCollection<TrackMatchRow> TrackRows { get; } = new();
    [ObservableProperty] private string _trackExtraNote = string.Empty;

    /// <summary>0 = album fields, 1 = tracks (album scope only).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFieldsPane), nameof(IsTracksPane))]
    private int _detailPane;

    public bool IsFieldsPane => DetailPane == 0 || !AlbumScope;
    public bool IsTracksPane => DetailPane == 1 && AlbumScope;
    public string TracksTabText => Localization.Loc.T("MetadataSearch.TracksTab", TrackRows.Count(r => r.IsMatched), TrackRows.Count);

    // ── Footer ──
    public int SelectedChangeCount =>
        Rows.Count(r => r.IsChecked && r.CanToggle)
        + (UseArtwork && HasNewArtwork ? 1 : 0)
        + TrackRows.Count(r => r.IsIncluded && r.CanToggle);

    public string ApplyText => SelectedChangeCount == 0
        ? Localization.Loc.T("MetadataSearch.ApplyNone")
        : SelectedChangeCount == 1
            ? Localization.Loc.T("MetadataSearch.ApplyOne")
            : Localization.Loc.T("MetadataSearch.ApplyMany", SelectedChangeCount);

    public string FooterText => SelectedCandidate == null
        ? string.Empty
        : Localization.Loc.T("MetadataSearch.FooterSelected", SelectedCandidate.Provider);

    /// <summary>The master tick: every storable change on (true), none (false), some (null).
    /// Covers the album's tracks and the cover too, like the old All / None links did.</summary>
    public bool? AllSelected
    {
        get
        {
            var ticks = Rows.Where(r => r.CanToggle).Select(r => r.IsChecked)
                .Concat(TrackRows.Where(t => t.CanToggle).Select(t => t.IsIncluded))
                .Concat(HasNewArtwork ? new[] { UseArtwork } : Array.Empty<bool>())
                .ToList();
            if (ticks.All(t => !t)) return false;
            return ticks.All(t => t) ? true : null;
        }
    }

    public bool HasSelectable => Rows.Any(r => r.CanToggle) || TrackRows.Any(t => t.CanToggle) || HasNewArtwork;

    // ── Open / close ──

    [RelayCommand]
    public void Open()
    {
        if (IsOpen) return;
        IsOpen = true;
        if (!_prefilled) Prefill();
        if (_service == null)
        {
            State = MetadataSearchState.Unavailable;
            return;
        }
        // First open, or a search the last close cancelled: (re)run it. Otherwise keep the
        // results and re-read the editor, which may have been edited since.
        // A close while some sources were still out (their partial results showing) cancelled
        // the rest of that search too.
        if (State is MetadataSearchState.Idle or MetadataSearchState.Searching or MetadataSearchState.WaitingForLoad
            || !_searchDone)
        {
            _ = SearchAsync();
        }
        else
        {
            RebuildComparison();
            // The close cancelled any thumbnails still on their way; fetch the missing ones.
            var missing = Candidates.Where(c => !c.HasThumbnail).ToList();
            if (missing.Count > 0)
            {
                var cts = new CancellationTokenSource();
                _searchCts = cts;
                _thumbDownloads = new Dictionary<Uri, Task<byte[]?>>(); // the close cancelled those
                _ = LoadThumbnailsAsync(missing, cts.Token);
            }
        }
    }

    [RelayCommand]
    public void Close()
    {
        if (!IsOpen) return;
        _searchCts?.Cancel();
        _artworkCts?.Cancel();
        _searchWhenLoaded = false;
        IsDownloadingArtwork = false;
        IsOpen = false;
    }

    private void Prefill()
    {
        _prefilled = true;
        var seed = _owner.SearchQuerySeed();
        QueryTitle = seed.Title;
        QueryArtist = seed.Artist;
        QueryAlbum = seed.Album;
        QueryAlbumArtist = seed.AlbumArtist;
    }

    // ── Search ──

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Search() => SearchAsync();

    /// <summary>Runs the query. A newer search (or a close) cancels this one; while the editor
    /// is still loading the file's tags the search waits for them, since the comparison needs
    /// the loaded values (ISRC, label, …) and Save is blocked until then anyway.</summary>
    public async Task SearchAsync()
    {
        if (_service == null) { State = MetadataSearchState.Unavailable; return; }

        _searchCts?.Cancel();
        if (_owner.IsLoading)
        {
            _searchWhenLoaded = true;
            State = MetadataSearchState.WaitingForLoad;
            return;
        }
        _searchWhenLoaded = false;

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _artworkCts?.Cancel();
        _showSeq++;
        _searchDone = false;
        SetSelection(null);
        _userPicked = false;
        ClearCandidates();
        _thumbDownloads = new Dictionary<Uri, Task<byte[]?>>();
        _thumbGate = new SemaphoreSlim(4);
        ProviderStatuses.Clear();
        RaiseStatusLine();
        State = MetadataSearchState.Searching;
        DebugLogger.Info(DebugLogger.Category.UI, "MetadataSearch.Search", $"album={AlbumScope}");

        MetadataSearchResult result;
        var partial = new PartialResults(this, cts);
        try
        {
            result = await _service.SearchAsync(BuildQuery(), partial, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return; // superseded or closed; whoever cancelled owns the state now
        }
        catch (Exception ex)
        {
            // The contract says providers never throw; a broken service still must not
            // leave the panel spinning.
            if (_searchCts != cts) return;
            _searchDone = true;
            ErrorText = ex.Message;
            State = MetadataSearchState.Failed;
            return;
        }
        if (_searchCts != cts || cts.IsCancellationRequested) return;
        partial.Done = true;
        _searchDone = true;
        await ShowResultAsync(result, cts, final: true);
    }

    /// <summary>Partial results of one search, shown on the UI thread while it is current.</summary>
    private sealed class PartialResults(MetadataSearchPanelViewModel vm, CancellationTokenSource cts) : IProgress<MetadataSearchResult>
    {
        public volatile bool Done;

        public void Report(MetadataSearchResult value)
            => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Done || vm._searchCts != cts || cts.IsCancellationRequested) return;
                _ = vm.ShowResultAsync(value, cts, final: false);
            });
    }

    /// <summary>
    /// Lays a (partial or final) result onto the list. Rows that are still the same result
    /// stay the same objects (cover, selection and the user's ticks stay put); the rest are
    /// added in rank order. The pick: the user's own if it is still listed, else the top row.
    /// </summary>
    private async Task ShowResultAsync(MetadataSearchResult result, CancellationTokenSource cts, bool final)
    {
        var seq = ++_showSeq;
        var old = Candidates.ToList();
        // Best first, whatever order the service returned (stable for equal scores).
        var ordered = result.Candidates.OrderByDescending(c => c.Confidence).ToList();
        var reused = new HashSet<CandidateItem>(ReferenceEqualityComparer.Instance);
        var items = new List<CandidateItem>(ordered.Count);
        var fresh = new List<CandidateItem>();
        foreach (var c in ordered)
        {
            var same = old.FirstOrDefault(o => !reused.Contains(o) && SameResult(o.Candidate, c));
            if (same != null) { reused.Add(same); items.Add(same); continue; }
            var item = new CandidateItem(c, AlbumScope);
            items.Add(item);
            fresh.Add(item);
        }
        // A thumbnail fetched earlier this session is on the row before it shows.
        await DecodeKnownThumbnailsAsync(fresh);
        if (seq != _showSeq || _searchCts != cts || cts.IsCancellationRequested)
        {
            foreach (var item in fresh) item.Dispose();
            return;
        }

        ProviderStatuses.Clear();
        foreach (var s in result.Providers)
            ProviderStatuses.Add(StatusItem(s));
        RaiseStatusLine();

        var picked = _userPicked ? SelectedCandidate : null;
        SyncCandidates(items);
        foreach (var gone in old.Where(o => !reused.Contains(o)))
        {
            if (ReferenceEquals(gone.Thumbnail, NewArtwork) && !_ownsNewArtwork) ReleaseNewArtwork();
            gone.Dispose();
        }

        // Every queried source down is not "no matches": the user should retry, not reword.
        var queried = result.Providers.Where(p => p.Outcome != ProviderOutcome.Disabled).ToList();
        if (final && items.Count == 0 && queried.Count > 0
            && queried.All(p => p.Outcome is ProviderOutcome.Failed or ProviderOutcome.TimedOut
                or ProviderOutcome.Busy or ProviderOutcome.Offline))
        {
            SetSelection(null);
            ErrorText = ProviderStatusLine;
            State = MetadataSearchState.Failed;
            return;
        }
        if (items.Count == 0 && !final) return; // still searching: the skeleton stays
        State = items.Count > 0 ? MetadataSearchState.Results : MetadataSearchState.Empty;
        OnPropertyChanged(nameof(IsStillSearching));
        OnPropertyChanged(nameof(StillSearchingText));

        var next = picked != null && items.Contains(picked) ? picked
            : picked != null ? items.FirstOrDefault(i => i.Candidate.ProviderId == picked.Candidate.ProviderId) ?? items.FirstOrDefault()
            : items.FirstOrDefault();
        if (!ReferenceEquals(next, SelectedCandidate)) SetSelection(next);
        _ = LoadThumbnailsAsync(items.Where(i => !i.HasThumbnail).ToList(), cts.Token);
    }

    /// <summary>The same result as a row already shown: same source(s), id and fields that
    /// show or apply (a source joining a merged row changes it).</summary>
    private static bool SameResult(MetadataCandidate a, MetadataCandidate b)
        => a.Provider == b.Provider && a.ProviderId == b.ProviderId && Math.Abs(a.Confidence - b.Confidence) < 1e-9
           && a.Title == b.Title && a.Artist == b.Artist && a.Album == b.Album && a.Year == b.Year
           && a.ReleaseDate == b.ReleaseDate && a.TrackNumber == b.TrackNumber && a.TrackCount == b.TrackCount
           && a.Isrc == b.Isrc && a.Barcode == b.Barcode && a.CatalogNumber == b.CatalogNumber && a.Label == b.Label && a.Composer == b.Composer
           && a.Genre == b.Genre && a.Copyright == b.Copyright && a.ArtworkUrl == b.ArtworkUrl && a.Tracks.Count == b.Tracks.Count
           && a.Explicit == b.Explicit;

    /// <summary>Puts the list in the new order with moves and inserts, so a row that stays is
    /// never removed (a list control drops the selection of a removed item).</summary>
    private void SyncCandidates(IReadOnlyList<CandidateItem> items)
    {
        var keep = new HashSet<CandidateItem>(items, ReferenceEqualityComparer.Instance);
        for (var i = Candidates.Count - 1; i >= 0; i--)
            if (!keep.Contains(Candidates[i])) Candidates.RemoveAt(i);
        for (var i = 0; i < items.Count; i++)
        {
            if (i < Candidates.Count && ReferenceEquals(Candidates[i], items[i])) continue;
            var at = Candidates.IndexOf(items[i]);
            if (at >= 0) Candidates.Move(at, i);
            else Candidates.Insert(i, items[i]);
        }
    }

    private void SetSelection(CandidateItem? item)
    {
        _settingSelection = true;
        try { SelectedCandidate = item; }
        finally { _settingSelection = false; }
    }

    internal MetadataQuery BuildQuery()
    {
        var seed = _owner.SearchQuerySeed();
        var all = Providers.All(p => p.IsSelected);
        var artist = AlbumScope ? QueryAlbumArtist.Trim() : QueryArtist.Trim();
        // The file's ISRC and barcode name ITS recording and release: they go with the search
        // only while it is for that file. Searching for something else (owner 11-30: "search
        // differently by editing the fields") must not pull the file's own release back in.
        var asFiled = AlbumScope
            ? SameText(QueryAlbum, seed.Album) && SameText(QueryAlbumArtist, seed.AlbumArtist)
            : SameText(QueryTitle, seed.Title) && SameText(QueryArtist, seed.Artist);
        return seed with
        {
            Title = AlbumScope ? string.Empty : QueryTitle.Trim(),
            Artist = artist,
            Album = QueryAlbum.Trim(),
            // Track scope: a cleared artist field searches by title alone (the file's album
            // artist used to stand in for it, unseen).
            AlbumArtist = AlbumScope ? QueryAlbumArtist.Trim() : artist.Length == 0 ? string.Empty : seed.AlbumArtist,
            Isrc = asFiled ? seed.Isrc : string.Empty,
            Barcode = asFiled ? seed.Barcode : string.Empty,
            Explicit = asFiled ? seed.Explicit : null,
            Providers = all ? Array.Empty<string>() : Providers.Where(p => p.IsSelected).Select(p => p.Name).ToArray(),
        };
    }

    private static bool SameText(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // Owner 11-30: "MusicBrainz offline" was shown for every failure, though MusicBrainz was
    // online and refusing for load (HTTP 503). Each outcome now says what happened.
    private static ProviderStatusItem StatusItem(ProviderStatus s) => s.Outcome switch
    {
        ProviderOutcome.Ok => new(s.Provider, $"{s.Provider} {s.ResultCount}", s.ResultCount.ToString(), true, false),
        ProviderOutcome.NoResults => new(s.Provider, $"{s.Provider} 0", "0", false, false),
        ProviderOutcome.Pending => new(s.Provider, Localization.Loc.T("MetadataSearch.StillSearching", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusSearching"), false, false) { IsPending = true },
        ProviderOutcome.TimedOut => new(s.Provider, Localization.Loc.T("MetadataSearch.ProviderTimedOut", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusTimedOut"), false, true),
        ProviderOutcome.Disabled => new(s.Provider, Localization.Loc.T("MetadataSearch.ProviderOff", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusOff"), false, false),
        ProviderOutcome.Busy => new(s.Provider, Localization.Loc.T("MetadataSearch.ProviderBusy", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusBusy"), false, true),
        ProviderOutcome.Failed => new(s.Provider, Localization.Loc.T("MetadataSearch.ProviderError", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusError"), false, true),
        _ => new(s.Provider, Localization.Loc.T("MetadataSearch.ProviderOffline", s.Provider),
            Localization.Loc.T("MetadataSearch.StatusOffline"), false, true),
    };

    /// <summary>Copies the last outcome onto the Sources menu rows and raises the summaries.</summary>
    private void RaiseStatusLine()
    {
        foreach (var chip in Providers)
        {
            var st = ProviderStatuses.FirstOrDefault(s => string.Equals(s.Provider, chip.Name, StringComparison.OrdinalIgnoreCase));
            chip.StatusText = st?.Short ?? string.Empty;
            chip.IsOk = st?.IsOk ?? false;
            chip.IsProblem = st?.IsProblem ?? false;
        }
        OnPropertyChanged(nameof(HasProviderStatuses));
        OnPropertyChanged(nameof(ProviderStatusLine));
        OnPropertyChanged(nameof(HasProviderProblem));
        OnPropertyChanged(nameof(ShowProviderProblem));
        OnPropertyChanged(nameof(ProviderProblemText));
        OnPropertyChanged(nameof(SourcesTip));
        OnPropertyChanged(nameof(IsStillSearching));
        OnPropertyChanged(nameof(StillSearchingText));
    }

    private void OnProviderChipChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProviderChip.IsSelected) || sender is not ProviderChip chip) return;
        // At least one source stays on: an empty filter would read as "all" to the service
        // while the chips say "none".
        if (!chip.IsSelected && Providers.All(p => !p.IsSelected))
        {
            chip.IsSelected = true;
            return;
        }
        OnPropertyChanged(nameof(SelectedSourceCount));
        // Owner 12-09: ticking sources in the open Sources menu re-ran the search on every
        // click, so the results under the menu dropped to the loading skeleton and every
        // source's count vanished each time (longest with Deezer, the slowest). While the menu
        // is open the change waits; closing it runs one search with the final choice.
        if (_sourcesMenuOpen) { _sourcesChangedInMenu = true; return; }
        RerunForSources();
    }

    private bool _sourcesMenuOpen;
    private bool _sourcesChangedInMenu;

    /// <summary>The view's Sources menu opened: source changes wait for it to close.</summary>
    public void SourcesMenuOpened()
    {
        _sourcesMenuOpen = true;
        _sourcesChangedInMenu = false;
    }

    /// <summary>The view's Sources menu closed: one search with the sources now picked, if any changed.</summary>
    public void SourcesMenuClosed()
    {
        _sourcesMenuOpen = false;
        if (!_sourcesChangedInMenu) return;
        _sourcesChangedInMenu = false;
        RerunForSources();
    }

    /// <summary>Re-runs what's on screen with the new sources (the previous run is cancelled) —
    /// a search still running too, or it would land results from the sources just turned off.</summary>
    private void RerunForSources()
    {
        if (IsOpen && State is MetadataSearchState.Results or MetadataSearchState.Empty or MetadataSearchState.Failed
                or MetadataSearchState.Searching)
            _ = SearchAsync();
    }

    private async Task LoadThumbnailsAsync(IReadOnlyList<CandidateItem> items, CancellationToken ct)
    {
        if (_thumbLoader == null || items.Count == 0) return;
        var loader = _thumbLoader;
        var gate = _thumbGate;
        // One download per distinct URL: MusicBrainz rows of one album all point at the same
        // release-group cover, and fetching it 6× at once left some rows blank (owner 10-08).
        // Bytes are shared, each row decodes its own Bitmap (rows dispose their thumbnails).
        // Shared by the partial lists of one search, so a row listed again is not refetched.
        var downloads = _thumbDownloads;
        async Task<byte[]?> DownloadOnce(Uri url)
        {
            if (KnownThumbnail(url) is { } known) return known;
            await gate.WaitAsync(ct);
            try
            {
                var data = await loader(url, ct);
                if (data is not { Length: > 0 })
                {
                    // CAA/archive.org occasionally refuses under load; one calm retry.
                    await Task.Delay(600, ct);
                    data = await loader(url, ct);
                }
                if (data is { Length: > 0 }) RememberThumbnail(url, data);
                return data;
            }
            finally { gate.Release(); }
        }
        await Task.WhenAll(items.Select(async item =>
        {
            var url = ThumbnailUrl(item);
            if (url == null) return;
            try
            {
                Task<byte[]?> download;
                lock (downloads)
                {
                    if (!downloads.TryGetValue(url, out download!))
                        downloads[url] = download = DownloadOnce(url);
                }
                var data = await download;
                if (data is not { Length: > 0 } || ct.IsCancellationRequested) return;
                var bmp = await Task.Run(() => DecodeThumbnail(data), ct);
                if (bmp == null) return;
                // A row the next partial list dropped (and disposed) takes no new cover.
                if (ct.IsCancellationRequested || item.IsDisposed || item.HasThumbnail) { bmp.Dispose(); return; }
                item.Thumbnail = bmp;
                if (item == SelectedCandidate && !_ownsNewArtwork) NewArtwork = bmp;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DebugLogger.Info(DebugLogger.Category.UI, "MetadataSearch.ThumbFailed", ex.Message);
            }
        }));
    }

    // ── Thumbnails seen this session (owner 10-08: "when I open the find online pop up, the
    // artwork on the first track goes blank and then appears") ──
    // Every search started each result's thumbnail empty and downloaded it again, even one
    // fetched moments before: re-running the search, reopening a search the close had
    // cancelled, or the next editor window for the same track showed blank tiles — and a blank
    // "new" cover for the selected first result — until the network answered. The bytes of
    // the last few dozen thumbnails (≈300 px JPEGs, a few KB to tens of KB each) are kept,
    // and a search decodes the known ones before its rows appear. Bytes, not bitmaps: each
    // row owns and disposes its own bitmap.
    private const int MaxKnownThumbnails = 64;
    private const int MaxKnownThumbnailBytes = 512 * 1024;
    private static readonly object s_thumbGate = new();
    private static readonly Dictionary<Uri, LinkedListNode<(Uri Url, byte[] Data)>> s_thumbs = new();
    private static readonly LinkedList<(Uri Url, byte[] Data)> s_thumbOrder = new();

    private static Uri? ThumbnailUrl(CandidateItem item) => item.Candidate.ArtworkThumbUrl ?? item.Candidate.ArtworkUrl;

    private static byte[]? KnownThumbnail(Uri url)
    {
        lock (s_thumbGate)
        {
            if (!s_thumbs.TryGetValue(url, out var node)) return null;
            s_thumbOrder.Remove(node);
            s_thumbOrder.AddFirst(node);
            return node.Value.Data;
        }
    }

    private static void RememberThumbnail(Uri url, byte[] data)
    {
        if (data.Length > MaxKnownThumbnailBytes) return;
        lock (s_thumbGate)
        {
            if (s_thumbs.TryGetValue(url, out var old)) s_thumbOrder.Remove(old);
            s_thumbs[url] = s_thumbOrder.AddFirst((url, data));
            while (s_thumbOrder.Count > MaxKnownThumbnails)
            {
                var last = s_thumbOrder.Last!;
                s_thumbOrder.RemoveLast();
                s_thumbs.Remove(last.Value.Url);
            }
        }
    }

    /// <summary>Test seam: forgets every remembered thumbnail.</summary>
    internal static void ForgetThumbnailsForTests()
    {
        lock (s_thumbGate)
        {
            s_thumbs.Clear();
            s_thumbOrder.Clear();
        }
    }

    // Decoded small and off the UI thread: a list of 3000 px covers would
    // otherwise cost ~36 MB each and stall the scroll.
    private static Bitmap? DecodeThumbnail(byte[] data)
    {
        try { using var ms = new MemoryStream(data); return Bitmap.DecodeToWidth(ms, 120); }
        catch { return null; }
    }

    /// <summary>Gives the rows whose thumbnail was downloaded before their bitmap now, so they
    /// (and the selected result's "new" cover) never show empty first. No await when none is known.</summary>
    private static async Task DecodeKnownThumbnailsAsync(IReadOnlyList<CandidateItem> items)
    {
        var known = new List<(CandidateItem Item, byte[] Data)>();
        foreach (var item in items)
            if (ThumbnailUrl(item) is { } url && KnownThumbnail(url) is { } data)
                known.Add((item, data));
        if (known.Count == 0) return;
        var decoded = await Task.Run(() => known.Select(k => (k.Item, Bitmap: DecodeThumbnail(k.Data))).ToList());
        foreach (var (item, bmp) in decoded)
            if (bmp != null) item.Thumbnail = bmp;
    }

    private void ClearCandidates()
    {
        ReleaseNewArtwork();
        foreach (var c in Candidates) c.Dispose();
        Candidates.Clear();
        _artworkCache.Clear();
        Rows.Clear();
        VisibleRows.Clear();
        TrackRows.Clear();
        RaiseCounts();
    }

    // ── Selection → comparison ──

    partial void OnSelectedCandidateChanged(CandidateItem? value)
    {
        if (!_settingSelection && value != null) _userPicked = true;
        _artworkCts?.Cancel();
        IsDownloadingArtwork = false;
        RebuildComparison();
        OnPropertyChanged(nameof(FooterText));
    }

    /// <summary>Re-reads the editor and lays the selected candidate over it.</summary>
    public void RebuildComparison()
    {
        foreach (var r in Rows) r.PropertyChanged -= OnRowChanged;
        foreach (var r in TrackRows) r.PropertyChanged -= OnRowChanged;
        Rows.Clear();
        TrackRows.Clear();
        ArtworkNote = string.Empty;
        ReleaseNewArtwork();
        RaiseArtworkCurrent();

        var item = SelectedCandidate;
        if (item == null)
        {
            HasNewArtwork = false;
            SetUseArtworkQuietly(false);
            RebuildVisibleRows();
            RaiseCounts();
            return;
        }

        var c = item.Candidate;
        foreach (var field in Enum.GetValues<MetadataSearchField>())
        {
            var row = BuildRow(field, c);
            if (row == null) continue;
            row.IsChecked = DefaultChecked(row);
            row.PropertyChanged += OnRowChanged;
            Rows.Add(row);
        }

        // Artwork: the thumbnail stands in until the user asks for the real cover.
        HasNewArtwork = c.ArtworkUrl != null || c.ArtworkThumbUrl != null;
        NewArtworkSize = c.ArtworkSize is > 0 ? $"{c.ArtworkSize} × {c.ArtworkSize}" : string.Empty;
        if (_artworkCache.TryGetValue(c, out var cached)) ShowFullArtwork(cached);
        else NewArtwork = item.Thumbnail;
        UpdateArtworkNote();
        // A track with no cover gets one by default; replacing an existing cover is opt-in.
        SetUseArtworkQuietly(HasNewArtwork && !HasCurrentArtwork);
        if (UseArtwork && !_artworkCache.ContainsKey(c)) _ = EnsureArtworkAsync();

        if (AlbumScope) BuildTrackRows(c);

        RebuildVisibleRows();
        RaiseCounts();
    }

    private CompareRow? BuildRow(MetadataSearchField field, MetadataCandidate c)
    {
        var state = _owner.GetSearchFieldState(field);
        if (!state.Applicable) return null;
        var value = CandidateValue(c, field, AlbumScope);
        if (string.IsNullOrWhiteSpace(value)) return null; // the provider doesn't know: never "clear"
        value = value.Trim();
        var changed = !SameValue(field, state.Raw, value);
        return new CompareRow(field, FieldLabel(field), state.Display, DisplayValue(field, value), value,
            changed, state.IsEmpty, state.BlockedReason);
    }

    private bool DefaultChecked(CompareRow row)
    {
        if (!row.CanToggle) return false;
        if (OnlyFillEmpty) return row.CurrentIsEmpty;
        // Filling a gap is always welcome.
        if (row.CurrentIsEmpty) return true;
        // A file that already carries an ISRC names its own recording: a result with another one
        // is another recording or edition (clean / explicit, a remaster), so replacing it waits
        // for a tick (seen live 12-05: "Perm" USAT21602955 → USAT21602947 started ticked).
        if (row.Field == MetadataSearchField.Isrc) return false;
        // An album's artist is per track: a release artist laid over "Mixed" would wipe every
        // featured artist on the album, so that one waits for an explicit tick.
        if (AlbumScope && row.Field == MetadataSearchField.Artist && _owner.IsSearchFieldMixed(row.Field))
            return false;
        return IsSafeOverwrite(row.Field, AlbumScope);
    }

    /// <summary>
    /// Whether replacing a value the file already has starts ticked (owner 10-08: declutter
    /// Find Metadata, "fix both": a single-track match pre-ticked Track count 17 → 15 from the
    /// standard edition of a deluxe album, and Composer swapped full legal names for
    /// MusicBrainz credit names). Only facts about the recording itself — the same on every
    /// release it appears on — overwrite by default. Everything that depends on WHICH release
    /// matched (album, dates, numbering, counts, label, copyright, barcode), on how a source
    /// formats credits (composer) or on the user's own taxonomy (genre) waits for a tick.
    /// The album editor is the exception for album / album artist: it renames every track
    /// at once, so nothing is split off; one track renamed alone would leave its album.
    /// </summary>
    internal static bool IsSafeOverwrite(MetadataSearchField field, bool albumScope) => field switch
    {
        MetadataSearchField.Title or MetadataSearchField.Artist or MetadataSearchField.Isrc
            or MetadataSearchField.Explicit or MetadataSearchField.Bpm => true,
        MetadataSearchField.Album or MetadataSearchField.AlbumArtist => albumScope,
        _ => false,
    };

    private void BuildTrackRows(MetadataCandidate c)
    {
        var locals = _owner.SearchAlbumTracks
            .OrderBy(t => Math.Max(1, t.DiscNumber)).ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var remote = c.Tracks.ToList();
        var matches = MatchTracks(locals, remote);
        foreach (var local in locals)
        {
            var row = new TrackMatchRow(local, matches.GetValueOrDefault(local));
            row.PropertyChanged += OnRowChanged;
            TrackRows.Add(row);
        }

        var extra = remote.Count - matches.Count;
        TrackExtraNote = extra > 0 ? Localization.Loc.T("MetadataSearch.TracksNotInLibrary", extra) : string.Empty;
        OnPropertyChanged(nameof(TracksTabText));
    }

    /// <summary>
    /// Pairs local tracks with the release's. The service's own pairing (MatchedLocalTrackId)
    /// wins whenever it gave any; without one, disc + track number, then position when both
    /// sides have the same number of tracks.
    /// </summary>
    internal static Dictionary<Models.Track, CandidateTrack> MatchTracks(
        IReadOnlyList<Models.Track> locals, IReadOnlyList<CandidateTrack> remote)
    {
        var result = new Dictionary<Models.Track, CandidateTrack>();
        if (remote.Count == 0) return result;

        if (remote.Any(r => r.MatchedLocalTrackId != null))
        {
            foreach (var local in locals)
            {
                var hit = remote.FirstOrDefault(r => r.MatchedLocalTrackId == local.Id);
                if (hit != null) result[local] = hit;
            }
            return result;
        }

        var used = new HashSet<CandidateTrack>(ReferenceEqualityComparer.Instance);
        foreach (var local in locals)
        {
            if (local.TrackNumber <= 0) continue;
            var hit = remote.FirstOrDefault(r => !used.Contains(r) && r.TrackNumber == local.TrackNumber
                                                 && (r.DiscNumber ?? 1) == Math.Max(1, local.DiscNumber));
            if (hit == null) continue;
            result[local] = hit;
            used.Add(hit);
        }
        if (locals.Count == remote.Count)
        {
            for (var i = 0; i < locals.Count; i++)
            {
                if (result.ContainsKey(locals[i]) || used.Contains(remote[i])) continue;
                result[locals[i]] = remote[i];
                used.Add(remote[i]);
            }
        }
        return result;
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CompareRow.IsChecked) or nameof(TrackMatchRow.IsIncluded))
            RaiseSelectionCounts();
    }

    private void RebuildVisibleRows()
    {
        VisibleRows.Clear();
        // Owner 10-08: declutter Find Metadata — by default only what can change shows; rows
        // that already match or can't be saved here wait behind "Show all fields".
        foreach (var r in Rows)
            if (r.CanToggle || ShowUnchanged) VisibleRows.Add(r);
    }

    partial void OnShowUnchangedChanged(bool value)
    {
        RebuildVisibleRows();
        OnPropertyChanged(nameof(HasActiveOptions));
    }

    partial void OnOnlyFillEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(HasActiveOptions));
        foreach (var r in Rows) r.IsChecked = DefaultChecked(r);
        // The cover follows the same rule: filled only when there is none.
        if (value && HasCurrentArtwork) UseArtwork = false;
        RaiseSelectionCounts();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var r in Rows) if (r.CanToggle) r.IsChecked = true;
        foreach (var t in TrackRows) if (t.CanToggle) t.IsIncluded = true;
        if (HasNewArtwork) UseArtwork = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var r in Rows) r.IsChecked = false;
        foreach (var t in TrackRows) t.IsIncluded = false;
        UseArtwork = false;
    }

    /// <summary>The master tick: all on unless they already are (a partial pick goes to all).</summary>
    [RelayCommand]
    private void ToggleAll()
    {
        if (AllSelected == true) SelectNone();
        else SelectAll();
        // The box toggled itself on click; put it back in step even when nothing changed.
        OnPropertyChanged(nameof(AllSelected));
    }

    [RelayCommand]
    private void ShowFieldsPane() => DetailPane = 0;

    [RelayCommand]
    private void ShowTracksPane() => DetailPane = 1;

    // ── Artwork ──

    partial void OnUseArtworkChanged(bool value)
    {
        if (value && !_suppressArtworkDownload) _ = EnsureArtworkAsync();
        RaiseSelectionCounts();
    }

    private void SetUseArtworkQuietly(bool value)
    {
        _suppressArtworkDownload = true;
        try { UseArtwork = value; }
        finally { _suppressArtworkDownload = false; }
    }

    /// <summary>Downloads the full cover (only once the user wants it, or the track has
    /// none), shows it with its real size, and keeps it for Apply.</summary>
    private async Task EnsureArtworkAsync()
    {
        var item = SelectedCandidate;
        if (item == null || _service == null || !HasNewArtwork) return;
        if (_artworkCache.TryGetValue(item.Candidate, out var cached)) { ShowFullArtwork(cached); return; }

        _artworkCts?.Cancel();
        var cts = new CancellationTokenSource();
        _artworkCts = cts;
        IsDownloadingArtwork = true;
        ArtworkNote = Localization.Loc.T("MetadataSearch.DownloadingCover");
        RaiseSelectionCounts();
        try
        {
            var data = await _service.DownloadArtworkAsync(item.Candidate, cts.Token);
            if (_artworkCts != cts || item != SelectedCandidate) return;
            if (data is not { Length: > 0 } || !HttpSafety.LooksLikeImage(data))
            {
                SetUseArtworkQuietly(false);
                ArtworkNote = Localization.Loc.T("MetadataSearch.CoverFailed");
                return;
            }
            _artworkCache[item.Candidate] = data;
            ShowFullArtwork(data);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_artworkCts == cts)
            {
                IsDownloadingArtwork = false;
                RaiseSelectionCounts();
            }
        }
    }

    private void ShowFullArtwork(byte[] data)
    {
        Bitmap? bmp = null;
        try { using var ms = new MemoryStream(data); bmp = Bitmap.DecodeToWidth(ms, 512); }
        catch { }
        var size = SkiaArtworkDecoder.ReadPixelSize(data);
        if (size is { } s) NewArtworkSize = $"{s.Width} × {s.Height}";
        if (bmp != null)
        {
            ReleaseNewArtwork();
            NewArtwork = bmp;
            _ownsNewArtwork = true;
        }
        UpdateArtworkNote(size?.Width);
    }

    private void UpdateArtworkNote(int? knownNewSide = null)
    {
        var item = SelectedCandidate;
        if (item == null || !HasNewArtwork) { ArtworkNote = string.Empty; return; }
        var newSide = knownNewSide ?? item.Candidate.ArtworkSize;
        var curSide = _owner.CurrentArtworkSide;
        if (!HasCurrentArtwork) ArtworkNote = Localization.Loc.T("MetadataSearch.CoverAdds");
        else if (newSide is not > 0 || curSide is not > 0) ArtworkNote = string.Empty;
        else if (newSide > curSide * 1.2) ArtworkNote = Localization.Loc.T("MetadataSearch.CoverSharper");
        else if (newSide * 1.2 < curSide) ArtworkNote = Localization.Loc.T("MetadataSearch.CoverSmaller");
        else ArtworkNote = Localization.Loc.T("MetadataSearch.CoverSameSize");
    }

    private void ReleaseNewArtwork()
    {
        var old = NewArtwork;
        var owned = _ownsNewArtwork;
        _ownsNewArtwork = false;
        NewArtwork = null;
        if (owned) old?.Dispose();
    }

    private void RaiseArtworkCurrent()
    {
        OnPropertyChanged(nameof(CurrentArtwork));
        OnPropertyChanged(nameof(HasCurrentArtwork));
        OnPropertyChanged(nameof(CurrentArtworkSize));
    }

    // ── Apply ──

    public bool CanApply => SelectedChangeCount > 0 && !(UseArtwork && IsDownloadingArtwork);

    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply()
    {
        var plan = BuildPlan();
        if (plan.Count == 0) return;
        _owner.ApplySearchPlan(plan);
        Close();
    }

    internal MetadataSearchPlan BuildPlan()
    {
        var item = SelectedCandidate;
        if (item == null) return new MetadataSearchPlan();
        byte[]? art = null;
        if (UseArtwork && HasNewArtwork) _artworkCache.TryGetValue(item.Candidate, out art);
        return new MetadataSearchPlan
        {
            Provider = item.Provider,
            Fields = Rows.Where(r => r.IsChecked && r.CanToggle).Select(r => (r.Field, r.NewValue)).ToList(),
            Artwork = art,
            Tracks = TrackRows.Where(r => r.IsIncluded && r.CanToggle)
                .Select(r => (r.Local, new StagedTrackChange(
                    r.TitleChanges ? r.NewTitle : null,
                    r.NewTrackNumber is { } tn && tn != r.Local.TrackNumber ? tn : null,
                    r.NewDiscNumber is { } dn && dn != Math.Max(1, r.Local.DiscNumber) ? dn : null)))
                .ToList(),
        };
    }

    private void RaiseCounts()
    {
        OnPropertyChanged(nameof(ChangedFieldCount));
        OnPropertyChanged(nameof(ChangeableFieldCount));
        OnPropertyChanged(nameof(OfferedChangeCount));
        OnPropertyChanged(nameof(FieldSummary));
        OnPropertyChanged(nameof(HasSelectable));
        OnPropertyChanged(nameof(TracksTabText));
        RaiseSelectionCounts();
    }

    private void RaiseSelectionCounts()
    {
        OnPropertyChanged(nameof(SelectedChangeCount));
        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(ApplyText));
        OnPropertyChanged(nameof(CanApply));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MetadataViewModel.IsLoading) when !_owner.IsLoading && _searchWhenLoaded && IsOpen:
                _ = SearchAsync();
                break;
            case nameof(MetadataViewModel.ArtworkPreview) or nameof(MetadataViewModel.HasArtwork):
                RaiseArtworkCurrent();
                break;
        }
    }

    // ── Value helpers ──

    internal static int? YearOf(string? date)
        => !string.IsNullOrWhiteSpace(date) && date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), out var y) && y > 0 ? y : null;

    internal static string? CandidateValue(MetadataCandidate c, MetadataSearchField field, bool albumScope) => field switch
    {
        MetadataSearchField.Title => c.Title,
        MetadataSearchField.Artist => c.Artist,
        MetadataSearchField.Album => c.Album,
        MetadataSearchField.AlbumArtist => c.AlbumArtist,
        MetadataSearchField.Year => (c.Year ?? YearOf(c.ReleaseDate))?.ToString(),
        MetadataSearchField.ReleaseDate => c.ReleaseDate,
        MetadataSearchField.Genre => c.Genre,
        MetadataSearchField.TrackNumber => Positive(c.TrackNumber),
        MetadataSearchField.TrackCount => Positive(c.TrackCount ?? (albumScope && c.Tracks.Count > 0 ? c.Tracks.Count : null)),
        MetadataSearchField.DiscNumber => Positive(c.DiscNumber),
        MetadataSearchField.DiscCount => Positive(c.DiscCount ?? (albumScope && c.Tracks.Any(t => t.DiscNumber is > 0)
            ? c.Tracks.Max(t => t.DiscNumber ?? 1) : null)),
        MetadataSearchField.Composer => c.Composer,
        MetadataSearchField.Label => c.Label,
        MetadataSearchField.Copyright => c.Copyright,
        MetadataSearchField.Isrc => c.Isrc,
        MetadataSearchField.Barcode => c.Barcode,
        MetadataSearchField.CatalogNumber => c.CatalogNumber,
        MetadataSearchField.Explicit => ExplicitValue(c, albumScope),
        MetadataSearchField.Bpm => Positive(c.Bpm),
        _ => null,
    };

    /// <summary>The Explicit field's value: "1" explicit, "0" not explicit, and for a song "2"
    /// when the result is the clean edition (the advisory picker's Clean). Applying a clean
    /// result used to set the song's advisory to None. The album box only knows explicit or not.</summary>
    private static string? ExplicitValue(MetadataCandidate c, bool albumScope) => c.Explicit switch
    {
        true => "1",
        false when !albumScope && c.IsCleanEdition => "2",
        false => "0",
        null => null,
    };

    private static string? Positive(int? v) => v is > 0 ? v.Value.ToString() : null;

    /// <summary>Numbers compare as numbers ("03" is 3), text exactly (a capitalisation fix is a change).
    /// A result that is only "not explicit" leaves a song marked Clean as it is (Clean is not explicit).</summary>
    internal static bool SameValue(MetadataSearchField field, string current, string proposed)
    {
        current = (current ?? string.Empty).Trim();
        if (field == MetadataSearchField.Explicit && current == "2" && proposed == "0") return true;
        if (int.TryParse(current, out var a) && int.TryParse(proposed, out var b)) return a == b;
        return string.Equals(current, proposed, StringComparison.Ordinal);
    }

    internal static string DisplayValue(MetadataSearchField field, string raw) => field switch
    {
        MetadataSearchField.Explicit => Localization.Loc.T(raw switch
        {
            "1" => "MetadataSearch.Explicit",
            "2" => "MetadataSearch.Clean",
            _ => "MetadataSearch.NotExplicit",
        }),
        _ => raw,
    };

    internal static string FieldLabel(MetadataSearchField field) => Localization.Loc.T("MetadataSearch.F." + field);

    public void Dispose()
    {
        _searchCts?.Cancel();
        _artworkCts?.Cancel();
        _owner.PropertyChanged -= OnOwnerPropertyChanged;
        ClearCandidates();
    }
}
