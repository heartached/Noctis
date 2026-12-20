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

        // Opening: the period, the name, the dates (no "Your", no "so far": owner 12-20, plain words).
        Range = Loc.T("Recap.Range", LocalDateFormat.Date(story.FirstDay, c, shortMonth: false),
            LocalDateFormat.Date(story.LastDay, c, shortMonth: false));

        var s = story.Stats;
        // Time listened
        FirstSongLabel = p.IsAllTime ? Loc.T("Recap.FirstSongLog") : Loc.T("Recap.FirstSongOf", PeriodShort);
        FirstSongWhen = story.FirstSongAt is { } at ? $"{WrapPeriod.MonthDay(at, c)}, {at.ToString("t", c)}" : string.Empty;
        MinutesLabel = Loc.T("Recap.MinutesListened");
        var chips = new List<string>();
        var hours = WholeHours(s.TotalMinutes);
        if (hours > 0) chips.Add(Loc.Plural("Recap.Hours", hours));
        if (s.DaysCovered > 0) chips.Add(Loc.T("Recap.DaysOf", s.ActiveDays.ToString("N0", c), s.DaysCovered.ToString("N0", c)));
        if (s.DaysCovered > 0) chips.Add(Loc.T("Recap.MinADay", Math.Round(s.AverageMinutesPerDay).ToString("N0", c)));
        MinuteChips = chips;

        // Plays by hour (on Minutes)
        var peak = story.PeakHour;
        PeakTitle = peak >= 0 ? Loc.T("Recap.MostPlayedAt", HourLabel(peak, c)) : string.Empty;
        PlaysByHour = Loc.T("Recap.PlaysByHour");
        HourTicks = new[] { HourLabel(0, c), HourLabel(6, c), HourLabel(12, c), HourLabel(18, c), HourLabel(23, c) };

        // Genres, artists
        GenresTitle = Loc.T("Recap.TopGenres");
        GenreShares = story.Genres.Select(g => WrapStatsBuilder.FormatShare(g.Share * 100)).ToList();
        ArtistsTitle = Loc.T("Recap.TopArtists");
        TopArtistLabel = Loc.T("Recap.TopArtistLabel");
        if (story.Artists.Count > 0)
        {
            var a = story.Artists[0];
            // "about N hours": the nearest hour, from an hour and a half (never "about 1 hour" for 39 minutes).
            var aHours = a.Minutes >= 90 ? (long)Math.Round(a.Minutes / 60.0) : 0;
            TopArtistHours = aHours > 0 ? Loc.Plural("Recap.AboutHours", aHours) : string.Empty;
            var lines = new List<string>();
            if (a.FirstPlayed is { } since) lines.Add(Loc.T("Recap.FirstPlayedOn", LocalDateFormat.Date(since, c, shortMonth: true)));
            if (a.TopSong is { } ts) lines.Add(Loc.T("Recap.MostPlayed", ts.Title));
            TopArtistLines = lines;
            TopArtistFact = TopArtistHours.Length > 0 ? PlaysText(a.Plays) + ", " + TopArtistHours : PlaysText(a.Plays);
        }
        TopArtistByMonthLabel = Loc.T("Recap.TopArtistByMonth");
        // "Jun" within one year, "Jun 2025" when the months run over more than one.
        var oneYear = story.TopArtistByMonth.Select(m => m.Month.Year).Distinct().Count() <= 1;
        MonthNames = story.TopArtistByMonth
            .Select(m => oneYear ? c.DateTimeFormat.GetAbbreviatedMonthName(m.Month.Month) : LocalDateFormat.YearMonth(m.Month, c))
            .ToList();

        // Songs, album
        SongsTitle = Loc.T("Recap.TopSongs");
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
            AlbumBest = al.TopSong is { } best ? Loc.T("Recap.MostPlayed", best.Title) : string.Empty;
            // "Most played: " and the title apart (drawn quiet and bold) when the title ends the line.
            var shape = Loc.T("Recap.MostPlayed", "\u0001");
            var mark = shape.IndexOf('\u0001');
            if (al.TopSong != null && mark > 0 && mark == shape.Length - 1) AlbumBestParts = (shape[..mark], al.TopSong.Title);
        }

        // Milestones
        MilestonesTitle = Loc.T("Recap.Slide.Milestones");
        MilestoneLabels = story.Milestones.Select(m => Loc.Plural(m.Kind switch
        {
            RecapMilestoneKind.Minutes => "Recap.MinutesListenedUnit",
            RecapMilestoneKind.Songs => "Recap.SongsPlayedUnit",
            _ => "Recap.ArtistsPlayedUnit",
        }, m.Threshold)).ToList();

        // Sound quality
        QualityTitle = Loc.T("Recap.Slide.Quality");
        LosslessLine = Loc.T("Recap.Lossless");
        HiResLine = Loc.T("Recap.HiRes");
        LosslessFinal = WrapStatsBuilder.FormatShare(s.LosslessPercent);
        HiResFinal = WrapStatsBuilder.FormatShare(s.HiResPercent);
        Formats = story.Formats.Select(f => (f.Name.Length > 0 ? f.Name : Loc.T("Recap.Other"), WrapStatsBuilder.FormatShare(f.Percent))).ToList();
        PlaysWord = story.Artists.Select(a => Loc.Plural("Recap.PlaysWord", a.Plays)).ToList();
        MostPlayedHiRes = Loc.T("Recap.MostPlayedHiRes");
        HiResRow = story.HiRes is { } hr ? (hr.Quality.Length > 0 ? $"{hr.Album}, {hr.Quality}" : hr.Album) : string.Empty;

        // End card
        TopSongLabel = Loc.T("Recap.TopSongLabel");
        MinutesUnit = Loc.Plural("Recap.MinutesListenedUnit", s.TotalMinutes);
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

    public string Range { get; }
    public string FirstSongLabel { get; }
    public string FirstSongWhen { get; }
    /// <summary>"Minutes listened": the label over the big number.</summary>
    public string MinutesLabel { get; }
    public IReadOnlyList<string> MinuteChips { get; }
    /// <summary>"Most played at 11 PM".</summary>
    public string PeakTitle { get; }
    public string PlaysByHour { get; }
    /// <summary>The hour axis: midnight, 6, noon, 18 and 23 in the user's clock format.</summary>
    public IReadOnlyList<string> HourTicks { get; }
    public string GenresTitle { get; }
    public IReadOnlyList<string> GenreShares { get; }
    public string ArtistsTitle { get; }
    public string TopArtistLabel { get; }
    public string TopArtistHours { get; } = string.Empty;
    public IReadOnlyList<string> TopArtistLines { get; } = Array.Empty<string>();
    /// <summary>"663 plays, about 38 hours".</summary>
    public string TopArtistFact { get; } = string.Empty;
    public string TopArtistByMonthLabel { get; }
    /// <summary>One per <see cref="RecapStory.TopArtistByMonth"/> entry.</summary>
    public IReadOnlyList<string> MonthNames { get; }
    public string SongsTitle { get; }
    public string TopSongArtist { get; }
    public string TopAlbumLabel { get; }
    public IReadOnlyList<string> AlbumChips { get; } = Array.Empty<string>();
    public string AlbumBest { get; } = string.Empty;
    public (string Lead, string Title) AlbumBestParts { get; } = (string.Empty, string.Empty);
    public string MilestonesTitle { get; }
    /// <summary>One per <see cref="RecapStory.Milestones"/> entry ("minutes listened").</summary>
    public IReadOnlyList<string> MilestoneLabels { get; }
    public string QualityTitle { get; }
    public string LosslessLine { get; }
    public string HiResLine { get; }
    public string LosslessFinal { get; }
    public string HiResFinal { get; }
    public IReadOnlyList<(string Name, string Share)> Formats { get; }
    /// <summary>"plays" beside each top artist's figure (its plural form).</summary>
    public IReadOnlyList<string> PlaysWord { get; }
    public string MostPlayedHiRes { get; }
    public string HiResRow { get; }
    public string TopSongLabel { get; }
    /// <summary>"minutes listened" under the summary's figure.</summary>
    public string MinutesUnit { get; }
    public string TopArtistsHeader { get; }
    public string TopSongsHeader { get; }
    public string EndMinutes { get; }
    public string EndFooter { get; }
    public string SaveImage { get; }
    public string SaveVideo { get; }
    public string Copy { get; }
    public string Replay { get; }
    public string NotEnoughTitle { get; }
    public string Paused { get; }
}
