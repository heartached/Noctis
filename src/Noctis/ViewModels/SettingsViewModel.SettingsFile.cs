using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Advanced › Settings File (GitHub #312: "there's no way to import or move just the
/// configuration into a new data folder"). Export writes the settings alone to a file
/// (<see cref="SettingsTransfer"/>: no library, covers, sign-ins or this computer's own values);
/// Import puts a file's settings onto the saved ones, after keeping the replaced ones beside them
/// (<see cref="SettingsTransfer.BackupFileName"/>), and asks for a restart: this view-model and the
/// services read their settings once at launch, and its own save would otherwise write the old
/// values back.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty] private string _settingsFileStatus = string.Empty;
    [ObservableProperty] private bool _isSettingsFileStatusError;
    /// <summary>Imported settings wait for a restart: nothing this session saves replaces them.</summary>
    [ObservableProperty] private bool _isSettingsImportRestartNeeded;

    public bool IsSettingsFileInfoVisible => SettingsFileStatus.Length > 0 && !IsSettingsFileStatusError;
    public bool IsSettingsFileErrorVisible => SettingsFileStatus.Length > 0 && IsSettingsFileStatusError;
    partial void OnSettingsFileStatusChanged(string value) => NotifySettingsFileStatusVisibility();
    partial void OnIsSettingsFileStatusErrorChanged(bool value) => NotifySettingsFileStatusVisibility();

    private void NotifySettingsFileStatusVisibility()
    {
        OnPropertyChanged(nameof(IsSettingsFileInfoVisible));
        OnPropertyChanged(nameof(IsSettingsFileErrorVisible));
    }

    private void SetSettingsFileStatus(string text, bool error)
    {
        SettingsFileStatus = text;
        IsSettingsFileStatusError = error;
    }

    /// <summary>The save picker behind Export (a path, or null when cancelled). Internal for tests.</summary>
    internal Func<Task<string?>> PickSettingsExportFile { get; set; } = () => PickSettingsFileAsync(save: true);

    /// <summary>The open picker behind Import (a path, or null when cancelled). Internal for tests.</summary>
    internal Func<Task<string?>> PickSettingsImportFile { get; set; } = () => PickSettingsFileAsync(save: false);

    private static async Task<string?> PickSettingsFileAsync(bool save)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var top = owner is null ? null : Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top is null) return null;
        var type = new FilePickerFileType(Loc.T("Settings.SettingsFile")) { Patterns = new[] { "*.json" } };
        if (save)
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Settings.SettingsExportPickTitle"),
                SuggestedFileName = "Noctis settings",
                DefaultExtension = "json",
                FileTypeChoices = new[] { type },
            });
            return file?.TryGetLocalPath();
        }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("Settings.SettingsImportPickTitle"),
            AllowMultiple = false,
            FileTypeFilter = new[] { type, new FilePickerFileType(Loc.T("Picker.AllFiles")) { Patterns = new[] { "*" } } },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    [RelayCommand]
    private async Task ExportSettings()
    {
        string? path;
        try { path = await PickSettingsExportFile(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Settings export picker failed: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            // What is on screen now, saved first, then read back as the file holds it.
            await SaveAsync();
            var settings = await Task.Run(() => _persistence.LoadSettingsAsync());
            var bytes = SettingsTransfer.Export(settings, RunningVersion);
            await Task.Run(() => AtomicFileWriter.WriteAllBytes(path, bytes));
            SetSettingsFileStatus(Loc.T("Settings.SettingsExported", path), error: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Settings export failed: {ex}");
            SetSettingsFileStatus(Loc.T("Settings.SettingsFileFailed", ex.Message), error: true);
        }
    }

    [RelayCommand]
    private async Task ImportSettings()
    {
        string? path;
        try { path = await PickSettingsImportFile(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Settings import picker failed: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(path)) return;
        await ImportSettingsFromAsync(path);
    }

    /// <summary>Import's work once a file is picked. Internal for tests.</summary>
    internal async Task ImportSettingsFromAsync(string path)
    {
        SettingsTransfer.Imported? imported;
        try
        {
            imported = await Task.Run(() =>
            {
                var info = new FileInfo(path);
                return info.Length > SettingsTransfer.MaxFileBytes ? null : SettingsTransfer.Read(File.ReadAllBytes(path));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            SetSettingsFileStatus(Loc.T("Settings.SettingsFileFailed", ex.Message), error: true);
            return;
        }
        if (imported is null)
        {
            SetSettingsFileStatus(Loc.T("Settings.SettingsImportNotSettings"), error: true);
            return;
        }

        var backup = Path.Combine(_persistence.DataDirectory, SettingsTransfer.BackupFileName);
        // Under the save lock: a save already running would land after the import otherwise.
        await _saveLock.WaitAsync();
        var wasSuspended = _suspendSettingPersistence;
        try
        {
            // From here this session saves nothing more over the imported file (the shutdown save
            // included): what it holds in memory is the settings from before.
            _suspendSettingPersistence = true;
            await Task.Run(async () =>
            {
                var before = await _persistence.LoadSettingsAsync();
                AtomicFileWriter.WriteAllBytes(backup, SettingsTransfer.Export(before, RunningVersion));
                await _persistence.UpdateSettingsAsync(current => SettingsTransfer.ApplyTo(current, imported));
            });
        }
        catch (Exception ex)
        {
            _suspendSettingPersistence = wasSuspended;
            Debug.WriteLine($"[Settings] Settings import failed: {ex}");
            SetSettingsFileStatus(Loc.T("Settings.SettingsFileFailed", ex.Message), error: true);
            return;
        }
        finally
        {
            _saveLock.Release();
        }
        IsSettingsImportRestartNeeded = true;
        SetSettingsFileStatus(Loc.T("Settings.SettingsImported", imported.Count, backup), error: false);
    }

    /// <summary>As Data Folder's Restart Now: a new Noctis waits for this one to exit.</summary>
    [RelayCommand]
    private void RestartAfterSettingsImport()
    {
        if (!StartReplacementInstance())
        {
            SetSettingsFileStatus(Loc.T("Settings.DataFolderRestartManually"), error: true);
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.TryShutdown();
        });
    }
}
