using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Noctis.Mobile.Services.Account;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services.Server;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 Discord #mobile-beta, against the real server and ledger: playlists made on the phone go to
/// the computer (Duckyvictus 12-01, 12-07), one made on both sides under one name becomes one (12-03,
/// two "Chill"), both sides' changes to one playlist are both kept, a phone song in a synced playlist,
/// and Only Songs on This Phone (DendyAly 12-08, 12-10).
/// </summary>
public partial class NoctisAccountServiceTests
{
    private async Task<Playlist> PhonePlaylistAsync(Guid id) =>
        (await _phonePersistence.LoadPlaylistsAsync()).Single(p => p.Id == id);

    private static string Key(string name) => name.Trim().ToUpperInvariant();

    [Fact]
    public async Task APlaylistMadeOnThePhone_ReachesTheComputer_AndChangesGoBothWays()
    {
        var ct = TestContext.Current.CancellationToken;
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);

        var trip = await tab.CreatePlaylistAsync("Road trip");
        await tab.AddToPlaylistAsync(trip, new[] { Phone(_t2) });
        Assert.False(svc.IsSyncedPlaylist(trip.Id));                 // not sent yet
        var result = await svc.SyncNowAsync(ct);

        Assert.Equal(2, result.Playlists);
        Assert.True(svc.IsSyncedPlaylist(trip.Id));
        var desk = _deskPersistence.Playlists.Single(p => p.Id == trip.Id);   // under the phone's id
        Assert.Equal("Road trip", desk.Name);
        Assert.Equal(new[] { _t2.Id }, desk.TrackIds);

        // The computer adds a song: the phone gets it.
        await Task.Delay(20, ct);
        desk.TrackIds = new List<Guid> { _t2.Id, _t1.Id };
        desk.ModifiedAt = DateTime.UtcNow;
        await svc.SyncNowAsync(ct);
        Assert.Equal(new[] { _t2.Id, _t1.Id }, (await PhonePlaylistAsync(trip.Id)).TrackIds);

