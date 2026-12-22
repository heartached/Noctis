using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// GitHub #279: the Wishlist page. The releases added from an artist page's Not in Library tab
/// (GitHub #277), newest first, in two groups (Albums; Singles &amp; EPs, as #278 asked), then the
/// songs added from an album page's songs the library lacks (Discord 12-15). Each row
/// copies "Artist - Title" with one click (the app's clipboard path and its "Copied!" tick) and
/// can be removed. Built per visit and disposed when it leaves the navigation history: the
/// service's Changed, the language event and the cover downloads are let go then.
/// </summary>
public sealed partial class WishlistViewModel : ViewModelBase, IDisposable
{
    private readonly WishlistService _wishlist;
    private readonly ILibraryService _library;
    private readonly WishlistCoverCache? _covers;
    private readonly CancellationTokenSource _cts = new();
    /// <summary>Covers already asked for this visit (a failed one is not asked for again).</summary>
    private readonly HashSet<string> _coversTried = new(StringComparer.Ordinal);
    private bool _loadingCovers;
    private bool _disposed;

    public BulkObservableCollection<WishlistRow> Albums { get; } = new();
    public BulkObservableCollection<WishlistRow> SinglesAndEps { get; } = new();
    public BulkObservableCollection<WishlistRow> Songs { get; } = new();

    [ObservableProperty] private bool _hasAlbums;
    [ObservableProperty] private bool _hasSinglesAndEps;
    [ObservableProperty] private bool _hasSongs;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _countText = string.Empty;

    /// <summary>How long a row shows "Copied!" (as Settings' copy buttons).</summary>
    internal TimeSpan CopiedFor { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Puts text on the clipboard; tests record it.</summary>
    internal Func<string, Task<bool>> SetClipboardText { get; set; } = AppClipboard.SetTextAsync;

    /// <summary>Go to Artist: the library artist's name (MainWindowViewModel opens the page).</summary>
    public event EventHandler<string>? ArtistOpened;

    public WishlistViewModel(WishlistService wishlist, ILibraryService library, WishlistCoverCache? covers = null)
    {
        _wishlist = wishlist;
        _library = library;
        _covers = covers;
        _wishlist.Changed += OnWishlistChanged;
        Loc.Instance.CultureChanged += OnCultureChanged;
        Rebuild();
    }

    private void OnWishlistChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess()) Rebuild();
        else Dispatcher.UIThread.Post(Rebuild);
    }

    private void OnCultureChanged(object? sender, EventArgs e) => UpdateCount();

    /// <summary>The rows again from the store; a row still listed keeps its object (and its
    /// "Copied!" tick). Cheap: a list a person fills by hand, one pass over the library's artists.</summary>
    private void Rebuild()
    {
        if (_disposed) return;
        var items = _wishlist.Items;
        var old = new Dictionary<string, WishlistRow>(StringComparer.Ordinal);
        foreach (var r in AllRows) old.TryAdd(r.Key, r);
        var libraryArtists = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artist in _library.Artists)
            libraryArtists.TryAdd(artist.Name.Trim(), artist.Name);

        var albums = new List<WishlistRow>();
        var singles = new List<WishlistRow>();
        var songs = new List<WishlistRow>();
        foreach (var item in items)
        {
            var key = WishlistRow.KeyOf(item);
            if (!old.TryGetValue(key, out var row)) row = new WishlistRow(item);
            row.LibraryArtistName = item.Artist.Trim().Length > 0 && libraryArtists.TryGetValue(item.Artist.Trim(), out var name) ? name : null;
            row.CoverPath ??= _covers?.CachedPath(item.CoverUrl);
            (row.IsSong ? songs : row.IsSingleOrEp ? singles : albums).Add(row);
        }
        Albums.ReplaceAll(albums);
        SinglesAndEps.ReplaceAll(singles);
        Songs.ReplaceAll(songs);
        HasAlbums = albums.Count > 0;
        HasSinglesAndEps = singles.Count > 0;
        HasSongs = songs.Count > 0;
        IsEmpty = items.Count == 0;
        UpdateCount();
        _ = LoadCoversAsync();
    }

    private IEnumerable<WishlistRow> AllRows => Albums.Concat(SinglesAndEps).Concat(Songs);

    /// <summary>"3 releases", "5 songs", or both ("3 releases · 5 songs").</summary>
    private void UpdateCount()
    {
        var releases = Albums.Count + SinglesAndEps.Count;
        var parts = new List<string>(2);
        if (releases > 0 || Songs.Count == 0) parts.Add(Loc.Plural("Wishlist.Count", releases));
        if (Songs.Count > 0) parts.Add(Loc.Plural("Count.Songs", Songs.Count));
        CountText = string.Join(" · ", parts);
    }

    /// <summary>Downloads the covers the rows still lack, one at a time (see WishlistCoverCache);
    /// stops when the page is left.</summary>
    private async Task LoadCoversAsync()
    {
        if (_covers == null || _loadingCovers) return;
        _loadingCovers = true;
        try
        {
            while (!_disposed)
            {
                var row = AllRows.FirstOrDefault(r => r.CoverPath == null
                    && WishlistCoverCache.IsFetchable(r.Item.CoverUrl) && !_coversTried.Contains(r.Item.CoverUrl));
                if (row == null) break;
                _coversTried.Add(row.Item.CoverUrl);
                var path = await _covers.FetchAsync(row.Item.CoverUrl, _cts.Token);
                if (path != null && !_disposed) row.CoverPath = path;
            }
        }
        catch (OperationCanceledException) { }
        finally { _loadingCovers = false; }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CopyAsync(WishlistRow? row)
    {
        if (row == null || _disposed || !await SetClipboardText(row.Item.CopyText) || _disposed) return;
        var version = ++row.CopyVersion;
        row.IsCopied = true;
        try { await Task.Delay(CopiedFor, _cts.Token); }
        catch (OperationCanceledException) { return; }
        if (row.CopyVersion == version) row.IsCopied = false;
    }

    [RelayCommand]
    private void Remove(WishlistRow? row)
    {
        if (row == null || !_wishlist.Remove(row.Item)) return;
        // Its cover goes with it, unless another entry shows the same picture.
        if (!_wishlist.Items.Any(i => string.Equals(i.CoverUrl, row.Item.CoverUrl, StringComparison.Ordinal)))
            _covers?.Forget(row.Item.CoverUrl);
    }

    [RelayCommand]
    private void GoToArtist(WishlistRow? row)
    {
        if (row?.LibraryArtistName is { } name) ArtistOpened?.Invoke(this, name);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wishlist.Changed -= OnWishlistChanged;
        Loc.Instance.CultureChanged -= OnCultureChanged;
        _cts.Cancel();
        _cts.Dispose();
    }
}

