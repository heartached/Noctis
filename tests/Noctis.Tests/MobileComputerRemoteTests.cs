using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Mobile.Services.Account;
using Noctis.Mobile.ViewModels;
using Xunit;
using FakeAccount = Noctis.Tests.MobileAccountTests.FakeAccount;

namespace Noctis.Tests;

/// <summary>
/// Settings › Account › Remote: the phone driving the computer's own player. The page asks only
/// while it is seen and stops for good when closed; the client's wire format (key in the header,
/// form POST, capped parsing) and error kinds.
/// </summary>
public class MobileComputerRemoteTests
{
    private static readonly Guid SongId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AlbumId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid NextId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    /// <summary>The page's wait between asks, released by the test.</summary>
    private sealed class Clock
    {
        private TaskCompletionSource? _pending;
        public List<TimeSpan> Waits { get; } = new();
        public bool IsWaiting => _pending is { Task.IsCompleted: false };

        public Task Delay(TimeSpan wait, CancellationToken ct)
        {
            Waits.Add(wait);
            var tcs = new TaskCompletionSource();
            _pending = tcs;
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        }

        public void Tick() => _pending!.SetResult();
    }

    private static ComputerPlayback Playing(bool playing = true, int upNext = 1) => new(
        new ComputerTrack(SongId, AlbumId, "Song", "Artist", "Album", 200_000),
        playing, 42_000, 200_000, 65, false, ComputerRepeat.Off,
        Enumerable.Range(0, upNext).Select(i => new ComputerTrack(i == 0 ? NextId : Guid.NewGuid(), null, "Next " + i, "B", "C", 1000)).ToList(),
        upNext + 3);

