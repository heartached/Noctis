using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Mobile.Services;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #316 (beta 7, OnePlus 13R, Android 16): "explain in on-boarding what the permissions are
/// used for". Android's "Allow notifications?" came straight at start-up, at every start until
/// Android stopped asking. Now a note on the prompt sheet says what they are for first, with Allow
/// Notifications (Android's dialog, or the notification settings once Android no longer shows it)
/// and Not Now; the answer is remembered, and Settings › Downloads › Notifications is the way back.
/// </summary>
public class MobileNotificationsTests
{
    internal sealed class FakeNotifications : INotificationPermission
    {
        public bool Runtime = true;
        public bool Allowed;
        public NotificationAnswer Answer = NotificationAnswer.Refused;
        public int Requests;
        public int SettingsOpened;
        public bool AsksAtRuntime => Runtime;
        public bool IsAllowed => !Runtime || Allowed;
        public Task<NotificationAnswer> RequestAsync()
        {
            Requests++;
            if (Answer == NotificationAnswer.Allowed) Allowed = true;
            return Task.FromResult(Answer);
        }
        public void OpenSettings() => SettingsOpened++;
    }

    private static MobileFixtures.Rig Rig(FakeNotifications fake, bool withMusic = true)
    {
        var rig = MobileFixtures.MakeRig(withMusic ? new[] { MobileFixtures.Song("Alpha") } : null);
        rig.Shell.NotificationPermission = fake;
        return rig;
    }

    private static AppSettings Settings(bool answered = false) => new() { MobileNotificationsAnswered = answered };

    /// <summary>The saved answer, once the save (fire-and-forget after Not Now) has landed.</summary>
    private static async Task<bool> SavedAnswerAsync(MobileFixtures.Rig rig)
    {
        for (var i = 0; i < 40; i++)
        {
            if ((await Task.Run(() => rig.Persistence.LoadSettingsAsync())).MobileNotificationsAnswered) return true;
            await Task.Delay(50);
        }
        return false;
    }

    // ── When it shows ──

