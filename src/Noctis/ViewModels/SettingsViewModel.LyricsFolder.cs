using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>Settings ▸ Lyrics ▸ Lyrics location: beside the song, a subfolder, or one central folder.</summary>
public partial class SettingsViewModel
{
    private static readonly string[] MovableLyricsExtensions = { ".lrc", ".elrc", ".ttml", ".lyricsfile" };

    [ObservableProperty] private string _lyricsLocationMode = nameof(Services.LyricsLocationMode.Beside);

    [ObservableProperty] private string _lyricsSubfolderName = LyricsSidecarLocator.DefaultSubfolderName;

    [ObservableProperty] private string _lyricsFolder = string.Empty;

    [ObservableProperty] private string _lyricsFolderStatus = string.Empty;

    [ObservableProperty] private bool _isMovingLyricsFiles;

    private Services.LyricsLocationMode ParsedLyricsLocationMode =>
        Enum.TryParse<Services.LyricsLocationMode>(LyricsLocationMode, out var mode) ? mode : Services.LyricsLocationMode.Beside;

    public bool IsLyricsLocationSubfolder => ParsedLyricsLocationMode == Services.LyricsLocationMode.Subfolder;

    public bool IsLyricsLocationCentral =>
        ParsedLyricsLocationMode is Services.LyricsLocationMode.CentralFlat or Services.LyricsLocationMode.CentralMirrored;

    public bool IsLyricsLocationMirrored => ParsedLyricsLocationMode == Services.LyricsLocationMode.CentralMirrored;

    public bool HasLyricsFolder => !string.IsNullOrWhiteSpace(LyricsFolder);

    public bool CanChooseLyricsMove => ParsedLyricsLocationMode != Services.LyricsLocationMode.Beside;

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

    partial void OnLyricsSubfolderNameChanged(string value) => OnLyricsLocationInputChanged();

    partial void OnLyricsFolderChanged(string value)
    {
        OnPropertyChanged(nameof(HasLyricsFolder));
        OnLyricsLocationInputChanged();
    }

    partial void OnIsMovingLyricsFilesChanged(bool value) => MoveLyricsFilesCommand.NotifyCanExecuteChanged();

    private void OnLyricsLocationInputChanged()
    {
        SyncLyricsLocator();
        OnPropertyChanged(nameof(IsLyricsLocationSubfolder));
        OnPropertyChanged(nameof(IsLyricsLocationCentral));
        OnPropertyChanged(nameof(IsLyricsLocationMirrored));
        OnPropertyChanged(nameof(CanChooseLyricsMove));
        MoveLyricsFilesCommand.NotifyCanExecuteChanged();
        if (_settingsLoaded) _ = SaveAsync();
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
    private void ClearLyricsFolder()
    {
        LyricsFolder = string.Empty;
        LyricsFolderStatus = string.Empty;
    }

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

    private bool CanMoveLyricsFiles() =>
        !IsMovingLyricsFiles
        && ParsedLyricsLocationMode switch
        {
            Services.LyricsLocationMode.Beside => false,
            Services.LyricsLocationMode.Subfolder => true,
            _ => HasLyricsFolder,
        };

    /// <summary>
    /// Moves lyrics files beside the songs to where the chosen location puts them; a name already
    /// taken there is skipped, never overwritten.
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
                if (string.IsNullOrEmpty(beside) || string.IsNullOrEmpty(stem) || !Directory.Exists(beside)) continue;
                if (PathComparison.Comparer.Equals(Path.GetFullPath(beside), Path.GetFullPath(LyricsSidecarLocator.WriteDirectory(audio)))) continue;

                foreach (var file in Directory.EnumerateFiles(beside, stem + ".*").ToList())
                {
                    if (!string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.Ordinal)) continue;
                    var ext = Path.GetExtension(file);
                    if (!MovableLyricsExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;

                    var target = LyricsSidecarLocator.PathFor(audio, ext);
                    if (File.Exists(target)) { skipped++; continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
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
