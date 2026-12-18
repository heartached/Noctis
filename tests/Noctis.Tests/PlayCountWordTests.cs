using System.Globalization;
using Noctis.Converters;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Bug (seen live 10-12): Home's Last Played and album rows read "1 plays": the word after
/// the count was always the plural. The singular shows at exactly one.
/// </summary>
public class PlayCountWordTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(16, false)]
    public void SingularWord_ShowsAtExactlyOne(int plays, bool singular)
    {
        Assert.Equal(singular, PlayCountConverters.IsOne.Convert(plays, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(!singular, PlayCountConverters.IsNotOne.Convert(plays, typeof(bool), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Views_ShowTheSingularWordAtOne()
    {
        var root = Path.GetDirectoryName(typeof(PlayCountWordTests).Assembly.Location)!;
        while (!File.Exists(Path.Combine(root, "Noctis.sln")) && Directory.GetParent(root) is { } parent) root = parent.FullName;
        var albums = File.ReadAllText(Path.Combine(root, "src", "Noctis", "Views", "LibraryAlbumsView.axaml"));
        Assert.Contains("{loc:T Common.Play}", albums);
        Assert.Contains("PlayCountConverters.IsOne", albums);
        Assert.Contains("PlayCountConverters.IsNotOne", albums);
        // Home's Most Played writes the count and its word as one line in the language's form
        // (12-18: two controls read word-then-count in Persian and Arabic).
        var home = File.ReadAllText(Path.Combine(root, "src", "Noctis", "Views", "HomeView.axaml"));
        Assert.Contains("ConverterParameter=\"Home.PlaysCount\"", home);
    }
}
