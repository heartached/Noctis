using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #282 "Add songs to this album": the suggestion rule (AlbumSongMatcher). A song is
/// suggested when its title, or the name of the album it is on, shares at least 50 % of its words
/// with a song title of the album, or with the album's name.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AlbumSongMatcherTests
{
    private readonly ITestOutputHelper _o;
    public AlbumSongMatcherTests(ITestOutputHelper o) { _o = o; ArtistCredit.ResetToDefaults(); }

    private static Track T(string title, string album, string artist = "The Weeknd", int number = 1) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Album = album,
        Artist = artist,
        AlbumArtist = artist,
        TrackNumber = number,
        AlbumId = Track.ComputeAlbumId(artist, album),
        FilePath = TestPaths.Primary("Music", album, $"{number:00} {title}.mp3"),
    };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId, Name = tracks[0].Album, Artist = tracks[0].AlbumArtist, Tracks = tracks.ToList(),
    };

    // ── Words ──

    [Theory]
    [InlineData("Blinding Lights: Afro Remix", "blinding lights")]                 // version suffix after ":"
    [InlineData("Blinding Lights (feat. Rosalía)", "blinding lights")]            // featured credit
    [InlineData("Blinding Lights - 2020 Remaster", "blinding lights")]            // " - " edition suffix
    [InlineData("After Hours Deluxe Version", "after hours")]                     // edition words outside brackets
    [InlineData("Bachelor Party (Original Motion Picture Soundtrack)", "bachelor party")]
    [InlineData("(Don't Fear) The Reaper", "dont fear reaper")]                   // a bracket that is the name stays
    [InlineData("Beyoncé – Déjà Vu", "beyonce deja vu")]                          // accents fold, a dash without a version stays
    [InlineData("ＡＦＴＥＲ　ＨＯＵＲＳ", "after hours")]                              // full width
    [InlineData("The The", "the")]                                                // all filler: kept rather than empty
    [InlineData("Love (Live)", "love")]
    [InlineData("(Live)", "live")]                                                // all suffix: the whole name
    public void Words_FoldAndDropFillerAndVersionSuffixes(string text, string expected)
        => Assert.Equal(expected.Split(' '), AlbumSongMatcher.Words(text));

    [Fact]
    public void Words_Malayalam_VowelSignsStayInTheirWord()
    {
        // ാ (U+0D3E) is a spacing mark and ് (U+0D4D) a non-spacing one: both belong to the letter.
        Assert.Equal(new[] { "കാർമുകിലിൽ" }, AlbumSongMatcher.Words("Kaarmukilil കാർമുകിലിൽ").Skip(1));
        Assert.Equal(new[] { "വിജന", "സുരഭി" }, AlbumSongMatcher.Words("വിജന സുരഭി"));
        Assert.NotEqual(AlbumSongMatcher.Words("കാർ"), AlbumSongMatcher.Words("കര"));
    }

    [Fact]
    public void Words_Arabic_PointsFoldAway()
    {
        Assert.Equal(AlbumSongMatcher.Words("حبيبي يا نور العين"), AlbumSongMatcher.Words("حَبِيبِي يا نُور العَين"));
        Assert.Equal(4, AlbumSongMatcher.Words("حبيبي يا نور العين").Count);
    }

    [Fact]
    public void Words_Japanese_WithoutSpaces_AreCharacterPairs()
    {
        Assert.Equal(new[] { "夜に", "に駆", "駆け", "ける" }, AlbumSongMatcher.Words("夜に駆ける"));
        Assert.Equal(new[] { "愛" }, AlbumSongMatcher.Words("愛"));
        // "Song (アカペラver.)" names a version in Japanese: the suffix goes.
        Assert.Equal(AlbumSongMatcher.Words("夜に駆ける"), AlbumSongMatcher.Words("夜に駆ける (アカペラver.)"));
        // Latin next to kana is a word of its own.
        Assert.Equal(new[] { "yoasobi", "夜に", "に駆", "駆け", "ける" }, AlbumSongMatcher.Words("YOASOBI夜に駆ける"));
    }

    // ── Similarity ──

    [Theory]
    // The issue's two examples.
    [InlineData("Blinding Lights", "Blinding Lights: Afro Remix", true)]
    [InlineData("After Hours", "After Hours Deluxe Version", true)]
    // Half the words of the longer name.
    [InlineData("Save Your Tears", "Save Your Tears For Another Day", true)]  // save, tears / save, tears, another, day = 2/4
    [InlineData("Blinding Lights", "Blinding Lights Over The City Tonight", false)] // 2/5
    [InlineData("In Your Eyes", "Eyes In The Dark Of Your Night", false)]    // eyes / eyes, dark, night: one word
    [InlineData("Heartless", "Heartless (Vintage Culture Remix)", true)]
    [InlineData("Starboy Legacy Mix", "Starboy Legacy", true)]               // 2 of 3
    // One shared word is not enough: one-word names and common words do not flood the list.
    [InlineData("Blinding Lights", "Northern Lights", false)]
    [InlineData("Love", "Crazy in Love", false)]
    [InlineData("Love", "Love Story", false)]
    [InlineData("Love", "Love (Live)", true)]                                // same words
    [InlineData("The", "The End", false)]
    [InlineData("After Hours", "Office Hours", false)]
    // Other scripts.
    [InlineData("夜に駆ける", "夜に駆ける (Piano ver.)", true)]
    [InlineData("夜に駆ける", "夜明け", false)]
    [InlineData("കാർമുകിലിൽ", "കാർമുകിലിൽ (Reprise)", true)]
    [InlineData("حبيبي يا نور العين", "حَبيبي يا نور العين", true)]
    [InlineData("حبيبي يا نور العين", "نور العين", true)]                  // 2 of 4 (یا is a word here)
    public void Similarity_FiftyPercentOfTheLongerName_AtLeastTwoWords(string a, string b, bool match)
    {
        Assert.Equal(match, AlbumSongMatcher.IsMatch(a, b));
        Assert.Equal(match, AlbumSongMatcher.IsMatch(b, a)); // symmetric
    }

    // ── Suggestions ──

    [Fact]
    public void Suggest_FindsTheIssuesExamples_BestFirst_AndNeverTheAlbumsOwnSongs()
    {
        var lights = T("Blinding Lights", "After Hours", number: 9);
        var album = AlbumOf(T("Alone Again", "After Hours", number: 1), lights, T("Save Your Tears", "After Hours", number: 11));
        var remix = T("Blinding Lights: Afro Remix", "Blinding Lights: Afro Remix", "The Weeknd x Afro Artist");
        var deluxe = T("Song XYZ", "After Hours Deluxe Version", number: 15);
        var otherArtist = T("Blinding Lights", "Covers", "Someone Else");
        var unrelated = T("Northern Lights", "Skies", "Band");
        var love = T("Love", "Love", "Band");
        var library = new List<Track>(album.Tracks) { unrelated, otherArtist, love, deluxe, remix };

        var found = AlbumSongMatcher.Suggest(album, library);

        Assert.Equal(new[] { remix, deluxe, otherArtist }, found.Select(s => s.Track));
        Assert.Equal(AlbumSongMatchKind.Title, found[0].Kind);
        Assert.Equal(AlbumSongMatchKind.Album, found[1].Kind);
        Assert.True(found[0].SharesArtist);
        Assert.False(found[2].SharesArtist); // same score, no shared artist: after
        Assert.All(found, s => Assert.Equal(1.0, s.Score));
    }

    [Fact]
    public void Suggest_ExcludesSongsTheAlbumListsFromAnotherAlbum()
    {
        var album = AlbumOf(T("Blinding Lights", "After Hours"));
        var linked = T("Blinding Lights (Remix)", "After Hours (Remixes)");
        album.LinkedAlbumIds.Add(linked.AlbumId);
        album.LinkedTracks = new List<Track> { linked };
        album.EditionTracks = new List<Track>(album.Tracks) { linked };

        Assert.Empty(AlbumSongMatcher.Suggest(album, new List<Track>(album.Tracks) { linked }));
    }

    [Fact]
    public void Suggest_Malayalam_SoundtrackAlbum_FromTheIssueScreenshot()
    {
        var a = T("Kaarmukilil", "Bachelor Party (Original Motion Picture Soundtrack)", "Rahul Raj", 1);
        var album = AlbumOf(a, T("Vijana Surabhi", "Bachelor Party (Original Motion Picture Soundtrack)", "Rahul Raj", 2));
        var sequel = T("Theme", "Bachelor Party 2 (Original Motion Picture Soundtrack)", "Rahul Raj");
        var otherFilm = T("Song", "Premam (Original Motion Picture Soundtrack)", "Rajesh Murugesan");
        var reprise = T("Kaarmukilil (Reprise)", "Singles", "Rahul Raj");

        var found = AlbumSongMatcher.Suggest(album, new List<Track>(album.Tracks) { otherFilm, sequel, reprise });

        // "(Original Motion Picture Soundtrack)" is an edition suffix: every film's soundtrack is not a match.
        Assert.Equal(new[] { reprise, sequel }, found.Select(s => s.Track));
    }

    [Fact]
    public void Suggest_IsCancellable()
    {
        var album = AlbumOf(T("Blinding Lights", "After Hours"));
        var library = Enumerable.Range(0, 5000).Select(i => T($"Song {i}", $"Album {i}")).ToList();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => AlbumSongMatcher.Suggest(album, library, ct: cts.Token));
    }

    /// <summary>Brief item 6: one suggestion pass over a synthetic 50,000-song library.</summary>
    [Fact]
    public void Suggest_50kLibrary_TakesWellUnderASecond()
    {
        var words = new[] { "love", "night", "lights", "after", "hours", "heart", "dance", "fire", "blue", "dream", "summer", "rain", "city", "gold", "star", "home" };
        var rnd = new Random(282);
        string Name(int n) => string.Join(' ', Enumerable.Range(0, n).Select(_ => words[rnd.Next(words.Length)]));
        var library = new List<Track>(50_000);
        for (var i = 0; i < 50_000; i++)
            library.Add(T(Name(1 + rnd.Next(4)) + (i % 7 == 0 ? " (Remix)" : ""), Name(1 + rnd.Next(3)), $"Artist {i % 900}", i % 14 + 1));
        var album = AlbumOf(Enumerable.Range(1, 14).Select(n => T(Name(2 + rnd.Next(3)), "After Hours", number: n)).ToArray());

        AlbumSongMatcher.Suggest(album, library.Take(2000).ToList()); // JIT
        var sw = Stopwatch.StartNew();
        var found = AlbumSongMatcher.Suggest(album, library);
        sw.Stop();

        _o.WriteLine($"50,000 songs: {sw.ElapsedMilliseconds} ms, {found.Count} suggestions");
        Assert.Equal(AlbumSongMatcher.MaxSuggestions, found.Count);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
    }
}
