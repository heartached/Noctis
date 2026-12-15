using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 version pairing edge cases (follow-up of GitHub #288):
/// <list type="bullet">
/// <item>(a) MatchText.Fold dropped the kana voicing marks with the accents: パ (ha + handakuten)
/// and バ (ha + dakuten) folded to ハ, so "ハート" (heart) and "パート" (part) had one key and two
/// such songs by one artist paired as versions.</item>
/// <item>(b) A katakana word made of an unknown word glued to a version word ("ウルトラリミックス")
/// was not read as a version.</item>
/// <item>(c) "Song-伴奏" (a trailing dash with no space and no closing dash) stays unread on purpose:
/// a hyphen inside a title ("Anti-Hero") is not a version suffix.</item>
/// </list>
/// </summary>
public class SongVersionsKana1213Tests
{
    private static Track T(string title, string artist = "アーティスト") => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Artist = artist,
        AlbumArtist = artist,
        Album = "Album",
        FilePath = $"C:/m/{Guid.NewGuid():N}.flac",
        Duration = TimeSpan.FromMinutes(4),
    };

    // ── (a) voicing marks ──

    [Theory]
    [InlineData("ハート", "パート")]
    [InlineData("ハート", "バート")]
    [InlineData("かき", "かぎ")]
    [InlineData("ヒカリ", "ビカリ")]
    public void Fold_KeepsTheKanaVoicingMarks(string a, string b)
        => Assert.NotEqual(MatchText.Fold(a), MatchText.Fold(b));

    [Fact]
    public void Fold_AVoicedKana_IsTheSameWrittenWhole_OrAsAKanaAndItsMark()
        => Assert.Equal(MatchText.Fold("パート"), MatchText.Fold("ハ\u309Aート"));

    [Fact]
    public void Fold_StillDropsLatinAccents()
        => Assert.Equal("beyonce", MatchText.Fold("Beyoncé"));

    [Fact]
    public void HeartAndPart_AreNotVersionsOfOneSong()
    {
        var heart = T("ハート");
        var part = T("パート (Live)");
        Assert.False(SongVersions.AreVersions(heart, part));
        Assert.Empty(SongVersions.FindOtherVersions(heart, new[] { heart, part }));
    }

    [Fact]
    public void AVoicedTitle_StillFindsItsOwnVersions()
    {
        // The cheap prefilter compares with the search key (which drops the marks): it must
        // still let a voiced title's versions through.
        var plain = T("パート");
        var live = T("パート (Live)");
        var acapella = T("ガラス (アカペラver.)");
        var glass = T("ガラス");
        Assert.Contains(live, SongVersions.FindOtherVersions(plain, new[] { plain, live }));
        Assert.Contains(acapella, SongVersions.FindOtherVersions(glass, new[] { glass, acapella }));
    }

    // ── (b) an unknown word glued to a version word ──

    [Theory]
    [InlineData("ハート (ウルトラリミックス)", "remix")]
    [InlineData("ハート (ハイパーリミックス)", "remix")]
    [InlineData("ハート (ピアノカラオケ)", "karaoke")]
    [InlineData("ハート (ストリングスアカペラ)", "acapella")]
    [InlineData("ハート (ドラマアコースティック)", "acoustic")]
    [InlineData("ハート (フルインストゥルメンタル)", "instrumental")]
    public void AnUnknownWord_GluedToAVersionWord_ReadsAsThatVersion(string title, string marker)
    {
        Assert.Contains(marker, MatchText.AnalyzeTitle(title).Markers);
        Assert.True(SongVersions.AreVersions(T("ハート"), T(title)));
    }

    [Theory]
    [InlineData("ハート (ドライブ)")]          // drive, not live
    [InlineData("ハート (アライブ)")]          // alive
    [InlineData("ハート (インストール)")]      // install
    [InlineData("ハート (サンライズ)")]
    public void WordsThatOnlyEndLikeAShortMarker_StayPartOfTheTitle(string title)
    {
        Assert.Empty(MatchText.AnalyzeTitle(title).Markers);
        Assert.False(SongVersions.AreVersions(T("ハート"), T(title)));
    }

    // ── (c) left as it is ──

    [Fact]
    public void AnUnclosedTrailingDash_WithNoSpace_IsNotReadAsAVersion()
    {
        Assert.Empty(MatchText.AnalyzeTitle("Song-伴奏").Markers);
        Assert.False(SongVersions.AreVersions(T("Song"), T("Song-伴奏")));
        // The spaced and wrapped forms are read.
        Assert.Contains("instrumental", MatchText.AnalyzeTitle("Song - 伴奏").Markers);
        Assert.Contains("instrumental", MatchText.AnalyzeTitle("Song-伴奏-").Markers);
    }
}
