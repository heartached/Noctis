using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep: dates on the Statistics page and in the Wrap in the UI language's own
/// words and order, as the album page's release date already is (owner 11-30: "May 14, 2026"
/// showed in English in every language).
///
/// The Statistics page wrote its dates with the OS regional culture and a fixed English
/// pattern ("MMM d, yyyy"), so in German on an English Windows "Verlauf seit Dec 14, 2025"
/// and day headings "Monday, December 15" under "Heute" / "Gestern". The Wrap took the UI
/// language but the English order ("MMM d"): "Aufgezeichnet seit Dez. 14" for "14. Dez.".
/// </summary>
[Collection("Localization")]
public class StatisticsDatesInUiLanguage1219Tests : IDisposable
{
    private readonly CultureInfo _osCulture = CultureInfo.CurrentCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"stats_dates_{Guid.NewGuid():N}");

    public StatisticsDatesInUiLanguage1219Tests()
    {
        Directory.CreateDirectory(_dir);
        // An English Windows (the regional format), whatever machine runs the test.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        CultureInfo.CurrentCulture = _osCulture;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly Track Song = new()
    {
        Title = "Song", Artist = "Artist", Album = "Album", AlbumArtist = "Artist",
        Duration = TimeSpan.FromMinutes(3), FilePath = "A:/a.flac",
    };

    private static PlayHistoryEvent Play(DateTime local) => new()
    {
        Id = Guid.NewGuid(), TrackId = Song.Id, Title = Song.Title, Artist = Song.Artist, PlayedAtUtc = local.ToUniversalTime(),
    };

    // Before the fix: "Verlauf seit Dec 14, 2025 · ..." and "Monday, December 15"-style headings.
    [AvaloniaFact]
    public void StatisticsPage_DatesFollowTheUiLanguage()
    {
        Loc.Instance.SetCulture("de");
        var de = Loc.Instance.Culture;
        var now = DateTime.Now;
        var first = new DateTime(now.Year - 1, 12, 14, 12, 0, 0);
        var older = now.Date.AddDays(-3).AddHours(12); // a day heading with a weekday name
        if (older.Year != now.Year) return; // Jan 1-3: that heading carries the year instead
        var library = new FakeLibraryService();
        library.TrackList.Add(Song);
        var vm = new StatisticsViewModel(library, new StatisticsNumbersTests.History(new[] { Play(first), Play(older) }));

        vm.Period = ListeningPeriod.AllTime;
        StatisticsNumbersTests.Refresh(vm);

        var date = LocalDateFormat.Date(first, de, shortMonth: true); // "14. Dez. 2025"
        Assert.Contains(date, vm.LogCoverageText);
        Assert.Contains(date, vm.PeriodCaption);
        var heading = vm.HistoryFeed.OfType<StatsDayHeader>()
            .Single(h => h.PlayIds.Count == 1 && h.Text != Loc.T("Stats.Today") && h.Text != Loc.T("Stats.Yesterday") && !h.Text.Contains(first.Year.ToString()));
        Assert.StartsWith(older.ToString("dddd", de), heading.Text); // "Mittwoch, ..."
        Assert.Contains(older.ToString(de.DateTimeFormat.MonthDayPattern, de), heading.Text);
    }

    // Before the fix: "Aufgezeichnet seit Dez. 14" (English order).
    [AvaloniaFact]
    public void Wrap_MonthAndDayInTheLanguagesOrder()
    {
        Loc.Instance.SetCulture("de");
        var de = Loc.Instance.Culture;
        var today = new DateTime(2026, 12, 18);
        var events = new List<PlayHistoryEvent>
        {
            Play(new DateTime(2026, 12, 14, 12, 0, 0)), Play(new DateTime(2026, 12, 15, 12, 0, 0)), Play(new DateTime(2026, 12, 16, 12, 0, 0)),
        };
        var library = new FakeLibraryService();
        library.TrackList.Add(Song);
        var vm = new WrapViewModel(new StatisticsNumbersTests.History(events), library,
            new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")), _ => null, today);
        var sw = Stopwatch.StartNew();
        while (!(vm.Loading.IsCompleted && !vm.IsLoading) && sw.ElapsedMilliseconds < 5000)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();

        string MonthDay(DateTime d) => d.ToString(de.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), de);
        Assert.Contains(MonthDay(new DateTime(2026, 12, 14)), vm.CoverageText); // "14. Dez."
        Assert.Equal($"{MonthDay(new DateTime(2026, 12, 14))} – {MonthDay(new DateTime(2026, 12, 16))}", vm.LongestStreakRangeText);
        Assert.Equal(MonthDay(new DateTime(2026, 12, 14)), vm.MostActiveDayText);
        vm.Dispose();
    }
}
