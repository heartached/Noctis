using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #323: Settings › Advanced › Automatic Backup, Backup Folder, Back Up Every, Back Up Now
/// and Restore Backup, driven through the view-model's real commands against temp folders.
/// </summary>
[Collection("DataBackup")]
public class DataBackupSettings323Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "backupvm323-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_root, "data");
    private string Folder => Path.Combine(_root, "Noctis Backups");
    private DateTime _now = new(2026, 12, 20, 14, 5, 0, DateTimeKind.Local);

    public DataBackupSettings323Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<SettingsViewModel> OpenAsync(Func<DataBackup.ApplyResult?>? lastRestore = null)
    {
        var vm = new SettingsViewModel(new PersistenceService(Data), new FakeLibraryService(), new FakeHistoryLog());
        vm.LastRestoreResult = lastRestore ?? (() => null);
        vm.DefaultBackupFolder = () => Folder;
        vm.BackupClock = () => _now;
        vm.RunningVersion = "1.8.0";
        await vm.LoadAsync();
        return vm;
    }

    [AvaloniaFact]
    public async Task Defaults_AreOff_Weekly_InDocumentsNoctisBackups()
    {
        var s = new Noctis.Models.AppSettings();
        Assert.False(s.AutoBackupEnabled);
        Assert.Equal("", s.BackupFolder);
        Assert.Equal("Week", s.BackupInterval);
        Assert.Equal(DataBackup.DefaultFolderName, Path.GetFileName(DataBackup.DefaultFolder()));
        var vm = await OpenAsync();
        Assert.Equal(Folder, vm.BackupFolderDisplay);
        Assert.Equal("Week", vm.SelectedBackupIntervalOption!.Value);
        Assert.Equal(new[] { "Day", "Week", "Month" }, vm.BackupIntervalOptions.Select(o => o.Value));
    }

    [AvaloniaFact]
    public async Task BackUpNow_WritesOneZipIntoTheFolder_AndSaysWhichAndWhen()
    {
        var vm = await OpenAsync();
        await vm.BackUpNowCommand.ExecuteAsync(null);

        var zip = Path.Combine(Folder, "Noctis-Backup-2026-12-20-1405.zip");
        Assert.True(File.Exists(zip));
        Assert.True(vm.IsBackupInfoVisible);
        Assert.Contains("Noctis-Backup-2026-12-20-1405.zip", vm.BackupStatus);
        Assert.False(DataBackup.ReadManifest(zip)!.Automatic);
        using (var z = ZipFile.OpenRead(zip))
            Assert.NotNull(z.GetEntry("settings.json")); // saved first, then backed up
        Assert.False(vm.IsBackupBusy);
    }

    [AvaloniaFact]
    public async Task ChooseFolder_InsideTheDataFolder_IsRefused_ElsewhereIsSaved()
    {
        var vm = await OpenAsync();
        vm.PickBackupFolder = () => Task.FromResult<string?>(Path.Combine(Data, "backups"));
        await vm.ChooseBackupFolderCommand.ExecuteAsync(null);
        Assert.Equal("", vm.BackupFolder);
        Assert.True(vm.IsBackupErrorVisible);
        Assert.Equal(Loc.T("Settings.BackupFolderInsideData"), vm.BackupStatus);

        var elsewhere = Path.Combine(_root, "USB", "Backups");
        vm.PickBackupFolder = () => Task.FromResult<string?>(elsewhere);
        await vm.ChooseBackupFolderCommand.ExecuteAsync(null);
        Assert.Equal(elsewhere, vm.BackupFolderDisplay);
        Assert.False(vm.IsBackupErrorVisible);
        await vm.SaveAsync();
        Assert.Equal(elsewhere, (await new PersistenceService(Data).LoadSettingsAsync()).BackupFolder);
    }

    [AvaloniaFact]
    public async Task Automatic_MakesOneWhenDue_NotAgainUntilTheIntervalPassed_AndAFolderThatIsGoneIsQuiet()
    {
        var vm = await OpenAsync();
        Assert.False(await vm.RunAutomaticBackupCheckAsync()); // switch off
        Assert.False(Directory.Exists(Folder));

        vm.AutoBackupEnabled = true;
        vm.BackupInterval = "Day";
        Assert.True(await vm.RunAutomaticBackupCheckAsync());
        Assert.Single(Directory.GetFiles(Folder));
        Assert.True(DataBackup.ReadManifest(Directory.GetFiles(Folder)[0])!.Automatic);

        _now = _now.AddHours(23);
        Assert.False(await vm.RunAutomaticBackupCheckAsync());
        _now = _now.AddHours(1);
        Assert.True(await vm.RunAutomaticBackupCheckAsync());
        Assert.Equal(2, Directory.GetFiles(Folder).Length);

        // The folder's drive is gone: no throw, no dialog, the row says so; the next check tries again.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "x");
        vm.BackupFolder = Path.Combine(blocker, "Backups");
        _now = _now.AddDays(2);
        Assert.False(await vm.RunAutomaticBackupCheckAsync());
        Assert.True(vm.IsBackupErrorVisible);
        Assert.False(vm.IsBackupBusy);

        vm.BackupFolder = "";
        Assert.True(await vm.RunAutomaticBackupCheckAsync());
        Assert.True(vm.IsBackupInfoVisible);
    }

    [AvaloniaFact]
    public async Task Restore_Checks_Confirms_BacksUpTheDataFirst_StagesIt_AndAsksForARestart()
    {
        var vm = await OpenAsync();
        File.WriteAllText(Path.Combine(Data, "playlists.json"), "[\"backup\"]");
        await vm.BackUpNowCommand.ExecuteAsync(null);
        var zip = Path.Combine(Folder, "Noctis-Backup-2026-12-20-1405.zip");
        File.WriteAllText(Path.Combine(Data, "playlists.json"), "[\"now\"]");

        // Not a backup.
        var junk = Path.Combine(_root, "junk.zip");
        File.WriteAllText(junk, "junk");
        await vm.AskToRestoreBackupAsync(junk);
        Assert.False(vm.IsBackupRestoreConfirmVisible);
        Assert.Equal(Loc.T("Settings.BackupNotBackup"), vm.BackupStatus);

        // From a newer Noctis.
        vm.RunningVersion = "1.7.0";
        await vm.AskToRestoreBackupAsync(zip);
        Assert.False(vm.IsBackupRestoreConfirmVisible);
        Assert.Equal(Loc.T("Settings.BackupFromNewer", "1.8.0"), vm.BackupStatus);
        vm.RunningVersion = "1.8.0";

        // Cancel leaves everything.
        await vm.AskToRestoreBackupAsync(zip);
        Assert.True(vm.IsBackupRestoreConfirmVisible);
        vm.CancelBackupRestoreCommand.Execute(null);
        Assert.False(vm.IsBackupRestoreConfirmVisible);
        Assert.False(DataBackup.IsRestorePending(Data));

        await vm.AskToRestoreBackupAsync(zip);
        _now = _now.AddMinutes(1);
        await vm.ConfirmBackupRestoreCommand.ExecuteAsync(null);

        Assert.True(vm.IsBackupRestoreRestartNeeded);
        Assert.False(vm.CanStartBackup);
        var before = Path.Combine(Folder, "Noctis-Before-Restore-2026-12-20-1406.zip");
        Assert.True(File.Exists(before));
        Assert.Equal(Loc.T("Settings.BackupRestoreReady", Path.GetFileName(before)), vm.BackupStatus);
        Assert.True(DataBackup.IsRestorePending(Data));
        // Nothing in use changed yet: the next launch swaps it in.
        Assert.Equal("[\"now\"]", File.ReadAllText(Path.Combine(Data, "playlists.json")));

        var applied = DataBackup.ApplyPendingRestore(Data)!;
        Assert.True(applied.Restored);
        Assert.Equal("[\"backup\"]", File.ReadAllText(Path.Combine(Data, "playlists.json")));
        // And the next Settings says so.
        var after = await OpenAsync(() => applied);
        Assert.True(after.IsBackupInfoVisible);
        Assert.Equal(Loc.T("Settings.BackupRestored", applied.BackupCreatedUtc.ToLocalTime().ToString("g")), after.BackupStatus);
    }

    [AvaloniaFact]
    public async Task SettingsView_SearchFindsTheBackupRows_InAdvanced()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = await OpenAsync();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var query in new[] { Loc.T("Settings.AutoBackup"), Loc.T("Settings.BackupFolder"), Loc.T("Settings.BackupNow"), Loc.T("Settings.BackupEvery") })
            {
                box.Text = query;
                Assert.Equal(SettingsViewModel.TabAdvanced, vm.SelectedSettingsTab);
                Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabAdvanced).MatchCount >= 1, query);
            }
            box.Text = "";

            // The rows sit in Advanced's Storage card, right after Settings File.
            var advanced = view.FindControl<Control>("AdvancedTabPanel")!;
            var texts = advanced.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            var settingsFile = texts.IndexOf(Loc.T("Settings.SettingsFile"));
            Assert.True(settingsFile >= 0);
            Assert.True(texts.IndexOf(Loc.T("Settings.AutoBackup")) > settingsFile);
            Assert.True(texts.IndexOf(Loc.T("Settings.Backups")) < texts.IndexOf(Loc.T("Settings.Sub.Advanced.ProgramsUpdates")));
        }
        finally { window.Close(); }
    }

    [Fact]
    public void EveryLanguage_HasTheBackupStrings()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        var loc = Path.Combine(dir!.FullName, "src", "Noctis.UI", "Localization");
        var keys = new[]
        {
            "AutoBackup", "AutoBackupHint", "BackupEvery", "BackupEveryDay", "BackupEveryWeek", "BackupEveryMonth",
            "BackupFolder", "BackupFolderPickTitle", "BackupFolderInsideData", "Backups", "BackupsHint", "BackupNow",
            "BackupRestore", "BackupRestorePickTitle", "BackupFileType", "BackupBackingUp", "BackupDone", "BackupFailed",
            "BackupAutoFailed", "BackupNotBackup", "BackupFromNewer", "BackupRestoreConfirm", "BackupRestoreConfirmButton",
            "BackupRestoreReady", "BackupRestored", "BackupRestoreFailed",
        };
        static Dictionary<string, string> Values(string file) => System.Xml.Linq.XDocument.Load(file).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
        static string Holes(string text) => string.Join(",", System.Text.RegularExpressions.Regex.Matches(text, @"\{\d\}")
            .Select(m => m.Value).OrderBy(h => h, StringComparer.Ordinal));
        var english = Values(Path.Combine(loc, "Strings.resx"));
        var files = Directory.GetFiles(loc, "Strings*.resx");
        Assert.Equal(13, files.Length);
        foreach (var file in files)
        {
            var values = Values(file);
            foreach (var key in keys.Select(k => "Settings." + k))
            {
                Assert.True(values.TryGetValue(key, out var v) && v.Trim().Length > 0, $"{Path.GetFileName(file)}: {key}");
                Assert.Equal(Holes(english[key]), Holes(v!));
            }
        }
    }
}
