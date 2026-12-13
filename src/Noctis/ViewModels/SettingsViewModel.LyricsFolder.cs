using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>Settings ▸ Lyrics ▸ Lyrics location (GitHub #302): beside the song, a subfolder of
/// its folder, or one central folder that mirrors the music folders.</summary>
public partial class SettingsViewModel
{
    private static readonly string[] MovableLyricsExtensions = { ".lrc", ".elrc", ".ttml", ".lyricsfile" };

    [ObservableProperty] private string _lyricsLocationMode = nameof(Services.LyricsLocationMode.Beside);

    [ObservableProperty] private string _lyricsSubfolderName = LyricsSidecarLocator.DefaultSubfolderName;

    [ObservableProperty] private string _lyricsFolder = string.Empty;

    [ObservableProperty] private string _lyricsFolderStatus = string.Empty;

    [ObservableProperty] private bool _isMovingLyricsFiles;

    private Services.LyricsLocationMode ParsedLyricsLocationMode => LyricsSidecarLocator.ParseMode(LyricsLocationMode);

    public bool IsLyricsLocationSubfolder => ParsedLyricsLocationMode == Services.LyricsLocationMode.Subfolder;

    public bool IsLyricsLocationCentral => ParsedLyricsLocationMode == Services.LyricsLocationMode.CentralMirrored;

    public bool HasLyricsFolder => !string.IsNullOrWhiteSpace(LyricsFolder);

    /// <summary>One folder is chosen as the mode but no folder is picked yet: lyrics stay beside
    /// the songs until one is, and the row says so.</summary>
    public bool ShowLyricsFolderNeededHint => IsLyricsLocationCentral && !HasLyricsFolder;

    public IReadOnlyList<LyricsChoiceOption> LyricsLocationOptions
    {
        get => _lyricsLocationOptions;
        private set => SetProperty(ref _lyricsLocationOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _lyricsLocationOptions = BuildLyricsLocationOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildLyricsLocationOptions() =>
        Enum.GetValues<Services.LyricsLocationMode>()
            .Select(m => new LyricsChoiceOption(m.ToString(), Loc.T($"Settings.LyricsLocation.{m}")))
            .ToList();

    public LyricsChoiceOption? SelectedLyricsLocationOption
    {
        get
        {
            var current = ParsedLyricsLocationMode.ToString();
            return LyricsLocationOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            LyricsLocationMode = value.Value;
        }
    }

    partial void OnLyricsLocationModeChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedLyricsLocationOption));
        OnLyricsLocationInputChanged();
    }

    partial void OnLyricsSubfolderNameChanged(string? oldValue, string newValue)
    {
        // One plain folder name only. Anything else ("a/b", "..", "CON", empty) is not taken:
        // the box goes back to the name in use, so it never shows a name lyrics are not saved to.
        if (!LyricsSidecarLocator.IsPlainName(newValue))
        {
            LyricsSubfolderName = LyricsSidecarLocator.IsPlainName(oldValue) ? oldValue!.Trim() : LyricsSidecarLocator.DefaultSubfolderName;
            return;
        }
        if (newValue != newValue.Trim())
        {
            LyricsSubfolderName = newValue.Trim();
            return;
        }
        OnLyricsLocationInputChanged();
    }

    partial void OnLyricsFolderChanged(string value)
    {
        OnPropertyChanged(nameof(HasLyricsFolder));
        OnLyricsLocationInputChanged();
    }

    partial void OnIsMovingLyricsFilesChanged(bool value) => MoveLyricsFilesCommand.NotifyCanExecuteChanged();

    private void OnLyricsLocationInputChanged()
    {
        SyncLyricsLocator();
        LyricsFolderStatus = string.Empty;
        OnPropertyChanged(nameof(IsLyricsLocationSubfolder));
        OnPropertyChanged(nameof(IsLyricsLocationCentral));
        OnPropertyChanged(nameof(ShowLyricsFolderNeededHint));
        MoveLyricsFilesCommand.NotifyCanExecuteChanged();
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    private void SyncLyricsLocator()
    {
        LyricsSidecarLocator.Mode = ParsedLyricsLocationMode;
        LyricsSidecarLocator.SubfolderName = LyricsSubfolderName;
        LyricsSidecarLocator.Folder = LyricsFolder;
        SyncLyricsMusicRoots();
    }

    private void SyncLyricsMusicRoots() => LyricsSidecarLocator.MusicRoots = MusicFolders.ToArray();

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
    private void ClearLyricsFolder() => LyricsFolder = string.Empty;

    [RelayCommand(CanExecute = nameof(CanMoveLyricsFiles))]
    private async Task MoveLyricsFilesAsync()
    {
        var audioPaths = _library.AllTracks
            .Where(t => t.SourceType == SourceType.Local && !string.IsNullOrWhiteSpace(t.FilePath))
            .Select(t => t.FilePath)
            .ToList();
        IsMovingLyricsFiles = true;
        LyricsFolderStatus = string.Empty;
        try
        {
            var (moved, skipped) = await Task.Run(() => MoveLyricsFilesToLocation(audioPaths));
            LyricsFolderStatus = moved == 0 && skipped == 0
                ? Loc.T("Settings.LyricsFolderNothingToMove")
                : Loc.T("Settings.LyricsFolderMoved", moved, skipped);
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

    /// <summary>Any mode can gather the files: Beside brings them back beside the songs. One
    /// folder needs its folder picked first.</summary>
    private bool CanMoveLyricsFiles() => !IsMovingLyricsFiles && !ShowLyricsFolderNeededHint;

    /// <summary>
    /// Moves each song's lyrics files from every other place the setting can name to the place
    /// it names now; a name already taken there is skipped, never overwritten. A plain .txt is
    /// only taken out of a lyrics folder, never from beside a song (there it may be the user's
    /// own notes). A lyrics folder the move empties is removed.
    /// </summary>
    internal static (int Moved, int Skipped) MoveLyricsFilesToLocation(IEnumerable<string> audioPaths,
        AppWrittenSidecarRegistry? registry = null)
    {
        registry ??= AppWrittenSidecarRegistry.Default;
        var moved = 0;
        var skipped = 0;
        foreach (var audio in audioPaths)
        {
            try
            {
                var beside = Path.GetDirectoryName(audio);
                var stem = Path.GetFileNameWithoutExtension(audio);
                if (string.IsNullOrEmpty(beside) || string.IsNullOrEmpty(stem)) continue;
                var targetDir = Path.GetFullPath(LyricsSidecarLocator.WriteDirectory(audio));

                foreach (var source in LyricsSidecarLocator.SearchDirectories(audio))
                {
                    if (PathComparison.Comparer.Equals(Path.GetFullPath(source), targetDir) || !Directory.Exists(source)) continue;
                    var fromBeside = PathComparison.Comparer.Equals(Path.GetFullPath(source), Path.GetFullPath(beside));

                    foreach (var file in Directory.EnumerateFiles(source, stem + ".*").ToList())
                    {
                        if (!string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.Ordinal)) continue;
                        var ext = Path.GetExtension(file);
                        var lyrics = MovableLyricsExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
                                     || (!fromBeside && ext.Equals(".txt", StringComparison.OrdinalIgnoreCase));
                        if (!lyrics) continue;

                        try
                        {
                            var target = Path.Combine(targetDir, Path.GetFileName(file));
                            if (File.Exists(target)) { skipped++; continue; }
                            LyricsSidecarLocator.EnsureDirectory(target);
                            // Still no folder: the song's own folder is gone. Its lyrics stay put.
                            if (!Directory.Exists(targetDir)) { skipped++; continue; }
                            File.Move(file, target);
                            if (registry.Remove(file)) registry.Add(target);
                            moved++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            skipped++;
                        }
                    }
                    LyricsSidecarLocator.RemoveIfEmptied(source);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                skipped++;
            }
        }
        return (moved, skipped);
    }
}
