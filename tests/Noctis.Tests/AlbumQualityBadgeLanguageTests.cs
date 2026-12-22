using System.Globalization;
using System.Resources;
using Noctis.Localization;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-06 audit (GitHub #281 neighbour): the album header's quality badge ("Lossless", "Hi-Res
/// Lossless", "Mixed") and its tooltip lines were English in every language: Core's Album and
/// Track wrote fixed English words. They read through the app's strings now
/// (<see cref="Track.SetQualityText"/>, as the album lengths do). Static like the album formats,
/// so this runs in the album-caption collection.
/// </summary>
[Collection("Album card song count")]
public class AlbumQualityBadgeLanguageTests
{
    private static readonly ResourceManager Strings = new("Noctis.Localization.Strings", typeof(Loc).Assembly);

    private static Func<string, object[], string> In(string culture)
    {
        var c = CultureInfo.GetCultureInfo(culture);
        return (key, args) => string.Format(c, Strings.GetString(key, c)!, args);
    }

    private static Track Flac(int rate = 44100) => new() { FilePath = "C:/m/a.flac", Codec = "Flac Audio", SampleRate = rate, BitsPerSample = 24 };
    private static Track Mp3() => new() { FilePath = "C:/m/b.mp3", Codec = "MPEG Version 1 Audio, Layer 3", Bitrate = 320 };

    [Theory]
    [InlineData("de", "Verlustfrei", "Hi-Res verlustfrei", "Gemischt")]
    [InlineData("fr", "Sans perte", "Hi-Res sans perte", "Mixte")]
    [InlineData("ja", "ロスレス", "ハイレゾロスレス", "混在")]
    [InlineData("fa", "بدون افت کیفیت", "Hi-Res بدون افت کیفیت", "ترکیبی")]
    [InlineData("nl", "Lossless", "Hi-Res Lossless", "Gemengd")]
    public void Badge_AndTooltip_ReadInTheAppLanguage(string culture, string lossless, string hiRes, string mixed)
    {
        try
        {
            Track.SetQualityText(In(culture));
            var lossless44 = new Album { Tracks = { Flac() } };
            var hiRes96 = new Album { Tracks = { Flac(96000) } };
            var mixedAlbum = new Album { Tracks = { Flac(), Flac(), Mp3() } };
            Assert.Equal(lossless, lossless44.AudioQualityBadge);
            Assert.Equal(hiRes, hiRes96.AudioQualityBadge);
            Assert.Equal(mixed, mixedAlbum.AudioQualityBadge);
            Assert.Equal(Strings.GetString("Statistics.LosslessMeaning", CultureInfo.GetCultureInfo(culture)), lossless44.AudioQualityDescription);
            Assert.Equal(Strings.GetString("Statistics.MixedMeaning", CultureInfo.GetCultureInfo(culture)), mixedAlbum.AudioQualityDescription);
            Assert.Contains("2", mixedAlbum.AudioQualityDetailedInfo);
            Assert.Contains("MP3", mixedAlbum.AudioQualityDetailedInfo);
            if (!lossless.Equals("Lossless", StringComparison.OrdinalIgnoreCase)) // Dutch says "lossless" too
                Assert.DoesNotContain("lossless", mixedAlbum.AudioQualityDetailedInfo);
            // A lossy codec name is a name: the same in every language.
            Assert.Equal("MP3", new Album { Tracks = { Mp3() } }.AudioQualityBadge);
        }
        finally { Track.SetQualityText(null); }
    }

    [Fact]
    public void English_ByDefault_AsBefore()
    {
        Track.SetQualityText(null);
        Assert.Equal("Lossless", new Album { Tracks = { Flac() } }.AudioQualityBadge);
        Assert.Equal("Hi-Res Lossless", Flac(96000).AudioQualityBadge);
        var mixed = new Album { Tracks = { Flac(), Mp3() } };
        Assert.Equal(Album.MixedQualityBadge, mixed.AudioQualityBadge);
        Assert.Equal(Album.MixedQualityDescription, mixed.AudioQualityDescription);
        Assert.Equal("1 lossless · 1 lossy (MP3)", mixed.AudioQualityDetailedInfo);
        Assert.Equal(Track.LosslessDescription, Flac().AudioQualityDescription);
        Assert.Equal(Track.LossyDescription, Mp3().AudioQualityDescription);
    }

    /// <summary>A language switch re-raises the badge with the album's other captions.</summary>
    [Fact]
    public void LanguageSwitch_ReRaisesTheBadge()
    {
        var album = new Album { Tracks = { Flac() } };
        var raised = new List<string?>();
        album.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        album.NotifyCaptionChanged();
        Assert.Contains(nameof(Album.AudioQualityBadge), raised);
        Assert.Contains(nameof(Album.AudioQualityDescription), raised);
        Assert.Contains(nameof(Album.AudioQualityDetailedInfo), raised);
    }
}
