namespace Noctis.Models;

/// <summary>
/// One line of the Genres page's colour wall: the genres of tiles <see cref="Index"/> ×
/// columns onwards. The wall's list virtualizes whole lines, as the Artists grid does with
/// <see cref="ArtistRow"/>; a line that holds the same genres stays the same object.
/// </summary>
public sealed class GenreTileRow(int index, IReadOnlyList<GenreRow> genres)
{
    /// <summary>The line's place in the wall (its key when the wall is re-cut).</summary>
    public int Index { get; } = index;

    public IReadOnlyList<GenreRow> Genres { get; } = genres;

    /// <summary>Whether this line holds exactly <paramref name="count"/> genres of
    /// <paramref name="rows"/> from <paramref name="start"/>, the same objects in the same order.</summary>
    internal bool Holds(IList<GenreRow> rows, int start, int count)
    {
        if (Genres.Count != count) return false;
        for (var k = 0; k < count; k++)
            if (!ReferenceEquals(Genres[k], rows[start + k])) return false;
        return true;
    }
}
