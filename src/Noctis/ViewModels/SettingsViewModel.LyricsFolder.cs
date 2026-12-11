using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>Settings ▸ Lyrics ▸ Lyrics folder: one folder for lyrics files instead of beside each song.</summary>
public partial class SettingsViewModel
{
    private static readonly string[] MovableLyricsExtensions = { ".lrc", ".elrc", ".ttml", ".lyricsfile" };

    [ObservableProperty] private string _lyricsFolder = string.Empty;

    [ObservableProperty] private string _lyricsFolderStatus = string.Empty;

    [ObservableProperty] private bool _isMovingLyricsFiles;

    public bool HasLyricsFolder => !string.IsNullOrWhiteSpace(LyricsFolder);

    partial void OnLyricsFolderChanged(string value)
    {
        LyricsSidecarLocator.Folder = value;
        OnPropertyChanged(nameof(HasLyricsFolder));
        MoveLyricsFilesCommand.NotifyCanExecuteChanged();
        if (_settingsLoaded) _ = SaveAsync();
    }

    internal Func<Task<string?>> PickLyricsFolder { get; set; } = PickLyricsFolderFromMainWindowAsync;

    private static async Task<string?> PickLyricsFolderFromMainWindowAsync()
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var top = owner is null ? null : Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top is null) return null;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
        {
            Title = Loc.T("Settings.LyricsFolder"),
            AllowMultiple = false
        });
        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    [RelayCommand]
    private async Task BrowseLyricsFolderAsync()
    {
        try
        {
            var path = await PickLyricsFolder();
            if (!string.IsNullOrWhiteSpace(path)) LyricsFolder = path;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Settings", $"lyrics folder picker failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearLyricsFolder()
    {
        LyricsFolder = string.Empty;
        LyricsFolderStatus = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanMoveLyricsFiles))]
    private async Task MoveLyricsFilesAsync()
    {
        var folder = LyricsFolder;
        var audioPaths = _library.AllTracks
            .Where(t => t.SourceType == SourceType.Local && !string.IsNullOrWhiteSpace(t.FilePath))
            .Select(t => t.FilePath)
            .ToList();
        IsMovingLyricsFiles = true;
        LyricsFolderStatus = string.Empty;
        try
        {
            var (moved, skipped) = await Task.Run(() => MoveLyricsFilesInto(folder, audioPaths));
            LyricsFolderStatus = Loc.T("Settings.LyricsFolderMoved", moved, skipped);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Settings", $"moving lyrics files failed: {ex.Message}");
            LyricsFolderStatus = Loc.T("Settings.LyricsFolderMoveFailed");
        }
        finally
        {
            IsMovingLyricsFiles = false;
        }
    }

    private bool CanMoveLyricsFiles() => HasLyricsFolder && !IsMovingLyricsFiles;

    partial void OnIsMovingLyricsFilesChanged(bool value) => MoveLyricsFilesCommand.NotifyCanExecuteChanged();

    /// <summary>Moves lyrics files beside the songs into <paramref name="folder"/>; a name already taken there is skipped, not overwritten.</summary>
    internal static (int Moved, int Skipped) MoveLyricsFilesInto(string folder, IEnumerable<string> audioPaths,
        AppWrittenSidecarRegistry? registry = null)
    {
        registry ??= AppWrittenSidecarRegistry.Default;
        Directory.CreateDirectory(folder);
        var moved = 0;
        var skipped = 0;
        foreach (var audio in audioPaths)
        {
            try
            {
                var beside = Path.GetDirectoryName(audio);
                var stem = Path.GetFileNameWithoutExtension(audio);
                if (string.IsNullOrEmpty(beside) || string.IsNullOrEmpty(stem) || !Directory.Exists(beside)) continue;
                if (PathComparison.Comparer.Equals(Path.GetFullPath(beside), Path.GetFullPath(folder))) continue;

                foreach (var file in Directory.EnumerateFiles(beside, stem + ".*").ToList())
                {
                    if (!string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.Ordinal)) continue;
                    var ext = Path.GetExtension(file);
                    if (!MovableLyricsExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;

                    var target = Path.Combine(folder, Path.GetFileName(file));
                    if (File.Exists(target)) { skipped++; continue; }
                    File.Move(file, target);
                    if (registry.Remove(file)) registry.Add(target);
                    moved++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return (moved, skipped);
    }
}