/// <summary>One Wishlist row: the stored entry plus what the page shows for it.</summary>
public sealed partial class WishlistRow : ObservableObject
{
    public WishlistRow(WishlistItem item)
    {
        Item = item;
        Key = KeyOf(item);
    }

    internal static string KeyOf(WishlistItem item) =>
        item.Artist.Trim().ToUpperInvariant() + "\u0001" + item.Title.Trim().ToUpperInvariant()
        + (item.IsSong ? "\u0002" + item.Album.Trim().ToUpperInvariant() : string.Empty);

    public WishlistItem Item { get; }
    internal string Key { get; }

    public string Title => Item.Title.Trim();
    public string Artist => Item.Artist.Trim();
    public bool HasArtist => Artist.Length > 0;

    /// <summary>The release year ("2021" of "2021-03-05"), or empty.</summary>
    public string Year => Item.ReleaseDate.Length >= 4 && Item.ReleaseDate.Take(4).All(char.IsAsciiDigit) ? Item.ReleaseDate[..4] : string.Empty;
    public bool HasYear => Year.Length > 0;

    public bool IsSingle => string.Equals(Item.Kind, "single", StringComparison.OrdinalIgnoreCase);
    public bool IsEp => string.Equals(Item.Kind, "ep", StringComparison.OrdinalIgnoreCase);
    public bool IsSingleOrEp => IsSingle || IsEp;

    /// <summary>One song (added from an album page); its album shows after the artist.</summary>
    public bool IsSong => Item.IsSong;
    public string Album => Item.Album.Trim();
    public bool HasSongAlbum => IsSong && Album.Length > 0;

    /// <summary>The kept cover file, or null (the placeholder shows).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    private string? _coverPath;
    public bool HasCover => CoverPath != null;

    [ObservableProperty] private bool _isCopied;
    internal int CopyVersion;

    /// <summary>The artist's name in the library, when they are in it (Go to Artist shows then).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoToArtist))]
    private string? _libraryArtistName;
    public bool CanGoToArtist => LibraryArtistName != null;
}
