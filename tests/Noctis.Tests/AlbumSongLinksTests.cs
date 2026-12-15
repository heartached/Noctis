using System;
using System.Collections.Generic;
using System.Linq;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 12-13): a song on a single, on the album and on a compilation, kept as one
/// file. An album lists single songs of other releases (AlbumSongLink), each at the place its
/// link names.
/// </summary>
public class AlbumSongLinksTests
{
    private static Track Song(string album, int number, string title, int seconds = 100, int disc = 1, string artist = "OsamaSon")
        => new()
        {
            Id = Guid.NewGuid(),
            Title = title,
            Album = album,
            AlbumArtist = artist,
            Artist = "OsamaSon",
            TrackNumber = number,
            DiscNumber = disc,
            Duration = TimeSpan.FromSeconds(seconds),
            AlbumId = Track.ComputeAlbumId(artist, album),
        };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId,
        Name = tracks[0].Album,
        Artist = tracks[0].AlbumArtist,
        Tracks = tracks.ToList(),
        TrackCount = tracks.Length,
        TotalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks)),
    };

    private static Dictionary<Guid, Album> Index(params Album[] albums) => albums.ToDictionary(a => a.Id);
    private static Dictionary<Guid, Track> Tracks(params Album[] albums) => albums.SelectMany(a => a.Tracks).ToDictionary(t => t.Id);

    private static AlbumSongLink Link(Album album, Track song, int number = 0, int disc = 0)
        => new() { AlbumId = album.Id, TrackId = song.Id, TrackNumber = number, DiscNumber = disc };

    [Fact]
    public void ACompilation_ListsOneSongOfAnAlbum_AtTheLinksPlace()
    {
        var blonde = Song("Flex Musix", 1, "Blonde");
        var other = Song("Flex Musix", 2, "Other");
        var album = AlbumOf(blonde, other);
        var hits = AlbumOf(Song("Hits", 1, "First", artist: "Various Artists"), Song("Hits", 3, "Third", artist: "Various Artists"));

        AlbumLinks.Attach(Index(album, hits), null, new[] { Link(hits, blonde, number: 2) }, Tracks(album, hits));

        Assert.Equal(new[] { "First", "Blonde", "Third" }, hits.EditionTracks.Select(t => t.Title));
        Assert.Same(blonde, hits.EditionTracks[1]);
        Assert.Equal((1, 2), hits.PlaceOf(blonde));
        Assert.False(hits.EditionRenumbered);
        Assert.Contains(blonde.Id, hits.SongLinkedIds);
        Assert.Equal(3, hits.TrackCount);
        Assert.Equal(2, hits.Tracks.Count);
        Assert.Equal(TimeSpan.FromSeconds(300), hits.TotalDuration);
        // The album the song belongs to is untouched.
        Assert.False(album.HasLinkedTracks);
    }

    [Fact]
    public void ADeluxe_WithItsCopiesRemoved_KeepsItsOwnOrder()
    {
        // FLXTRA: bonus 01-06 are its own files, the original's songs stood at 07 and 08.
        var blonde = Song("Flex Musix", 1, "Blonde");
        var second = Song("Flex Musix", 2, "Second");
        var original = AlbumOf(blonde, second);
        var deluxe = AlbumOf(Enumerable.Range(1, 6).Select(i => Song("FLXTRA", i, "Bonus " + i)).ToArray());

        AlbumLinks.Attach(Index(original, deluxe), null,
            new[] { Link(deluxe, second, number: 8), Link(deluxe, blonde, number: 7) }, Tracks(original, deluxe));

        Assert.Equal(8, deluxe.EditionTracks.Count);
        Assert.Same(blonde, deluxe.EditionTracks[6]);
        Assert.Same(second, deluxe.EditionTracks[7]);
        Assert.False(deluxe.EditionRenumbered);
        Assert.Equal(7, deluxe.PlaceOf(blonde).Number);
        Assert.Equal(1, deluxe.PlaceOf(deluxe.Tracks[0]).Number);
    }

    [Fact]
    public void ALinkWithNoPlace_UsesTheSongsOwnNumber()
    {
        var single = AlbumOf(Song("Blonde - Single", 1, "Blonde"));
        var album = AlbumOf(Song("Flex Musix", 2, "Second"), Song("Flex Musix", 3, "Third"));

        AlbumLinks.Attach(Index(single, album), null, new[] { Link(album, single.Tracks[0]) }, Tracks(single, album));

        Assert.Equal(new[] { "Blonde", "Second", "Third" }, album.EditionTracks.Select(t => t.Title));
        Assert.Empty(album.EditionPlaces);
    }

    [Fact]
    public void AnOwnCopy_WinsOverTheLinkedSong()
    {
        // The removed file came back from the Recycle Bin: the album lists its own copy again.
        var single = AlbumOf(Song("Blonde - Single", 1, "Blonde", seconds: 101));
        var album = AlbumOf(Song("Flex Musix", 1, "Blonde", seconds: 100), Song("Flex Musix", 2, "Second"));

        AlbumLinks.Attach(Index(single, album), null, new[] { Link(album, single.Tracks[0], number: 1) }, Tracks(single, album));

        Assert.False(album.HasLinkedTracks);
        Assert.Equal(2, album.EditionTracks.Count);
    }

    [Fact]
    public void ADiscPlace_PutsTheSongOnThatDisc()
    {
        var single = AlbumOf(Song("Blonde - Single", 1, "Blonde"));
        var album = AlbumOf(Song("Double", 1, "A", disc: 1), Song("Double", 1, "B", disc: 2));

        AlbumLinks.Attach(Index(single, album), null, new[] { Link(album, single.Tracks[0], number: 2, disc: 2) }, Tracks(single, album));

        Assert.Equal(new[] { "A", "B", "Blonde" }, album.EditionTracks.Select(t => t.Title));
        Assert.Equal((2, 2), album.PlaceOf(single.Tracks[0]));
    }

    [Fact]
    public void AnAlbumLinkAndASongLink_ListASongOnce_AndThePlaceApplies()
    {
        var blonde = Song("Flex Musix", 1, "Blonde");
        var original = AlbumOf(blonde);
        var deluxe = AlbumOf(Song("FLXTRA", 1, "Bonus"));

        AlbumLinks.Attach(Index(original, deluxe),
            new[] { new AlbumLink { AlbumId = deluxe.Id, SourceAlbumId = original.Id } },
            new[] { Link(deluxe, blonde, number: 2) }, Tracks(original, deluxe));

        Assert.Equal(new[] { "Bonus", "Blonde" }, deluxe.EditionTracks.Select(t => t.Title));
        Assert.False(deluxe.EditionRenumbered);
        Assert.Equal(2, deluxe.PlaceOf(blonde).Number);
    }

    [Fact]
    public void AMissingSong_OrALinkToTheAlbumsOwnSong_IsIgnored()
    {
        var album = AlbumOf(Song("Flex Musix", 1, "Blonde"));
        var links = new[]
        {
            new AlbumSongLink { AlbumId = album.Id, TrackId = Guid.NewGuid(), TrackNumber = 2 },
            Link(album, album.Tracks[0], number: 5),
        };

        AlbumLinks.Attach(Index(album), null, links, Tracks(album));

        Assert.False(album.HasLinkedTracks);
        Assert.Single(album.EditionTracks);
        Assert.Equal(1, album.PlaceOf(album.Tracks[0]).Number);
    }

    [Fact]
    public void WithSongs_KeepsOneLinkPerAlbumAndSong_TheNewerOne()
    {
        var a = Guid.NewGuid();
        var t = Guid.NewGuid();
        var links = AlbumLinks.WithSongs(Array.Empty<AlbumSongLink>(), new[]
        {
            new AlbumSongLink { AlbumId = a, TrackId = t, TrackNumber = 3 },
            new AlbumSongLink { AlbumId = a, TrackId = t, TrackNumber = 4 },
            new AlbumSongLink { AlbumId = Guid.Empty, TrackId = t },
        });

        var link = Assert.Single(links);
        Assert.Equal(4, link.TrackNumber);
        Assert.Empty(AlbumLinks.WithoutSong(links, a, t));
    }

    [Fact]
    public void RemapSongs_FollowsARenamedAlbum()
    {
        var song = Song("Flex Musix", 1, "Blonde");
        var source = AlbumOf(song);
        var own = Song("Hits", 1, "First");
        var oldAlbum = AlbumOf(own);
        var links = new[] { Link(oldAlbum, song, number: 2) };

        own.Album = "Hits (Renamed)";
        own.AlbumId = Track.ComputeAlbumId(own.AlbumArtist, own.Album);
        var newAlbum = AlbumOf(own);

        var remapped = AlbumLinks.RemapSongs(links, Index(source, oldAlbum),
            new Dictionary<Guid, Track> { [song.Id] = song, [own.Id] = own }, Index(source, newAlbum));

        var link = Assert.Single(remapped!);
        Assert.Equal(newAlbum.Id, link.AlbumId);
        Assert.Equal(2, link.TrackNumber);
        Assert.Null(AlbumLinks.RemapSongs(links, Index(source, oldAlbum), new Dictionary<Guid, Track> { [song.Id] = song, [own.Id] = own }, Index(source, oldAlbum)));
    }
}
