using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noctis.Models;

namespace Noctis.Services.Sync;

/// <summary>A play removed from the log (Statistics › Play History), remembered by its id so the
/// removal reaches the other computer and the play never comes back from there.</summary>
public readonly record struct RemovedPlay(Guid Id, DateTime PlayedAtUtc);

/// <summary>One UTC day of the play log as two computers compare it: how many plays and removals
/// it holds and a hash of their ids (and each play's skip and listening time). Equal digests: the
/// day is the same on both computers and nothing of it travels.</summary>
public readonly record struct PlayDayDigest(int Day, int Plays, int Removed, ulong Hash);

/// <summary>What merging another computer's plays did: plays added, plays already here whose skip
/// or listening time moved on, and the plays its removals took out of this log. <paramref name="Recounted"/>:
/// the songs whose count the removals lowered or the arriving plays raised (set by the applier that
/// saved them), for the caller to put in its sync ledger at once (see <see cref="PlaySync"/>, counts).
/// <paramref name="Counted"/>: the added plays that count on their songs here (see <see cref="PlaySync.Count"/>).</summary>
public sealed record PlayMergeResult(int Added, int Updated, IReadOnlyList<PlayHistoryEvent> Removed, IReadOnlyList<Track>? Recounted = null,
    IReadOnlyList<PlayHistoryEvent>? Counted = null)
{
    public static readonly PlayMergeResult None = new(0, 0, Array.Empty<PlayHistoryEvent>());
    public int Changes => Added + Updated + Removed.Count;
}

/// <summary>One answer of noctisPlays: the days that differ (oldest first, after the asked day),
/// the answering computer's plays and removals of those days, the names of the devices they come
/// from, and whether more days differ after these.</summary>
public sealed record PlayPage(IReadOnlyList<int> Days, IReadOnlyList<PlayHistoryEvent> Plays, IReadOnlyList<RemovedPlay> Removed,
    IReadOnlyDictionary<string, string> Devices, bool More);

/// <summary>
/// Play history between two linked computers (<see cref="ComputerLinkService"/> and the server's
/// noctisPlays / pushNoctisPlays). Plays are paired by their own id (<see cref="PlayHistoryEvent.Id"/>),
/// never by song or time, so a sync run twice adds nothing and the order of syncs does not matter;
/// a removal travels as its id. The two logs are compared day by day (<see cref="PlayDayDigest"/>),
/// and only days that differ travel, so a sync with nothing new sends a list of day digests and
/// no plays. A play keeps the device that logged it (<see cref="PlayHistoryEvent.Device"/>; a play
/// of "this computer" goes out under the sender's sync device id).
///
/// Counts: a song's count is the plays logged for it (each play once, paired by its id, whatever
/// device logged it) plus a base no log holds (an imported Last.fm / play count total, plays from
/// before the log, plays the log trimmed), the same on every computer. A play counts once on each
/// computer, when it enters that computer's log: played here (PlayerViewModel), scrobbled by a
/// phone, or arriving from the other computer (<see cref="Count"/>; a play the log already has, or
/// removed, does not arrive). The song's sync state still travels with its count and the higher
/// count wins: that carries the base, and keeps a computer from before arriving plays counted (it
/// sends its lower count) in step. Until 12-13 an arriving play was not counted (the state was to
/// bring it), so a song played on both computers between two syncs counted one of the two plays.
/// A removed play takes one off its song's count on every computer that had the play
/// (<see cref="Uncount"/>). Plays sync before the songs' state, and the changed counts go into the
/// sync ledger at once (stamped now), not by the library save's background record: the state merge
/// that follows then compares counts that already hold both computers' plays and lack the removed
/// ones. With the record late, a computer sent its old, higher count, which won on the other one
/// and came back: count 6 beside 5 logged plays (ComputerLinkServiceTests, a removal and a new
/// play crossing).
/// </summary>
public static class PlaySync
{
    /// <summary>Plays one noctisPlays answer carries at most (a single busier day still goes whole).</summary>
    public const int MaxPlaysPerPage = 5000;

    /// <summary>Plays one pushNoctisPlays carries at most.</summary>
    public const int MaxPlaysPerPush = 2000;

