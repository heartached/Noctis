using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Advanced › Backup (GitHub #323, Arshen0: "an auto backup option which backs up
/// our settings, preferences, playlists etc. ... with the option to select a folder").
/// Back Up Now and the automatic backups write one zip of the data nothing can rebuild
/// (<see cref="DataBackup"/>) into the backup folder, off the UI thread at low priority.
/// Restore Backup checks the file, backs up the data as it is now, then stages the backup for
/// the next launch and asks for a restart, as Import Settings does: this session holds its data
/// in memory and would write it back over files replaced under it.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty] private bool _autoBackupEnabled;
    /// <summary>Where backups go; empty = <see cref="DefaultBackupFolder"/>.</summary>
    [ObservableProperty] private string _backupFolder = string.Empty;
    /// <summary>"Day", "Week" or "Month".</summary>
    [ObservableProperty] private string _backupInterval = "Week";

    [ObservableProperty] private string _backupStatus = string.Empty;
    [ObservableProperty] private bool _isBackupStatusError;
    /// <summary>A backup or restore is being written: the buttons wait.</summary>
    [ObservableProperty] private bool _isBackupBusy;
    [ObservableProperty] private bool _isBackupRestoreConfirmVisible;
    [ObservableProperty] private string _backupRestoreConfirmText = string.Empty;
    /// <summary>A backup waits for the next launch to go in.</summary>
    [ObservableProperty] private bool _isBackupRestoreRestartNeeded;

    private string? _backupToRestore;
    private bool _autoBackupLoopStarted;
    private string? _lastAutoBackupError;

    public bool IsBackupInfoVisible => BackupStatus.Length > 0 && !IsBackupStatusError;
    public bool IsBackupErrorVisible => BackupStatus.Length > 0 && IsBackupStatusError;
    public bool CanStartBackup => !IsBackupBusy && !IsBackupRestoreRestartNeeded;
    partial void OnBackupStatusChanged(string value) => NotifyBackupStatusVisibility();
    partial void OnIsBackupStatusErrorChanged(bool value) => NotifyBackupStatusVisibility();
    partial void OnIsBackupBusyChanged(bool value) => OnPropertyChanged(nameof(CanStartBackup));
    partial void OnIsBackupRestoreRestartNeededChanged(bool value) => OnPropertyChanged(nameof(CanStartBackup));

    private void NotifyBackupStatusVisibility()
    {
        OnPropertyChanged(nameof(IsBackupInfoVisible));
        OnPropertyChanged(nameof(IsBackupErrorVisible));
    }

    private void SetBackupStatus(string text, bool error)
    {
        BackupStatus = text;
        IsBackupStatusError = error;
    }

    /// <summary>Documents/Noctis Backups. Tests point it at a temp folder.</summary>
    internal Func<string> DefaultBackupFolder { get; set; } = DataBackup.DefaultFolder;

    /// <summary>What this launch did with a restore the last session staged. Tests set it.</summary>
    internal Func<DataBackup.ApplyResult?> LastRestoreResult { get; set; } = () => DataBackup.LastApply;

    /// <summary>The time a backup is stamped with. Tests set it.</summary>
    internal Func<DateTime> BackupClock { get; set; } = () => DateTime.Now;

    /// <summary>The folder the backups go to.</summary>
    public string BackupFolderDisplay => string.IsNullOrWhiteSpace(BackupFolder) ? DefaultBackupFolder() : BackupFolder;

    partial void OnBackupFolderChanged(string value)
    {
        OnPropertyChanged(nameof(BackupFolderDisplay));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnAutoBackupEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        // Turned on while the app runs: the first backup need not wait for the hourly check.
        if (value && _autoBackupLoopStarted) _ = RunAutomaticBackupCheckAsync();
    }

    partial void OnBackupIntervalChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedBackupIntervalOption));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    /// <summary>One row of the Back Up Every picker.</summary>
    public sealed record BackupIntervalOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<BackupIntervalOption> BackupIntervalOptions
    {
        get => _backupIntervalOptions;
        private set => SetProperty(ref _backupIntervalOptions, value);
    }
    private IReadOnlyList<BackupIntervalOption> _backupIntervalOptions = BuildBackupIntervalOptions();

    private static IReadOnlyList<BackupIntervalOption> BuildBackupIntervalOptions() => new[]
    {
        new BackupIntervalOption("Day", Loc.T("Settings.BackupEveryDay")),
        new BackupIntervalOption("Week", Loc.T("Settings.BackupEveryWeek")),
        new BackupIntervalOption("Month", Loc.T("Settings.BackupEveryMonth")),
    };

    public BackupIntervalOption? SelectedBackupIntervalOption
    {
        get => BackupIntervalOptions.FirstOrDefault(o => o.Value == DataBackup.NormalizeInterval(BackupInterval));
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            BackupInterval = value.Value;
        }
    }

    private void RelabelBackupIntervalOptions()
    {
        BackupIntervalOptions = BuildBackupIntervalOptions();
        OnPropertyChanged(nameof(SelectedBackupIntervalOption));
    }

    // ── Settings plumbing (LoadAsync / SyncToSettings / ResetSettingsToDefaults) ──

    private void LoadBackupSettings(AppSettings s)
    {
        AutoBackupEnabled = s.AutoBackupEnabled;
        BackupFolder = s.BackupFolder ?? string.Empty;
        BackupInterval = DataBackup.NormalizeInterval(s.BackupInterval);
        // What this launch did with a backup the last session staged.
        if (LastRestoreResult() is { } applied)
        {
            SetBackupStatus(applied.Restored
                    ? Loc.T("Settings.BackupRestored", applied.BackupCreatedUtc.ToLocalTime().ToString("g"))
                    : Loc.T("Settings.BackupRestoreFailed", applied.Error ?? ""),
                error: !applied.Restored);
        }
    }

    private void SaveBackupSettings(AppSettings s)
    {
        s.AutoBackupEnabled = AutoBackupEnabled;
        s.BackupFolder = BackupFolder ?? string.Empty;
        s.BackupInterval = DataBackup.NormalizeInterval(BackupInterval);
    }

    private void ResetBackupSettings(AppSettings defaults)
    {
        AutoBackupEnabled = defaults.AutoBackupEnabled;
        BackupFolder = defaults.BackupFolder;
        BackupInterval = DataBackup.NormalizeInterval(defaults.BackupInterval);
        BackupStatus = string.Empty;
        IsBackupStatusError = false;
        IsBackupRestoreConfirmVisible = false;
        _backupToRestore = null;
    }

    // ── Pickers ──

    /// <summary>The folder picker behind Choose. Internal for tests.</summary>
    internal Func<Task<string?>> PickBackupFolder { get; set; } = PickBackupFolderFromMainWindowAsync;

    /// <summary>The open picker behind Restore Backup. Internal for tests.</summary>
    internal Func<Task<string?>> PickBackupFile { get; set; } = PickBackupFileFromMainWindowAsync;

    private static Avalonia.Controls.TopLevel? MainTopLevel()
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        return owner is null ? null : Avalonia.Controls.TopLevel.GetTopLevel(owner);
    }

    private static async Task<string?> PickBackupFolderFromMainWindowAsync()
    {
        if (MainTopLevel() is not { } top) return null;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("Settings.BackupFolderPickTitle"),
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private static async Task<string?> PickBackupFileFromMainWindowAsync()
    {
        if (MainTopLevel() is not { } top) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("Settings.BackupRestorePickTitle"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(Loc.T("Settings.BackupFileType")) { Patterns = new[] { "*.zip" } },
                new FilePickerFileType(Loc.T("Picker.AllFiles")) { Patterns = new[] { "*" } },
            },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    // ── Commands ──

    [RelayCommand]
    private async Task ChooseBackupFolder()
    {
        string? picked;
        try { picked = await PickBackupFolder(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Backup folder picker failed: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(picked)) return;
        if (DataBackup.IsInsideDataFolder(picked, _persistence.DataDirectory))
        {
            SetBackupStatus(Loc.T("Settings.BackupFolderInsideData"), error: true);
            return;
        }
        BackupFolder = picked;
        if (IsBackupStatusError) SetBackupStatus(string.Empty, error: false);
    }

    [RelayCommand]
    private async Task BackUpNow()
    {
        if (IsBackupBusy) return;
        IsBackupBusy = true;
        SetBackupStatus(Loc.T("Settings.BackupBackingUp"), error: false);
        try
        {
            // What is on screen now goes in.
            await SaveAsync();
            var path = await MakeBackupAsync(DataBackup.BackupPrefix, automatic: false);
            SetBackupStatus(BackupDoneText(path), error: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Backup failed: {ex}");
            SetBackupStatus(Loc.T("Settings.BackupFailed", ex.Message), error: true);
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    private string BackupDoneText(string path) =>
        Loc.T("Settings.BackupDone", Path.GetFileName(path), BackupClock().ToString("t"));

    /// <summary>Writes one backup into the backup folder on a low-priority thread.</summary>
    private Task<string> MakeBackupAsync(string prefix, bool automatic)
    {
        var data = _persistence.DataDirectory;
        var folder = BackupFolderDisplay;
        var version = RunningVersion;
        var now = BackupClock();
        return RunLowPriorityAsync(() =>
            DataBackup.Create(data, folder, prefix, automatic, version, SecretProtector.Current.ComputerId, now));
    }

    /// <summary>
    /// Backups run on their own below-normal thread: zipping a big library takes seconds of CPU
    /// and must never compete with playback or the UI.
    /// </summary>
    private static Task<T> RunLowPriorityAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // Not every OS lets a process change a thread's priority: then it runs as it is.
            try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; }
            catch (Exception ex) when (ex is ThreadStateException or PlatformNotSupportedException) { }
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
        })
        {
            IsBackground = true,
            Name = "Noctis backup",
        };
        thread.Start();
        return done.Task;
    }

    [RelayCommand]
    private async Task RestoreBackup()
    {
        string? path;
        try { path = await PickBackupFile(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Backup picker failed: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(path)) return;
        await AskToRestoreBackupAsync(path);
    }

    /// <summary>Restore's check once a file is picked: a backup this Noctis can restore opens
    /// the confirm step. Internal for tests.</summary>
    internal async Task AskToRestoreBackupAsync(string path)
    {
        IsBackupRestoreConfirmVisible = false;
        var running = RunningVersion;
        var (outcome, manifest) = await Task.Run(() => DataBackup.Check(path, running));
        if (outcome == DataBackup.CheckOutcome.Newer)
        {
            SetBackupStatus(Loc.T("Settings.BackupFromNewer", manifest?.AppVersion ?? ""), error: true);
            return;
        }
        if (outcome != DataBackup.CheckOutcome.Ok || manifest is null)
        {
            SetBackupStatus(Loc.T("Settings.BackupNotBackup"), error: true);
            return;
        }
        _backupToRestore = path;
        BackupRestoreConfirmText = Loc.T("Settings.BackupRestoreConfirm", manifest.CreatedUtc.ToLocalTime().ToString("g"));
        SetBackupStatus(string.Empty, error: false);
        IsBackupRestoreConfirmVisible = true;
    }

    [RelayCommand]
    private void CancelBackupRestore()
    {
        IsBackupRestoreConfirmVisible = false;
        _backupToRestore = null;
    }

    [RelayCommand]
    private async Task ConfirmBackupRestore()
    {
        var path = _backupToRestore;
        IsBackupRestoreConfirmVisible = false;
        _backupToRestore = null;
        if (path is null || IsBackupBusy) return;
        IsBackupBusy = true;
        SetBackupStatus(Loc.T("Settings.BackupBackingUp"), error: false);
        try
        {
            // The data as it is now, first: the way back from this restore.
            await SaveAsync();
            var before = await MakeBackupAsync(DataBackup.BeforeRestorePrefix, automatic: false);
            var data = _persistence.DataDirectory;
            var running = RunningVersion;
            await RunLowPriorityAsync(() => DataBackup.StageRestore(path, data, running, SecretProtector.Current.ComputerId));
            IsBackupRestoreRestartNeeded = true;
            SetBackupStatus(Loc.T("Settings.BackupRestoreReady", Path.GetFileName(before)), error: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Backup restore failed: {ex}");
            SetBackupStatus(ex is InvalidDataException
                    ? Loc.T("Settings.BackupNotBackup")
                    : Loc.T("Settings.BackupFailed", ex.Message),
                error: true);
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>As Data Folder's Restart Now: a new Noctis waits for this one to exit and puts the backup in.</summary>
    [RelayCommand]
    private void RestartAfterBackupRestore()
    {
        if (!StartReplacementInstance())
        {
            SetBackupStatus(Loc.T("Settings.DataFolderRestartManually"), error: true);
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.TryShutdown();
        });
    }

    // ── Automatic backups ──

    /// <summary>The first check waits this long after start-up: never part of the launch.</summary>
    internal static readonly TimeSpan AutoBackupFirstCheck = TimeSpan.FromMinutes(3);
    /// <summary>Then the folder is looked at this often while the app runs.</summary>
    internal static readonly TimeSpan AutoBackupCheckEvery = TimeSpan.FromHours(1);

    /// <summary>Started once by the main window: checks a while after start-up, then hourly.</summary>
    public async Task RunAutomaticBackupsAsync(CancellationToken ct = default)
    {
        if (_autoBackupLoopStarted) return;
        _autoBackupLoopStarted = true;
        try
        {
            await Task.Delay(AutoBackupFirstCheck, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await Dispatcher.UIThread.InvokeAsync<bool>(() => RunAutomaticBackupCheckAsync());
                await Task.Delay(AutoBackupCheckEvery, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// One check: with the switch on and the newest backup in the folder older than the interval,
    /// makes one and deletes the automatic ones past the newest ten. A folder that is missing,
    /// read-only or full gives one quiet log line and the row's error line; the next check tries
    /// again. True when a backup was made. Internal for tests.
    /// </summary>
    internal async Task<bool> RunAutomaticBackupCheckAsync()
    {
        if (!AutoBackupEnabled || IsBackupBusy || IsBackupRestoreRestartNeeded) return false;
        var data = _persistence.DataDirectory;
        var folder = BackupFolderDisplay;
        var interval = BackupInterval;
        var version = RunningVersion;
        var now = BackupClock();
        IsBackupBusy = true;
        try
        {
            var made = await RunLowPriorityAsync(() =>
            {
                if (!DataBackup.IsDue(DataBackup.NewestUtc(folder), interval, now.ToUniversalTime())) return null;
                var path = DataBackup.Create(data, folder, DataBackup.BackupPrefix, automatic: true, version,
                    SecretProtector.Current.ComputerId, now);
                DataBackup.PruneAutomatic(folder);
                return path;
            });
            if (made is null) return false;
            _lastAutoBackupError = null;
            SetBackupStatus(BackupDoneText(made), error: false);
            return true;
        }
        catch (Exception ex)
        {
            if (_lastAutoBackupError != ex.Message)
                DebugLog.Write("Backup", $"automatic backup to '{folder}' failed: {ex.Message}");
            _lastAutoBackupError = ex.Message;
            SetBackupStatus(Loc.T("Settings.BackupAutoFailed", ex.Message), error: true);
            return false;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }
}