    private static (ShellViewModel Shell, FakeAccount Account, ComputerRemotePageViewModel Page, Clock Clock) Open(
        MobileFixtures.Rig rig, ComputerPlayback? playback = null, Func<long>? nowMs = null)
    {
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = playback ?? Playing(), CoverPath = "/covers/a.jpg" };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Account = account,
            Marshal = a => a(),
            TintFactory = rig.Shell.TintFactory,
        };
        shell.OpenAccountCommand.Execute(null);
        var clock = new Clock();
        // A still clock unless the test runs one: the playhead stays where the answers put it.
        var page = new ComputerRemotePageViewModel(shell, account, clock.Delay, nowMs ?? (() => 0));
        shell.Navigate(page);
        return (shell, account, page, clock);
    }

    /// <summary>Lets queued continuations run until <paramref name="done"/> (at most a few seconds).</summary>
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    // ── Lag (Discord #mobile-beta 12-08: "maybe fixing the pc to mobile controls", "a bit of lag") ──

    /// <summary>A poll that left before a press and landed while the press was still on its way
    /// put the old state back: Play/Pause flipped to the new glyph, back to the old one when the
    /// poll landed, and to the new one again with the press's answer (a seek bar or volume let go
    /// jumped back and forth the same way). An ask that may not include a press is not applied.</summary>
    [AvaloniaFact]
    public async Task APollInFlightDuringAPress_DoesNotSnapThePlayerBack()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, clock) = Open(rig, Playing(playing: true));
        var poll = new TaskCompletionSource<ComputerPlayback>();
        account.PlaybackHook = _ => poll.Task;
        clock.Tick();                                                       // a poll leaves, unanswered
        var press = new TaskCompletionSource<ComputerPlayback>();
        account.CommandHook = _ => press.Task;

        var toggle = page.TogglePlayPauseCommand.ExecuteAsync(null);
        Assert.False(page.IsPlaying);                                       // the glyph answers at once
        poll.SetResult(Playing(playing: true));                             // the computer as it was before the press
        await Task.Yield();
        Assert.False(page.IsPlaying);                                       // was: back to playing
        press.SetResult(Playing(playing: false));
        await toggle;
        Assert.False(page.IsPlaying);

        // A seek let go: the bar stays where the finger left it while an older poll lands.
        var poll2 = new TaskCompletionSource<ComputerPlayback>();
        account.PlaybackHook = _ => poll2.Task;
        clock.Tick();
        var press2 = new TaskCompletionSource<ComputerPlayback>();
        account.CommandHook = _ => press2.Task;
        var seek = page.SeekAsync(150);
        poll2.SetResult(Playing(playing: false));                           // 0:42, from before the seek
        await Task.Yield();
        Assert.Equal(150, page.PositionSeconds, 3);
        press2.SetResult(Playing(playing: false) with { PositionMs = 150_000 });
        await seek;
        Assert.Equal(150, page.PositionSeconds, 3);
    }

    /// <summary>A press disabled its button until the computer answered (the generated command
    /// does not run twice at once), so the glyph went grey for each round trip and a second tap on
    /// Next in that time was dropped. The buttons stay live; presses go out one after another, in
    /// the order they were made, and only the last one's answer is shown.</summary>
    [AvaloniaFact]
    public async Task APressInFlight_LeavesTheButtonsLive_AndASecondTapFollowsInOrder()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, _) = Open(rig, Playing(playing: true));
        var answers = new List<TaskCompletionSource<ComputerPlayback>>();
        account.CommandHook = _ =>
        {
            var tcs = new TaskCompletionSource<ComputerPlayback>();
            answers.Add(tcs);
            return tcs.Task;
        };

        var first = page.NextCommand.ExecuteAsync(null);
        Assert.True(page.NextCommand.CanExecute(null));                     // was: false (a grey glyph) until the answer
        Assert.True(page.TogglePlayPauseCommand.CanExecute(null));
        var second = page.NextCommand.ExecuteAsync(null);
        var pause = page.TogglePlayPauseCommand.ExecuteAsync(null);
        Assert.Single(account.Commands);                                    // in order: the second waits for the first

        answers[0].SetResult(Playing(playing: true) with { Track = new ComputerTrack(NextId, null, "Second", "B", "C", 1000) });
        await first;
        await Until(() => account.Commands.Count == 2);
        Assert.Equal("Song", page.SongTitle);                               // more presses on their way: not shown yet
        Assert.False(page.IsPlaying);                                       // the pause's own glyph stays
        Assert.Equal(2, account.Commands.Count);
        var third = Guid.NewGuid();
        answers[1].SetResult(Playing(playing: true) with { Track = new ComputerTrack(third, null, "Third", "B", "C", 1000) });
        await second;
        await Until(() => account.Commands.Count == 3);
        answers[2].SetResult(Playing(playing: false) with { Track = new ComputerTrack(third, null, "Third", "B", "C", 1000) });
        await pause;

        Assert.Equal(new[] { "next", "next", "toggle" }, account.Commands.Select(c => c.Action));
        Assert.Equal("Third", page.SongTitle);
        Assert.False(page.IsPlaying);
    }

    /// <summary>The place moved only when an answer came, once a second plus the round trip, so
    /// the bar stepped and the elapsed time skipped a second now and then. Between answers it now
    /// runs on from the last one while the computer plays.</summary>
    [AvaloniaFact]
    public void ThePlayhead_RunsOnBetweenAnswers_WhilePlaying_AndHoldsWhilePaused()
    {
        using var rig = MobileFixtures.MakeRig();
        long now = 10_000;
        var (_, _, page, _) = Open(rig, Playing(playing: true), () => now);
        Assert.Equal(42, page.PositionSeconds, 3);

        now += 700;
        page.AdvancePlayhead();
        Assert.Equal(42.7, page.PositionSeconds, 3);
        Assert.Equal("00:42", page.ElapsedText);
        now += 400;
        page.AdvancePlayhead();
        Assert.Equal("00:43", page.ElapsedText);

        // An answer a hair behind the running place (the round trip) does not pull it back a second.
        page.Apply(Playing(playing: true) with { PositionMs = 42_900 }, withQueue: false, ticket: 1_000);
        Assert.Equal(43.1, page.PositionSeconds, 3);
        // One far off (a seek on the computer) is taken as it is.
        page.Apply(Playing(playing: true) with { PositionMs = 120_000 }, withQueue: false, ticket: 1_001);
        Assert.Equal(120, page.PositionSeconds, 3);

        // Dragged: left alone.
        page.IsSeeking = true;
        now += 500;
        page.AdvancePlayhead();
        Assert.Equal(120, page.PositionSeconds, 3);
        page.IsSeeking = false;

        // Paused: holds.
        page.Apply(Playing(playing: false) with { PositionMs = 121_000 }, withQueue: false, ticket: 1_002);
        now += 3_000;
        page.AdvancePlayhead();
        Assert.Equal(121, page.PositionSeconds, 3);

        // Never past the end.
        page.Apply(Playing(playing: true) with { PositionMs = 199_500 }, withQueue: false, ticket: 1_003);
        now += 5_000;
        page.AdvancePlayhead();
        Assert.Equal(200, page.PositionSeconds, 3);
    }

    /// <summary>Opening Remote while the computer played nothing showed "Nothing is playing on
    /// Studio PC" and no control at all: nothing could be started from the phone ("it's not working
    /// for me"). The hero now has Play, which starts the computer as its own Play button does (its
    /// Up Next, else its library shuffled).</summary>
    [AvaloniaFact]
    public async Task NothingPlaying_OffersPlay_ThatStartsTheComputer()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = new ComputerPlayback(null, false, 0, 0, 40, false, ComputerRepeat.Off, null, 0) };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var window = MobileFixtures.Mount(shell, out var view);
        try
        {
            var vm = new ComputerRemotePageViewModel(shell, account, new Clock().Delay);
            shell.Navigate(vm);
            window.UpdateLayout();
            var page = MobileFixtures.Find<Noctis.Mobile.Views.ComputerRemotePage>(view);
            var play = MobileFixtures.Named<Avalonia.Controls.Button>(page, "RemoteStartButton");
            Assert.True(play.IsEffectivelyVisible);
            Assert.Equal("Play", Avalonia.Automation.AutomationProperties.GetName(play));

            account.Playback = Playing();
            play.Command!.Execute(null);
            await Task.Yield();
            Assert.Equal("toggle", Assert.Single(account.Commands).Action);
            window.UpdateLayout();
            Assert.True(vm.ShowsPlayer);
            Assert.False(play.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Opening_AsksWithUpNext_ShowsTheComputersSong_ThenAsksOnceASecondWithout()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, clock) = Open(rig);

        Assert.Equal(new[] { true }, account.PlaybackAsks);
        Assert.Equal(RemoteStatus.Ready, page.Status);
        Assert.True(page.ShowsPlayer);
        Assert.Equal("Song", page.SongTitle);
        Assert.Equal("Artist", page.Artist);
        Assert.True(page.IsPlaying);
        Assert.Equal(42, page.PositionSeconds, 3);
        Assert.Equal(200, page.DurationSeconds, 3);
        Assert.Equal(0.65, page.VolumeLevel, 3);
        Assert.Equal("Up Next on Studio PC", page.UpNextTitle);
        Assert.Equal(NextId, Assert.Single(page.UpNext).Id);
        Assert.Equal(4, page.UpNextTotal);
        Assert.Equal("and 3 more", page.UpNextMoreText);
        Assert.Equal(new[] { AlbumId }, account.CoverAsks);
        Assert.Equal("/covers/a.jpg", page.ArtworkPath);
        Assert.Equal(ComputerRemotePageViewModel.PollInterval, Assert.Single(clock.Waits));

        clock.Tick();
        Assert.Equal(new[] { true, false }, account.PlaybackAsks);       // the queue only when it can have changed
        Assert.Single(account.CoverAsks);                                // same album: not fetched again
    }

    [AvaloniaFact]
    public async Task Closing_StopsEverything_AndNothingAsksAfterwards()
    {
        using var rig = MobileFixtures.MakeRig();
        var (shell, account, page, clock) = Open(rig);
        Assert.True(page.IsRunning);

        shell.GoBack();

        Assert.False(page.IsRunning);
        await page.Loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(clock.IsWaiting);                                    // the pending wait was cancelled
        var asks = account.PlaybackAsks.Count;
        shell.IsSuspended = true;
        shell.IsSuspended = false;                                        // a closed page never restarts
        Assert.Equal(asks, account.PlaybackAsks.Count);
        Assert.False(page.IsRunning);
    }

    [AvaloniaFact]
    public async Task Backgrounded_OrCoveredByNowPlaying_Stops_AndComesBackWithUpNext()
    {
        using var rig = MobileFixtures.MakeRig();
        var (shell, account, page, _) = Open(rig);

        shell.IsSuspended = true;
        Assert.False(page.IsRunning);
        await page.Loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        shell.IsSuspended = false;
        Assert.True(page.IsRunning);
        Assert.True(account.PlaybackAsks[^1]);                           // back on screen: Up Next re-read

        shell.IsNowPlayingOpen = true;
        Assert.False(page.IsRunning);
        shell.IsNowPlayingOpen = false;
        Assert.True(page.IsRunning);
    }

    /// <summary>A cover that failed (or whose fetch was cut off by leaving the page) is asked for
    /// again when the page comes back, not only with the next song: it stayed blank for the rest
    /// of a long song.</summary>
    [AvaloniaFact]
    public async Task AFailedCover_IsAskedAgain_WhenThePageComesBack()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing(), CoverError = new System.IO.IOException("reset") };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Account = account,
            Marshal = a => a(),
            TintFactory = rig.Shell.TintFactory,
        };
        shell.OpenAccountCommand.Execute(null);
        var page = new ComputerRemotePageViewModel(shell, account, new Clock().Delay);
        shell.Navigate(page);
        Assert.Null(page.ArtworkPath);
        Assert.Single(account.CoverAsks);

        account.CoverError = null;
        account.CoverPath = "/covers/a.jpg";
        shell.IsSuspended = true;
        await page.Loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        shell.IsSuspended = false;

        Assert.Equal(new[] { AlbumId, AlbumId }, account.CoverAsks);
        Assert.Equal("/covers/a.jpg", page.ArtworkPath);

        // A cover that is showing is not fetched again on the next return.
        shell.IsSuspended = true;
        await page.Loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        shell.IsSuspended = false;
        Assert.Equal(2, account.CoverAsks.Count);
    }

    [AvaloniaFact]
    public void AnotherPagePushedOverIt_Stops()
    {
        using var rig = MobileFixtures.MakeRig();
        var (shell, account, page, _) = Open(rig);
        shell.Navigate(new AccountPageViewModel(shell, account));
        Assert.False(page.IsRunning);
        shell.GoBack();
        Assert.True(page.IsRunning);
    }

    [AvaloniaFact]
    public void Unreachable_SaysSo_RetriesSlowly_AndRecovers()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount
        {
            Account = FakeAccount.SignedInAs(),
            PlaybackError = new NoctisServerException(NoctisErrorKind.Unreachable, "x"),
        };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var clock = new Clock();
        var page = new ComputerRemotePageViewModel(shell, account, clock.Delay);
        shell.Navigate(page);

        Assert.Equal(RemoteStatus.Unreachable, page.Status);
        Assert.True(page.ShowsMessage);
        Assert.False(page.ShowsPlayer);
        Assert.True(page.CanRetry);
        Assert.Equal("Can't reach Studio PC", page.MessageTitle);
        Assert.False(string.IsNullOrWhiteSpace(page.MessageText));
        Assert.Equal(ComputerRemotePageViewModel.RetryInterval, clock.Waits[^1]);
        Assert.True(page.IsRunning);                                     // still asking, slowly, while seen

        account.PlaybackError = null;
        account.Playback = Playing();
        clock.Tick();
        Assert.Equal(RemoteStatus.Ready, page.Status);
        Assert.True(page.ShowsPlayer);
    }

    /// <summary>A computer that answered, but with an HTTP error or something unreadable, read as
    /// "Can't reach Studio PC … check that Noctis is open and on the same Wi-Fi": it was reached,
    /// and the Wi-Fi advice sent people the wrong way. Now it says the computer answered with an
    /// error (a mismatched update, most often) and keeps asking slowly, as for unreachable.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnErrorAnswer_IsNotCalledUnreachable(bool serverError)
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount
        {
            Account = FakeAccount.SignedInAs(),
            PlaybackError = serverError ? new NoctisServerException(NoctisErrorKind.Server, "The server answered HTTP 500.") : new InvalidOperationException("bad json"),
        };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var clock = new Clock();
        var page = new ComputerRemotePageViewModel(shell, account, clock.Delay);
        shell.Navigate(page);

        Assert.Equal(RemoteStatus.ServerError, page.Status);
        Assert.Equal("Something went wrong talking to Studio PC", page.MessageTitle);
        Assert.Equal("Studio PC answered with an error. Update Noctis on it, then try again.", page.MessageText);
        Assert.True(page.CanRetry);
        Assert.Equal(ComputerRemotePageViewModel.RetryInterval, clock.Waits[^1]);
        Assert.True(page.IsRunning);

        account.PlaybackError = null;
        account.Playback = Playing();
        clock.Tick();
        Assert.Equal(RemoteStatus.Ready, page.Status);
    }

    [AvaloniaTheory]
    [InlineData(NoctisErrorKind.RemoteNotAllowed, RemoteStatus.NotAllowed)]
    [InlineData(NoctisErrorKind.Outdated, RemoteStatus.Outdated)]
    public void NotAllowedOrTooOld_StopsAsking_UntilTryAgain(NoctisErrorKind kind, RemoteStatus status)
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, clock) = Open(rig);
        account.PlaybackError = new NoctisServerException(kind, "x");
        clock.Tick();

        Assert.Equal(status, page.Status);
        Assert.False(page.IsRunning);
        Assert.Contains("Studio PC", page.MessageText);
        if (status == RemoteStatus.NotAllowed)   // what to do, not just what is refused
            Assert.Equal("Only the main account on Studio PC can control what it plays. Sign out here, then scan the QR code in Noctis on Studio PC to sign in with that account.", page.MessageText);
        var asks = account.PlaybackAsks.Count;

        account.PlaybackError = null;
        page.RetryCommand.Execute(null);
        Assert.Equal(asks + 1, account.PlaybackAsks.Count);
        Assert.Equal(RemoteStatus.Ready, page.Status);
        Assert.True(page.IsRunning);
    }

    /// <summary>A computer whose security code changed (and that none of its other addresses
    /// answers as the pinned one) read as "Can't reach … Check that Noctis is open", every 4 s for
    /// ever: nothing told the user the fix is signing in again.</summary>
    [AvaloniaFact]
    public void CertificateChanged_SaysSo_AndStopsAsking()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, clock) = Open(rig);
        account.PlaybackError = new NoctisServerException(NoctisErrorKind.CertificateChanged, "x");
        clock.Tick();

        Assert.Equal(RemoteStatus.CertificateChanged, page.Status);
        Assert.Equal(Noctis.Localization.Loc.T("Mobile.Account.Error.CertificateChanged"), page.MessageText);
        Assert.False(page.IsRunning);
        Assert.True(page.CanRetry);
    }

    [AvaloniaFact]
    public async Task Presses_GoToTheComputer_NotThePhonesPlayer()
    {
        using var rig = MobileFixtures.MakeRig();
        var (shell, account, page, _) = Open(rig, Playing(playing: false));
        var phoneTrack = shell.Player.CurrentTrack;
        var phoneState = shell.Player.IsPlaying;

        var toggle = page.TogglePlayPauseCommand.ExecuteAsync(null);
        await toggle;
        await page.NextCommand.ExecuteAsync(null);
        await page.PreviousCommand.ExecuteAsync(null);
        await page.ToggleShuffleCommand.ExecuteAsync(null);
        await page.CycleRepeatCommand.ExecuteAsync(null);
        await page.PlayUpNextCommand.ExecuteAsync(page.UpNext[0]);
        page.IsSeeking = true;
        await page.SeekAsync(61.5);
        await page.SetVolumeAsync(0.304);

        Assert.Equal(new[] { "toggle", "next", "previous", "shuffle", "repeat", "jump", "seek", "volume" }, account.Commands.Select(c => c.Action));
        Assert.Equal(("index", "0", "tr-" + NextId.ToString("N")), (account.Commands[5].Name, account.Commands[5].Value, account.Commands[5].Id));
        Assert.Equal("61500", account.Commands[6].Value);
        Assert.Equal("30", account.Commands[7].Value);
        Assert.False(page.IsSeeking);

        // The phone's own player was never touched.
        Assert.Same(phoneTrack, shell.Player.CurrentTrack);
        Assert.Equal(phoneState, shell.Player.IsPlaying);
    }

    [AvaloniaFact]
    public async Task APressTheComputerRefuses_KeepsThePlayer_AndRereadsUpNext()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, account, page, clock) = Open(rig);
        account.CommandError = new NoctisServerException(NoctisErrorKind.Server, "70");

        await page.PlayUpNextCommand.ExecuteAsync(page.UpNext[0]);

        Assert.Equal(RemoteStatus.Ready, page.Status);
        clock.Tick();
        Assert.True(account.PlaybackAsks[^1]);
    }

    [AvaloniaFact]
    public void AnOlderAnswerLandingLate_IsIgnored_AndADraggedBarIsLeftAlone()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, _, page, _) = Open(rig);

        page.Apply(Playing() with { PositionMs = 90_000 }, withQueue: false, ticket: 100);
        page.Apply(Playing() with { PositionMs = 10_000, Playing = false }, withQueue: false, ticket: 99);
        Assert.Equal(90, page.PositionSeconds, 3);
        Assert.True(page.IsPlaying);

        page.IsSeeking = true;
        page.Apply(Playing() with { PositionMs = 120_000 }, withQueue: false, ticket: 101);
        Assert.Equal(90, page.PositionSeconds, 3);
    }

    [AvaloniaFact]
    public void NothingPlayingOnTheComputer_SaysSo()
    {
        using var rig = MobileFixtures.MakeRig();
        var (_, _, page, _) = Open(rig, new ComputerPlayback(null, false, 0, 0, 40, false, ComputerRepeat.Off, null, 0));
        Assert.True(page.ShowsNothingPlaying);
        Assert.False(page.ShowsPlayer);
        Assert.Equal("Nothing is playing on Studio PC", page.NothingPlayingText);
    }

    [AvaloniaFact]
    public void AccountPage_OffersTheRemote_ForASignedInPhone()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        shell.OpenAccountCommand.Execute(null);
        var accountPage = Assert.IsType<AccountPageViewModel>(shell.CurrentPage);
        // Who may use it, said before the first try (a phone of another account learned it only
        // from the Remote page's refusal).
        Assert.Equal("Play and skip on Studio PC. Main account only.", accountPage.RemoteHint);

        shell.OpenComputerRemoteCommand.Execute(null);
        var remote = Assert.IsType<ComputerRemotePageViewModel>(shell.CurrentPage);
        shell.OpenComputerRemoteCommand.Execute(null);                     // a second tap opens no second page
        Assert.Same(remote, shell.CurrentPage);
        shell.GoBack();
        Assert.False(remote.IsRunning);
    }

    [AvaloniaFact]
    public void TheView_ShowsThePlayer_ThenTheUnreachableHero()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var window = MobileFixtures.Mount(shell, out var view);
        try
        {
            shell.OpenAccountCommand.Execute(null);
            window.UpdateLayout();
            var accountView = MobileFixtures.Find<Noctis.Mobile.Views.AccountPage>(view);
            Assert.True(MobileFixtures.Named<Avalonia.Controls.Button>(accountView, "RemoteButton").IsEffectivelyVisible);

            var clock = new Clock();
            var vm = new ComputerRemotePageViewModel(shell, account, clock.Delay);
            shell.Navigate(vm);
            window.UpdateLayout();
            var page = MobileFixtures.Find<Noctis.Mobile.Views.ComputerRemotePage>(view);
            Assert.Equal("Song", MobileFixtures.Named<Avalonia.Controls.TextBlock>(page, "RemoteTitle").Text);
            Assert.True(MobileFixtures.Named<Avalonia.Controls.Border>(page, "PlayerCard").IsEffectivelyVisible);
            Assert.False(MobileFixtures.Named<Avalonia.Controls.StackPanel>(page, "RemoteMessage").IsEffectivelyVisible);

            account.PlaybackError = new NoctisServerException(NoctisErrorKind.Unreachable, "x");
            clock.Tick();
            window.UpdateLayout();
            Assert.False(MobileFixtures.Named<Avalonia.Controls.Border>(page, "PlayerCard").IsEffectivelyVisible);
            Assert.True(MobileFixtures.Named<Avalonia.Controls.Button>(page, "RetryButton").IsEffectivelyVisible);
            Assert.Equal("Can't reach Studio PC", MobileFixtures.Named<Avalonia.Controls.TextBlock>(page, "MessageTitleText").Text);
        }
        finally
        {
            window.Close();
        }
    }

    // ── Play on Computer (Discord #mobile-beta 11-29, Halil: "only one plays at a time") ──

    private static Noctis.Models.Track ComputerSong(string title)
    {
        var t = MobileFixtures.Song(title);
        t.FilePath = "noctis-remote://tr-" + t.Id.ToString("N");
        return t;
    }

    private static ShellViewModel ShellFor(MobileFixtures.Rig rig, FakeAccount account) =>
        new(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };

    /// <summary>The playing song's menu (Now Playing's ⋯): the phone's queue from the playing song
    /// goes to the computer at the phone's place (its own files, which the computer lacks, left
    /// out), the computer plays it, the phone pauses and the Remote shows the computer.</summary>
    [AvaloniaFact]
    public async Task PlayOnComputer_FromThePlayingSong_MovesThePhonesQueueOver_AndPausesThePhone()
    {
        var a = ComputerSong("A");
        var local = MobileFixtures.Song("Local");
        var b = ComputerSong("B");
        using var rig = MobileFixtures.MakeRig(new[] { a, local, b });
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = ShellFor(rig, account);
        shell.Player.PlayTracks(new[] { a, local, b }, 0);
        rig.Player.RaisePositionChanged(TimeSpan.FromSeconds(12));
        Assert.True(shell.Player.IsPlaying);

        shell.OpenNowPlayingMenuCommand.Execute(null);
        var sheet = shell.Sheet!;
        Assert.True(sheet.CanPlayOnComputer);
        Assert.Equal("Play on Studio PC", sheet.PlayOnComputerLabel);
        await sheet.PlayOnComputerCommand.ExecuteAsync(null);

        var c = Assert.Single(account.Commands);
        Assert.Equal("playQueue", c.Action);
        Assert.Equal($"tr-{a.Id:N},tr-{b.Id:N}", c.Value);
        Assert.Equal(new KeyValuePair<string, string>[] { new("current", $"tr-{a.Id:N}"), new("positionMs", "12000") }, c.More);
        Assert.False(shell.Player.IsPlaying);                              // only one plays
        Assert.Null(shell.Sheet);
        Assert.IsType<ComputerRemotePageViewModel>(shell.CurrentPage);
    }

    /// <summary>Another song's, an album's or a playlist's menu: its computer songs play there from
    /// the first, and whatever the phone plays goes on. A phone file alone has nothing to send.</summary>
    [AvaloniaFact]
    public async Task PlayOnComputer_FromAnotherMenu_SendsItsSongs_AndLeavesThePhonePlaying()
    {
        var a = ComputerSong("A");
        var b = ComputerSong("B");
        var local = MobileFixtures.Song("Local");
        using var rig = MobileFixtures.MakeRig(new[] { a, b, local });
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = ShellFor(rig, account);
        shell.Player.PlayTracks(new[] { local }, 0);

        Assert.False(ContextSheetViewModel.ForTrack(shell, local).CanPlayOnComputer);
        var sheet = ContextSheetViewModel.ForTracks(shell, new[] { b, local, a });
        Assert.True(sheet.CanPlayOnComputer);
        shell.Sheet = sheet;
        await sheet.PlayOnComputerCommand.ExecuteAsync(null);

        var c = Assert.Single(account.Commands);
        Assert.Equal($"tr-{b.Id:N},tr-{a.Id:N}", c.Value);
        Assert.Equal(new KeyValuePair<string, string>[] { new("current", $"tr-{b.Id:N}"), new("positionMs", "0") }, c.More);
        Assert.True(shell.Player.IsPlaying);

        // Signed out: not offered.
        account.Account = null;
        Assert.False(ContextSheetViewModel.ForTrack(shell, a).CanPlayOnComputer);
    }

    /// <summary>A computer that refused or could not be reached: the phone keeps playing, a banner
    /// says it did not work, and the Remote that opens says why.</summary>
    [AvaloniaFact]
    public async Task PlayOnComputer_Refused_KeepsThePhonePlaying_AndSaysSo()
    {
        var a = ComputerSong("A");
        using var rig = MobileFixtures.MakeRig(new[] { a });
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing(), CommandError = new NoctisServerException(NoctisErrorKind.Unreachable, "x") };
        var shell = ShellFor(rig, account);
        shell.Player.PlayTracks(new[] { a }, 0);

        shell.OpenNowPlayingMenuCommand.Execute(null);
        await shell.Sheet!.PlayOnComputerCommand.ExecuteAsync(null);

        Assert.True(shell.Player.IsPlaying);
        Assert.Equal("Couldn't play on Studio PC", shell.Player.Notice);
        Assert.IsType<ComputerRemotePageViewModel>(shell.CurrentPage);
    }

    // ── Show Remote on Home (Discord beta 11-22) ──

    [AvaloniaFact]
    public void HomeRemote_ShowsOnlyWithTheSwitchOn_WhileSignedIn()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var raised = new List<string?>();
        shell.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.True(shell.ShowRemoteOnHome);                               // on by default
        Assert.True(shell.ShowsHomeRemote);
        shell.ShowRemoteOnHome = false;
        Assert.False(shell.ShowsHomeRemote);
        Assert.Contains(nameof(ShellViewModel.ShowsHomeRemote), raised);
        raised.Clear();
        shell.ShowRemoteOnHome = true;
        Assert.True(shell.ShowsHomeRemote);
        Assert.Contains(nameof(ShellViewModel.ShowsHomeRemote), raised);

        raised.Clear();
        var signedIn = account.Account;
        account.Account = null;                                            // signed out
        account.RaiseStateChanged();
        Assert.False(shell.ShowsHomeRemote);
        Assert.Contains(nameof(ShellViewModel.ShowsHomeRemote), raised);

        raised.Clear();
        account.Account = signedIn;                                        // signed in again
        account.RaiseStateChanged();
        Assert.True(shell.ShowsHomeRemote);
        Assert.Contains(nameof(ShellViewModel.ShowsHomeRemote), raised);
    }

    [Fact]
    public async Task HomeRemote_IsSaved_AndReadBack()
    {
        using var rig = MobileFixtures.MakeRig(seed: async p =>
        {
            var s = await p.LoadSettingsAsync();
            Assert.True(s.MobileHomeRemote);                               // the default
            s.MobileHomeRemote = false;
            await p.SaveSettingsAsync(s);
        });
        await rig.Shell.InitializeAsync();
        Assert.False(rig.Shell.ShowRemoteOnHome);                          // a saved off stays off

        rig.Shell.ShowRemoteOnHome = true;
        await rig.Shell.PendingPlayerBarSave;
        Assert.True((await rig.Persistence.LoadSettingsAsync()).MobileHomeRemote);
    }

    /// <summary>A settings file from before the default flipped (no MobileHomeRemote field) reads as on.</summary>
    [Fact]
    public async Task HomeRemote_ASettingsFileWithoutTheField_ReadsAsOn()
    {
        using var rig = MobileFixtures.MakeRig(seed: async p =>
        {
            var s = await p.LoadSettingsAsync();
            s.MobileHomeRemote = false;
            await p.SaveSettingsAsync(s);
            var path = System.IO.Path.Combine(p.DataDirectory, "settings.json");
            var json = System.Text.Json.Nodes.JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!.AsObject();
            Assert.True(json.Remove("mobileHomeRemote"));
            await System.IO.File.WriteAllTextAsync(path, json.ToJsonString());
        });
        await rig.Shell.InitializeAsync();
        Assert.True(rig.Shell.ShowRemoteOnHome);
    }

    [AvaloniaFact]
    public void TheAccountSwitch_PutsARemoteButtonOnHome_ThatOpensTheRemote()
    {
        using var rig = MobileFixtures.MakeRig();
        var account = new FakeAccount { Account = FakeAccount.SignedInAs(), Playback = Playing() };
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics) { Account = account, Marshal = a => a(), TintFactory = rig.Shell.TintFactory };
        var window = MobileFixtures.Mount(shell, out var view);
        try
        {
            window.UpdateLayout();
            var home = MobileFixtures.Find<Noctis.Mobile.Views.HomePage>(view);
            var glass = MobileFixtures.Named<Noctis.Controls.GlassPanel>(home, "HomeRemoteGlass");
            Assert.True(glass.IsEffectivelyVisible);                        // on by default
            Assert.True(MobileFixtures.Named<Noctis.Mobile.Views.ProfileButton>(home, "HomeProfile").IsEffectivelyVisible);

            shell.OpenAccountCommand.Execute(null);
            window.UpdateLayout();
            var accountView = MobileFixtures.Find<Noctis.Mobile.Views.AccountPage>(view);
            var toggle = MobileFixtures.Named<Avalonia.Controls.Primitives.ToggleButton>(accountView, "HomeRemoteSwitch");
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.Equal("Show Remote on Home", Avalonia.Automation.AutomationProperties.GetName(toggle));
            Assert.True(toggle.IsChecked);
            toggle.IsChecked = false;
            Assert.False(shell.ShowRemoteOnHome);
            shell.PopToRoot();
            window.UpdateLayout();
            Assert.False(glass.IsEffectivelyVisible);                       // turned off: the button goes

            shell.OpenAccountCommand.Execute(null);
            window.UpdateLayout();
            accountView = MobileFixtures.Find<Noctis.Mobile.Views.AccountPage>(view);
            toggle = MobileFixtures.Named<Avalonia.Controls.Primitives.ToggleButton>(accountView, "HomeRemoteSwitch");
            Assert.False(toggle.IsChecked);
            toggle.IsChecked = true;
            Assert.True(shell.ShowRemoteOnHome);

            shell.PopToRoot();
            window.UpdateLayout();
            Assert.True(glass.IsEffectivelyVisible);
            var button = MobileFixtures.Named<Avalonia.Controls.Button>(home, "HomeRemoteButton");
            Assert.Equal("Remote", Avalonia.Automation.AutomationProperties.GetName(button));
            Assert.Equal(MobileFixtures.Named<Noctis.Mobile.Views.ProfileButton>(home, "HomeProfile").Bounds.Height, glass.Bounds.Height);

            button.Command!.Execute(null);
            var remote = Assert.IsType<ComputerRemotePageViewModel>(shell.CurrentPage);
            shell.GoBack();
            Assert.False(remote.IsRunning);

            account.Account = null;                                        // signed out: the button goes
            account.RaiseStateChanged();
            window.UpdateLayout();
            Assert.False(glass.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    // ── The client ──

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string? Body)> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request, body));
            return respond(request);
        }
    }

    private static HttpResponseMessage Json(string inner) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"subsonic-response\":{\"status\":\"ok\",\"version\":\"1.16.1\"" + inner + "}}", Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Error(int code) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"subsonic-response\":{\"status\":\"failed\",\"error\":{\"code\":" + code + ",\"message\":\"x\"}}}", Encoding.UTF8, "application/json"),
    };

    private const string State = ",\"noctisRemote\":{\"playing\":true,\"positionMs\":5000,\"durationMs\":-3,\"volume\":250,\"shuffle\":true,\"repeat\":\"one\"," +
        "\"track\":{\"id\":\"tr-11111111111111111111111111111111\",\"albumId\":\"al-22222222222222222222222222222222\",\"title\":\"Song\",\"artist\":\"A\",\"album\":\"B\",\"durationMs\":200000}," +
        "\"queue\":{\"total\":9,\"entry\":[{\"id\":\"tr-33333333333333333333333333333333\",\"title\":\"N\"},{\"id\":\"bogus\",\"title\":\"skipped\"},5]}}";

    [Fact]
    public async Task Client_ReadsThePlayer_WithEveryValueBounded()
    {
        var handler = new ScriptedHandler(_ => Json(State));
        using var client = new NoctisServerClient(_ => handler, "http://127.0.0.1:4533", "", "nk_key");

        var p = await client.GetComputerPlaybackAsync(withQueue: true, TestContext.Current.CancellationToken);

        Assert.Equal(SongId, p.Track!.Id);
        Assert.Equal(AlbumId, p.Track.AlbumId);
        Assert.True(p.Playing);
        Assert.Equal(0, p.DurationMs);                                   // negative clamped
        Assert.Equal(100, p.Volume);                                     // over 100 clamped
        Assert.True(p.Shuffle);
        Assert.Equal(ComputerRepeat.One, p.Repeat);
        Assert.Equal(NextId, Assert.Single(p.UpNext!).Id);               // invalid entries skipped
        Assert.Equal(9, p.UpNextTotal);

        var (request, _) = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Contains("/rest/getNoctisRemote.view", request.RequestUri!.AbsolutePath);
        Assert.Contains("queue=50", request.RequestUri.Query);
        Assert.DoesNotContain("nk_key", request.RequestUri.ToString());
        Assert.Equal("nk_key", Assert.Single(request.Headers.GetValues(NoctisServerClient.KeyHeader)));
    }

    [Fact]
    public async Task Client_SendsPressesAsAFormPost()
    {
        var handler = new ScriptedHandler(_ => Json(State));
        using var client = new NoctisServerClient(_ => handler, "http://127.0.0.1:4533", "", "nk_key");

        await client.ControlComputerAsync(ComputerCommand.Jump(3, NextId), withQueue: false, TestContext.Current.CancellationToken);
        await client.ControlComputerAsync(ComputerCommand.Seek(-5), withQueue: true, TestContext.Current.CancellationToken);

        var (jump, jumpForm) = handler.Seen[0];
        Assert.Equal(HttpMethod.Post, jump.Method);
        Assert.Contains("/rest/noctisRemoteControl.view", jump.RequestUri!.AbsolutePath);
        Assert.Equal("action=jump&index=3&id=tr-33333333333333333333333333333333", jumpForm);
        Assert.Equal("action=seek&positionMs=0&queue=50", handler.Seen[1].Body);
        Assert.DoesNotContain("nk_key", jumpForm);
    }

    [Theory]
    [InlineData(0, NoctisErrorKind.Outdated)]          // a computer from before the remote: "Unknown method"
    [InlineData(50, NoctisErrorKind.RemoteNotAllowed)]
    [InlineData(40, NoctisErrorKind.SignedOut)]
    [InlineData(70, NoctisErrorKind.Server)]
    public async Task Client_ErrorsMapToKinds(int code, NoctisErrorKind kind)
    {
        var handler = new ScriptedHandler(_ => Error(code));
        using var client = new NoctisServerClient(_ => handler, "http://127.0.0.1:4533", "", "nk_key");
        var a = await Assert.ThrowsAsync<NoctisServerException>(() => client.GetComputerPlaybackAsync(false, TestContext.Current.CancellationToken));
        var b = await Assert.ThrowsAsync<NoctisServerException>(() => client.ControlComputerAsync(ComputerCommand.Toggle, false, TestContext.Current.CancellationToken));
        Assert.Equal(kind, a.Kind);
        Assert.Equal(kind, b.Kind);
    }
}
