using Noctis.Models;

namespace Noctis.Services;

/// <summary>The slides of a listening recap story, in play order.</summary>
public enum RecapSlideKind
{
    Opening,
    Minutes,
    When,
    Genres,
    Artists,
    TopArtist,
    Songs,
    Album,
    Discoveries,
    Quality,
    Compare,
    End,
    /// <summary>The one card a period with too little listening gets instead of a story.</summary>
    NotEnough,
}

/// <summary>
/// The song a slide would play under it (phase 1 plays nothing: the audio phase plugs in here).
/// Slides in a row naming the same clip keep it going; <see cref="FadeOut"/> marks the last one.
/// </summary>
public sealed record RecapClip(Guid TrackId, string Title, string Artist, string? FilePath, TimeSpan StartOffset, bool FadeOut = false)
{
    /// <summary>Same song (the next slide carries on with it rather than starting it again).</summary>
    public bool SameSong(RecapClip? other) => other != null && other.TrackId == TrackId
        && string.Equals(other.Title, Title, StringComparison.Ordinal) && string.Equals(other.Artist, Artist, StringComparison.Ordinal);
}

/// <summary>One slide: what it shows, how long it plays, the cover its colours come from and its song.</summary>
public sealed class RecapSlide
{
    public RecapSlideKind Kind { get; init; }
    public TimeSpan Duration { get; init; }
    /// <summary>The artwork the slide's blurred background and colours come from; null: the app accent.</summary>
    public string? ArtworkPath { get; init; }
    public RecapClip? Clip { get; init; }
}

/// <summary>A song as a slide shows it.</summary>
public sealed class RecapSong
{
    public Guid TrackId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string? ArtworkPath { get; init; }
    public string? FilePath { get; init; }
    public TimeSpan Length { get; init; }
    public int Plays { get; init; }
}

/// <summary>An artist as a slide shows it. <see cref="ImagePath"/> is filled in by the app (its
/// portrait cache), never by the builder.</summary>
public sealed class RecapArtist
{
    public string Name { get; init; } = string.Empty;
    public int Plays { get; init; }
    /// <summary>Listening time in the period, by the Wrap's minute rule.</summary>
    public double Minutes { get; init; }
    /// <summary>First counted play of this artist in the whole log; null when unknown.</summary>
    public DateTime? FirstPlayed { get; init; }
    /// <summary>Their most played song in the period.</summary>
    public RecapSong? TopSong { get; init; }
    /// <summary>A cover to show when there is no portrait (their top song's).</summary>
    public string? ArtworkPath { get; init; }
    public string? ImagePath { get; set; }
}

public sealed class RecapAlbum
{
    public string Name { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string? ArtworkPath { get; init; }
    public int Plays { get; init; }
    public double Minutes { get; init; }
    /// <summary>Different songs of the album played in the period (0: unknown).</summary>
    public int SongsHeard { get; init; }
    /// <summary>Songs the library holds of the album (0: unknown).</summary>
    public int SongCount { get; init; }
    public RecapSong? TopSong { get; init; }
}

public sealed class RecapGenre
{
    public string Name { get; init; } = string.Empty;
    public int Plays { get; init; }
    /// <summary>Share of the genre-tagged plays, 0-1 (as the Wrap's genre list).</summary>
    public double Share { get; init; }
    public string? ArtworkPath { get; init; }
}

/// <summary>A file format's share of the plays the library could place ("FLAC", 74).</summary>
public sealed record RecapFormat(string Name, double Percent);

/// <summary>The most played hi-res album and its format line ("24-bit/96 kHz FLAC").</summary>
public sealed record RecapHiRes(string Album, string? ArtworkPath, string Quality);

/// <summary>
/// A listening recap told as a story: the slides to play and everything they show, for one
/// period. Built by <see cref="RecapStoryBuilder"/> from the Wrap's own figures
/// (<see cref="WrapStats"/>) plus the few things the slides need that the Wrap does not compute.
/// Plain data, no UI: the phone can tell the same story.
/// </summary>
public sealed class RecapStory
{
    public WrapPeriod Period { get; init; }
    /// <summary>First day the story covers (all time: the log's first day).</summary>
    public DateTime FirstDay { get; init; }
    /// <summary>Last day it covers, inclusive (today while the period runs).</summary>
    public DateTime LastDay { get; init; }
    /// <summary>The period has not ended yet: the story says "so far".</summary>
    public bool IsRunning { get; init; }
    public WrapStats Stats { get; init; } = new();
    /// <summary>Enough listening for a story; otherwise <see cref="Slides"/> holds one NotEnough card.</summary>
    public bool IsEnough { get; init; }

    public RecapSong? FirstSong { get; init; }
    public DateTime? FirstSongAt { get; init; }
    /// <summary>The hour most plays started in (0-23), -1 without plays.</summary>
    public int PeakHour { get; init; } = -1;
    public RecapSong? PeakHourSong { get; init; }
    public IReadOnlyList<RecapArtist> Artists { get; init; } = Array.Empty<RecapArtist>();
    public IReadOnlyList<RecapSong> Songs { get; init; } = Array.Empty<RecapSong>();
    public RecapAlbum? Album { get; init; }
    public IReadOnlyList<RecapGenre> Genres { get; init; } = Array.Empty<RecapGenre>();
    /// <summary>Artists first heard in the period (the Wrap's count); null when the log does not
    /// reach back before the period.</summary>
    public int? NewArtists { get; init; }
    /// <summary>Songs first heard in the period; null as <see cref="NewArtists"/>.</summary>
    public int? NewSongs { get; init; }
    /// <summary>The most played of the new artists (up to three), with the day each was first played.</summary>
    public IReadOnlyList<RecapArtist> NewArtistList { get; init; } = Array.Empty<RecapArtist>();
    public IReadOnlyList<RecapFormat> Formats { get; init; } = Array.Empty<RecapFormat>();
    public RecapHiRes? HiRes { get; init; }
    /// <summary>The timeline bar with the most minutes (-1: none).</summary>
    public int BestBucket { get; init; } = -1;
    public RecapSong? BestBucketSong { get; init; }
    /// <summary>Covers for the opening wall (up to 15, most played first).</summary>
    public IReadOnlyList<string> Wall { get; init; } = Array.Empty<string>();

    public IReadOnlyList<RecapSlide> Slides { get; init; } = Array.Empty<RecapSlide>();

    public TimeSpan TotalDuration => TimeSpan.FromTicks(Slides.Sum(s => s.Duration.Ticks));

    public int IndexOf(RecapSlideKind kind)
    {
        for (var i = 0; i < Slides.Count; i++)
            if (Slides[i].Kind == kind) return i;
        return -1;
    }
}
