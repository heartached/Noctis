using System.Globalization;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Services;

/// <summary>
/// Every word a recap story shows, in the UI language at the moment it is prepared: made once per
/// story (with <see cref="RecapAssets"/>), never per frame. Counting numbers are formatted per
/// frame through <see cref="Number"/> / <see cref="PlaysText"/>.
/// </summary>
public sealed class RecapTexts
{
    public CultureInfo Culture { get; }
    public bool RightToLeft { get; }

    /// <summary>The feature's name (one key: the owner has not picked it yet).</summary>
    public string Name { get; }
    /// <summary>"Afterglow 2026": the label over every slide.</summary>
    public string Label { get; }
    public string PeriodShort { get; }

    public RecapTexts(RecapStory story, CultureInfo? culture = null)
    {
        Culture = culture ?? Loc.Instance.Culture;
        RightToLeft = Culture.TextInfo.IsRightToLeft;
        var c = Culture;
        var p = story.Period;
        Name = Loc.T("Recap.Name");
        PeriodShort = p.Label(c);
        Label = Loc.T("Recap.LabelFormat", Name, PeriodShort);

        // Opening
        if (p.IsAllTime)
        {
            HeadTop = Loc.T("Recap.Everything");
            HeadBottom = Loc.T("Recap.Since", LocalDateFormat.YearMonth(story.FirstDay, c));
        }
        else
        {
            HeadTop = Loc.T("Recap.Your", PeriodShort);
            HeadBottom = Loc.T(story.IsRunning ? "Recap.SoFar" : "Recap.StartToFinish");
        }
        Range = Loc.T("Recap.Range", LocalDateFormat.Date(story.FirstDay, c, shortMonth: false),
            LocalDateFormat.Date(story.LastDay, c, shortMonth: false));

        var s = story.Stats;
        // Time listened
        FirstSongLabel = p.IsAllTime ? Loc.T("Recap.FirstSongLog") : Loc.T("Recap.FirstSongOf", PeriodShort);
        FirstSongWhen = story.FirstSongAt is { } at ? $"{WrapPeriod.MonthDay(at, c)}, {at.ToString("t", c)}" : string.Empty;
        ListenedFor = Loc.T("Recap.ListenedFor");
        MinutesWord = Loc.Plural("Recap.MinutesWord", s.TotalMinutes);
        var chips = new List<string>();
        var hours = WholeHours(s.TotalMinutes);
        if (hours > 0) chips.Add(Loc.Plural("Recap.Hours", hours));
        if (s.DaysCovered > 0) chips.Add(Loc.T("Recap.DaysOf", s.ActiveDays.ToString("N0", c), s.DaysCovered.ToString("N0", c)));
        if (s.DaysCovered > 0) chips.Add(Loc.T("Recap.MinADay", Math.Round(s.AverageMinutesPerDay).ToString("N0", c)));
        MinuteChips = chips;

        // When
        var peak = story.PeakHour;
        PeakTitle = peak >= 0 ? Loc.T("Recap.MostAt", HourLabel(peak, c)) : string.Empty;
        PeakSub = Loc.T(peak switch
        {
            >= 5 and < 12 => "Recap.Morning",
            >= 12 and < 18 => "Recap.Afternoon",
            >= 18 => "Recap.Evening",
            _ => "Recap.Night",
        });
        PlaysByHour = Loc.T("Recap.PlaysByHour");
        HourTicks = new[] { HourLabel(0, c), HourLabel(6, c), HourLabel(12, c), HourLabel(18, c) };
        MostPlayedAt = peak >= 0 ? Loc.T("Recap.MostPlayedAt", HourLabel(peak, c)) : string.Empty;
        BusiestDayLabel = Loc.T("Recap.BusiestDay");
        BusiestDay = s.MostActiveDay is { } day
            ? $"{c.DateTimeFormat.GetAbbreviatedDayName(day.DayOfWeek)} {WrapPeriod.MonthDay(day, c)}"
            : string.Empty;
        BusiestMinutes = Loc.Plural("Recap.Minutes", s.MostActiveDayMinutes);
        BusiestPlays = Loc.Plural("Recap.Plays", s.MostActiveDayPlays);
        StreakLabel = Loc.T("Recap.LongestStreak");
        StreakDays = Loc.Plural("Recap.Days", s.LongestStreakDays);
        StreakRange = s.LongestStreakStart is { } st
            ? s.LongestStreakDays > 1
                ? $"{WrapPeriod.MonthDay(st, c)} – {WrapPeriod.MonthDay(st.AddDays(s.LongestStreakDays - 1), c)}"
                : WrapPeriod.MonthDay(st, c)
            : string.Empty;

        // Genres, artists
        SoundsTitle = Loc.T("Recap.SoundsTitle");
        SoundsSub = Loc.Plural("Recap.SoundsSub", story.Genres.Count);
        GenreShares = story.Genres.Select(g => WrapStatsBuilder.FormatShare(g.Share * 100)).ToList();
        CloseBehind = Loc.T("Recap.CloseBehind");
        ArtistsSub = Loc.Plural("Recap.ArtistsSub", Math.Max(0, Math.Min(story.Artists.Count, 5) - 1));
        TopArtistLabel = Loc.T("Recap.TopArtistLabel");
        if (story.Artists.Count > 0)
        {
            var a = story.Artists[0];
            // "about N hours": the nearest hour, from an hour and a half (never "about 1 hour" for 39 minutes).
            var aHours = a.Minutes >= 90 ? (long)Math.Round(a.Minutes / 60.0) : 0;
            TopArtistHours = aHours > 0 ? Loc.Plural("Recap.AboutHours", aHours) : string.Empty;
            var lines = new List<string>();
            if (a.FirstPlayed is { } since) lines.Add(Loc.T("Recap.WithYouSince", LocalDateFormat.Date(since, c, shortMonth: true)));
            if (a.TopSong is { } ts) lines.Add(Loc.T("Recap.MostPlayed", ts.Title));
            TopArtistLines = lines;
        }

        // Songs, album
        TopSongArtist = story.Songs.Count > 0 ? story.Songs[0].Artist : string.Empty;
        TopAlbumLabel = Loc.T("Recap.TopAlbumLabel");
        if (story.Album is { } al)
        {
            var albumChips = new List<string> { Loc.Plural("Recap.Plays", al.Plays) };
            var alHours = WholeHours(al.Minutes);
            if (alHours > 0) albumChips.Add(Loc.Plural("Recap.Hours", alHours));
            if (al.SongCount > 0 && al.SongsHeard > 0)
                albumChips.Add(al.SongsHeard >= al.SongCount
                    ? Loc.Plural("Recap.AllSongs", al.SongCount)
                    : Loc.Plural("Recap.SongsHeard", al.SongCount, al.SongsHeard.ToString("N0", c)));
            AlbumChips = albumChips;
            AlbumBest = al.TopSong is { } best ? Loc.T("Recap.MostPlayedFromIt", best.Title) : string.Empty;
        }

        // Discoveries
        NewArtistsWord = Loc.Plural("Recap.NewArtistsWord", story.NewArtists ?? 0);
        NewSongsLine = story.NewSongs is int ns ? Loc.Plural("Recap.NewSongs", ns) : string.Empty;
        NewArtistDates = story.NewArtistList
            .Select(a => a.FirstPlayed is { } d ? Loc.T("Recap.FirstPlayedOn", WrapPeriod.MonthDay(d, c)) : string.Empty)
            .ToList();

        // Sound quality
        LosslessLine = Loc.T("Recap.LosslessLine");
        HiResLine = Loc.T("Recap.HiResLine");
        LosslessFinal = WrapStatsBuilder.FormatShare(s.LosslessPercent);
        HiResFinal = WrapStatsBuilder.FormatShare(s.HiResPercent);
        Formats = story.Formats.Select(f => (f.Name.Length > 0 ? f.Name : Loc.T("Recap.Other"), WrapStatsBuilder.FormatShare(f.Percent))).ToList();
        MostPlayedHiRes = Loc.T("Recap.MostPlayedHiRes");
        HiResRow = story.HiRes is { } hr ? (hr.Quality.Length > 0 ? $"{hr.Album}, {hr.Quality}" : hr.Album) : string.Empty;

        // Compared with before
        if (!p.IsAllTime && s.Previous is { Minutes: > 0 } prev)
        {
            var prevLabel = WrapViewModel.PreviousLabel(prev, p, c);
            Delta = (s.TotalMinutes - prev.Minutes) * 100.0 / prev.Minutes;
            var rounded = Math.Round(Delta);
            // A short fixed title; the exact range compared with goes on the small line under it
            // (the title with the range in it ran over two lines: "More than Jan 1 – Dec 19, 2025").
            CompareTitle = Loc.T(rounded > 0 ? "Recap.MoreThanLastTime" : rounded < 0 ? "Recap.LessThanLastTime" : "Recap.AboutTheSame");
            CompareSub = Loc.T("Recap.ComparedWith", prevLabel);
            CompareNow = p.Label(c, withYear: false);
            ComparePrev = prevLabel;
            CompareNowMinutes = Loc.T("Recap.MinutesShort", s.TotalMinutes.ToString("N0", c));
            ComparePrevMinutes = Loc.T("Recap.MinutesShort", prev.Minutes.ToString("N0", c));
        }
        MinutesOverTime = Loc.T("Recap.MinutesOverTime");
        var unit = WrapViewModel.TimelineUnitOf(s);
        TimelineLabels = WrapViewModel.TimelineLabelsOf(s.Timeline, unit, c);
        if (story.BestBucket >= 0 && story.BestBucket < s.Timeline.Count)
        {
            var b = s.Timeline[story.BestBucket];
            var name = unit switch
            {
                WrapViewModel.TimelineUnit.Day or WrapViewModel.TimelineUnit.Week => WrapPeriod.MonthDay(b.Start, c),
                WrapViewModel.TimelineUnit.Year => b.Start.Year.ToString(c),
                _ => p.IsAllTime ? LocalDateFormat.YearMonth(b.Start, c) : c.DateTimeFormat.GetMonthName(b.Start.Month),
            };
            BestLabel = Loc.T("Recap.Busiest", name);
            var minutes = Loc.Plural("Recap.Minutes", b.Minutes);
            BestLine = story.BestBucketSong is { } bs ? Loc.T("Recap.MinutesMostly", minutes, bs.Title) : minutes;
        }

        // End card
        TopArtistsHeader = Loc.T("Recap.TopArtists");
        TopSongsHeader = Loc.T("Recap.TopSongs");
        EndMinutes = Loc.Plural("Recap.Minutes", s.TotalMinutes);
        EndFooter = story.Genres.Count > 0 && story.Formats.Count > 0
            ? Loc.T("Recap.TopGenreLossless", story.Genres[0].Name, LosslessFinal)
            : story.Genres.Count > 0 ? Loc.T("Recap.TopGenre", story.Genres[0].Name) : string.Empty;
        SaveImage = Loc.T("Recap.SaveImage");
        SaveVideo = Loc.T("Recap.SaveVideo");
        Copy = Loc.T("Recap.Copy");
        Replay = Loc.T("Recap.Replay");

        NotEnoughTitle = Loc.T("Recap.NotEnoughTitle");
        NotEnoughBody = Loc.T("Recap.NotEnoughBody");
        Paused = Loc.T("Recap.Paused");
    }

