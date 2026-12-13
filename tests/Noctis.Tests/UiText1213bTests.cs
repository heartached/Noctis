using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-13 text batch, part two: the account store's messages in the app language, the
/// Settings search behind every switched-off fold, Persian lines built from Runs.</summary>
public class UiText1213bTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public UiText1213bTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    // ── 1. The account store's own messages ──

    /// <summary>Every reason the store gives has its own text in the app language (a new reason
    /// without one would show the store's English message).</summary>
    [AvaloniaFact]
    public void EveryAccountProblem_HasATranslatedText_ForTheAccountAndTheGuestForm()
    {
        Loc.Instance.SetCulture("fa");
        foreach (var problem in Enum.GetValues<ServerUserProblem>())
            foreach (var guest in new[] { false, true })
            {
                var english = "the store's English message";
                var text = SettingsViewModel.AccountErrorText(new ServerUserException(problem, english), guest);
                Assert.NotEqual(english, text);
                Assert.DoesNotContain("{0}", text);
                Assert.Matches("[؀-ۿ]", text);
            }
        // Not the store's: shown as it came.
        Assert.Equal("disk full", SettingsViewModel.AccountErrorText(new IOException("disk full"), guest: false));
    }

    [AvaloniaFact]
    public async Task AccountAndGuestForms_ShowTheStoresReasons_InTheAppLanguage()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Loc.Instance.SetCulture("fa");

        string Create(string email, string password)
        {
            vm.ServerUserError = string.Empty;
            vm.NewServerUserName = email;
            vm.NewServerUserPassword = password;
            vm.CreatePrimaryAccountCommand.Execute(null);
            return vm.ServerUserError;
        }
        string AddGuest(string name, string password)
        {
            vm.GuestError = string.Empty;
            vm.NewGuestName = name;
            vm.NewGuestPassword = password;
            vm.AddGuestCommand.Execute(null);
            return vm.GuestError;
        }

        Assert.Equal(Loc.T("AccountSync.EmailNeeded"), Create("  ", "correct horse"));
        Assert.Equal(Loc.T("AccountSync.EmailTooLong", 64), Create(new string('a', 60) + "@b.com", "correct horse"));
        Assert.Equal(Loc.T("AccountSync.NameBadCharacters"), Create("me/you@example.com", "correct horse"));
        Assert.Equal(Loc.T("Guests.PasswordTooShort"), Create("me@example.com", "short"));
        Assert.False(vm.HasPrimaryAccount);

        Assert.Equal(Loc.T("Guests.NameTooLong", 64), AddGuest(new string('g', 65), "guest pass 1"));
        Assert.Equal(Loc.T("AccountSync.NameBadCharacters"), AddGuest("a:b", "guest pass 1"));
        Assert.Equal(string.Empty, AddGuest("friend@example.com", "guest pass 1"));
        Assert.Equal(Loc.T("AccountSync.EmailTaken"), Create("Friend@example.com", "correct horse"));

        Assert.Equal(string.Empty, Create("me@example.com", "correct horse"));
        Assert.True(vm.HasPrimaryAccount);
        vm.ChangePasswordValue = "short";
        vm.ChangePrimaryPasswordCommand.Execute(null);
        Assert.Equal(Loc.T("Guests.PasswordTooShort"), vm.ServerUserError);

        // Removed meanwhile (the command-line tool, another window): the card still lists it.
        new ServerUserStore(Path.Combine(_root, "server", "users.db")).Delete("me@example.com");
        vm.ServerUserError = string.Empty;
        vm.ChangePasswordValue = "another good one";
        vm.ChangePrimaryPasswordCommand.Execute(null);
        Assert.Equal(Loc.T("AccountSync.AccountGone"), vm.ServerUserError);

        foreach (var key in new[] { "AccountSync.EmailNeeded", "AccountSync.EmailTooLong", "AccountSync.NameBadCharacters",
                     "AccountSync.EmailTaken", "AccountSync.AccountGone", "Guests.NameTooLong", "Guests.PasswordTooShort" })
            Assert.NotEqual(Loc.English(key), Loc.T(key));
    }
}
