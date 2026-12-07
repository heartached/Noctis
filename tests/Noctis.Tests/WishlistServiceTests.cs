using System;
using System.IO;
using System.Linq;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #279: the Wishlist's store (wishlist.json). An entry per artist + title, newest first,
/// kept across a restart (a fresh service over the same file), and a damaged file never costs the
/// user the list silently.
/// </summary>
public sealed class WishlistServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-wishlist-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "wishlist.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static WishlistItem Item(string artist, string title, string kind = "album") =>
        new() { Artist = artist, Title = title, Kind = kind, ReleaseDate = "2021-03-05", CoverUrl = "https://example.org/c.jpg" };

    [Fact]
    public void Add_PutsTheNewestFirst_AndRaisesChanged()
    {
        var service = new WishlistService(File_);
        var changes = 0;
        service.Changed += (_, _) => changes++;

        Assert.True(service.Add(Item("Lorde", "Melodrama")));
        Assert.True(service.Add(Item("Lorde", "Solar Power")));

        Assert.Equal(new[] { "Solar Power", "Melodrama" }, service.Items.Select(i => i.Title));
        Assert.Equal(2, service.Count);
        Assert.Equal(2, changes);
        Assert.NotEqual(default, service.Items[0].AddedAtUtc);
    }

    [Fact]
    public void Add_TheSameReleaseTwice_KeepsOne_IgnoringCaseAndSpaces()
    {
        var service = new WishlistService(File_);
        var changes = 0;
        service.Add(Item("Lorde", "Melodrama"));
        service.Changed += (_, _) => changes++;

        Assert.False(service.Add(Item(" lorde ", "MELODRAMA ")));
        Assert.True(service.Contains("LORDE", "melodrama"));
        Assert.Equal(1, service.Count);
        Assert.Equal(0, changes);
        // Same title by another artist is another release.
        Assert.True(service.Add(Item("Other", "Melodrama")));
    }

    [Fact]
    public void Add_WithoutATitle_IsRefused()
    {
        var service = new WishlistService(File_);
        Assert.False(service.Add(Item("Lorde", "  ")));
        Assert.False(service.Add(null!));
        Assert.Equal(0, service.Count);
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void Remove_TakesOnlyThatEntry_AndSurvivesARestart()
    {
        var service = new WishlistService(File_);
        service.Add(Item("Lorde", "Melodrama"));
        service.Add(Item("Lorde", "Pure Heroine"));
        var changes = 0;
        service.Changed += (_, _) => changes++;

        Assert.True(service.Remove("lorde", "melodrama"));
        Assert.False(service.Remove("lorde", "melodrama"));
        Assert.Equal(1, changes);

        var reloaded = new WishlistService(File_);
        Assert.Equal(new[] { "Pure Heroine" }, reloaded.Items.Select(i => i.Title));
    }

    [Fact]
    public void Reload_KeepsEveryField_AndTheOrder()
    {
        var added = new DateTime(2026, 12, 6, 10, 30, 0, DateTimeKind.Utc);
        var service = new WishlistService(File_);
        service.Add(new WishlistItem { Kind = "ep", Artist = "A", Title = "First", ReleaseDate = "2019-01-02", CoverUrl = "https://x/1.jpg", AddedAtUtc = added });
        service.Add(Item("B", "Second", "single"));

        var reloaded = new WishlistService(File_).Items;
        Assert.Equal(new[] { "Second", "First" }, reloaded.Select(i => i.Title));
        var first = reloaded[1];
        Assert.Equal(("ep", "A", "2019-01-02", "https://x/1.jpg", added), (first.Kind, first.Artist, first.ReleaseDate, first.CoverUrl, first.AddedAtUtc));
        Assert.Equal("single", reloaded[0].Kind);
    }

    [Fact]
    public void Clear_ForgetsTheListAndTheFile_AndTheNextAddWritesOnlyItself()
    {
        var service = new WishlistService(File_);
        service.Add(Item("Lorde", "Melodrama"));
        var changes = 0;
        service.Changed += (_, _) => changes++;

        service.Clear();

        Assert.Equal(0, service.Count);
        Assert.False(File.Exists(File_));
        Assert.Equal(1, changes);
        service.Add(Item("Other", "Album"));
        Assert.DoesNotContain("Melodrama", File.ReadAllText(File_));
    }

    [Fact]
    public void ADamagedFile_LoadsEmpty_AndIsKeptAside_NotOverwrittenByTheNextAdd()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "[{\"Artist\":\"Lorde\",\"Title\":\"Melo");

        var service = new WishlistService(File_);
        Assert.Equal(0, service.Count);
        service.Add(Item("Other", "Album"));

        var aside = Directory.GetFiles(_dir, "wishlist.json.corrupt-*");
        Assert.Single(aside);
        Assert.Contains("Melo", File.ReadAllText(aside[0]));
        Assert.Equal(new[] { "Album" }, new WishlistService(File_).Items.Select(i => i.Title));
    }

    [Fact]
    public void EntriesWithNullOrEmptyFields_LoadAsEmptyText_AndStillMatch()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_,
            "[{\"Kind\":null,\"Artist\":null,\"Title\":\"No Artist\",\"ReleaseDate\":null,\"CoverUrl\":null}," +
            "{\"Artist\":\"A\",\"Title\":null},null," +
            "{\"Artist\":\"B\",\"Title\":\"Twice\"},{\"Artist\":\"b\",\"Title\":\"TWICE\"}]");

        var service = new WishlistService(File_);

        Assert.Equal(new[] { "No Artist", "Twice" }, service.Items.Select(i => i.Title));
        var noArtist = service.Items[0];
        Assert.Equal(("", "album", "", ""), (noArtist.Artist, noArtist.Kind, noArtist.ReleaseDate, noArtist.CoverUrl));
        Assert.Equal("No Artist", noArtist.CopyText);
        Assert.True(service.Contains(null, "no artist"));
        Assert.True(service.Contains("", "No Artist"));
        Assert.True(service.Remove(null, "No Artist"));
        Assert.True(service.Add(new WishlistItem { Artist = null!, Title = "Bare", Kind = null!, ReleaseDate = null!, CoverUrl = null! }));
        Assert.True(service.Contains("", "Bare"));
        Assert.Equal("", service.Items[0].Artist);
    }

    [Fact]
    public void CopyText_IsArtistDashTitle_Trimmed()
    {
        Assert.Equal("Lorde - Melodrama", Item(" Lorde ", " Melodrama ").CopyText);
        Assert.Equal("Melodrama", Item("  ", "Melodrama").CopyText);
    }
}
