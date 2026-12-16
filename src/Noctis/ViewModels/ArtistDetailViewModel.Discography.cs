using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// GitHub #277, the simple version the owner promised: the "Not in Library" tab lists the
/// artist's releases on Deezer that the library does not have, as Albums and Singles &amp; EPs.
/// Nothing is fetched until the tab is opened (<see cref="ArtistDiscographyService"/>, cached
/// on disk like Similar Artists); the comparison (<see cref="DiscographyMatcher"/>) runs off
/// the UI thread and again, from the list already loaded, when the library changes. Each tile
/// offers Add to / Remove from Wishlist (GitHub #279, hidden without a
/// <see cref="WishlistService"/>) and Copy Name, nothing else: they cannot be played.
/// </summary>
public partial class ArtistDetailViewModel
{
    private ArtistDiscographyService? _discography;
    private WishlistService? _wishlist;
    private EventHandler? _wishlistChangedHandler;
    private bool _missingRequested;
    private int _missingGeneration;
    private int _missingAlbumsFill;
    private int _missingSinglesFill;
    /// <summary>Deezer's list as last loaded; null until the tab has loaded it.</summary>
    private IReadOnlyList<DiscographyRelease>? _deezerReleases;

    /// <summary>The comparison and the fills it led to, for tests (completed when idle).</summary>
    internal Task MissingTask { get; private set; } = Task.CompletedTask;

    /// <summary>Writes the clipboard; the main window's by default (tests replace it).</summary>
    internal Func<string, Task<bool>> ClipboardWriter { get; set; } = WriteMainWindowClipboardAsync;

    private void InitDiscography(ArtistDiscographyService? discography, WishlistService? wishlist)
    {
        _discography = discography;
        _wishlist = wishlist;
        if (_wishlist == null) return;
        // Raised on the caller's thread (this page, the Wishlist page, a sync): marshalled.
        _wishlistChangedHandler = (_, _) => Dispatcher.UIThread.Post(RefreshWishlistFlags);
        _wishlist.Changed += _wishlistChangedHandler;
    }

    private void DisposeDiscography()
    {
        ++_missingGeneration; // stops an in-flight comparison and the slice fills
        ++_missingAlbumsFill;
        ++_missingSinglesFill;
        if (_wishlist != null && _wishlistChangedHandler != null) _wishlist.Changed -= _wishlistChangedHandler;
        _wishlistChangedHandler = null;
    }

    /// <summary>The tab is offered when the service is there and the name is a real artist's
    /// (not "Unknown Artist" / "Various Artists").</summary>
    public bool ShowMissingTab => _discography != null && ArtistDiscographyService.IsLookupName(ArtistName);

    public bool IsTabMissing => SelectedTab == "missing";

    /// <summary>The tiles' Add to / Remove from Wishlist (hidden without the Wishlist).</summary>
    public bool CanWishlist => _wishlist != null;

    public BulkObservableCollection<MissingReleaseRow> MissingAlbums { get; } = new();
    public BulkObservableCollection<MissingReleaseRow> MissingSingles { get; } = new();
    public bool HasMissingAlbums => _missingAlbums.Count > 0;
    public bool HasMissingSingles => _missingSingles.Count > 0;
    public int MissingAlbumCount => _missingAlbums.Count;
    public int MissingSingleCount => _missingSingles.Count;
    private List<MissingReleaseRow> _missingAlbums = new();
    private List<MissingReleaseRow> _missingSingles = new();