    /// <summary>"11 PM" in a 12-hour culture, "23:00" in a 24-hour one.</summary>
    public static string HourLabel(int hour, CultureInfo c)
    {
        var at = DateTime.Today.AddHours(hour);
        return c.DateTimeFormat.ShortTimePattern.Contains('t')
            ? at.ToString("h tt", c).Trim()
            : at.ToString("HH:mm", c);
    }

    /// <summary>Whole hours in <paramref name="minutes"/>, the minutes cut (DurationText's rule on the
    /// Statistics page): 0 under an hour, never rounded up ("39 minutes" read "1 hour").</summary>
    public static long WholeHours(double minutes) => minutes >= 60 ? (long)Math.Floor(minutes / 60.0) : 0;

    public string Number(double value) => Math.Round(value).ToString("N0", Culture);

    public string PlaysText(double plays) => Loc.Plural("Recap.Plays", (long)Math.Round(plays));

    public string Percent(double value) => $"{Math.Round(value).ToString("0", Culture)}%";

    public string HeadTop { get; }
    public string HeadBottom { get; }
    public string Range { get; }
    public string FirstSongLabel { get; }
    public string FirstSongWhen { get; }
    public string ListenedFor { get; }
    public string MinutesWord { get; }
    public IReadOnlyList<string> MinuteChips { get; }
    public string PeakTitle { get; }
    public string PeakSub { get; }
    public string PlaysByHour { get; }
    public IReadOnlyList<string> HourTicks { get; }
    public string MostPlayedAt { get; }
    public string BusiestDayLabel { get; }
    public string BusiestDay { get; }
    public string BusiestMinutes { get; }
    public string BusiestPlays { get; }
    public string StreakLabel { get; }
    public string StreakDays { get; }
    public string StreakRange { get; }
    public string SoundsTitle { get; }
    public string SoundsSub { get; }
    public IReadOnlyList<string> GenreShares { get; }
    public string CloseBehind { get; }
    public string ArtistsSub { get; }
    public string TopArtistLabel { get; }
    public string TopArtistHours { get; } = string.Empty;
    public IReadOnlyList<string> TopArtistLines { get; } = Array.Empty<string>();
    public string TopSongArtist { get; }
    public string TopAlbumLabel { get; }
    public IReadOnlyList<string> AlbumChips { get; } = Array.Empty<string>();
    public string AlbumBest { get; } = string.Empty;
    public string NewArtistsWord { get; }
    public string NewSongsLine { get; }
    public IReadOnlyList<string> NewArtistDates { get; }
    public string LosslessLine { get; }
    public string HiResLine { get; }
    public string LosslessFinal { get; }
    public string HiResFinal { get; }
    public IReadOnlyList<(string Name, string Share)> Formats { get; }
    public string MostPlayedHiRes { get; }
    public string HiResRow { get; }
    public double Delta { get; }
    public string CompareTitle { get; } = string.Empty;
    /// <summary>The small line under the comparison's title: the exact range compared with.</summary>
    public string CompareSub { get; } = string.Empty;
    public string CompareNow { get; } = string.Empty;
    public string ComparePrev { get; } = string.Empty;
    public string CompareNowMinutes { get; } = string.Empty;
    public string ComparePrevMinutes { get; } = string.Empty;
    public string MinutesOverTime { get; }
    public IReadOnlyList<string> TimelineLabels { get; }
    public string BestLabel { get; } = string.Empty;
    public string BestLine { get; } = string.Empty;
    public string TopArtistsHeader { get; }
    public string TopSongsHeader { get; }
    public string EndMinutes { get; }
    public string EndFooter { get; }
    public string SaveImage { get; }
    public string SaveVideo { get; }
    public string Copy { get; }
    public string Replay { get; }
    public string NotEnoughTitle { get; }
    public string NotEnoughBody { get; }
    public string Paused { get; }
}