        // The phone renames it and takes a song out: the computer follows.
        await Task.Delay(20, ct);
        await tab.ReloadPlaylistsAsync();
        var held = tab.Playlists.Single(p => p.Id == trip.Id);
        await tab.RenamePlaylistAsync(held, "Road trip 2");
        await tab.RemoveFromPlaylistAsync(held, new[] { Phone(_t2) });
        await svc.SyncNowAsync(ct);
        desk = _deskPersistence.Playlists.Single(p => p.Id == trip.Id);
        Assert.Equal("Road trip 2", desk.Name);
        Assert.Equal(new[] { _t1.Id }, desk.TrackIds);
        Assert.Single(_deskPersistence.Playlists, p => p.Name.StartsWith("Road trip", StringComparison.Ordinal));
        Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Name.StartsWith("Road trip", StringComparison.Ordinal));
        Assert.Equal(0, (await svc.SyncNowAsync(ct)).StateChangesPushed);      // settled

        // Deleted on the phone: deleted on the computer.
        svc.RecordPlaylistDeleted(trip.Id);
        await tab.DeletePlaylistAsync(held);
        await svc.SyncNowAsync(ct);
        Assert.DoesNotContain(_deskPersistence.Playlists, p => p.Id == trip.Id);
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == trip.Id);
    }

    /// <summary>Both sides changed a playlist before the next sync: the older change was dropped whole
    /// (last writer wins), a song added on one side lost to a rename on the other.</summary>
    [Fact]
    public async Task BothSidesChangeAPlaylist_BeforeTheNextSync_NeitherChangeIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);                                   // Desk mix: Alpha, Gamma

        await Task.Delay(20, ct);
        var desk = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        desk.Name = "Renamed on the computer";
        desk.TrackIds = new List<Guid> { _t1.Id };                     // Gamma out
        desk.ModifiedAt = DateTime.UtcNow;
        await Task.Delay(20, ct);
        var tab = await LibraryTabAsync();
        await tab.AddToPlaylistAsync(tab.Playlists.Single(p => p.Id == _deskMixId), new[] { Phone(_t2) });   // later: Beta in

        await svc.SyncNowAsync(ct);

        desk = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        Assert.Equal("Renamed on the computer", desk.Name);
        Assert.Equal(new[] { _t1.Id, _t2.Id }, desk.TrackIds);
        var phone = await PhonePlaylistAsync(_deskMixId);
        Assert.Equal("Renamed on the computer", phone.Name);
        Assert.Equal(new[] { _t1.Id, _t2.Id }, phone.TrackIds);
        Assert.Equal(0, (await svc.SyncNowAsync(ct)).StateChangesPushed);
    }

    [Fact]
    public void MergeTrackIds_KeepsBothSidesAdditionsAndRemovals_TheNewerOrderFirst()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid(), e = Guid.NewGuid();
        var agreed = new[] { a, b, c };
        var mine = new[] { c, a, b, d };          // reordered, d added
        var theirs = new[] { a, c, e };           // b out, e added

        Assert.Equal(new[] { c, a, d, e }, NoctisAccountService.MergeTrackIds(agreed, mine, theirs, mineNewer: true));
        Assert.Equal(new[] { a, c, e, d }, NoctisAccountService.MergeTrackIds(agreed, mine, theirs, mineNewer: false));
        // A song both took out stays out; one both put in is there once.
        Assert.Equal(new[] { a, d }, NoctisAccountService.MergeTrackIds(agreed, new[] { a, d }, new[] { a, d }, mineNewer: true));
    }

    /// <summary>Discord 12-03 (Duckyvictus): two "Chill" on the phone, one made on the phone and one on
    /// the computer, "they did not merge". Now they become the computer's one, with both sides' songs.</summary>
    [Fact]
    public async Task SameNamedPlaylists_MadeOnBothSides_BecomeOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var chill = new Playlist { Name = "Chill", TrackIds = { _t2.Id, _t3.Id }, ModifiedAt = DateTime.UtcNow.AddMinutes(-5), IsPinned = true };
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { chill });
        var deskChill = new Playlist { Name = "chill ", TrackIds = { _t1.Id, _t3.Id }, ModifiedAt = DateTime.UtcNow.AddMinutes(-10) };
        _deskPersistence.Playlists.Add(deskChill);
        var svc = await SignedInAsync();

        var result = await svc.SyncNowAsync(ct);

        var phone = await _phonePersistence.LoadPlaylistsAsync();
        var one = Assert.Single(phone, p => Key(p.Name) == "CHILL");
        Assert.Equal(deskChill.Id, one.Id);
        Assert.Equal(new[] { _t2.Id, _t3.Id, _t1.Id }, one.TrackIds);            // the newer one's songs first, each once
        Assert.True(one.IsPinned);
        Assert.Equal(new[] { _t2.Id, _t3.Id, _t1.Id }, _deskPersistence.Playlists.Single(p => p.Id == deskChill.Id).TrackIds);
        Assert.Single(_deskPersistence.Playlists, p => Key(p.Name) == "CHILL");
        Assert.DoesNotContain(_desk.AppliedPlaylists, a => a.Id == chill.Id);
        Assert.Equal(2, result.Playlists);
        Assert.True(svc.IsSyncedPlaylist(deskChill.Id));

        // The phone had its own copy in it: sign-out leaves it on the phone.
        await svc.SignOutAsync(removeDownloads: false, ct);
        Assert.Contains(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == deskChill.Id);
        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
    }

    /// <summary>Two of one name on one side are two playlists made on purpose: never merged.</summary>
    [Fact]
    public async Task TwoOfOneNameOnOneSide_AreNeverMerged()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new Playlist { Name = "Chill", TrackIds = { _t2.Id } };
        var second = new Playlist { Name = "Chill", TrackIds = { _t3.Id } };
        await _phonePersistence.SavePlaylistsAsync(new List<Playlist> { first, second });
        var deskChill = new Playlist { Name = "Chill", TrackIds = { _t1.Id }, ModifiedAt = DateTime.UtcNow.AddMinutes(-10) };
        _deskPersistence.Playlists.Add(deskChill);
        var svc = await SignedInAsync();

        await svc.SyncNowAsync(ct);

        Assert.Equal(3, _deskPersistence.Playlists.Count(p => p.Name == "Chill"));
        Assert.Equal(3, (await _phonePersistence.LoadPlaylistsAsync()).Count(p => p.Name == "Chill"));
        Assert.Equal(new[] { _t1.Id }, _deskPersistence.Playlists.Single(p => p.Id == deskChill.Id).TrackIds);

        // A "Chill" made on the phone while the computer's one is already here is one of its own too.
        var tab = await LibraryTabAsync();
        var later = await tab.CreatePlaylistAsync("Desk mix");
        await svc.SyncNowAsync(ct);
        Assert.Contains(_deskPersistence.Playlists, p => p.Id == later.Id);
        Assert.Equal(2, _deskPersistence.Playlists.Count(p => p.Name == "Desk mix"));
    }

    /// <summary>A phone that synced before this rule has the computer's "Chill" and its own one side by
    /// side (the tester's screenshot): the first sync under the rule makes them one.</summary>
    [Fact]
    public async Task ATwinFromBeforeThisRule_BecomesOne_AtTheNextSync()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var tab = await LibraryTabAsync();
        var mine = await tab.CreatePlaylistAsync("Desk mix");
        await tab.AddToPlaylistAsync(mine, new[] { Phone(_t2) });
        var syncFile = Path.Combine(AccountDir, "sync.json");
        File.WriteAllText(syncFile, File.ReadAllText(syncFile).Replace("\"playlistsMerged\":true", "\"playlistsMerged\":false"));

        var updated = Restart();
        await updated.SyncNowAsync(ct);

        var one = Assert.Single(await _phonePersistence.LoadPlaylistsAsync(), p => p.Name == "Desk mix");
        Assert.Equal(_deskMixId, one.Id);
        Assert.Equal(new[] { _t2.Id, _t1.Id, _t3.Id }, one.TrackIds);
        Assert.Equal(new[] { _t2.Id, _t1.Id, _t3.Id }, _deskPersistence.Playlists.Single(p => p.Id == _deskMixId).TrackIds);
        Assert.DoesNotContain(_deskPersistence.Playlists, p => p.Id == mine.Id);
    }

    [Fact]
    public async Task SignOut_KeepsThePlaylistsThePhoneMade_AndSigningInAgainMakesNoSecondCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        var trip = await tab.CreatePlaylistAsync("Road trip");
        await svc.SyncNowAsync(ct);
        Assert.True(svc.IsSyncedPlaylist(trip.Id));

        await svc.SignOutAsync(removeDownloads: false, ct);
        var lists = await _phonePersistence.LoadPlaylistsAsync();
        Assert.Contains(lists, p => p.Id == trip.Id);
        Assert.DoesNotContain(lists, p => p.Id == _deskMixId);

        var again = await SignedInAsync();
        await again.SyncNowAsync(ct);
        lists = await _phonePersistence.LoadPlaylistsAsync();
        Assert.Single(lists, p => p.Name == "Road trip");
        Assert.Contains(lists, p => p.Id == _deskMixId);
        Assert.Single(_deskPersistence.Playlists, p => p.Name == "Road trip");

        // Still the phone's after that sign-in: the next sign-out leaves it too.
        await again.SignOutAsync(removeDownloads: false, ct);
        Assert.Contains(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == trip.Id);
    }

    /// <summary>A song only the phone has, in a synced playlist: it goes up as the phone's id (the
    /// computer keeps it, unseen, so a change made there never drops it), and once the computer has the
    /// song (sent from the phone, or added there) the computer's playlist names the computer's song.</summary>
    [Fact]
    public async Task APhoneSongInASyncedPlaylist_StaysInIt_AndTheComputerNamesItsOwnCopyOnceItHasOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var local = await PhoneHasDesktopGammaAsync();
        _desk.Show(_t1, _t2);                                          // the computer has no Gamma yet
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.Null(svc.DesktopIdOf(local));

        var mine = await tab.CreatePlaylistAsync("Mine");
        await tab.AddToPlaylistAsync(mine, new[] { local, Phone(_t1) });
        await svc.SyncNowAsync(ct);
        var desk = _deskPersistence.Playlists.Single(p => p.Id == mine.Id);
        Assert.Equal(new[] { local.Id, _t1.Id }, desk.TrackIds);

        // A change on the computer keeps it, on both.
        await Task.Delay(20, ct);
        desk.TrackIds = desk.TrackIds.Append(_t2.Id).ToList();
        desk.ModifiedAt = DateTime.UtcNow;
        await svc.SyncNowAsync(ct);
        Assert.Equal(new[] { local.Id, _t1.Id, _t2.Id }, (await PhonePlaylistAsync(mine.Id)).TrackIds);

        // The computer gets the song: its copy of the playlist names it.
        _desk.Show(_t1, _t2, _t3);
        await svc.SyncNowAsync(ct);
        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));
        Assert.Equal(new[] { _t3.Id, _t1.Id, _t2.Id }, _deskPersistence.Playlists.Single(p => p.Id == mine.Id).TrackIds);
        Assert.Equal(new[] { local.Id, _t1.Id, _t2.Id }, (await PhonePlaylistAsync(mine.Id)).TrackIds);
        Assert.Equal(0, (await svc.SyncNowAsync(ct)).StateChangesPushed);
    }

    /// <summary>A playlist made on the phone with a computer song in it: when the phone found its own copy
    /// of that song, the computer's row went and the song vanished from the playlist (only the computer's
    /// playlists were pointed at the phone's file).</summary>
    [Fact]
    public async Task APhonePlaylistsComputerSong_StaysInIt_WhenThePhoneFindsItsOwnCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        var mine = await tab.CreatePlaylistAsync("Mine");
        await tab.AddToPlaylistAsync(mine, new[] { Phone(_t3) });

        var local = await PhoneHasDesktopGammaAsync();
        await svc.SyncNowAsync(ct);

        Assert.Equal(_t3.Id, svc.DesktopIdOf(local));
        Assert.Null(_phoneLibrary.GetTrackById(_t3.Id));
        Assert.Equal(new[] { local.Id }, (await PhonePlaylistAsync(mine.Id)).TrackIds);
        Assert.Equal(new[] { _t3.Id }, _deskPersistence.Playlists.Single(p => p.Id == mine.Id).TrackIds);
    }

    /// <summary>A playlist deleted on the phone while the computer had signed it out (its key refused):
    /// the delete was not recorded, and the first sync after signing in again brought it back.</summary>
    [Fact]
    public async Task APlaylistDeletedWhileTheComputerHadSignedThePhoneOut_StaysDeleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        Assert.True(_users.RevokeDevice("alice", svc.DeviceId));
        await Assert.ThrowsAsync<NoctisServerException>(() => svc.SyncNowAsync(ct));
        Assert.True(svc.WasSignedOutByComputer);

        var tab = await LibraryTabAsync();
        svc.RecordPlaylistDeleted(_deskMixId);                          // what ShellViewModel.DeletePlaylistAsync does
        await tab.DeletePlaylistAsync(tab.Playlists.Single(p => p.Id == _deskMixId));
        var fingerprint = await svc.ProbeFingerprintAsync(_url, ct);
        await svc.SignInAsync(_url, "alice", "correct horse", fingerprint, ct);
        await svc.SyncNowAsync(ct);

        Assert.DoesNotContain(await _phonePersistence.LoadPlaylistsAsync(), p => p.Id == _deskMixId);
        Assert.DoesNotContain(_deskPersistence.Playlists, p => p.Id == _deskMixId);
    }

    /// <summary>DendyAly 12-08, 12-10: "stop the mobile app syncing my pc library but keep the playlists
    /// and liked". The computer's songs the phone has not downloaded leave its library; playlists and
    /// favorites still sync for the songs it has; off again, they come back without their covers being
    /// fetched again.</summary>
    [Fact]
    public async Task OnlySongsOnThisPhone_KeepsTheComputersSongsOff_PlaylistsAndFavoritesStillSync()
    {
        var ct = TestContext.Current.CancellationToken;
        _desk.SecondHasCover = true;
        var tab = await LibraryTabAsync();
        var svc = await SignedInAsync();
        await svc.SyncNowAsync(ct);
        await svc.DownloadAsync(new[] { Phone(_t1) }, ct);
        var secondCover = _phonePersistence.GetArtworkPath(AlbumB);
        Assert.True(File.Exists(secondCover));

        await _phonePersistence.UpdateSettingsAsync(s => s.MobilePhoneSongsOnly = true);
        var result = await svc.SyncNowAsync(ct);

        Assert.Equal(new[] { _t1.Id }, _phoneLibrary.Tracks.Where(t => t.SourceType == SourceType.NoctisServer).Select(t => t.Id));
        Assert.Equal(1, result.Songs);
        Assert.True(File.Exists(secondCover));                         // kept for when it is switched off
        var mix = await PhonePlaylistAsync(_deskMixId);
        Assert.Equal(new[] { _t1.Id, _t3.Id }, mix.TrackIds);         // Gamma stays in it, unseen
        Assert.Equal(1, tab.PlaylistSongCount(mix));

        // Favorites still follow, for the songs the phone has.
        _t1.IsFavorite = true;
        _sync.RecordTrackStates(new[] { _t1 });
        await svc.SyncNowAsync(ct);
        Assert.True(Phone(_t1).IsFavorite);

        // A playlist edit on the phone keeps the songs it does not show.
        await Task.Delay(20, ct);
        await tab.ReloadPlaylistsAsync();
        await tab.RenamePlaylistAsync(tab.Playlists.Single(p => p.Id == _deskMixId), "Phone named");
        await svc.SyncNowAsync(ct);
        var desk = _deskPersistence.Playlists.Single(p => p.Id == _deskMixId);
        Assert.Equal("Phone named", desk.Name);
        Assert.Equal(new[] { _t1.Id, _t3.Id }, desk.TrackIds);

        // Off again: the songs come back with the next sync, no cover fetched again.
        await _phonePersistence.UpdateSettingsAsync(s => s.MobilePhoneSongsOnly = false);
        lock (_coverSizes) _coverSizes.Clear();
        result = await svc.SyncNowAsync(ct);
        Assert.Equal(3, result.Songs);
        Assert.NotNull(Phone(_t3));
        Assert.True(Phone(_t3).IsFavorite);
        lock (_coverSizes) Assert.Empty(_coverSizes);
    }
}