    /// <summary>Removals one pushNoctisPlays carries at most.</summary>
    public const int MaxRemovedPerPush = 20_000;

    private const int MaxText = 512, MaxDevice = 64;

    /// <summary>The UTC day of a play as a number (20261205).</summary>
    public static int DayKey(DateTime utc) => utc.Year * 10000 + utc.Month * 100 + utc.Day;

    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    private static (ulong Lo, ulong Hi) Halves(Guid id)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        return (BitConverter.ToUInt64(b), BitConverter.ToUInt64(b[8..]));
    }

    /// <summary>An id for a play logged before plays had one: from its song and time, so every load
    /// gives the same id until the next save writes it.</summary>
    public static Guid DerivedId(Guid trackId, long ticks)
    {
        var (lo, hi) = Halves(trackId);
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b, lo ^ Mix((ulong)ticks));
        BitConverter.TryWriteBytes(b[8..], hi ^ Mix(Mix((ulong)ticks) ^ 0x5DEECE66DUL));
        var id = new Guid(b);
        return id == Guid.Empty ? new Guid(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0) : id;
    }

    private static ulong LiveHash(PlayHistoryEvent e)
    {
        var (lo, hi) = Halves(e.Id ?? Guid.Empty);
        var state = unchecked(((ulong)(e.ListenedMs ?? -1) << 1) | (e.Skipped ? 1UL : 0UL));
        return Mix(lo ^ Mix(hi ^ Mix(state)));
    }

    private static ulong RemovedHash(Guid id)
    {
        var (lo, hi) = Halves(id);
        return Mix(~lo ^ Mix(hi ^ 0xA5A5_5A5A_C3C3_3C3CUL));
    }

    /// <summary>The log's day digests.</summary>
    public static Dictionary<int, PlayDayDigest> Digest(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyList<RemovedPlay> removed)
    {
        var days = new Dictionary<int, PlayDayDigest>();
        foreach (var e in events)
        {
            if (e?.Id is null) continue;
            var day = DayKey(e.PlayedAtUtc);
            days.TryGetValue(day, out var d);
            days[day] = new PlayDayDigest(day, d.Plays + 1, d.Removed, d.Hash ^ LiveHash(e));
        }
        foreach (var r in removed)
        {
            var day = DayKey(r.PlayedAtUtc);
            days.TryGetValue(day, out var d);
            days[day] = new PlayDayDigest(day, d.Plays, d.Removed + 1, d.Hash ^ RemovedHash(r.Id));
        }
        return days;
    }

    /// <summary>The days whose digests differ (one side lacks it, or the two differ), oldest first, after <paramref name="after"/>.</summary>
    public static List<int> DifferingDays(IReadOnlyDictionary<int, PlayDayDigest> mine, IReadOnlyDictionary<int, PlayDayDigest> theirs, int after)
    {
        var days = new List<int>();
        foreach (var day in mine.Keys.Concat(theirs.Keys).Distinct())
        {
            if (day <= after) continue;
            if (mine.TryGetValue(day, out var a) && theirs.TryGetValue(day, out var b) && a == b) continue;
            days.Add(day);
        }
        days.Sort();
        return days;
    }

    /// <summary>
    /// The answer to a computer that sent its day digests: the next days that differ (as many as
    /// fit <see cref="MaxPlaysPerPage"/> of this log's plays, at least one), with this log's plays
    /// and removals of those days. A play of this computer goes out under <paramref name="ownDevice"/>.
    /// </summary>
    public static PlayPage Page(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyList<RemovedPlay> removed,
        IReadOnlyDictionary<string, string> names, IReadOnlyDictionary<int, PlayDayDigest> theirs, int after,
        string ownDevice, string ownName)
    {
        var mine = Digest(events, removed);
        var differing = DifferingDays(mine, theirs, after);
        var days = new List<int>();
        var total = 0;
        foreach (var day in differing)
        {
            var plays = mine.TryGetValue(day, out var d) ? d.Plays : 0;
            if (days.Count > 0 && total + plays > MaxPlaysPerPage) break;
            days.Add(day);
            total += plays;
        }
        var set = new HashSet<int>(days);
        var outgoing = events.Where(e => e?.Id is not null && set.Contains(DayKey(e.PlayedAtUtc)))
            .Select(e => Outgoing(e, e.TrackId, ownDevice)).ToList();
        var gone = removed.Where(r => set.Contains(DayKey(r.PlayedAtUtc))).ToList();
        return new PlayPage(days, outgoing, gone, DevicesOf(outgoing, names, ownDevice, ownName), days.Count < differing.Count);
    }

    /// <summary>The names to send along with <paramref name="plays"/>: this computer's own, and every
    /// other device of the plays this log knows a name for.</summary>
    public static Dictionary<string, string> DevicesOf(IEnumerable<PlayHistoryEvent> plays, IReadOnlyDictionary<string, string> names,
        string ownDevice, string ownName)
    {
        var devices = new Dictionary<string, string>(StringComparer.Ordinal) { [ownDevice] = ownName };
        foreach (var p in plays)
            if (p.Device is { } id && !devices.ContainsKey(id) && names.TryGetValue(id, out var name)) devices[id] = name;
        return devices;
    }

    /// <summary>A copy of the play as it travels: its song in the receiver's id, and this computer's
    /// own play under <paramref name="ownDevice"/>. A JSON copy, so members this build does not know
    /// (a newer build's) travel too; see <see cref="Translated"/> for the playlist.</summary>
    public static PlayHistoryEvent Outgoing(PlayHistoryEvent e, Guid trackId, string ownDevice,
        IReadOnlyDictionary<Guid, Guid>? playlists = null) => Translated(e, trackId, playlists, ownDevice);

    /// <summary>The JSON member that names the playlist a play was started from (Statistics' top
    /// playlists). Read as JSON, so it is translated whether this build has the member or not.</summary>
    public const string PlaylistIdMember = "PlaylistId";

    /// <summary>
    /// A JSON copy of the play with its song <paramref name="trackId"/> and its playlist (the
    /// <see cref="PlaylistIdMember"/> member) translated through <paramref name="playlists"/>: a
    /// playlist both computers had under one name has a different id on each
    /// (<c>ComputerLinkAccount.PlaylistLinks</c>); one that travelled keeps its id and needs no entry.
    /// Every other member, the playlist's name included, travels as it is.
    /// </summary>
    public static PlayHistoryEvent Translated(PlayHistoryEvent e, Guid trackId, IReadOnlyDictionary<Guid, Guid>? playlists, string? ownDevice)
    {
        var node = JsonSerializer.SerializeToNode(e)!.AsObject();
        if (playlists is { Count: > 0 } && node[PlaylistIdMember] is JsonValue v && v.TryGetValue<string>(out var raw)
            && Guid.TryParse(raw, out var playlist) && playlists.TryGetValue(playlist, out var to))
            node[PlaylistIdMember] = JsonValue.Create(to);
        var copy = node.Deserialize<PlayHistoryEvent>()!;
        copy.TrackId = trackId;
        if (ownDevice is not null) copy.Device ??= ownDevice;
        return copy;
    }

    // ── Wire ─────────────────────────────────────────────────────────────

    public static JsonArray DigestsToJson(IEnumerable<PlayDayDigest> digests) =>
        new(digests.OrderBy(d => d.Day).Select(d => (JsonNode)new JsonObject
        {
            ["d"] = d.Day,
            ["n"] = d.Plays,
            ["r"] = d.Removed,
            ["h"] = d.Hash.ToString("x16", CultureInfo.InvariantCulture),
        }).ToArray());

    public static Dictionary<int, PlayDayDigest> ReadDigests(JsonNode? node)
    {
        var digests = new Dictionary<int, PlayDayDigest>();
        if (node is not JsonArray arr) return digests;
        foreach (var item in arr)
        {
            if (item is not JsonObject o || Int(o["d"]) is not { } day || day is < 19000101 or > 99991231) continue;
            if (!ulong.TryParse(Str(o["h"]), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash)) continue;
            digests[day] = new PlayDayDigest(day, Int(o["n"]) ?? 0, Int(o["r"]) ?? 0, hash);
        }
        return digests;
    }

    public static JsonArray PlaysToJson(IEnumerable<PlayHistoryEvent> plays) =>
        new(plays.Select(p => JsonSerializer.SerializeToNode(p)).ToArray());

    public static JsonArray RemovedToJson(IEnumerable<RemovedPlay> removed) =>
        new(removed.Select(r => (JsonNode)new JsonObject
        {
            ["id"] = r.Id.ToString("N"),
            ["at"] = r.PlayedAtUtc.ToString("O", CultureInfo.InvariantCulture),
        }).ToArray());

    public static JsonObject DevicesToJson(IReadOnlyDictionary<string, string> devices)
    {
        var o = new JsonObject();
        foreach (var (id, name) in devices) o[id] = name;
        return o;
    }

    /// <summary>Another computer's plays, each checked (it is untrusted input): an id, a time from
    /// 2000 to now, text and device ids of sane length. A play that fails is left out.</summary>
    public static List<PlayHistoryEvent> ReadPlays(JsonNode? node, DateTime now)
    {
        var plays = new List<PlayHistoryEvent>();
        if (node is not JsonArray arr) return plays;
        foreach (var item in arr)
        {
            if (item is not JsonObject) continue;
            PlayHistoryEvent? e;
            try { e = item.Deserialize<PlayHistoryEvent>(); }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { continue; }
            if (Normalize(e, now) is { } play) plays.Add(play);
        }
        return plays;
    }

    internal static PlayHistoryEvent? Normalize(PlayHistoryEvent? e, DateTime now)
    {
        if (e?.Id is not { } id || id == Guid.Empty) return null;
        var at = Utc(e.PlayedAtUtc);
        if (at < LibrarySyncService.OldestStamp) return null;
        e.PlayedAtUtc = at > now ? now : at;
        e.Title = Clip(e.Title ?? string.Empty, MaxText);
        e.Artist = Clip(e.Artist ?? string.Empty, MaxText);
        e.Device = CleanDevice(e.Device);
        if (e.ListenedMs is { } ms) e.ListenedMs = Math.Clamp(ms, 0, (long)TimeSpan.FromDays(1).TotalMilliseconds);
        if (e.ServerAlbumKey is { Length: > MaxText }) e.ServerAlbumKey = null;
        // A newer build's own members travel, within reason.
        if (e.ExtensionData is { Count: > 16 }) e.ExtensionData = null;
        return e;
    }

    public static List<RemovedPlay> ReadRemoved(JsonNode? node, DateTime now)
    {
        var removed = new List<RemovedPlay>();
        if (node is not JsonArray arr) return removed;
        foreach (var item in arr)
        {
            if (item is not JsonObject o || !Guid.TryParse(Str(o["id"]), out var id) || id == Guid.Empty) continue;
            if (!DateTime.TryParse(Str(o["at"]), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) continue;
            removed.Add(new RemovedPlay(id, at > now ? now : at));
        }
        return removed;
    }

    public static Dictionary<string, string> ReadDevices(JsonNode? node)
    {
        var devices = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject o) return devices;
        foreach (var (id, value) in o)
        {
            if (devices.Count >= 256) break;
            if (CleanDevice(id) is { } clean && CleanName(Str(value)) is { } name) devices[clean] = name;
        }
        return devices;
    }

    public static PlayPage ReadPage(JsonElement element, DateTime now)
    {
        var node = JsonNode.Parse(element.GetRawText()) as JsonObject ?? new JsonObject();
        var days = node["days"] is JsonArray arr ? arr.Select(Int).Where(d => d.HasValue).Select(d => d!.Value).ToList() : new List<int>();
        return new PlayPage(days, ReadPlays(node["plays"], now), ReadRemoved(node["removed"], now), ReadDevices(node["devices"]),
            node["more"] is JsonValue more && more.TryGetValue<bool>(out var m) && m);
    }

    public static JsonObject PageToJson(PlayPage page) => new()
    {
        ["days"] = new JsonArray(page.Days.Select(d => (JsonNode)d).ToArray()),
        ["plays"] = PlaysToJson(page.Plays),
        ["removed"] = RemovedToJson(page.Removed),
        ["devices"] = DevicesToJson(page.Devices),
        ["more"] = page.More,
    };

    /// <summary>A device id as it may be stored: 1–64 characters without control characters, else none.</summary>
    public static string? CleanDevice(string? id)
    {
        var clean = id?.Trim();
        return string.IsNullOrEmpty(clean) || clean.Length > MaxDevice || clean.Any(char.IsControl) ? null : clean;
    }

    /// <summary>A device name as Settings shows them: control and format characters dropped, 1–64 characters.</summary>
    public static string? CleanName(string? raw)
    {
        if (raw is null) return null;
        var clean = new string(raw.Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray()).Trim();
        return clean.Length is >= 1 and <= MaxDevice ? clean : null;
    }

    // ── Counts ───────────────────────────────────────────────────────────

    /// <summary>
    /// Takes removed plays off their songs: one play each off the play count (never below 0), and
    /// a "last played" that was the removed play goes back to the song's latest play still in
    /// <paramref name="remaining"/> (none, with no plays left: never played). Returns the songs
    /// changed, for the caller to save.
    /// </summary>
    public static List<Track> Uncount(Func<Guid, Track?> lookup, IReadOnlyList<PlayHistoryEvent> removed, IReadOnlyList<PlayHistoryEvent> remaining)
    {
        var changed = new List<Track>();
        if (removed.Count == 0) return changed;
        var byTrack = removed.GroupBy(e => e.TrackId).ToDictionary(g => g.Key, g => (Count: g.Count(), Latest: g.Max(e => e.PlayedAtUtc)));
        var latestLeft = new Dictionary<Guid, DateTime>();
        for (var i = remaining.Count - 1; i >= 0 && latestLeft.Count < byTrack.Count; i--)
        {
            var e = remaining[i];
            if (byTrack.ContainsKey(e.TrackId)) latestLeft.TryAdd(e.TrackId, e.PlayedAtUtc);
        }
        foreach (var (trackId, gone) in byTrack)
        {
            if (lookup(trackId) is not { } track) continue;
            var before = (track.PlayCount, track.LastPlayed);
            track.PlayCount = Math.Max(0, track.PlayCount - gone.Count);
            // "Last played" is the removed play's time, or the moment it was counted (a few ms
            // before the play was logged on this computer), unless a play still logged is as late.
            var hasLeft = latestLeft.TryGetValue(trackId, out var left);
            if (track.LastPlayed is { } last && gone.Latest >= Utc(last) - TimeSpan.FromSeconds(5) && !(hasLeft && left >= Utc(last)))
            {
                if (hasLeft) track.LastPlayed = left;
                else if (track.PlayCount == 0) track.LastPlayed = null;
            }
            if ((track.PlayCount, track.LastPlayed) != before) changed.Add(track);
        }
        return changed;
    }

    /// <summary>
    /// Counts plays that arrived from another computer on their songs: one each on the play count,
    /// and a "last played" moved on to the play when it is later. Returns the songs changed, for
    /// the caller to save. A play of a song not in this library counts nowhere (its count arrives
    /// with the song's state once it is paired). <paramref name="inImportedTotal"/>: a play from
    /// before a play count import that the imported total already holds (PlayCountImportMarks)
    /// does not count again; its time still moves "last played" on.
    /// </summary>
    public static List<Track> Count(Func<Guid, Track?> lookup, IReadOnlyList<PlayHistoryEvent> arrived,
        Func<Track, PlayHistoryEvent, bool>? inImportedTotal = null)
    {
        var changed = new List<Track>();
        if (arrived.Count == 0) return changed;
        foreach (var g in arrived.GroupBy(e => e.TrackId))
        {
            if (lookup(g.Key) is not { } track) continue;
            var before = (track.PlayCount, track.LastPlayed);
            var latest = g.Max(e => e.PlayedAtUtc);
            var counted = inImportedTotal == null ? g.Count() : g.OrderBy(e => e.PlayedAtUtc).Count(e => !inImportedTotal(track, e));
            track.PlayCount = (int)Math.Min(int.MaxValue, (long)track.PlayCount + counted);
            if (track.LastPlayed is not { } last || latest > Utc(last)) track.LastPlayed = latest;
            if ((track.PlayCount, track.LastPlayed) != before) changed.Add(track);
        }
        return changed;
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}
