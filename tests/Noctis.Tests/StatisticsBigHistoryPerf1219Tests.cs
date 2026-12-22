using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep: how long the Statistics page, the Settings › Statistics tab and the Wrap
/// take on a big history (200,000 plays, 10,000 songs). A probe: it runs only with
/// NOCTIS_STATS_PERF=1 and writes its times to NOCTIS_STATS_PERF_LOG (or the test output).
/// </summary>
public class StatisticsBigHistoryPerf1219Tests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("NOCTIS_STATS_PERF") == "1";

    internal static (List<Track> Tracks, List<Album> Albums, List<Artist> Artists, List<PlayHistoryEvent> Events) BigHistory(
        int plays = 200_000, int songs = 10_000, DateTime? nowLocal = null)
    {
        var rng = new Random(1219);
        var now = nowLocal ?? DateTime.Now;
        var artists = Enumerable.Range(0, 1_000).Select(i => new Artist { Id = Guid.NewGuid(), Name = $"Artist {i}" }).ToList();
        var albums = Enumerable.Range(0, 800).Select(i => new Album { Id = Guid.NewGuid(), Name = $"Album {i}", Artist = artists[i % artists.Count].Name }).ToList();
        var tracks = Enumerable.Range(0, songs).Select(i =>
        {
            var album = albums[i % albums.Count];
            return new Track
            {
                Title = $"Song {i}",
                Artist = i % 7 == 0 ? $"{album.Artist} feat. Artist {(i * 13) % 1_000}" : album.Artist,
                AlbumArtist = album.Artist,
                Album = album.Name,
                AlbumId = album.Id,
                Genre = (i % 5) switch { 0 => "Rock", 1 => "Pop; Dance", 2 => "Hip-Hop", 3 => "Jazz", _ => "" },
                Duration = TimeSpan.FromSeconds(150 + i % 150),
                FilePath = $"C:/Music/{i}.flac",
                IsFavorite = i % 50 == 0,
            };
        }).ToList();

        // ~44 plays a day back from now; a few bursts (short plays), 10% from a phone, 15% under
        // an old id (a re-added folder: resolved by title + artist).
        var events = new List<PlayHistoryEvent>(plays);
        var at = now.ToUniversalTime().AddMinutes(-(double)plays * 33);
        for (var i = 0; i < plays; i++)
        {
            var t = tracks[(int)Math.Min(songs - 1, Math.Abs(rng.NextDouble() * rng.NextDouble()) * songs)];
            events.Add(new PlayHistoryEvent
            {
                Id = Guid.NewGuid(),
                TrackId = rng.Next(100) < 15 ? Guid.NewGuid() : t.Id,
                Title = t.Title,
                Artist = t.Artist,
                PlayedAtUtc = at,
                Skipped = rng.Next(100) < 8,
                Device = rng.Next(100) < 10 ? "phone-1" : null,
            });
            at = at.AddSeconds(rng.Next(100) < 5 ? rng.Next(1, 20) : rng.Next(120, 3_840));
        }
        return (tracks, albums, artists, events);
    }

    /// <summary>The fastest of five runs after a warm-up, each from a collected heap: the machine
    /// is shared with other builds, so the minimum is the steadiest figure.</summary>
    private static string Median(Action run, int times = 7)
    {
        run(); // warm-up (JIT, first-touch)
        var best = double.MaxValue;
        long allocated = 0;
        for (var i = 0; i < times; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            run();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        return $"{best:F0} ms, {allocated / 1048576.0:F1} MB allocated";
    }

    [Fact]
    public void Probe_BigHistoryTimes()
    {
        if (!Enabled) return;
        var now = DateTime.Now;
        var (tracks, albums, artists, events) = BigHistory(nowLocal: now);
        var byId = tracks.ToDictionary(t => t.Id);
        var lines = new List<string> { $"{events.Count:N0} plays, {tracks.Count:N0} songs" };

        foreach (var period in new[] { ListeningPeriod.Last7Days, ListeningPeriod.Last30Days, ListeningPeriod.ThisYear, ListeningPeriod.AllTime })
            lines.Add($"Statistics page Compute {period}: {Median(() => StatisticsViewModel.Compute(tracks, albums, artists, events, period, now, null))}");
        foreach (var period in new[] { ListeningPeriod.Last7Days, ListeningPeriod.AllTime })
            lines.Add($"  report Build alone {period}: {Median(() => ListeningReportBuilder.Build(events, new PlayEventResolver(tracks), period, now))}");
        lines.Add($"  resolver alone: {Median(() => { var r = new PlayEventResolver(tracks); foreach (var e in events) r.Resolve(e); })}");
        lines.Add($"  primary artist per play alone: {Median(() => { foreach (var e in events) Track.GetPrimaryArtist(e.Artist); })}");
        lines.Add($"  song key string per play alone: {Median(() => { foreach (var e in events) e.TrackId.ToString("N"); })}");
        lines.Add($"  ToLocalTime alone: {Median(() => { long s = 0; foreach (var e in events) s += e.PlayedAtUtc.ToLocalTime().Ticks; })}");
        foreach (var period in new[] { ListeningPeriod.Last7Days, ListeningPeriod.AllTime })
            lines.Add($"Settings tab B (12-20) ComputeForSettingsTab {period}: {Median(() => StatisticsViewModel.ComputeForSettingsTab(tracks, albums, artists, events, period, now, null))}");
        lines.Add($"Settings tab report (AllTime build, no play list): {Median(() => ListeningReportBuilder.Build(events, new PlayEventResolver(tracks), ListeningPeriod.AllTime, now, withRecent: false))}");
        lines.Add($"Settings tab report as it was (AllTime build with the play list): {Median(() => ListeningReportBuilder.Build(events, new PlayEventResolver(tracks), ListeningPeriod.AllTime, now))}");
        lines.Add($"  genres split 200,000 times alone: {Median(() => { foreach (var t in tracks) for (var k = 0; k < 20; k++) Track.SplitGenres(t.Genre); })}");
        lines.Add($"Wrap year: {Median(() => WrapStatsBuilder.Build(events, byId, WrapPeriod.Containing(WrapPeriodKind.Year, now, DayOfWeek.Sunday), now))}");
        lines.Add($"Wrap month: {Median(() => WrapStatsBuilder.Build(events, byId, WrapPeriod.Containing(WrapPeriodKind.Month, now, DayOfWeek.Sunday), now))}");
        lines.Add($"Wrap all time: {Median(() => WrapStatsBuilder.Build(events, byId, WrapPeriod.AllTime, now))}");
        lines.Add($"Wrap periods with plays: {Median(() => WrapPeriodIndex.PeriodsWithPlays(events, DayOfWeek.Sunday))}");
        lines.Add($"Wrap days of the log: {Median(() => WrapStatsBuilder.DaysOf(events, byId))}");

        var text = string.Join(Environment.NewLine, lines);
        var log = Environment.GetEnvironmentVariable("NOCTIS_STATS_PERF_LOG");
        if (log != null) File.AppendAllText(log, text + Environment.NewLine + Environment.NewLine);
        Assert.NotEmpty(text);
    }
}
