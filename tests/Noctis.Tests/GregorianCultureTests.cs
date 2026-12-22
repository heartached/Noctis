using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Avalonia.Headless.XUnit;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #271 (Persian UI): .NET formats "fa" on the Persian calendar, so with the UI in Persian
/// an album tagged 2012 read "آذر 24, 1391" while its year tag read 2012, and a date typed
/// "2012/12/14" parsed as the year 2634. The app formats on the Gregorian calendar in every
/// language, with the language's own month names; Thai and "ar-SA" (Buddhist, Umm al-Qura) too.
/// </summary>
[Collection("Localization")] // Loc.Instance is process-wide
public class GregorianCultureTests
{
    private static readonly DateTime Dec14 = new(2012, 12, 14, 15, 4, 5);

    [Theory]
    [InlineData("fa", "دسامبر 14, 2012")]
    [InlineData("fa-IR", "دسامبر 14, 2012")]
    [InlineData("th", "ธันวาคม 14, 2012")]
    public void For_KeepsTheMonthNames_OnGregorianYears(string name, string expected)
    {
        var raw = CultureInfo.GetCultureInfo(name);
        Assert.IsNotType<GregorianCalendar>(raw.DateTimeFormat.Calendar); // the problem: .NET's default for the language
        var culture = GregorianCulture.For(raw);
        Assert.IsType<GregorianCalendar>(culture.DateTimeFormat.Calendar);
        Assert.Equal(name, culture.Name);
        Assert.True(culture.IsReadOnly);
        Assert.Equal(expected, Dec14.ToString("MMMM d, yyyy", culture));
        Assert.Equal("2012", Dec14.ToString("yyyy", culture));
        // The number formats are the language's own.
        Assert.Equal(raw.NumberFormat.NumberGroupSeparator, culture.NumberFormat.NumberGroupSeparator);
    }

    [Fact]
    public void For_SaudiArabic_CountsGregorianYears()
        => Assert.Equal("2012", Dec14.ToString("yyyy", GregorianCulture.For(CultureInfo.GetCultureInfo("ar-SA"))));

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("de")]
    [InlineData("ja")]
    [InlineData("nl")]
    public void For_LeavesAGregorianCultureAlone(string name)
    {
        var culture = CultureInfo.GetCultureInfo(name);
        Assert.Same(culture, GregorianCulture.For(culture));
    }

    /// <summary>The UI language's culture (what every date on screen is formatted with) is Gregorian.</summary>
    [AvaloniaFact]
    public void PersianUi_FormatsAndParsesGregorianDates()
    {
        try
        {
            Loc.Instance.SetCulture("fa");
            var culture = Loc.Instance.Culture;
            Assert.Equal("fa", culture.Name);
            Assert.IsType<GregorianCalendar>(culture.DateTimeFormat.Calendar);

            var album = new Album { Id = Guid.NewGuid(), Name = "A", Artist = "B", Year = 2026, Tracks = new List<Track>() };
            album.Tracks.Add(new Track { Id = Guid.NewGuid(), Title = "T", AlbumId = album.Id, ReleaseDate = "2026-05-14" });
            Assert.Equal("2026 مهٔ 14", album.FormatReleaseDate(culture, shortMonth: false));
            Assert.Equal("2026 مه", LocalDateFormat.YearMonth(new DateTime(2026, 5, 3), culture));
            Assert.Equal("2012/12/14", Dec14.ToString("d", culture));

            Assert.True(DateTime.TryParse("2012/12/14", culture, DateTimeStyles.None, out var parsed));
            Assert.Equal(2012, parsed.Year);

            // The OS-language path ("" = follow Windows) goes through the same conversion.
            Loc.Instance.SetCulture("en");
            Loc.Instance.SetCulture("fa-IR");
            Assert.IsType<GregorianCalendar>(Loc.Instance.Culture.DateTimeFormat.Calendar);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}

/// <summary>The process culture (the OS regional format): file name stamps and interpolated dates.</summary>
[Collection("Process culture")]
public class GregorianProcessCultureTests
{
    [Fact]
    public void ApplyToProcess_PutsAPersianRegionalFormatOnTheGregorianCalendar()
    {
        var before = CultureInfo.CurrentCulture;
        var beforeDefault = CultureInfo.DefaultThreadCurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");
            var date = new DateTime(2026, 5, 14, 10, 0, 0);
            Assert.Equal("14050224-100000", date.ToString("yyyyMMdd-HHmmss")); // the bug this guards against

            Assert.True(GregorianCulture.ApplyToProcess());
            Assert.Equal("20260514-100000", date.ToString("yyyyMMdd-HHmmss"));
            Assert.Equal("2026-05-14", $"{date:yyyy-MM-dd}");

            string? onNewThread = null;
            var thread = new Thread(() => onNewThread = date.ToString("yyyy"));
            thread.Start();
            thread.Join();
            Assert.Equal("2026", onNewThread);

            Assert.False(GregorianCulture.ApplyToProcess()); // already Gregorian: nothing to do
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = beforeDefault;
            CultureInfo.CurrentCulture = before;
        }
    }
}

[CollectionDefinition("Process culture", DisableParallelization = true)]
public class ProcessCultureCollection { }
