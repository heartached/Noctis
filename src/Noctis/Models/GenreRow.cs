using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using Noctis.Helpers;
using Noctis.Localization;

namespace Noctis.Models;

/// <summary>
/// One row of the Genres page (GitHub #220): a genre with how many albums and songs carry it.
/// Built off the UI thread from the library's albums, so the values are plain; a rebuild keeps
/// the rows whose content did not change and hands the list new ones only for those that did
/// (<see cref="HasSameContent"/>).
/// </summary>
public sealed class GenreRow : INotifyPropertyChanged
{
    /// <summary>The bucket for songs with no genre tag. A song tagged "Unknown" lands here too:
    /// genres merge case-insensitively, and an untagged album already shows "Unknown"
    /// (<see cref="Album.Genre"/>).</summary>
    public const string UnknownKey = "Unknown";

    /// <summary>The genre as tagged (the first spelling met wins), or <see cref="UnknownKey"/>.</summary>
    public required string Name { get; init; }

    public int AlbumCount { get; init; }
    public int SongCount { get; init; }
    public TimeSpan TotalDuration { get; init; }

    /// <summary>Cover of the genre's most played album that has one (most songs, then name, when
    /// nothing was played), for the row's thumbnail and the tile's tilted cover.</summary>
    public string? ArtworkPath { get; init; }

    public bool HasArtwork => !string.IsNullOrEmpty(ArtworkPath);

    /// <summary>The cover file's write time when the row was built: a new cover written over the
    /// same file makes the row new, so the tile reads its colour again.</summary>
    internal DateTime ArtworkStamp { get; init; }

    /// <summary>"346 albums" / "1,607 songs": the tile's two count lines, in the language's plural forms.</summary>
    public string AlbumsText => Loc.Plural("Count.Albums", AlbumCount);
    public string SongsText => Loc.Plural("Count.Songs", SongCount);

    /// <summary>The two count lines as one text (one control on the tile, not two).</summary>
    public string CountsText => AlbumsText + "\n" + SongsText;

    /// <summary>The app's language changed: the texts made here.</summary>
    internal void RefreshLanguage()
    {
        foreach (var name in new[] { nameof(AlbumsText), nameof(SongsText), nameof(CountsText), nameof(DisplayName) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    // ── The colour wall's tile colour (GenreTileColors) ──

    private Color? _coverColor;
    private IBrush? _tileBrush;

    /// <summary>The colour read from <see cref="ArtworkPath"/> (worker thread, cached), or null
    /// until it is read. Set on the UI thread; the tile repaints.</summary>
    public Color? CoverColor
    {
        get => _coverColor;
        set
        {
            if (_coverColor == value) return;
            _coverColor = value;
            _tileBrush = null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverColor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileColor)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileBrush)));
        }
    }

    /// <summary>True once the tile wears its final colour (a cover's, or its name's without one).</summary>
    public bool HasTileColor => CoverColor != null || !HasArtwork;

    /// <summary>The tile's fill: the cover colour made readable under white text; the name's own
    /// colour for a genre without a cover; a neutral grey while the cover is still being read.</summary>
    public Color TileColor => GenreTileColors.TileFill(CoverColor
        ?? (HasArtwork ? GenreTileColors.NameColor(Name, unknown: true) : GenreTileColors.NameColor(Name, IsUnknown)));

    /// <summary>The tile's background: <see cref="TileColor"/> deepening towards the lower right.
    /// Built on first use, on the UI thread (a brush is an Avalonia object); immutable, so a tile
    /// re-bound to another genre while the wall scrolls hands the renderer a finished brush.</summary>
    public IBrush TileBrush => _tileBrush ??= new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(TileColor, 0),
            new GradientStop(GenreTileColors.TileShade(TileColor), 1),
        },
    }.ToImmutable();

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsUnknown => IsUnknownKey(Name);
    public string DisplayName => IsUnknown ? Loc.T("Genres.Unknown") : Name;
    public string DurationFormatted => Album.FormatHeaderDuration(TotalDuration);

    /// <summary>The same genre, spelled the same, with the same counts, time and cover: a rebuild
    /// keeps the row already shown instead of handing the list a new one.</summary>
    internal bool HasSameContent(GenreRow other) =>
        string.Equals(Name, other.Name, StringComparison.Ordinal)
        && AlbumCount == other.AlbumCount && SongCount == other.SongCount
        && TotalDuration == other.TotalDuration
        && string.Equals(ArtworkPath, other.ArtworkPath, StringComparison.Ordinal)
        && ArtworkStamp == other.ArtworkStamp;

    public static bool IsUnknownKey(string? genre) => string.Equals(genre?.Trim(), UnknownKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>A screen reader reads the row (a ListBoxItem) as the genre's name.</summary>
    public override string ToString() => DisplayName;
}