    [AvaloniaFact]
    public async Task AppStart_ShowsTheNote_WithAllowAndNotNow_AndAsksNothingYet()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake);
        await rig.Shell.InitializeAsync();

        var note = rig.Shell.Prompt;
        Assert.NotNull(note);
        Assert.Same(rig.Shell.Notifications.Note, note);
        Assert.Equal(Loc.T("Mobile.Notifications.Row"), note!.Title);
        Assert.Equal(Loc.T("Mobile.Notifications.Explain"), note.Message);
        Assert.Equal(Loc.T("Mobile.Notifications.Allow"), Assert.Single(note.Actions).Label);
        Assert.Equal(Loc.T("Mobile.Notifications.NotNow"), note.CancelLabel);
        Assert.Equal(0, fake.Requests);   // Android's own dialog only after Allow Notifications
    }

    [AvaloniaFact]
    public void NotShown_WhenAllowedAlready_BelowAndroid13_OrAnsweredBefore()
    {
        using (var rig = Rig(new FakeNotifications { Allowed = true }))
        {
            rig.Shell.Notifications.Start(Settings());
            Assert.Null(rig.Shell.Prompt);
        }
        using (var rig = Rig(new FakeNotifications { Runtime = false }))
        {
            rig.Shell.Notifications.Start(Settings());
            Assert.Null(rig.Shell.Prompt);
            Assert.False(rig.Shell.Notifications.ShowsRow);   // nothing to allow below Android 13
        }
        using (var rig = Rig(new FakeNotifications()))
        {
            rig.Shell.Notifications.Start(Settings(answered: true));
            Assert.Null(rig.Shell.Prompt);
        }
        // Settings that could not be read: the answer cannot be known or kept, so no note.
        using (var rig = Rig(new FakeNotifications()))
        {
            rig.Shell.Notifications.Start(null);
            Assert.Null(rig.Shell.Prompt);
        }
        // No host permission at all (tests, desktop): nothing.
        using (var rig = MobileFixtures.MakeRig(new[] { MobileFixtures.Song("Alpha") }))
        {
            rig.Shell.Notifications.Start(Settings());
            Assert.Null(rig.Shell.Prompt);
            Assert.False(rig.Shell.Notifications.ShowsRow);
        }
    }

    /// <summary>The first start: the "Add your music" card and its Choose Folder / Find All Music
    /// (with Android's audio dialog) come first. Nothing is remembered, so a later start shows it.</summary>
    [AvaloniaFact]
    public void FirstRunCard_ComesFirst_TheNoteWaitsForALaterStart()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake, withMusic: false);
        Assert.True(rig.Shell.Library.ShowConnectCard);
        rig.Shell.Notifications.Start(Settings());
        Assert.Null(rig.Shell.Prompt);
        Assert.Equal(0, fake.Requests);
    }

    [AvaloniaFact]
    public void AnotherQuestionUp_TheNoteDoesNotReplaceIt()
    {
        using var rig = Rig(new FakeNotifications());
        var other = new PromptViewModel(rig.Shell, "x", "y", Array.Empty<PromptAction>());
        rig.Shell.ShowPrompt(other);
        rig.Shell.Notifications.Start(Settings());
        Assert.Same(other, rig.Shell.Prompt);
    }

    /// <summary>A start in the background (the download job started the process): the note waits
    /// for the app to come to the front.</summary>
    [AvaloniaFact]
    public void StartInTheBackground_ShowsTheNoteWhenTheAppComesToTheFront()
    {
        using var rig = Rig(new FakeNotifications());
        rig.Shell.IsSuspended = true;
        rig.Shell.Notifications.Start(Settings());
        Assert.Null(rig.Shell.Prompt);
        rig.Shell.IsSuspended = false;
        Assert.Same(rig.Shell.Notifications.Note, rig.Shell.Prompt);
        Assert.NotNull(rig.Shell.Prompt);
    }

    // ── What each button does, and what is remembered ──

    [AvaloniaFact]
    public async Task NotNow_ClosesIt_AsksNothing_AndIsRemembered()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        rig.Shell.Prompt!.CancelCommand.Execute(null);

        Assert.Null(rig.Shell.Prompt);
        Assert.Equal(0, fake.Requests);
        Assert.Equal(0, fake.SettingsOpened);
        Assert.True(await SavedAnswerAsync(rig));
        // The next start reads it and stays quiet.
        rig.Shell.Notifications.Start(await Task.Run(() => rig.Persistence.LoadSettingsAsync()));
        Assert.Null(rig.Shell.Prompt);
    }

    [AvaloniaFact]
    public async Task AndroidBack_ClosesIt_AsNotNow()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        Assert.True(rig.Shell.TryHandleBack());
        Assert.Null(rig.Shell.Prompt);
        Assert.Equal(0, fake.Requests);
        Assert.True(await SavedAnswerAsync(rig));
    }

    [AvaloniaFact]
    public async Task AllowNotifications_ShowsAndroidsDialog_Allowed_TurnsTheRowOn()
    {
        var fake = new FakeNotifications { Answer = NotificationAnswer.Allowed };
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        Assert.Equal(Loc.T("Mobile.Off"), rig.Shell.Notifications.Value);

        await rig.Shell.Prompt!.Actions[0].RunCommand.ExecuteAsync(null);

        Assert.Null(rig.Shell.Prompt);
        Assert.Equal(1, fake.Requests);
        Assert.Equal(0, fake.SettingsOpened);
        Assert.True(rig.Shell.Notifications.IsAllowed);
        Assert.Equal(Loc.T("Mobile.Notifications.On"), rig.Shell.Notifications.Value);
        Assert.True(await SavedAnswerAsync(rig));
    }

    [AvaloniaFact]
    public async Task AllowNotifications_RefusedInAndroidsDialog_StaysOff_IsRemembered_NoSettingsOpened()
    {
        var fake = new FakeNotifications { Answer = NotificationAnswer.Refused };
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        await rig.Shell.Prompt!.Actions[0].RunCommand.ExecuteAsync(null);

        Assert.Equal(1, fake.Requests);
        Assert.Equal(0, fake.SettingsOpened);
        Assert.False(rig.Shell.Notifications.IsAllowed);
        Assert.True(await SavedAnswerAsync(rig));
    }

    /// <summary>Refused for good before (beta 7 asked at every start): Android answers without its
    /// dialog, so Allow Notifications opens the app's notification settings instead.</summary>
    [AvaloniaFact]
    public async Task AllowNotifications_WhenAndroidNoLongerShowsItsDialog_OpensTheNotificationSettings()
    {
        var fake = new FakeNotifications { Answer = NotificationAnswer.NotShown };
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        await rig.Shell.Prompt!.Actions[0].RunCommand.ExecuteAsync(null);

        Assert.Equal(1, fake.Requests);
        Assert.Equal(1, fake.SettingsOpened);
        Assert.True(await SavedAnswerAsync(rig));
    }

    /// <summary>Allowed in Android's settings while Noctis was in the background: back in front,
    /// the row says On and a note still up goes away.</summary>
    [AvaloniaFact]
    public async Task AllowedInTheSystemSettings_WhileAway_IsPickedUpOnReturn()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake);
        rig.Shell.Notifications.Start(Settings());
        Assert.NotNull(rig.Shell.Prompt);

        rig.Shell.IsSuspended = true;
        fake.Allowed = true;
        rig.Shell.IsSuspended = false;

        Assert.Null(rig.Shell.Prompt);
        Assert.True(rig.Shell.Notifications.IsAllowed);
        Assert.True(await SavedAnswerAsync(rig));
        Assert.Equal(0, fake.Requests);
    }

    /// <summary>The activity recreated (a language or density change) while the note is up: the
    /// shell outlives it, and the new view shows the same note.</summary>
    [AvaloniaFact]
    public void ANewView_OverTheSameShell_ShowsTheSameNote()
    {
        using var rig = Rig(new FakeNotifications());
        rig.Shell.Notifications.Start(Settings());
        var note = rig.Shell.Prompt;
        var first = MobileFixtures.Mount(rig.Shell, out _);
        first.Close();
        var second = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            MobileFixtures.Land(second);
            var sheet = view.FindControl<PromptSheet>("Prompt")!;
            Assert.True(sheet.IsVisible);
            Assert.Same(note, MobileFixtures.Named<StackPanel>(sheet, "PromptBody").DataContext);
        }
        finally
        {
            second.Close();
        }
    }

    // ── Settings › Library › Downloads › Notifications ──

    [AvaloniaFact]
    public async Task SettingsRow_Off_AsksAndroid_On_OpensTheNotificationSettings()
    {
        var fake = new FakeNotifications { Answer = NotificationAnswer.Allowed };
        using var rig = Rig(fake);
        var row = rig.Shell.Notifications;
        Assert.True(row.ShowsRow);

        await row.ChangeCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Requests);
        Assert.Equal(0, fake.SettingsOpened);
        Assert.True(row.IsAllowed);

        await row.ChangeCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Requests);
        Assert.Equal(1, fake.SettingsOpened);
    }

    [AvaloniaFact]
    public async Task SettingsRow_RefusedForGood_OpensTheNotificationSettings()
    {
        var fake = new FakeNotifications { Answer = NotificationAnswer.NotShown };
        using var rig = Rig(fake);
        await rig.Shell.Notifications.ChangeCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Requests);
        Assert.Equal(1, fake.SettingsOpened);
    }

    /// <summary>Android 15 emulator, 12-17: the answer without a dialog took 385 to 920 ms, was read
    /// as a refusal in the dialog, and the Settings row did nothing.</summary>
    [Theory]
    // allowed, explain before, explain after, refused before, ms
    [InlineData(true, false, false, false, 2000, NotificationAnswer.Allowed)]
    [InlineData(false, false, true, false, 2000, NotificationAnswer.Refused)]    // first refusal in the dialog
    [InlineData(false, true, false, true, 2000, NotificationAnswer.Refused)]     // second one, the last dialog
    [InlineData(false, false, false, true, 920, NotificationAnswer.NotShown)]    // refused for good, slow phone
    [InlineData(false, false, false, true, 5000, NotificationAnswer.NotShown)]
    [InlineData(false, false, false, false, 505, NotificationAnswer.NotShown)]   // refused for good in beta 7
    [InlineData(false, false, false, false, 3000, NotificationAnswer.Refused)]   // first dialog closed without an answer
    public void AndroidsAnswer_IsReadWithoutDependingOnTheClock(bool allowed, bool before, bool after,
        bool refusedBefore, long ms, NotificationAnswer expected) =>
        Assert.Equal(expected, NotificationAnswers.Read(allowed, before, after, refusedBefore, ms));

    [AvaloniaFact]
    public async Task SettingsDownloads_ShowsTheNotificationsRow_WithItsValue()
    {
        var fake = new FakeNotifications();
        using var rig = Rig(fake);
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            rig.Shell.OpenSettingsCommand.Execute(null);
            var vm = (SettingsPageViewModel)rig.Shell.CurrentPage!;
            await vm.Loaded;
            vm.OpenPaneCommand.Execute(SettingsPane.Downloads);
            MobileFixtures.Land(window);

            var page = MobileFixtures.Find<SettingsPage>(view);
            var row = MobileFixtures.Named<Button>(page, "NotificationsRow");
            Assert.True(row.IsEffectivelyVisible);
            Assert.Equal(Loc.T("Mobile.Off"), MobileFixtures.Named<TextBlock>(page, "NotificationsValueLabel").Text);
            Assert.Equal($"{Loc.T("Mobile.Notifications.Row")}, {Loc.T("Mobile.Off")}", Avalonia.Automation.AutomationProperties.GetName(row));

            fake.Allowed = true;
            rig.Shell.IsSuspended = true;
            rig.Shell.IsSuspended = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Loc.T("Mobile.Notifications.On"), MobileFixtures.Named<TextBlock>(page, "NotificationsValueLabel").Text);
        }
        finally
        {
            window.Close();
        }
    }

    // ── The note on screen, light and dark ──

    [AvaloniaFact]
    public void TheNote_RendersOnThePromptGlass_InLightAndDark()
    {
        var app = Application.Current!;
        var before = app.RequestedThemeVariant;
        var titleColours = new System.Collections.Generic.List<Color>();
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                using var rig = Rig(new FakeNotifications());
                var window = MobileFixtures.Mount(rig.Shell, out var view);
                try
                {
                    rig.Shell.Notifications.Start(Settings());
                    MobileFixtures.Land(window);
                    var sheet = view.FindControl<PromptSheet>("Prompt")!;
                    Assert.True(sheet.IsEffectivelyVisible);
                    Assert.Equal(variant, MobileFixtures.Named<ThemeVariantScope>(sheet, "PromptScope").ActualThemeVariant);

                    var title = MobileFixtures.Named<TextBlock>(sheet, "PromptTitle");
                    var message = MobileFixtures.Named<TextBlock>(sheet, "PromptMessage");
                    Assert.Equal(Loc.T("Mobile.Notifications.Row"), title.Text);
                    Assert.True(message.IsEffectivelyVisible);
                    Assert.Equal(Loc.T("Mobile.Notifications.Explain"), message.Text);
                    var labels = sheet.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
                        .Select(b => Avalonia.Automation.AutomationProperties.GetName(b)).ToList();
                    Assert.Contains(Loc.T("Mobile.Notifications.Allow"), labels);
                    Assert.Contains(Loc.T("Mobile.Notifications.NotNow"), labels);

                    // The card sits inside the window, the whole explanation laid out (wrapped, not cut).
                    var card = MobileFixtures.Named<Border>(sheet, "PromptCard");
                    var box = new Rect(card.Bounds.Size).TransformToAABB(card.TransformToVisual(window)!.Value);
                    Assert.True(box.Top >= 0 && box.Bottom <= window.Bounds.Height + 0.5, $"{variant}: card {box}");
                    Assert.True(message.Bounds.Height > title.Bounds.Height, $"{variant}: the explanation wraps over lines");
                    Assert.True(message.Bounds.Width <= card.Bounds.Width);

                    // Its own theme's glass text (dark on the light glass, light on the dark one).
                    var fg = ((ISolidColorBrush)title.Foreground!).Color;
                    titleColours.Add(fg);
                    var lum = (0.2126 * fg.R + 0.7152 * fg.G + 0.0722 * fg.B) / 255;
                    Assert.True(variant == ThemeVariant.Light ? lum < 0.5 : lum > 0.5, $"{variant}: title {fg}");
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            app.RequestedThemeVariant = before;
        }
        Assert.NotEqual(titleColours[0], titleColours[1]);
    }
}
