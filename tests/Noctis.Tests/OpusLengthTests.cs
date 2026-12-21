using System;
using System.IO;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A 15.0 s Opus file showed 0:14. The fixture (ffmpeg libopus, 15 s, pre-skip 312) ends on
/// granule 720312: (720312 - 312) / 48000 = 15.000 s, ffprobe 15.0065 s. TagLib takes the
/// pre-skip off a second time, so it read 14.9935 s, and the m:ss formatter (which
/// truncates, for every format) showed 0:14. The reader now takes the length from the last
/// page's granule less the pre-skip.
/// </summary>
public class OpusLengthTests
{
    private static string Fixture() =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "Opus", "fifteen-seconds.opus");

    [Fact]
    public void AFifteenSecondOpusFile_Reads15Seconds_AndShows0_15()
    {
        var info = new MetadataService().ReadFileInfo(Fixture());
        Assert.NotNull(info);
        Assert.Equal(TimeSpan.FromSeconds(15), info!.Duration);

        var track = new MetadataService().ReadTrackMetadata(Fixture());
        Assert.NotNull(track);
        Assert.InRange(track!.Duration.TotalSeconds, 14.99, 15.01);
        Assert.Equal("0:15", track.DurationFormatted);
    }

    [Fact]
    public void OpusLength_IsTheLastGranuleLessThePreSkip()
    {
        Assert.True(OggOpusLength.TryMeasure(Fixture(), out var length));
        Assert.Equal(TimeSpan.FromSeconds(15), length);
        // Not an Opus stream: no answer, the reader keeps TagLib's.
        var ogg = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "Silence", "silence.ogg");
        Assert.False(OggOpusLength.TryMeasure(ogg, out _));
    }
}
