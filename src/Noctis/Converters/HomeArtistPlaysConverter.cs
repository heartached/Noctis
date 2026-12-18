using System.Globalization;
using Avalonia.Data.Converters;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.Converters;

/// <summary>
/// Home's Top Artists portrait line: "412 plays". Values: [0] the artist, [1] the page's plays
/// by artist name (HomeViewModel.TopArtistStats), [2] (optional) any value that changes with
/// the app language, so the line follows a live language switch. Empty for an artist the
/// ranking does not know.
/// </summary>
public sealed class HomeArtistPlaysConverter : IMultiValueConverter
{
    public static readonly HomeArtistPlaysConverter Instance = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count < 2 || values[0] is not Artist artist
            || values[1] is not IReadOnlyDictionary<string, HomeRowsBuilder.ArtistPlays> stats
            || !stats.TryGetValue(artist.Name, out var plays))
            return string.Empty;
        return Loc.Plural("Home.PlaysCount", plays.Plays);
    }
}
