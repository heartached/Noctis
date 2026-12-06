using System.Globalization;
using Noctis.Helpers;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #285 (drewski-00h): the playlists can't be sorted where a song is added to one. One
/// order (the Playlists page's Sort choices) for every list of playlists; these pin the order
/// itself: natural, case-insensitive, culture-aware names, newest-first dates, most songs
/// first, and ties (and "default") keeping the user's own order.
/// </summary>
public class PlaylistOrderTests
{
    private sealed record P(string Name, DateTime Created = default, DateTime Modified = default, int Tracks = 0);

    private static List<string> Order(string? mode, params P[] items)
        => PlaylistOrder.Sort(items, mode, p => p.Name, p => p.Created, p => p.Modified, p => p.Tracks)
            .Select(p => p.Name).ToList();

    private static void InCulture(string name, Action body)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try { body(); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Name_IsNaturalCaseInsensitiveAndCultureAware() => InCulture("en-US", () =>
    {
        var order = Order("name", new P("Mix 10"), new P("Zebra"), new P("mix 2"), new P("Éclair"), new P("eagle"), new P("ambient"), new P("Mix 9"));

        Assert.Equal(new[] { "ambient", "eagle", "Éclair", "mix 2", "Mix 9", "Mix 10", "Zebra" }, order);
    });

    [Fact]
    public void Name_EqualNames_KeepTheirOwnOrder() => InCulture("en-US", () =>
    {
        var order = PlaylistOrder.Sort(new[] { ("Techno", 1), ("b", 2), ("techno", 3), ("TECHNO", 4) }, "name",
            p => p.Item1, _ => default, _ => default, _ => 0);

        Assert.Equal(new[] { 2, 1, 3, 4 }, order.Select(p => p.Item2));
    });

    [Fact]
    public void Dates_NewestFirst_TracksMostFirst_TiesKeepTheirOrder()
    {
        var d = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new[]
        {
            new P("A", Created: d, Modified: d.AddDays(5), Tracks: 3),
            new P("B", Created: d.AddDays(2), Modified: d.AddDays(1), Tracks: 10),
            new P("C", Created: d, Modified: d.AddDays(9), Tracks: 3),
        };

        Assert.Equal(new[] { "B", "A", "C" }, Order("created", items));
        Assert.Equal(new[] { "C", "A", "B" }, Order("modified", items));
        Assert.Equal(new[] { "B", "A", "C" }, Order("tracks", items));
    }

    [Theory]
    [InlineData("default")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bogus")]
    public void DefaultAndUnknown_KeepTheGivenOrder(string? mode)
    {
        Assert.Equal(new[] { "Zed", "mix 10", "Mix 2" }, Order(mode, new P("Zed"), new P("mix 10"), new P("Mix 2")));
        Assert.Equal("default", PlaylistOrder.Normalize(mode));
    }

    [Fact]
    public void Choices_AreThePlaylistsPagesSortChoices()
    {
        Assert.Equal(new[] { "default", "name", "created", "modified", "tracks" }, PlaylistOrder.Modes);
        Assert.Equal(Noctis.Localization.Loc.T("Main.Name"), PlaylistOrder.Label("name"));
        Assert.Equal(Noctis.Localization.Loc.T("Main.Default"), PlaylistOrder.Label("bogus"));
    }

    [Fact]
    public void Rows_TakeTheirPlaylistsDates_AndTheCountTheyShow()
    {
        var old = new Playlist { Name = "Old", CreatedAt = new DateTime(2020, 1, 1), ModifiedAt = new DateTime(2026, 1, 1) };
        var fresh = new Playlist { Name = "Fresh", CreatedAt = new DateTime(2025, 1, 1), ModifiedAt = new DateTime(2025, 1, 1) };
        var rows = new[] { old, fresh }.Select((p, i) => new PlaylistNavItem
        {
            Key = $"playlist:{p.Id}", Label = p.Name, PlaylistId = p.Id, TrackCount = i * 7,
        }).ToList();
        var lookup = PlaylistOrder.Lookup(new[] { old, fresh });

        Assert.Equal(new[] { "Fresh", "Old" }, PlaylistOrder.Sort(rows, "created", lookup).Select(r => r.Label));
        Assert.Equal(new[] { "Old", "Fresh" }, PlaylistOrder.Sort(rows, "modified", lookup).Select(r => r.Label));
        Assert.Equal(new[] { "Fresh", "Old" }, PlaylistOrder.Sort(rows, "tracks", lookup).Select(r => r.Label));
    }
}
