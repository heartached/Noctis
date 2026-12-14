using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.Mobile.Services;

/// <summary>
/// Apple Music's animated covers for the phone's own albums, found the way the desktop's Settings ›
/// Artwork › Fetch animated artwork when opening an album finds them, with its code
/// (<see cref="AnimatedArtworkBulkService.FindAndDownloadAsync"/>): only a store album clearly the
/// same (title and artist close, no karaoke or tribute look), square loops only, the album's own
/// cover compared with the store's so another edition's loop stays out, the 1080p loop. Requests
/// spaced as the desktop's (<see cref="AnimatedArtworkBulkService.OnOpenRequestInterval"/>), and an
/// album with no clear match is not asked about again for
/// <see cref="AnimatedArtworkBulkService.OnOpenMissLifetime"/> (a small file beside the loops).
/// <see cref="AnimatedCoverSource"/> decides when (the setting, the network, one download at a
/// time) and keeps the loop in its cache.
/// </summary>
public sealed class AppleMusicLoops
{
    private readonly AnimatedArtworkBulkService _lookup;
    private readonly PoliteGate _gate;
    private readonly BulkRunLedger _misses;

    public AppleMusicLoops(AnimatedArtworkBulkService lookup, string? missLedgerPath,
        Func<DateTime>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _lookup = lookup;
        _gate = new PoliteGate(AnimatedArtworkBulkService.OnOpenRequestInterval, clock, delay);
        _misses = new BulkRunLedger(missLedgerPath, clock)
        {
            EntryLifetime = AnimatedArtworkBulkService.OnOpenMissLifetime,
            Generation = AnimatedArtworkBulkService.LookupGeneration,
        };
    }

    /// <summary>The phone's wiring: Apple's public search and album pages through <paramref name="http"/>.</summary>
    public static AppleMusicLoops For(HttpClient http, string missLedgerPath, Func<Guid, IReadOnlyList<Track>?>? albumTracks = null) =>
        new(AnimatedArtworkBulkService.LookupOnly(new ITunesArtworkService(http)), missLedgerPath) { AlbumTracks = albumTracks };

    /// <summary>The album's songs (the query's year and song count); null or empty: the song alone.</summary>
    public Func<Guid, IReadOnlyList<Track>?>? AlbumTracks { get; init; }

    /// <summary>The album could be looked up: one of the phone's songs with an album name and id.</summary>
    internal static bool CanLookUp(Track track) =>
        AnimatedArtworkBulkService.GroupAlbums(new[] { track }).Count > 0;

    /// <summary>Asked lately and Apple had no clear match with a loop.</summary>
    internal bool MissedRecently(Guid album) => _misses.CheckedRecently(album, 0);

    /// <summary>Looks the song's album up and downloads its loop to <paramref name="destination"/>.
    /// A store that answered with no clear match is remembered; no answer at all (likelier offline)
    /// is not, as on the desktop.</summary>
    internal async Task<AnimatedArtworkLookup> FindAsync(Track track, string destination, CancellationToken ct)
    {
        var songs = AlbumTracks?.Invoke(track.AlbumId) is { Count: > 0 } tracks
            ? tracks.Where(t => t.AlbumId == track.AlbumId).ToList()
            : new List<Track>();
        // The playing song first: its cover file is the one compared with the store's.
        songs.RemoveAll(t => ReferenceEquals(t, track) || t.Id == track.Id);
        songs.Insert(0, track);
        if (AnimatedArtworkBulkService.GroupAlbums(songs).FirstOrDefault(g => g[0].AlbumId == track.AlbumId) is not { } album)
            return AnimatedArtworkLookup.NoCandidates;

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var outcome = await _lookup.FindAndDownloadAsync(album, _gate, destination, preferMax: false, ct).ConfigureAwait(false);
        if (outcome == AnimatedArtworkLookup.NoMatch)
        {
            _misses.Record(track.AlbumId, 0);
            _misses.Save();
        }
        return outcome;
    }
}
