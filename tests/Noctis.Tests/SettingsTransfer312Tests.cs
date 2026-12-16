using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #312: "there's no way to import or move just the configuration into a new data folder".
/// Settings › Advanced › Settings File exports the settings alone and imports them into another
/// data folder. Never in the file: a sign-in, a password, a token, this computer's own values, its
/// folders, or the library's own data; an import keeps all of those as they are on this computer.
/// </summary>
public class SettingsTransfer312Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "settings312-" + Guid.NewGuid().ToString("N"));

    public SettingsTransfer312Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private const string SessionKey = "SECRET-lastfm-session-7f3a";
    private const string LbToken = "SECRET-listenbrainz-token-91c2";
    private const string ServerPassword = "SECRET-navidrome-password-55aa";
    private const string OtherComputerCopy = "SECRET-other-computer-copy-0d0d";

    /// <summary>Settings as an old data folder holds them: preferences, sign-ins, folders, this computer's values.</summary>
    private static AppSettings OldFolderSettings() => new()
    {
        Theme = "Dark",
        ThemeV2Migrated = true,
        AccentColorHex = "#3366FF",
        AccentPresetName = "Custom",
        Language = "es",
        CrossfadeDuration = 9,
        EqualizerEnabled = true,
        EqualizerBands = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10],
        CustomThemes = [new CustomThemeDefinition { Id = "mine", Name = "Mía" }],
        ShowAlbumSongCount = false,
        // Never exported:
        LastFmSessionKey = SessionKey,
        LastFmUsername = "old-user",
        ListenBrainzToken = LbToken,
        OtherComputerSecrets = new() { ["lastFmSessionKey"] = [OtherComputerCopy] },
        SourceConnections = [new SourceConnection { Name = "Home server", BaseUriOrPath = "https://music.example", Username = "me", TokenOrPassword = ServerPassword }],
        MusicFolders = [@"E:\Old Music"],
        WindowWidth = 1777,
        UiScalePercent = 125,
        AudioOutputDeviceId = "old-speakers",
        SyncDeviceId = "old-device-id",
        MetadataSchemaVersion = 3,
        NoctisServerPort = 5050,
    };

    [Fact]
    public void TheFile_HoldsThePreferences_AndNoSignInPasswordTokenFolderOrComputerValue()
    {
        var text = Encoding.UTF8.GetString(SettingsTransfer.Export(OldFolderSettings(), "1.8.0"));

        foreach (var secret in new[] { SessionKey, LbToken, ServerPassword, OtherComputerCopy, "old-user", "Old Music",
                     "old-speakers", "old-device-id", "music.example" })
            Assert.DoesNotContain(secret, text);
        foreach (var key in new[] { "lastFmSessionKey", "listenBrainzToken", "otherComputerSecrets", "sourceConnections",
                     "tokenOrPassword", "musicFolders", "windowWidth", "uiScalePercent", "audioOutputDeviceId", "syncDeviceId",
                     "metadataSchemaVersion", "noctisServerPort" })
            Assert.DoesNotContain($"\"{key}\"", text);
        Assert.Contains("\"format\": \"noctis-settings\"", text);
        Assert.Contains("#3366FF", text);
        Assert.Contains("Mía", text);
    }

    /// <summary>Any setting added later whose name says it is a secret, or that is kept per computer,
    /// must be on the kept list: the file never carries it.</summary>
    [Fact]
    public void NoSettingNamedLikeASecret_NorAComputersOwn_IsEverInTheFile()
    {
        var names = SettingsTransfer.TransferableNames.ToList();
        Assert.NotEmpty(names);
        var secretLike = new Regex("Token|Password|Secret|SessionKey|Credential|Cookie|ApiKey|Pairing", RegexOptions.IgnoreCase);
        Assert.DoesNotContain(names, n => secretLike.IsMatch(n));
        // Nor an address or a program of this computer: a file from somebody else could name theirs.
        Assert.DoesNotContain(names, n => n.EndsWith("Url", StringComparison.Ordinal) || n.EndsWith("Path", StringComparison.Ordinal));
        foreach (var local in PersistenceService.ComputerLocalSettings)
            Assert.DoesNotContain(local, names);
        foreach (var kept in SettingsTransfer.KeptOnThisComputer)
            Assert.NotNull(typeof(AppSettings).GetProperty(kept));
    }

    [Fact]
    public void AnImport_TakesThePreferences_AndKeepsWhatBelongsHere()
    {
        var file = SettingsTransfer.Export(OldFolderSettings(), "1.8.0");
        var here = new AppSettings
        {
            LastFmSessionKey = "here-session", LastFmUsername = "here-user", MusicFolders = [@"D:\Música"],
            WindowWidth = 1200, UiScalePercent = 100, SyncDeviceId = "here-device", MetadataSchemaVersion = 15,
            NoctisServerPort = 4747, Volume = 33,
        };

        var imported = SettingsTransfer.Read(file);
        Assert.NotNull(imported);
        SettingsTransfer.ApplyTo(here, imported);

        Assert.Equal("Dark", here.Theme);
        Assert.Equal("#3366FF", here.AccentColorHex);
        Assert.Equal("es", here.Language);
        Assert.Equal(9.0, here.CrossfadeDuration);
        Assert.Equal([1f, 2, 3, 4, 5, 6, 7, 8, 9, 10], here.EqualizerBands);
        Assert.Equal("Mía", Assert.Single(here.CustomThemes).Name);
        Assert.False(here.ShowAlbumSongCount);

        Assert.Equal("here-session", here.LastFmSessionKey);
        Assert.Equal("here-user", here.LastFmUsername);
        Assert.Equal([@"D:\Música"], here.MusicFolders);
        Assert.Equal(1200, here.WindowWidth);
        Assert.Equal(100, here.UiScalePercent);
        Assert.Equal("here-device", here.SyncDeviceId);
        Assert.Equal(15, here.MetadataSchemaVersion);
        Assert.Equal(4747, here.NoctisServerPort);
        Assert.Equal(33, here.Volume);
        Assert.Empty(here.SourceConnections);
    }

    [Fact]
    public void AFileThatIsNotASettingsFile_IsRefused_AndOneNamingOnlySomeSettingsChangesOnlyThose()
    {
        Assert.Null(SettingsTransfer.Read([]));
        Assert.Null(SettingsTransfer.Read(Encoding.UTF8.GetBytes("not json at all")));
        Assert.Null(SettingsTransfer.Read(Encoding.UTF8.GetBytes("{\"theme\":\"Dark\"}")));                         // a settings.json, not an export
        Assert.Null(SettingsTransfer.Read(Encoding.UTF8.GetBytes("{\"format\":\"something-else\",\"settings\":{}}")));
        Assert.Null(SettingsTransfer.Read(Encoding.UTF8.GetBytes("{\"format\":\"noctis-settings\",\"settings\":[1,2]}")));
        Assert.Null(SettingsTransfer.Read(Encoding.UTF8.GetBytes("{\"format\":\"noctis-settings\",\"settings\":{\"crossfadeDuration\":\"loud\"}}")));
        Assert.Null(SettingsTransfer.Read(new byte[SettingsTransfer.MaxFileBytes + 1]));

        // An older export (or a hand-edited one) naming two settings, plus a sign-in and a folder
        // someone put in: only the two preferences change; out-of-range values are brought back in.
        var partial = SettingsTransfer.Read(Encoding.UTF8.GetBytes(
            "{\"format\":\"noctis-settings\",\"formatVersion\":1,\"settings\":{\"theme\":\"Light\",\"crossfadeDuration\":99," +
            "\"lastFmSessionKey\":\"injected\",\"musicFolders\":[\"C:\\\\x\"],\"someFutureSetting\":true}}"));
        Assert.NotNull(partial);
        Assert.Equal(2, partial.Count);
        var here = new AppSettings { Theme = "Gray", Language = "de", LastFmSessionKey = "mine", MusicFolders = [@"D:\Music"] };
        SettingsTransfer.ApplyTo(here, partial);
        Assert.Equal("Light", here.Theme);
        Assert.Equal(12.0, here.CrossfadeDuration);
        Assert.Equal("de", here.Language);
        Assert.Equal("mine", here.LastFmSessionKey);
        Assert.Equal([@"D:\Music"], here.MusicFolders);
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// The issue's case end to end: settings exported from the old data folder, imported in a new
    /// one with its own sign-in, folders and window. The new folder's settings.json then holds the
    /// preferences, keeps its own sign-in (still protected), its folders and window, the settings
    /// from before are kept beside it (no secret in that file either), and nothing the open Settings
    /// page saves before the restart puts the old values back.
    /// </summary>
    [AvaloniaFact]
    public async Task ExportFromOneDataFolder_ImportIntoAnother_SurvivesTheSessionAndTheRestart()
    {
        var oldRoot = Path.Combine(_root, "old");
        var newRoot = Path.Combine(_root, "new");
        await new PersistenceService(oldRoot).SaveSettingsAsync(OldFolderSettings());
        await new PersistenceService(newRoot).SaveSettingsAsync(new AppSettings
        {
            Theme = "Gray", LastFmSessionKey = "new-folder-session", LastFmUsername = "new-user",
            MusicFolders = [@"D:\Música"], WindowWidth = 1300, CrossfadeDuration = 4,
        });

        var exportPath = Path.Combine(_root, "Noctis settings.json");
        var oldVm = new SettingsViewModel(new PersistenceService(oldRoot), new FakeLibraryService(), new NoOpPlayHistoryService())
        {
            PickSettingsExportFile = () => Task.FromResult<string?>(exportPath),
        };
        await oldVm.LoadAsync();
        await oldVm.ExportSettingsCommand.ExecuteAsync(null);
        Assert.False(oldVm.IsSettingsFileStatusError, oldVm.SettingsFileStatus);
        var exported = File.ReadAllText(exportPath);
        Assert.DoesNotContain(SessionKey, exported);
        Assert.DoesNotContain(ServerPassword, exported);

        var newPersistence = new PersistenceService(newRoot);
        var vm = new SettingsViewModel(newPersistence, new FakeLibraryService(), new NoOpPlayHistoryService());
        await vm.LoadAsync();
        await vm.ImportSettingsFromAsync(exportPath);
        Assert.False(vm.IsSettingsFileStatusError, vm.SettingsFileStatus);
        Assert.True(vm.IsSettingsImportRestartNeeded);

        // The open page saves (a toggle, the window closing): the imported file stands.
        vm.DeveloperMode = !vm.DeveloperMode;
        await vm.SaveAsync();
        await Task.Delay(300);

        var saved = await new PersistenceService(newRoot).LoadSettingsAsync();
        Assert.Equal("Dark", saved.Theme);
        Assert.Equal("#3366FF", saved.AccentColorHex);
        Assert.Equal(9.0, saved.CrossfadeDuration);
        Assert.Equal("new-folder-session", saved.LastFmSessionKey);
        Assert.Equal("new-user", saved.LastFmUsername);
        Assert.Equal([@"D:\Música"], saved.MusicFolders);
        Assert.Equal(1300, saved.WindowWidth);
        Assert.Empty(saved.SourceConnections);
        var onDisk = File.ReadAllText(Path.Combine(newRoot, "settings.json"));
        Assert.DoesNotContain("new-folder-session", onDisk);   // still protected at rest

        var backup = Path.Combine(newRoot, SettingsTransfer.BackupFileName);
        var backupText = File.ReadAllText(backup);
        Assert.DoesNotContain("new-folder-session", backupText);
        Assert.DoesNotContain("Música", backupText);
        var before = SettingsTransfer.Read(File.ReadAllBytes(backup));
        Assert.NotNull(before);
        var undo = new AppSettings();
        SettingsTransfer.ApplyTo(undo, before);
        Assert.Equal("Gray", undo.Theme);
        Assert.Equal(4.0, undo.CrossfadeDuration);

        // The restart: the next Settings page shows the imported settings.
        var restarted = new SettingsViewModel(new PersistenceService(newRoot), new FakeLibraryService(), new NoOpPlayHistoryService());
        await restarted.LoadAsync();
        Assert.Equal(9.0, restarted.CrossfadeDuration);
        Assert.False(restarted.IsSettingsImportRestartNeeded);
    }

    [AvaloniaFact]
    public async Task ImportingAFileThatIsNotASettingsFile_ChangesNothing_AndSaysSo()
    {
        var root = Path.Combine(_root, "data");
        await new PersistenceService(root).SaveSettingsAsync(new AppSettings { Theme = "Gray", CrossfadeDuration = 4 });
        var notSettings = Path.Combine(_root, "settings.json");
        File.WriteAllText(notSettings, "{\"theme\":\"Dark\",\"crossfadeDuration\":9}");

        var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistoryService());
        await vm.LoadAsync();
        await vm.ImportSettingsFromAsync(notSettings);

        Assert.True(vm.IsSettingsFileStatusError);
        Assert.False(vm.IsSettingsImportRestartNeeded);
        Assert.False(File.Exists(Path.Combine(root, SettingsTransfer.BackupFileName)));
        Assert.Equal(4.0, (await new PersistenceService(root).LoadSettingsAsync()).CrossfadeDuration);
    }
}
