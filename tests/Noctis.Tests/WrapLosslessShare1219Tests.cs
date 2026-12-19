using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep: the Wrap's Lossless and Hi-Res tiles rounded the share to a whole
/// percent, so 249 FLAC plays and one MP3 read "Lossless 100%", and one hi-res play in 250 read
/// "Hi-Res 0%": the same lie the Statistics page's "MP3 0%" was (owner 10-09). A sliver now reads
/// "&lt;1%", all but a sliver "99%".
/// </summary>
public class WrapLosslessShare1219Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wrap_share_{Guid.NewGuid():N}");

    public WrapLosslessShare1219Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // Before the fix: Lossless "100%", Hi-Res "0%".
    [AvaloniaFact]
    public void ASliverOfPlays_IsNeverRoundedAway()
    {
        var flac = new Track { Title = "A", Artist = "X", Album = "Y", FilePath = "C:/m/a.flac", Codec = "Flac Audio", Duration = TimeSpan.FromMinutes(3), SampleRate = 44100, BitsPerSample = 16 };
        var hiRes = new Track { Title = "B", Artist = "X", Album = "Y", FilePath = "C:/m/b.flac", Codec = "Flac Audio", Duration = TimeSpan.FromMinutes(3), SampleRate = 96000, BitsPerSample = 24 };
        var mp3 = new Track { Title = "C", Artist = "X", Album = "Y", FilePath = "C:/m/c.mp3", Codec = "MPEG Version 1 Audio, Layer 3", Duration = TimeSpan.FromMinutes(3) };
        var library = new FakeLibraryService();
        library.TrackList.AddRange(new[] { flac, hiRes, mp3 });

        var today = new DateTime(2026, 12, 18);
        var at = new DateTime(2026, 12, 1, 8, 0, 0);
        var events = new List<PlayHistoryEvent>();
        void Log(Track t)
        {
            events.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = at.ToUniversalTime() });
            at = at.AddMinutes(5);
        }
        for (var i = 0; i < 248; i++) Log(flac);
        Log(hiRes);
        Log(mp3);

        var vm = new WrapViewModel(new StatisticsNumbersTests.History(events), library,
            new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")), _ => null, today);
        var sw = Stopwatch.StartNew();
        while (!(vm.Loading.IsCompleted && !vm.IsLoading) && sw.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(250, vm.Stats.TotalPlays);
        Assert.Equal(99.6, vm.Stats.LosslessPercent, 3);
        Assert.Equal("99%", vm.LosslessText);
        Assert.Equal("<1%", vm.HiResText);
        vm.Dispose();
    }

    [Fact]
    public void Share_KeepsWholeAndNothingForTheRealThing()
    {
        Assert.Equal("0%", WrapStatsBuilder.FormatShare(0));
        Assert.Equal("100%", WrapStatsBuilder.FormatShare(100));
        Assert.Equal("51%", WrapStatsBuilder.FormatShare(50.6));
        Assert.Equal("<1%", WrapStatsBuilder.FormatShare(0.2));
        Assert.Equal("99%", WrapStatsBuilder.FormatShare(99.9));
    }
}