/// <summary>Account › Only Songs on This Phone over a fake account service.</summary>
public class MobileAccountPhoneSongsOnlyTests
{
    [Fact]
    public async Task TheSwitch_IsSaved_AndASyncAppliesItAtOnce()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new MobileAccountTests.FakeAccount { Account = MobileAccountTests.FakeAccount.SignedInAs() };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Account = account,
            Marshal = a => a(),
            TintFactory = rig.Shell.TintFactory,
        };
        var page = new AccountPageViewModel(shell, account);
        Assert.False(page.PhoneSongsOnly);
        Assert.True(page.ShowsDownloadEverything);

        page.PhoneSongsOnly = true;
        await page.PendingPhoneSongsSave;

        Assert.True((await rig.Persistence.LoadSettingsAsync()).MobilePhoneSongsOnly);
        Assert.Equal(1, account.Syncs);
        Assert.False(page.ShowsDownloadEverything);                    // nothing for it to fetch

        // Opened again: the switch shows what was saved.
        var again = new AccountPageViewModel(shell, account);
        var start = Environment.TickCount64;
        while (!again.PhoneSongsOnly && Environment.TickCount64 - start < 5000) await Task.Delay(20);
        Assert.True(again.PhoneSongsOnly);
        Assert.Equal(1, account.Syncs);                                // showing it syncs nothing
    }
}
