using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16, Settings › Folders and scanning: the "Skip songs you already have" switch
/// (saved, reloaded, reset) and the status line after a scan that skipped some; and the folder
/// list never takes the same folder twice (other case, trailing slash, inside or around one).
/// </summary>
[Collection("Localization")]
public class SkipKnownSongsSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "skipknownvm-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private SettingsViewModel CreateViewModel(ILibraryService? library = null) => new(
        new PersistenceService(Path.Combine(_root, "data")), library ?? new SkippingLibrary(0), new NoPlays());

    [AvaloniaFact]
    public async Task Switch_StartsOff_SurvivesSaveAndReload()
    {
        var vm = CreateViewModel();
        await vm.LoadAsync();
        Assert.False(vm.SkipKnownSongs);

        vm.SkipKnownSongs = true;
        await vm.SaveAsync();
        var reloaded = CreateViewModel();
        await reloaded.LoadAsync();
        Assert.True(reloaded.SkipKnownSongs);
        Assert.True((await new PersistenceService(Path.Combine(_root, "data")).LoadSettingsAsync()).SkipKnownSongs);
    }

    [AvaloniaFact]
    public void StatusText_SaysHowMany()
    {
        Loc.Instance.SetCulture("en");
        Assert.Equal("12 songs you already have were skipped.", SettingsViewModel.SkippedKnownSongsText(12));
        Assert.Equal("1 song you already have was skipped.", SettingsViewModel.SkippedKnownSongsText(1));
        Assert.Equal("1,234 songs you already have were skipped.", SettingsViewModel.SkippedKnownSongsText(1234));
    }

    [AvaloniaFact]
    public async Task AScanThatSkipped_SaysSoOnTheStatusLine_AndItStaysUp()
    {
        Loc.Instance.SetCulture("en");
        var vm = CreateViewModel(new SkippingLibrary(12));
        await vm.LoadAsync();

        await vm.RescanCommand.ExecuteAsync(null);
        await Task.Delay(3500);

        Assert.Contains("12 songs you already have were skipped.", vm.ScanStatusText);
    }

    [AvaloniaFact]
    public async Task AddFolder_TheSameFolderInAnyForm_OrOneInsideOrAround_IsNotAddedAgain()
    {
        var vm = CreateViewModel();
        await vm.LoadAsync();
        var music = Directory.CreateDirectory(Path.Combine(_root, "Music")).FullName;
        var inside = Directory.CreateDirectory(Path.Combine(music, "Drake")).FullName;

        Assert.True(await vm.AddFolderPath(inside, autoScan: false));
        Assert.False(await vm.AddFolderPath(inside, autoScan: false));
        Assert.False(await vm.AddFolderPath(inside.ToUpperInvariant(), autoScan: false));
        Assert.False(await vm.AddFolderPath(inside + Path.DirectorySeparatorChar, autoScan: false));
        Assert.False(await vm.AddFolderPath(inside + "/", autoScan: false));
        Assert.False(await vm.AddFolderPath(Directory.CreateDirectory(Path.Combine(inside, "Views")).FullName, autoScan: false));
        Assert.False(await vm.AddFolderPath(music, autoScan: false));

        Assert.Equal(new[] { inside }, vm.MusicFolders.ToArray());
    }

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>A library whose every scan skips <c>count</c> files, as LibraryService reports it:
    /// the event during the scan, before it returns.</summary>
    private sealed class SkippingLibrary(int count) : ILibraryService
    {
        private EventHandler<int>? _skipped;
        public event EventHandler<int>? KnownSongsSkipped { add => _skipped += value; remove => _skipped -= value; }

        public Task ScanAsync(IEnumerable<string> folders, CancellationToken ct = default)
        {
            if (count > 0) _skipped?.Invoke(this, count);
            return Task.CompletedTask;
        }

        public IReadOnlyList<Track> Tracks => Array.Empty<Track>();
        public IReadOnlyList<Album> Albums => Array.Empty<Album>();
        public IReadOnlyList<Artist> Artists => Array.Empty<Artist>();
        public event EventHandler? LibraryUpdated { add { } remove { } }
        public event EventHandler<int>? ScanProgress { add { } remove { } }
        public event EventHandler? FavoritesChanged { add { } remove { } }
        public event EventHandler<List<string>>? MusicFoldersChanged { add { } remove { } }
        public event EventHandler<string[]>? ScanAborted { add { } remove { } }
        public Task PauseActiveScanForShutdownAsync(TimeSpan timeout) => Task.CompletedTask;
        public Task ImportFilesAsync(IEnumerable<string> filePaths, CancellationToken ct = default, IProgress<int>? progress = null) => Task.CompletedTask;
        public Track? GetTrackById(Guid id) => null;
        public Album? GetAlbumById(Guid id) => null;
        public IReadOnlyList<Album> GetAlbumsByArtist(string artistName) => Array.Empty<Album>();
        public Task RemoveTrackAsync(Guid id) => Task.CompletedTask;
        public Task RemoveTracksAsync(IEnumerable<Guid> ids) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<Guid, Guid>> RelocateTracksAsync(
            IReadOnlyList<(string oldPath, string newPath)> moves, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid>());
        public Task LoadAsync() => Task.CompletedTask;
        public Task SaveAsync() => Task.CompletedTask;
        public Task SaveTrackUserStateAsync(IReadOnlyCollection<Track> tracks) => Task.CompletedTask;
        public Task ClearAsync() => Task.CompletedTask;
        public Task RebuildIndexAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void NotifyFavoritesChanged() { }
        public void NotifyFavoritesChanged(IReadOnlyCollection<Track>? changed) { }
        public Task SetTracksRatingAsync(IReadOnlyList<Track> tracks, int rating) => Task.CompletedTask;
        public Task SetTracksDislikedAsync(IReadOnlyList<Track> tracks, bool isDisliked) => Task.CompletedTask;
        public Task SetTracksSnoozedAsync(IReadOnlyList<Track> tracks, DateTime? until) => Task.CompletedTask;
        public Task SetTracksBadgeAsync(IReadOnlyList<Track> tracks, string? badge) => Task.CompletedTask;
        public IReadOnlyList<string> GetBadgeNames() => Array.Empty<string>();
        public void NotifyMetadataChanged() { }
        public Task<int> ApplyMergeFeaturedFromTitlesAsync(bool enabled, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> ApplyArtistCreditJoinAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> BackfillMissingArtworkAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
