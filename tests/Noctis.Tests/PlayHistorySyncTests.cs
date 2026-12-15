using System.Text.Json;
using System.Text.Json.Nodes;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Sync;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The play log's side of sync with another computer (Discord 12-02, "plays do not sync between
/// computers"): every play has an id that travels, removals are remembered, merging is the same
/// whichever computer goes first, and logs written by older builds load and keep what they hold.
/// </summary>
public class PlayHistorySyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "play-sync-" + Guid.NewGuid().ToString("N"));

    public PlayHistorySyncTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private PlayHistoryService Log(string name) => new(Path.Combine(_dir, name, "play_history.json"));

    private static Track Song(string title) => new() { Id = Guid.NewGuid(), Title = title, Artist = "Artist" };

    [Fact]
    public async Task PlaysFromAnOlderBuild_GetTheSameIdOnEveryLoad_AndKeepWhatTheyHold()
    {
        var path = Path.Combine(_dir, "old", "play_history.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var track = Guid.NewGuid();
        // As 1.7.4 wrote it (no Id, no Device), plus a member from some newer build.
        File.WriteAllText(path, $$"""
            [{"TrackId":"{{track}}","Title":"Old","Artist":"A","PlayedAtUtc":"2026-11-01T10:00:00Z","Skipped":false,"FutureThing":42},
             {"TrackId":"{{track}}","Title":"Old","Artist":"A","PlayedAtUtc":"2026-11-02T10:00:00Z","Skipped":true}]
            """);

        var first = new PlayHistoryService(path);
        var ids = first.Events.Select(e => e.Id).ToList();
        var again = new PlayHistoryService(path).Events.Select(e => e.Id).ToList();

        Assert.All(ids, id => Assert.NotNull(id));
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(ids, again);
        Assert.All(first.Events, e => Assert.Null(e.Device)); // logged here before devices were told apart

        // The next save writes the ids; the newer build's member survives it.
        first.RecordPlay(Song("New"));
        await first.FlushAsync();
        var saved = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        Assert.Equal(ids[0], saved[0]!["Id"]!.GetValue<Guid>());
        Assert.Equal(42, saved[0]!["FutureThing"]!.GetValue<int>());
        Assert.Equal(ids, new PlayHistoryService(path).Events.Take(2).Select(e => e.Id));
    }

    [Fact]
    public void AMerge_EndsTheSame_WhicheverComputerTakesTheOthersFirst()
    {
        var now = DateTime.UtcNow;
        var a = Log("a");
        var b = Log("b");
        a.RecordPlay(Song("One"), now.AddHours(-5));
        a.RecordPlay(Song("Two"), now.AddHours(-1));
        b.RecordPlay(Song("Three"), now.AddHours(-3));
        b.RecordPlay(Song("Four"), now.AddDays(-2));
        var removedOnB = b.Events[0].Id!.Value;
        b.RemovePlays(new[] { removedOnB });
        // The same two logs again, for the other order.
        var a2 = Log("a2");
        var b2 = Log("b2");
        a2.MergePlays(Copies(a), a.RemovedPlays, null);
        b2.MergePlays(Copies(b), b.RemovedPlays, null);

        // A takes B's, then B takes A's (now holding B's too) ...
        a.MergePlays(Copies(b), b.RemovedPlays, "desktop-a");
        b.MergePlays(Copies(a), a.RemovedPlays, "desktop-b");
        // ... or B takes A's first.
        b2.MergePlays(Copies(a2), a2.RemovedPlays, null);
        a2.MergePlays(Copies(b2), b2.RemovedPlays, null);

        foreach (var log in new[] { a, b, a2, b2 })
        {
            Assert.Equal(3, log.Events.Count);
            Assert.DoesNotContain(log.Events, e => e.Id == removedOnB);
            Assert.Equal(log.Events.OrderBy(e => e.PlayedAtUtc).Select(e => e.Id), log.Events.Select(e => e.Id));
            Assert.Equal(a.Events.Select(e => (e.Id, e.PlayedAtUtc)), log.Events.Select(e => (e.Id, e.PlayedAtUtc)));
            Assert.Equal(PlaySync.Digest(a.Events, a.RemovedPlays), PlaySync.Digest(log.Events, log.RemovedPlays));
        }
    }

    /// <summary>What a computer sends: copies (the receiver must not share the sender's objects).</summary>
    private static List<PlayHistoryEvent> Copies(PlayHistoryService log) =>
        log.Events.Select(e => PlaySync.Outgoing(e, e.TrackId, "sender")).ToList();

    [Fact]
    public async Task ARemovedPlay_IsRemembered_AndAMergeNeverBringsItBack()
    {
        var log = Log("r");
        var song = Song("One");
        log.RecordPlay(song, DateTime.UtcNow.AddMinutes(-2));
        log.RecordPlay(song, DateTime.UtcNow.AddMinutes(-1));
        var copy = PlaySync.Outgoing(log.Events[0], song.Id, "other");

        var removed = log.RemovePlays(new[] { log.Events[0].Id!.Value });
        await log.FlushAsync();
        var reloaded = Log("r");
        var result = reloaded.MergePlays(new[] { copy }, Array.Empty<RemovedPlay>(), null);

        Assert.Single(removed);
        Assert.Equal(0, result.Changes);
        Assert.Single(reloaded.Events);
        Assert.Equal(copy.Id, Assert.Single(reloaded.RemovedPlays).Id);
    }

    [Fact]
    public void AMerge_TakesTheOthersSkip_AndMakesThisComputersOwnPlaysOwnAgain()
    {
        var a = Log("s");
        a.RecordPlay(Song("One"));
        var theirs = PlaySync.Outgoing(a.Events[0], a.Events[0].TrackId, "desktop-a");
        var b = Log("s2");
        b.MergePlays(new[] { theirs }, Array.Empty<RemovedPlay>(), "desktop-b");
        var before = PlaySync.Digest(b.Events, b.RemovedPlays);
        Assert.Equal("desktop-a", b.Events[0].Device);

        // Skipped on A after B had it: the day differs, and the merge takes the skip.
        a.Events[0].Skipped = true;
        Assert.NotEqual(before, PlaySync.Digest(a.Events, a.RemovedPlays));
        var result = b.MergePlays(new[] { PlaySync.Outgoing(a.Events[0], a.Events[0].TrackId, "desktop-a") }, Array.Empty<RemovedPlay>(), "desktop-b");
        Assert.Equal(1, result.Updated);
        Assert.True(b.Events[0].Skipped);
        Assert.Equal(PlaySync.Digest(a.Events, a.RemovedPlays), PlaySync.Digest(b.Events, b.RemovedPlays));

        // B's own play, sent back to it (B lost its log): this computer's again.
        b.RecordPlay(Song("Mine"));
        var mine = PlaySync.Outgoing(b.Events[^1], b.Events[^1].TrackId, "desktop-b");
        var c = Log("s3");
        c.MergePlays(new[] { mine }, Array.Empty<RemovedPlay>(), "desktop-b");
        Assert.Null(c.Events[0].Device);
    }

    [Fact]
    public void PlaysFromTheWire_AreChecked_AndANewerBuildsMembersTravel()
    {
        var now = DateTime.UtcNow;
        var good = new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = "Song", PlayedAtUtc = now.AddDays(1) };
        // A member this build does not know (the stand-in used to be "PlaylistId", which a play has for real now).
        good.ExtensionData = new Dictionary<string, JsonElement> { ["SomethingNewer"] = JsonDocument.Parse("\"abc\"").RootElement };
        var json = PlaySync.PlaysToJson(new[]
        {
            good,
            new PlayHistoryEvent { TrackId = Guid.NewGuid(), Title = "No id", PlayedAtUtc = now },
            new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = "Too old", PlayedAtUtc = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        });
        json.Add(JsonNode.Parse("{\"Id\":\"not a guid\"}"));

        var plays = PlaySync.ReadPlays(JsonNode.Parse(json.ToJsonString()), now);

        var play = Assert.Single(plays);
        Assert.Equal(good.Id, play.Id);
        Assert.Equal(now, play.PlayedAtUtc); // a time ahead of this computer's clock is now
        Assert.Equal("abc", play.ExtensionData!["SomethingNewer"].GetString());
    }

    [Fact]
    public void ARemovedPlay_ComesOffItsSongsCount_AndLastPlayedGoesBack()
    {
        var song = Song("One");
        var log = Log("u");
        var t1 = DateTime.UtcNow.AddHours(-2);
        var t2 = DateTime.UtcNow.AddHours(-1);
        log.RecordPlay(song, t1);
        log.RecordPlay(song, t2);
        song.PlayCount = 7; // plays from before the log count too
        song.LastPlayed = t2;

        var removed = log.RemovePlays(new[] { log.Events[^1].Id!.Value });
        var changed = PlaySync.Uncount(id => id == song.Id ? song : null, removed, log.Events);

        Assert.Same(song, Assert.Single(changed));
        Assert.Equal(6, song.PlayCount);
        Assert.Equal(t1, song.LastPlayed);

        // An older play removed: "last played" stays.
        log.RecordPlay(song, t2);
        song.LastPlayed = t2;
        removed = log.RemovePlays(new[] { log.Events[0].Id!.Value });
        PlaySync.Uncount(id => id == song.Id ? song : null, removed, log.Events);
        Assert.Equal(5, song.PlayCount);
        Assert.Equal(t2, song.LastPlayed);
    }

    /// <summary>
    /// 12-13: the plays a merge adds that count on their songs (PlaySync.Count): another
    /// computer's, new to this log. Not this computer's own sent back (counted when played), not
    /// one already here or removed, and at the cap not one older than every play here (one this log
    /// trimmed, already in the count).
    /// </summary>
    [Fact]
    public void AMerge_CountsTheOtherComputersNewPlays_Once()
    {
        var now = DateTime.UtcNow;
        var song = Song("One");
        var log = new PlayHistoryService(Path.Combine(_dir, "c", "play_history.json"), maxEvents: 3);
        log.RecordPlay(song, now.AddHours(-3));
        log.RecordPlay(song, now.AddHours(-2));
        var removed = log.Events[0].Id!.Value;
        log.RemovePlays(new[] { removed });
        PlayHistoryEvent Theirs(DateTime at, string device = "desktop-a", Guid? id = null) =>
            new() { Id = id ?? Guid.NewGuid(), TrackId = song.Id, Title = "One", PlayedAtUtc = at, Device = device };
        var known = PlaySync.Outgoing(log.Events[0], song.Id, "desktop-b");
        var fresh = Theirs(now.AddHours(-1));
        var mine = Theirs(now.AddMinutes(-30), "desktop-b");

        var result = log.MergePlays(new[] { known, fresh, mine, Theirs(now.AddHours(-3), id: removed) }, Array.Empty<RemovedPlay>(), "desktop-b");

        Assert.Equal(2, result.Added);
        Assert.Equal(fresh.Id, Assert.Single(result.Counted!).Id);
        Assert.Equal(3, log.Events.Count);
        song.PlayCount = 2;
        song.LastPlayed = now.AddHours(-2);
        Assert.Same(song, Assert.Single(PlaySync.Count(id => id == song.Id ? song : null, result.Counted!)));
        Assert.Equal((3, fresh.PlayedAtUtc), (song.PlayCount, song.LastPlayed));

        // At the cap: an older play the log lacks went out of it here (trimmed), it does not count.
        var trimmedBack = Theirs(now.AddDays(-1));
        var newer = Theirs(now.AddMinutes(-1));
        result = log.MergePlays(new[] { trimmedBack, newer }, Array.Empty<RemovedPlay>(), "desktop-b");
        Assert.Equal(newer.Id, Assert.Single(result.Counted!).Id);
    }

    /// <summary>A computer from before play sync answers "Unknown method" (error 0): the link
    /// reads that as too old and goes on with the rest of the sync.</summary>
    [Fact]
    public void AnOlderComputer_WithoutPlaySync_IsOutdated_NotAFailure()
    {
        foreach (var method in new[] { Noctis.Mobile.Services.Account.NoctisServerClient.PlaysMethod, Noctis.Mobile.Services.Account.NoctisServerClient.PushPlaysMethod })
            Assert.Equal(Noctis.Mobile.Services.Account.NoctisErrorKind.Outdated,
                Noctis.Mobile.Services.Account.NoctisServerClient.MapError(0, signingIn: false, method).Kind);
        Assert.Equal(Noctis.Mobile.Services.Account.NoctisErrorKind.Server,
            Noctis.Mobile.Services.Account.NoctisServerClient.MapError(0, signingIn: false, "getNoctisSyncChanges").Kind);
    }

    [Fact]
    public async Task APhonesPlay_IsLoggedAsThePhones()
    {
        var log = Log("p");
        log.RecordPlay(Song("One"), DateTime.UtcNow, "phone-1234abcd");
        log.NameDevices(new Dictionary<string, string> { ["phone-1234abcd"] = "Galaxy" });
        await log.FlushAsync();

        var reloaded = Log("p");
        Assert.Equal("phone-1234abcd", Assert.Single(reloaded.Events).Device);
        Assert.Equal("Galaxy", reloaded.DeviceNames["phone-1234abcd"]);
    }

    /// <summary>Lead 12-05: the saved Wrap periods are rebuilt for the time span plays left or
    /// came into (MainWindowViewModel listens), so the log has to say which span that was.</summary>
    [Fact]
    public void RemovedAndArrivedPlays_AnnounceTheTimeSpanTheyTouch()
    {
        var log = Log("a");
        var song = Song("One");
        var t1 = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);
        log.RecordPlay(song, t1);
        log.RecordPlay(song, t2);
        log.RecordPlay(song, t3);
        var seen = new List<(DateTime From, DateTime To, bool Arrived)>();
        log.PlaysChanged += (from, to, arrived) => seen.Add((from, to, arrived));

        // Removed here: the first to the last removed play.
        log.RemovePlays(log.Events.Where(e => e.PlayedAtUtc <= t2).Select(e => e.Id!.Value).ToList());
        Assert.Equal((t1, t2, false), Assert.Single(seen));

        // Nothing removed, nothing announced.
        seen.Clear();
        log.RemovePlays(new[] { Guid.NewGuid() });
        Assert.Empty(seen);

        // From another computer: its plays arrive (their span), and its removal takes April's out.
        var other = Log("b");
        var a1 = new DateTime(2025, 12, 30, 8, 0, 0, DateTimeKind.Utc);
        var a2 = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
        other.RecordPlay(song, a1);
        other.RecordPlay(song, a2);
        var removedThere = new RemovedPlay(log.Events[0].Id!.Value, t3);
        log.MergePlays(other.Events.ToList(), new[] { removedThere }, ownDevice: null);
        Assert.Equal(2, seen.Count);
        Assert.Contains((t3, t3, false), seen);
        Assert.Contains((a1, a2, true), seen);

        // The same plays again change nothing: nothing announced.
        seen.Clear();
        log.MergePlays(other.Events.ToList(), new[] { removedThere }, ownDevice: null);
        Assert.Empty(seen);
    }
}