    /// <summary>What the tab says instead of (or while waiting for) tiles.</summary>
    public enum MissingStatus { None, Loading, HaveAll, NothingFound, Failed }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MissingStatusText))]
    [NotifyPropertyChangedFor(nameof(HasMissingStatus))]
    private MissingStatus _missingState;

    public bool HasMissingStatus => MissingState != MissingStatus.None;

    public string MissingStatusText => MissingState switch
    {
        MissingStatus.Loading => Loc.T("ArtistDetail.FindingReleases"),
        MissingStatus.HaveAll => Loc.T("ArtistDetail.HaveEveryRelease"),
        MissingStatus.NothingFound => Loc.T("ArtistDetail.NoReleasesFound"),
        MissingStatus.Failed => Loc.T("ArtistDetail.ReleasesLoadFailed"),
        _ => string.Empty,
    };

    /// <summary>Fetches Deezer's list the first time the tab opens (later opens use it), then
    /// compares. A failure is not remembered: the next open tries again.</summary>
    private async Task LoadMissingAsync()
    {
        if (_missingRequested || _discography == null || !ShowMissingTab || _cts.IsCancellationRequested) return;
        _missingRequested = true;
        var generation = ++_missingGeneration;
        var discography = _discography;
        var pinned = _images?.GetPinnedDeezerId(Artist.Id);
        var ct = _cts.Token;
        if (_missingAlbums.Count + _missingSingles.Count == 0) MissingState = MissingStatus.Loading;
        try
        {
            var result = await Task.Run(() => discography.GetAsync(Artist.Id, ArtistName, pinned, ct), ct);
            if (ct.IsCancellationRequested || generation != _missingGeneration) return;
            if (result.Failed)
            {
                _missingRequested = false;
                if (_deezerReleases == null) MissingState = MissingStatus.Failed;
                return;
            }
            _deezerReleases = result.Releases;
            RefilterMissing();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.Discography", ex.Message);
            _missingRequested = false;
            if (generation == _missingGeneration && _deezerReleases == null) MissingState = MissingStatus.Failed;
        }
    }

    /// <summary>The artist's Deezer account changed (a pick, a reset) or the artwork cache was
    /// cleared: the list is read again (from disk unless the account changed) and the covers
    /// with it, now if the tab is open, else when it opens.</summary>
    private void ReloadMissing()
    {
        if (!_missingRequested) return;
        _missingRequested = false; // the tiles shown stay until the list read again replaces them
        if (IsTabMissing) _ = LoadMissingAsync();
    }

    /// <summary>Compares the loaded list with the library as it is now, off the UI thread (the
    /// titles are copied here), then fills the two grids. Called after a load and on every
    /// library change while the list is loaded: no request.</summary>
    private void RefilterMissing()
    {
        if (_deezerReleases is not { } deezer || _discography is not { } discography || _cts.IsCancellationRequested) return;
        MissingTask = RefilterMissingAsync(deezer, discography, ++_missingGeneration, _cts.Token);
    }

    /// <summary>UI-thread time of the last comparison (copying the titles, then showing the
    /// result), in ms; the comparison itself runs on the thread pool. For the cost report.</summary>
    internal double LastMissingUiMs { get; private set; }

    private async Task RefilterMissingAsync(IReadOnlyList<DiscographyRelease> deezer, ArtistDiscographyService discography, int generation, CancellationToken ct)
    {
        var ui = System.Diagnostics.Stopwatch.StartNew();
        var releaseTitles = _allReleases.Select(a => (string?)a.Name).ToList();
        var songTitles = _allSongs.Select(t => (string?)t.Title).ToList();
        // Songs on a drive that is away (Hide songs when their drive is disconnected) are still the
        // library's: their releases are not "not in the library" meanwhile.
        if (_library.OfflineTracks is { Count: > 0 } away)
        {
            var nameTokens = Models.Track.ParseArtistTokens(ArtistName);
            foreach (var t in away)
            {
                if (LibraryAlbumsViewModel.ContainsArtistToken(t.AlbumArtist, ArtistName, nameTokens)
                    || LibraryAlbumsViewModel.ContainsArtistToken(t.Artist, ArtistName, nameTokens))
                {
                    releaseTitles.Add(t.Album);
                    songTitles.Add(t.Title);
                }
            }
        }
        var wished = _wishlist;
        var artist = ArtistName;
        var before = ui.Elapsed.TotalMilliseconds;
        try
        {
            var (albums, singles) = await Task.Run(() =>
            {
                var gaps = DiscographyMatcher.Missing(deezer, releaseTitles, songTitles);
                MissingReleaseRow Row(DiscographyRelease r) => new()
                {
                    Release = r,
                    CoverPath = discography.CachedCover(r) ?? string.Empty,
                    IsWishlisted = wished?.Contains(artist, r.Title) ?? false,
                };
                return (gaps.Albums.Select(Row).ToList(), gaps.Singles.Select(Row).ToList());
            }, ct);
            // Back on the UI thread (the caller's context).
            if (ct.IsCancellationRequested || generation != _missingGeneration) return;
            ui.Restart();
            var shown = ShowMissing(albums, singles, deezer.Count);
            LastMissingUiMs = before + ui.Elapsed.TotalMilliseconds;
            await LoadMissingCoversAsync(shown.Where(r => !r.HasCover).ToList(), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.DiscographyCompare", ex.Message);
        }
    }

    /// <summary>Puts the comparison's tiles on screen; returns the tiles shown (the ones already
    /// there when the same releases come back).</summary>
    private List<MissingReleaseRow> ShowMissing(List<MissingReleaseRow> albums, List<MissingReleaseRow> singles, int listed)
    {
        // Same tiles as before (a library change that changed nothing here): keep them, so the
        // covers on screen are not rebuilt; a cover deleted since (Clear Artwork Cache) is
        // fetched again.
        if (SameRows(_missingAlbums, albums)) Adopt(_missingAlbums, albums);
        else
        {
            _missingAlbums = albums;
            StreamingFill.Into(MissingAlbums, albums, ++_missingAlbumsFill, () => _missingAlbumsFill, first: TabGridFirstSlice, chunk: TabGridSlice);
        }
        if (SameRows(_missingSingles, singles)) Adopt(_missingSingles, singles);
        else
        {
            _missingSingles = singles;
            StreamingFill.Into(MissingSingles, singles, ++_missingSinglesFill, () => _missingSinglesFill, first: TabGridFirstSlice, chunk: TabGridSlice);
        }
        MissingState = albums.Count + singles.Count > 0 ? MissingStatus.None
            : listed > 0 ? MissingStatus.HaveAll
            : MissingStatus.NothingFound;
        OnPropertyChanged(nameof(HasMissingAlbums));
        OnPropertyChanged(nameof(HasMissingSingles));
        OnPropertyChanged(nameof(MissingAlbumCount));
        OnPropertyChanged(nameof(MissingSingleCount));
        return _missingAlbums.Concat(_missingSingles).ToList();
    }

    private static void Adopt(List<MissingReleaseRow> shown, List<MissingReleaseRow> fresh)
    {
        for (var i = 0; i < shown.Count; i++)
        {
            shown[i].CoverPath = fresh[i].CoverPath;
            shown[i].IsWishlisted = fresh[i].IsWishlisted;
        }
    }

    private static bool SameRows(List<MissingReleaseRow> current, List<MissingReleaseRow> next)
        => current.Count == next.Count && current.Zip(next).All(p => p.First.Release.DeezerId == p.Second.Release.DeezerId);

    /// <summary>The covers the shown tiles lack, downloaded a few at a time by the service;
    /// stops with the page or a newer comparison.</summary>
    private async Task LoadMissingCoversAsync(List<MissingReleaseRow> rows, CancellationToken ct)
    {
        if (_discography is not { } discography || rows.Count == 0) return;
        try
        {
            await Task.WhenAll(rows.Select(async row =>
            {
                var path = await discography.GetCoverAsync(row.Release, ct).ConfigureAwait(false);
                if (path == null || ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ct.IsCancellationRequested) row.CoverPath = path;
                });
            })).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.DiscographyCovers", ex.Message);
        }
    }

    private void RefreshWishlistFlags()
    {
        if (_wishlist == null) return;
        foreach (var row in _missingAlbums.Concat(_missingSingles))
            row.IsWishlisted = _wishlist.Contains(ArtistName, row.Title);
    }

    /// <summary>Add to Wishlist, or Remove from Wishlist when it is there; the pill above the
    /// player says which.</summary>
    [RelayCommand]
    private void ToggleWishlist(MissingReleaseRow? row)
    {
        if (row == null || _wishlist == null) return;
        if (_wishlist.Contains(ArtistName, row.Title))
        {
            _wishlist.Remove(ArtistName, row.Title);
            _player.ShowToast(Loc.T("ArtistDetail.RemovedFromWishlist"), row.Title);
        }
        else
        {
            _wishlist.Add(new WishlistItem
            {
                Kind = row.Release.IsSingleOrEp ? row.Release.Kind : "album",
                Artist = ArtistName,
                Title = row.Title,
                ReleaseDate = row.Release.ReleaseDate,
                CoverUrl = row.Release.CoverUrl,
            });
            _player.ShowToast(Loc.T("ArtistDetail.AddedToWishlist"), row.Title);
        }
        // Changed posts the refresh too; the tile shows its state at once.
        row.IsWishlisted = _wishlist.Contains(ArtistName, row.Title);
    }

    /// <summary>Copy Name: "Artist - Title" on the clipboard, confirmed in the pill.</summary>
    [RelayCommand]
    private async Task CopyReleaseName(MissingReleaseRow? row)
    {
        if (row == null) return;
        var text = new WishlistItem { Artist = ArtistName, Title = row.Title }.CopyText;
        if (!await ClipboardWriter(text)) return;
        _player.ShowToast(Loc.T("ArtistDetail.NameCopied"), text);
    }

    private static async Task<bool> WriteMainWindowClipboardAsync(string text)
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return false;
        try { await clipboard.SetTextAsync(text); return true; }
        catch { return false; }
    }
}

/// <summary>One release on the Not in Library tab.</summary>
public sealed partial class MissingReleaseRow : ObservableObject
{
    public required DiscographyRelease Release { get; init; }
    public string Title => Release.Title;
    public bool IsExplicit => Release.Explicit;

    /// <summary>"Album · 1982", "Single · 2013", "EP · 2005"; the kind alone without a year.</summary>
    public string Caption
    {
        get
        {
            var kind = Loc.T(Release.Kind switch
            {
                "single" => "Album.Kind.Single",
                "ep" => "Album.Kind.EP",
                "compile" => "Album.Kind.Compilation",
                _ => "Album.Kind.Album",
            });
            return Release.Year > 0 ? $"{kind} · {Release.Year}" : kind;
        }
    }

    /// <summary>The small cover under artwork/discography, empty until it is there.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    private string _coverPath = string.Empty;
    public bool HasCover => CoverPath.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WishlistActionText))]
    private bool _isWishlisted;

    /// <summary>The tile's toggle: what a click does.</summary>
    public string WishlistActionText => Loc.T(IsWishlisted ? "ArtistDetail.RemoveFromWishlist" : "ArtistDetail.AddToWishlist");
}
