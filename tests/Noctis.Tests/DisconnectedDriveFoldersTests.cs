using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (jfoifs, 12-16): a music folder on an SD card / USB drive that is not always there.
/// With Settings › Library › Hide Songs on Disconnected Drives on, its songs leave every list while
/// it is away (nothing deleted, nothing saved as hidden) and come back with their plays, favorites
/// and places when it returns, that folder alone scanned. Either switch: a folder back is watched
/// and scanned again. Removal is simulated by renaming the folder (and a fake probe for the drive
/// check's timing); no real drive is touched.
/// </summary>
[Collection("MetadataServiceStatics")]
public class DisconnectedDriveFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "drives-" + Guid.NewGuid().ToString("N"));
    private readonly string _card;
    private readonly string _disk;

    public DisconnectedDriveFoldersTests()
    {
        _card = Path.Combine(_root, "card", "Music");
        _disk = Path.Combine(_root, "disk", "Music");
        WriteMp3(Path.Combine(_card, "Card Album", "01 A1.mp3"), "A1", "Card Album", "Carder");
        WriteMp3(Path.Combine(_card, "Card Album", "02 A2.mp3"), "A2", "Card Album", "Carder");
        WriteMp3(Path.Combine(_card, "Mixed", "01 M1.mp3"), "M1", "Mixed Album", "Mixer");
        WriteMp3(Path.Combine(_disk, "Disk Album", "01 D1.mp3"), "D1", "Disk Album", "Disker");
        WriteMp3(Path.Combine(_disk, "Mixed", "02 M2.mp3"), "M2", "Mixed Album", "Mixer");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string DataDir => Path.Combine(_root, "data");
    private string CardAway => _card + ".away";

    private static void WriteMp3(string path, string title, string album, string artist)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Title = title; f.Tag.Performers = new[] { artist }; f.Tag.AlbumArtists = new[] { artist }; f.Tag.Album = album;
            f.Tag.Track = (uint)(title.EndsWith("2") ? 2 : 1);
            TestTagFiles.Save(f);
        }
    }

    private void CardOut() => Directory.Move(_card, CardAway);
    private void CardIn() => Directory.Move(CardAway, _card);

    private async Task SaveSettingsAsync(PersistenceService persistence, bool hide, bool watch = true)
    {
        var settings = await persistence.LoadSettingsAsync();
        settings.MusicFolders = new List<string> { _card, _disk };
        settings.HideSongsOnDisconnectedDrives = hide;
        settings.WatchFoldersEnabled = watch;
        settings.MetadataSchemaVersion = 1000;
        await persistence.SaveSettingsAsync(settings);
    }

    private static LibraryService NewLibrary(PersistenceService persistence) =>
        new(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new NoOpAudit());

    /// <summary>The card and the disk scanned; A1 a favorite with plays and a rating.</summary>
    private async Task<(LibraryService Library, PersistenceService Persistence)> ScannedAsync(bool hide, IFolderAvailabilityProbe? probe = null)
    {
        var persistence = new PersistenceService(DataDir);
        await SaveSettingsAsync(persistence, hide);
        var library = NewLibrary(persistence);
        if (probe != null) library.FolderProbe = probe;
        await library.ScanAsync(new[] { _card, _disk });
        Assert.Equal(5, library.Tracks.Count);
        var a1 = ByTitle(library.Tracks, "A1")!;
        a1.IsFavorite = true;
        a1.PlayCount = 12;
        a1.Rating = 4;
        await library.SaveAsync();
        return (library, persistence);
    }

    private async Task<LibraryService> ReloadedAsync(PersistenceService persistence)
    {
        var library = NewLibrary(persistence);
        await library.LoadAsync();
        await library.BackgroundInit;
        return library;
    }

    private static Track? ByTitle(IEnumerable<Track> tracks, string title) => tracks.FirstOrDefault(t => t.Title == title);
    private static string[] Titles(IEnumerable<Track> tracks) => tracks.Select(t => t.Title).OrderBy(t => t).ToArray();

    private static void AssertA1StateKept(Track? a1)
    {
        Assert.NotNull(a1);
        Assert.True(a1!.IsFavorite);
        Assert.Equal(12, a1.PlayCount);
        Assert.Equal(4, a1.Rating);
    }

    // ── The library: away and back ──

    [Fact]
    public async Task FolderAway_LeavesEveryList_ButIsFoundById_AndBackBringsItAll()
    {
        var (library, _) = await ScannedAsync(hide: true);
        var a1 = ByTitle(library.Tracks, "A1")!;
        var updates = 0;
        library.LibraryUpdated += (_, _) => updates++;

        await library.SetOfflineFoldersAsync(new[] { _card });

        Assert.Equal(1, updates);
        Assert.Equal(new[] { "D1", "M2" }, Titles(library.Tracks));
        Assert.Equal(5, library.AllTracks.Count);
        Assert.Equal(new[] { "A1", "A2", "M1" }, Titles(library.OfflineTracks));
        Assert.DoesNotContain(library.Albums, a => a.Name == "Card Album");
        Assert.DoesNotContain(library.Artists, a => a.Name == "Carder");
        // An album with songs on both drives shows only the ones that are there.
        var mixed = Assert.Single(library.Albums, a => a.Name == "Mixed Album");
        Assert.Equal(new[] { "M2" }, Titles(mixed.Tracks));
        // Found by id: the queue, playlists and sync never take it for a deleted song.
        Assert.Same(a1, library.GetTrackById(a1.Id));
        Assert.True(library.IsOffline(a1.Id));
        Assert.False(library.IsOffline(ByTitle(library.Tracks, "D1")!.Id));
        // Same set again: nothing to do.
        await library.SetOfflineFoldersAsync(new[] { _card + Path.DirectorySeparatorChar });
        Assert.Equal(1, updates);

        await library.SetOfflineFoldersAsync(Array.Empty<string>());

        Assert.Equal(2, updates);
        Assert.Equal(5, library.Tracks.Count);
        Assert.Equal(2, Assert.Single(library.Albums, a => a.Name == "Mixed Album").Tracks.Count);
        Assert.Same(a1, ByTitle(library.Tracks, "A1"));
        AssertA1StateKept(a1);
        Assert.Empty(library.OfflineTracks);
    }

    [Fact]
    public async Task FolderAway_NothingIsSavedAsHidden_TheSavedLibraryKeepsEverySongAndItsState()
    {
        var (library, persistence) = await ScannedAsync(hide: true);
        await library.SetOfflineFoldersAsync(new[] { _card });
        // A save while away (a play elsewhere, the shutdown flush).
        await library.SaveAsync();

        var settings = await persistence.LoadSettingsAsync();
        Assert.Empty(settings.HiddenLibraryFolders);
        var saved = await persistence.LoadLibraryAsync();
        Assert.Equal(5, saved!.Count);
        AssertA1StateKept(ByTitle(saved, "A1"));

        // A crash while away, the switch off at the next start, the card there: all of it shows.
        await SaveSettingsAsync(persistence, hide: false);
        var next = await ReloadedAsync(persistence);
        Assert.Equal(5, next.Tracks.Count);
        Assert.Empty(next.OfflineFolders);
        AssertA1StateKept(ByTitle(next.Tracks, "A1"));
    }

    [Fact]
    public async Task StartWithTheCardOut_SwitchOn_TheFirstListsLeaveItOut_SwitchOff_AsBefore()
    {
        var (_, persistence) = await ScannedAsync(hide: true);
        CardOut();

        var on = await ReloadedAsync(persistence);
        Assert.True(FolderPathMatch.IsSame(_card, Assert.Single(on.OfflineFolders)));
        Assert.Equal(new[] { "D1", "M2" }, Titles(on.Tracks));
        AssertA1StateKept(ByTitle(on.OfflineTracks, "A1"));

        await SaveSettingsAsync(persistence, hide: false);
        var off = await ReloadedAsync(persistence);
        Assert.Empty(off.OfflineFolders);
        Assert.Equal(5, off.Tracks.Count);
    }

    // ── Scans ──

    [Fact]
    public async Task ScanWithTheCardOut_SwitchOn_KeepsItsSongs_AndAppliesTheOtherFolders()
    {
        var (library, _) = await ScannedAsync(hide: true);
        string[]? aborted = null;
        library.ScanAborted += (_, roots) => aborted = roots;
        CardOut();
        WriteMp3(Path.Combine(_disk, "Disk Album", "02 D2.mp3"), "D2", "Disk Album", "Disker");

        await library.ScanAsync(new[] { _card, _disk });

        Assert.NotNull(aborted);
        Assert.True(FolderPathMatch.IsSame(_card, Assert.Single(aborted!)));
        Assert.Equal(new[] { "A1", "A2", "D1", "D2", "M1", "M2" }, Titles(library.AllTracks));
        AssertA1StateKept(ByTitle(library.AllTracks, "A1"));
    }

    [Fact]
    public async Task ScanWithTheCardOut_SwitchOff_IsAbandonedAsBefore()
    {
        var (library, _) = await ScannedAsync(hide: false);
        CardOut();
        WriteMp3(Path.Combine(_disk, "Disk Album", "02 D2.mp3"), "D2", "Disk Album", "Disker");

        await library.ScanAsync(new[] { _card, _disk });

        // Today's rule: the library as it was, the new disk song waits for a scan with the card in.
        Assert.Equal(new[] { "A1", "A2", "D1", "M1", "M2" }, Titles(library.AllTracks));
    }

    /// <summary>The real file system, with the volume a folder is on (and whether it is a fixed
    /// drive) chosen by the test: no real drive is swapped.</summary>
    private sealed class VolumeProbe : IFolderAvailabilityProbe
    {
        public string? Volume = "vol:CARD";
        public bool Fixed;
        public bool FolderExists(string folder) => Directory.Exists(folder);
        public bool FileExists(string path) => File.Exists(path);
        public IReadOnlyCollection<string> MountedVolumes() => Array.Empty<string>();
        public bool IsOnRemovableDrive(string folder) => false;
        public string? Card;
        // The card's folder is on Volume; every other folder on one disk.
        public string? VolumeId(string folder) => Card != null && FolderPathMatch.IsSame(folder, Card) ? Volume : "vol:DISK";
        public bool IsOnFixedDrive(string folder) => Fixed;
        public bool HasEntries(string folder) => Directory.EnumerateFileSystemEntries(folder).Any();
    }

    [Fact]
    public async Task ScanOfAFolderReorganisedOutsideTheApp_SameVolume_IsScannedAsUsual_NotHeldBack()
    {
        // Review 12-16: Picard / a file manager moved and renamed every file, so none of the known
        // paths exists any more. The card is the same: a normal scan, as with the switch off.
        var probe = new VolumeProbe { Card = _card };
        var (library, _) = await ScannedAsync(hide: true, probe);
        string[]? heldBack = null;
        library.FoldersHeldBack += (_, r) => heldBack = r;
        var sorted = Path.Combine(_card, "Sorted");
        Directory.Move(Path.Combine(_card, "Card Album"), Path.Combine(_root, "tmp-album"));
        Directory.Move(Path.Combine(_card, "Mixed"), Path.Combine(_root, "tmp-mixed"));
        Directory.CreateDirectory(sorted);
        Directory.Move(Path.Combine(_root, "tmp-album"), Path.Combine(sorted, "Carder - Card Album"));
        Directory.Move(Path.Combine(_root, "tmp-mixed"), Path.Combine(sorted, "Mixer - Mixed Album"));

        await library.ScanAsync(new[] { _card, _disk });

        Assert.Null(heldBack);
        Assert.Equal(new[] { "A1", "A2", "D1", "M1", "M2" }, Titles(library.Tracks));
        Assert.All(library.Tracks.Where(t => t.Artist != "Disker" && t.Title != "M2"),
            t => Assert.StartsWith(sorted, t.FilePath, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]  // another card in the slot, a folder of the same name with other songs
    [InlineData(false)] // a blank card / an empty Linux mount point: the folder, empty
    public async Task ScanWithAnotherCardInTheSlot_SwitchOn_KeepsTheKnownSongs_TakesNothingFromIt_AndSaysSo(bool otherSongs)
    {
        var probe = new VolumeProbe { Card = _card };
        var (library, _) = await ScannedAsync(hide: true, probe);
        string[]? heldBack = null;
        library.FoldersHeldBack += (_, r) => heldBack = r;
        CardOut();
        Directory.CreateDirectory(_card);
        if (otherSongs) WriteMp3(Path.Combine(_card, "Stranger", "01 S1.mp3"), "S1", "Stranger Album", "Stranger");
        probe.Volume = "vol:OTHER";

        await library.ScanAsync(new[] { _card, _disk });

        Assert.Equal(new[] { "A1", "A2", "D1", "M1", "M2" }, Titles(library.AllTracks));
        AssertA1StateKept(ByTitle(library.AllTracks, "A1"));
        Assert.True(FolderPathMatch.IsSame(_card, Assert.Single(heldBack!)));
        var status = SettingsViewModel.ScanHeldBackStatus(heldBack!);
        Assert.Contains(heldBack![0], status);
        Assert.DoesNotContain("Settings.", status);
    }

    [Fact]
    public async Task VolumeRemembered_SurvivesARestart_AndARemovedFolderIsForgotten()
    {
        var probe = new VolumeProbe { Card = _card };
        var (library, persistence) = await ScannedAsync(hide: true, probe);
        var file = new FolderVolumes(Path.Combine(DataDir, FolderVolumes.FileName));
        Assert.Equal("vol:CARD", file.Get(_card));

        await SaveSettingsAsync(persistence, hide: true);
        var settings = await persistence.LoadSettingsAsync();
        settings.MusicFolders = new List<string> { _disk };
        await persistence.SaveSettingsAsync(settings);
        await library.ScanAsync(new[] { _disk });
        Assert.Null(new FolderVolumes(Path.Combine(DataDir, FolderVolumes.FileName)).Get(_card));
    }

    // ── The same-folder rules (FolderPresence.Check) ──

    private static (FakeProbe Probe, FolderVolumes Volumes) Rules(string? volumeNow, string? volumeBefore, bool fixedDrive = false, bool empty = false)
    {
        var probe = new FakeProbe();
        probe.Folders.Add(CardRoot);
        if (volumeNow != null) probe.VolumeIds[CardRoot] = volumeNow;
        probe.Fixed = fixedDrive;
        probe.Empty = empty;
        var volumes = new FolderVolumes(null);
        if (volumeBefore != null) volumes.Remember(CardRoot, volumeBefore);
        return (probe, volumes);
    }

    private static readonly string[] Known = { CardRoot + @"\A\01.mp3", CardRoot + @"\A\02.mp3" };

    [Fact]
    public void Rules_SameVolume_IsTheSameFolder_WhateverItsFilesAreCalledNow()
    {
        var (probe, volumes) = Rules("vol:1", "vol:1");
        Assert.Equal(FolderPresence.State.Present, FolderPresence.Check(probe, CardRoot, Known, volumes));
    }

    [Fact]
    public void Rules_AnotherKnownVolume_IsAnotherCard_EvenWithTheSameFileNames()
    {
        var (probe, volumes) = Rules("vol:2", "vol:1");
        probe.Files.UnionWith(Known);
        Assert.Equal(FolderPresence.State.Other, FolderPresence.Check(probe, CardRoot, Known, volumes));
        Assert.Equal("vol:1", volumes.Get(CardRoot));
    }

    [Theory]
    [InlineData(null, "vol:1")]
    [InlineData("vol:1", null)]
    [InlineData(null, null)]
    public void Rules_AVolumeUnknown_AKnownSongThere_IsTheSameFolder_AndItsVolumeIsRemembered(string? now, string? before)
    {
        var (probe, volumes) = Rules(now, before);
        probe.Files.Add(Known[1]);
        Assert.Equal(FolderPresence.State.Present, FolderPresence.Check(probe, CardRoot, Known, volumes));
        Assert.Equal(now ?? before, volumes.Get(CardRoot));
    }

    [Theory]
    [InlineData(true, false, FolderPresence.State.Present)] // a fixed drive's folder with something in it
    [InlineData(true, true, FolderPresence.State.Other)]    // a fixed drive's folder, empty
    [InlineData(false, false, FolderPresence.State.Other)]  // a card with other songs, its volume unknown
    [InlineData(false, true, FolderPresence.State.Other)]   // an empty (Linux) mount point
    public void Rules_VolumeUnknown_NoKnownSongThere(bool fixedDrive, bool empty, FolderPresence.State expected)
    {
        var (probe, volumes) = Rules(null, null, fixedDrive, empty);
        Assert.Equal(expected, FolderPresence.Check(probe, CardRoot, Known, volumes));
    }

    [Fact]
    public void Rules_NoKnownSongs_TheFolderIsEnough_AndMissingIsMissing()
    {
        var (probe, volumes) = Rules("vol:2", "vol:1");
        Assert.Equal(FolderPresence.State.Present, FolderPresence.Check(probe, CardRoot, Array.Empty<string>(), volumes));
        probe.Folders.Clear();
        Assert.Equal(FolderPresence.State.Missing, FolderPresence.Check(probe, CardRoot, Known, volumes));
    }

    [Fact]
    public async Task RescanFolder_WalksThatFolderAlone_ItsChangesApply_TheOthersAreLeftAsTheyAre()
    {
        var (library, _) = await ScannedAsync(hide: true);
        WriteMp3(Path.Combine(_card, "Card Album", "03 A3.mp3"), "A3", "Card Album", "Carder");
        File.Delete(Path.Combine(_card, "Card Album", "02 A2.mp3"));
        // On the disk: not walked by the card's scan (a sleeping disk stays asleep).
        WriteMp3(Path.Combine(_disk, "Disk Album", "02 D2.mp3"), "D2", "Disk Album", "Disker");

        await library.RescanFolderAsync(new[] { _card, _disk }, _card);

        Assert.Equal(new[] { "A1", "A3", "D1", "M1", "M2" }, Titles(library.AllTracks));
        AssertA1StateKept(ByTitle(library.Tracks, "A1"));
    }

    [Fact]
    public async Task RescanFolder_OfAFolderStillAway_ChangesNothing()
    {
        var (library, _) = await ScannedAsync(hide: true);
        CardOut();

        await library.RescanFolderAsync(new[] { _card, _disk }, _card);

        Assert.Equal(5, library.AllTracks.Count);
        AssertA1StateKept(ByTitle(library.AllTracks, "A1"));
    }

    // ── The folder watcher ──

    [Fact]
    public async Task WatcherRemoval_OfSongsWhoseMusicFolderIsNotThere_IsNotApplied()
    {
        var (library, persistence) = await ScannedAsync(hide: false);
        var settings = await persistence.LoadSettingsAsync();
        using var watcher = new LibraryWatcherService(library, () => settings);
        CardOut();
        var cardFile = Path.Combine(_card, "Card Album", "01 A1.mp3");
        var diskFile = Path.Combine(_disk, "Disk Album", "01 D1.mp3");
        File.Delete(diskFile);

        var apply = typeof(LibraryWatcherService).GetMethod("ApplyBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)apply.Invoke(watcher, new object[]
        {
            new WatchBatch(Array.Empty<string>(), new[] { cardFile, diskFile }, new[] { Path.Combine(_card, "Mixed") }),
        })!;

        // The disk file really went; the card's songs stay (a drive pulled out is no deletion).
        Assert.Equal(new[] { "A1", "A2", "M1", "M2" }, Titles(library.AllTracks));
        Assert.Empty((await persistence.LoadSettingsAsync()).ExcludedFilePaths.Where(p => p.StartsWith(_card, StringComparison.OrdinalIgnoreCase)));
    }

    // ── The player ──

    [AvaloniaFact]
    public async Task QueueOfACardThatLeaves_IsKept_AndAllOnTheCard_IsNotAnEmptyLibrary()
    {
        var persistence = new PersistenceService(DataDir);
        await SaveSettingsAsync(persistence, hide: true);
        var library = NewLibrary(persistence);
        await library.ScanAsync(new[] { _card });
        var songs = library.Tracks.OrderBy(t => t.Title).ToList();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.ReplaceQueueAndPlay(songs, 0);
        Assert.Equal(2, vm.UpNext.Count);

        // Every song of the library is on the card.
        await library.SetOfflineFoldersAsync(new[] { _card });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Empty(library.Tracks);

        Assert.Same(songs[0], vm.CurrentTrack);
        Assert.Equal(new[] { "A2", "M1" }, vm.UpNext.Select(t => t.Title));

        vm.MarkFolderAvailability(new[] { _card }, Array.Empty<string>());
        Assert.True(songs.All(t => t.IsFileMissing));
        vm.MarkFolderAvailability(Array.Empty<string>(), new[] { _card });
        Assert.True(songs.All(t => !t.IsFileMissing));
    }

    // ── The phone's server ──

    [Fact]
    public async Task ServerCatalog_WhileAFolderIsAway_SaysItIsPartial_SoAPhoneDropsNothing()
    {
        var (library, persistence) = await ScannedAsync(hide: true);
        var adapter = new LibraryServerAdapter(library, persistence, new NoOpPlayHistory());
        Assert.False(adapter.IsScanning);

        await library.SetOfflineFoldersAsync(new[] { _card });
        Assert.True(adapter.IsScanning);
        // A phone's play of a song on the card still counts on it.
        var a1 = ByTitle(library.OfflineTracks, "A1")!;
        await adapter.ScrobbleAsync(a1.Id, DateTime.UtcNow);
        Assert.Equal(13, a1.PlayCount);

        await library.SetOfflineFoldersAsync(Array.Empty<string>());
        Assert.False(adapter.IsScanning);
    }

    // ── The drive check (FolderAvailabilityMonitor) ──

    private static FolderAvailabilityMonitor.Options Fast => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(40),
        ConfirmDelay = TimeSpan.FromMilliseconds(200),
        ProbeTimeout = TimeSpan.FromMilliseconds(250),
        OfflineRetryFirst = TimeSpan.FromMilliseconds(80),
        OfflineRetryMax = TimeSpan.FromMilliseconds(300),
        NudgeDelay = TimeSpan.FromMilliseconds(20),
        RemovableCheckInterval = TimeSpan.FromHours(1),
    };

    private sealed class FakeProbe : IFolderAvailabilityProbe
    {
        public readonly HashSet<string> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Volumes = new();
        public readonly ConcurrentDictionary<string, int> FolderCalls = new(StringComparer.OrdinalIgnoreCase);
        public string? HangOn;
        public readonly ManualResetEventSlim Release = new(false);

        public bool FolderExists(string folder)
        {
            FolderCalls.AddOrUpdate(folder, 1, (_, n) => n + 1);
            if (string.Equals(HangOn, folder, StringComparison.OrdinalIgnoreCase)) Release.Wait(TimeSpan.FromSeconds(10));
            lock (this) return Folders.Contains(folder);
        }

        public bool FileExists(string path) { lock (this) return Files.Contains(path); }
        public IReadOnlyCollection<string> MountedVolumes() { lock (this) return Volumes.ToArray(); }
        public bool IsOnRemovableDrive(string folder) => false;
        public readonly Dictionary<string, string> VolumeIds = new(StringComparer.OrdinalIgnoreCase);
        public bool Fixed;
        public bool Empty;
        public string? VolumeId(string folder) => VolumeIds.TryGetValue(folder, out var v) ? v : null;
        public bool IsOnFixedDrive(string folder) => Fixed;
        public bool HasEntries(string folder) => !Empty;
        public int Calls(string folder) => FolderCalls.TryGetValue(folder, out var n) ? n : 0;
    }

    private const string CardRoot = @"X:\Music";
    private const string DiskRoot = @"B:\Music";

    private static (FolderAvailabilityMonitor Monitor, FakeProbe Probe, ConcurrentQueue<FolderAvailabilityChange> Changes) Monitor(
        Func<string, IReadOnlyList<string>>? known = null, IEnumerable<string>? offline = null)
    {
        var probe = new FakeProbe();
        probe.Folders.Add(CardRoot);
        probe.Folders.Add(DiskRoot);
        probe.Volumes.AddRange(new[] { @"B:\", @"X:\" });
        var monitor = new FolderAvailabilityMonitor(probe, known ?? (_ => Array.Empty<string>()), Fast);
        var changes = new ConcurrentQueue<FolderAvailabilityChange>();
        monitor.Changed += (_, c) => changes.Enqueue(c);
        monitor.SetRoots(new[] { CardRoot, DiskRoot }, offline);
        return (monitor, probe, changes);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int ms = 5000)
    {
        var until = Environment.TickCount64 + ms;
        while (!condition() && Environment.TickCount64 < until) await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }

    [Fact]
    public async Task Monitor_AFolderThatIsThere_IsNeverAskedWithoutAReason()
    {
        var (monitor, probe, _) = Monitor();
        using var _m = monitor;
        monitor.Start();
        await Task.Delay(600); // ~15 rounds
        // A sleeping disk is never woken by the check: no device message, no volume change, no look.
        Assert.Equal(0, probe.Calls(DiskRoot));
        Assert.Equal(0, probe.Calls(CardRoot));

        // A volume of its own coming or going is a reason, for that drive's folders only.
        lock (probe) probe.Volumes.Add(@"Q:\");
        await Task.Delay(300);
        Assert.Equal(0, probe.Calls(DiskRoot));
        monitor.Nudge(new[] { @"X:\" });
        await WaitUntilAsync(() => probe.Calls(CardRoot) > 0);
        Assert.Equal(0, probe.Calls(DiskRoot));
    }

    [Fact]
    public async Task Monitor_ACardPulledOut_CountsAfterTheSecondLook_ACardThatBlinks_ChangesNothing()
    {
        var (monitor, probe, changes) = Monitor();
        using var _m = monitor;
        monitor.Start();

        // Blink: gone for ~100 ms, back before the second look.
        lock (probe) probe.Folders.Remove(CardRoot);
        monitor.Nudge(new[] { @"X:\" });
        await WaitUntilAsync(() => probe.Calls(CardRoot) >= 1);
        lock (probe) probe.Folders.Add(CardRoot);
        await Task.Delay(600);
        Assert.Empty(changes);
        Assert.Empty(monitor.Offline);

        // Pulled out for good: the volume leaves the table (no device message needed).
        var started = Environment.TickCount64;
        lock (probe)
        {
            probe.Folders.Remove(CardRoot);
            probe.Volumes.Remove(@"X:\");
        }
        await WaitUntilAsync(() => !changes.IsEmpty);
        Assert.True(Environment.TickCount64 - started >= 190, "a change counts only after the second look");
        Assert.True(changes.TryDequeue(out var lost));
        Assert.Equal(new[] { CardRoot }, lost!.Lost);
        Assert.Empty(lost.Returned);
        Assert.Equal(new[] { CardRoot }, monitor.Offline);
        Assert.Equal(0, probe.Calls(DiskRoot));
    }

    [Fact]
    public async Task Monitor_AFolderAway_IsLookedForAgain_AndComesBackOnlyAsTheSameFolder()
    {
        var known = new[] { CardRoot + @"\Album\01.mp3", CardRoot + @"\Album\02.mp3" };
        var (monitor, probe, changes) = Monitor(f => FolderPathMatch.IsSame(f, CardRoot) ? known : Array.Empty<string>(),
            offline: new[] { CardRoot });
        using var _m = monitor;
        lock (probe) probe.Folders.Remove(CardRoot);
        monitor.Start();
        await WaitUntilAsync(() => probe.Calls(CardRoot) >= 3); // backed-off retries, no nudge

        // Another card in the slot: the folder is there, none of its songs.
        lock (probe) probe.Folders.Add(CardRoot);
        await Task.Delay(800);
        Assert.Empty(changes);
        Assert.Equal(new[] { CardRoot }, monitor.Offline);

        // The right card.
        lock (probe) probe.Files.Add(known[1]);
        await WaitUntilAsync(() => !changes.IsEmpty);
        Assert.True(changes.TryDequeue(out var back));
        Assert.Equal(new[] { CardRoot }, back!.Returned);
        Assert.Empty(monitor.Offline);
    }

    [Fact]
    public async Task Monitor_AShareThatHangs_IsGivenUpOnInTime_AndNotAskedAgainWhileItHangs()
    {
        var (monitor, probe, changes) = Monitor();
        using var _m = monitor;
        probe.HangOn = CardRoot;
        monitor.Start();
        monitor.Nudge(new[] { CardRoot });

        // No answer in 250 ms is "not there": away after the second look, without a second thread on it.
        await WaitUntilAsync(() => !changes.IsEmpty);
        Assert.Equal(new[] { CardRoot }, monitor.Offline);
        await Task.Delay(500);
        Assert.Equal(1, probe.Calls(CardRoot));

        probe.HangOn = null;
        probe.Release.Set();
        await WaitUntilAsync(() => changes.Count >= 2);
        Assert.Empty(monitor.Offline);
    }

    // ── The coordinator, on real (renamed) folders ──

    private sealed class Watcher
    {
        public int Refreshes;
        public void Refresh() => Interlocked.Increment(ref Refreshes);
    }

    private (OfflineFoldersCoordinator Coordinator, Watcher Watcher, ConcurrentQueue<(IReadOnlyList<string> Lost, IReadOnlyList<string> Returned)> Marks)
        Coordinator(LibraryService library, AppSettings settings)
    {
        var watcher = new Watcher();
        var marks = new ConcurrentQueue<(IReadOnlyList<string>, IReadOnlyList<string>)>();
        var monitor = new FolderAvailabilityMonitor(LocalFolderAvailabilityProbe.Instance, library.KnownFilesUnder, Fast);
        var coordinator = new OfflineFoldersCoordinator(library, () => settings, watcher.Refresh,
            (lost, returned) => marks.Enqueue((lost, returned)), monitor);
        return (coordinator, watcher, marks);
    }

    [Fact]
    public async Task Coordinator_SwitchOn_CardOutLeavesTheLists_CardBackReturnsWithItsNewSongs()
    {
        var (library, persistence) = await ScannedAsync(hide: true);
        var settings = await persistence.LoadSettingsAsync();
        var (coordinator, watcher, marks) = Coordinator(library, settings);
        using var _c = coordinator;
        await coordinator.StartAsync();
        Assert.True(coordinator.Monitor.IsRunning);
        Assert.Empty(library.OfflineFolders);

        CardOut();
        coordinator.Nudge();
        await WaitUntilAsync(() => library.OfflineFolders.Count == 1);
        Assert.Equal(new[] { "D1", "M2" }, Titles(library.Tracks));
        await WaitUntilAsync(() => !marks.IsEmpty);
        Assert.True(marks.TryDequeue(out var mark));
        Assert.True(FolderPathMatch.IsSame(_card, Assert.Single(mark.Lost)));

        // While away a song was added to the card (on another computer).
        WriteMp3(Path.Combine(CardAway, "Card Album", "03 A3.mp3"), "A3", "Card Album", "Carder");
        CardIn();
        coordinator.Nudge();
        await WaitUntilAsync(() => library.OfflineFolders.Count == 0 && ByTitle(library.Tracks, "A3") != null);
        Assert.Equal(new[] { "A1", "A2", "A3", "D1", "M1", "M2" }, Titles(library.Tracks));
        AssertA1StateKept(ByTitle(library.Tracks, "A1"));
        Assert.True(watcher.Refreshes >= 2); // dead watcher dropped, new one made
    }

    [Fact]
    public async Task Coordinator_SwitchOff_AFolderMissingAtStart_IsWatchedAndScannedWhenItComesBack()
    {
        var (library, persistence) = await ScannedAsync(hide: false);
        var settings = await persistence.LoadSettingsAsync();
        CardOut();
        var (coordinator, watcher, marks) = Coordinator(library, settings);
        using var _c = coordinator;
        await coordinator.StartAsync();
        Assert.True(FolderPathMatch.IsSame(_card, Assert.Single(coordinator.Monitor.Offline)));
        // Off: nothing leaves the lists.
        Assert.Equal(5, library.Tracks.Count);

        WriteMp3(Path.Combine(CardAway, "New", "01 N1.mp3"), "N1", "New Album", "Newer");
        CardIn();
        await WaitUntilAsync(() => ByTitle(library.Tracks, "N1") != null); // found by the backed-off retry
        Assert.Empty(library.OfflineFolders);
        Assert.Empty(marks);
        Assert.True(watcher.Refreshes >= 1);
    }

    [Fact]
    public async Task Coordinator_SwitchTurnedOff_ShowsEverySongAgain_BothOff_FollowsNothing()
    {
        var (library, persistence) = await ScannedAsync(hide: true);
        var settings = await persistence.LoadSettingsAsync();
        CardOut();
        await library.SetOfflineFoldersAsync(new[] { _card }); // as LoadAsync would have
        var (coordinator, _, _) = Coordinator(library, settings);
        using var _c = coordinator;
        await coordinator.StartAsync();
        Assert.Single(library.OfflineFolders);

        settings.HideSongsOnDisconnectedDrives = false;
        await coordinator.SettingsChangedAsync();
        Assert.Empty(library.OfflineFolders);
        Assert.Equal(5, library.Tracks.Count);

        settings.WatchFoldersEnabled = false;
        await coordinator.SettingsChangedAsync();
        Assert.False(coordinator.Monitor.IsRunning);

        settings.HideSongsOnDisconnectedDrives = true;
        await coordinator.SettingsChangedAsync();
        Assert.True(coordinator.Monitor.IsRunning);
        Assert.Single(library.OfflineFolders);
    }

    [Fact]
    public void VolumeHook_UnitMask_NamesTheDriveRoots()
    {
        Assert.Equal(new[] { @"A:\", @"E:\", @"Z:\" }, VolumeChangeHook.DrivesOf((1u << 0) | (1u << 4) | (1u << 25)));
        Assert.Empty(VolumeChangeHook.DrivesOf(0));
    }

    private sealed class NoOpAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    // ── macOS: the startup disk is a fixed drive ──

    /// <summary>macOS 12-21: with no drive type and no volume id on a Mac, a folder on the Mac's
    /// own disk whose songs were all moved outside the app was "another card": away at every
    /// start, its new files never scanned. The startup disk is told from the mount table.</summary>
    [Theory]
    [InlineData("/Users/me/Music/Incoming", true)]
    [InlineData("/private/tmp/music", true)]
    [InlineData("/System/Volumes/Data/Users/me/Music", true)]
    [InlineData("/Volumes/CARD/Music", false)]          // a card, a USB disk, a disk image
    [InlineData("/Volumes/CARD", false)]
    [InlineData("/Volumes/Gone/Music", true)]            // not mounted: a plain folder on the startup disk
    [InlineData("/Users/me/nas/Music", false)]           // a share mounted in the home folder
    public void MacStartupVolume_IsToldFromTheMountTable(string folder, bool expected)
    {
        // Asked on a Mac only. Windows makes C:\Volumes\CARD of these paths (Path.GetFullPath).
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix paths");
        var mounts = new[] { "/", "/System/Volumes/Data", "/System/Volumes/VM", "/dev", "/Volumes/CARD/", "/Users/me/nas" };

        Assert.Equal(expected, LocalFolderAvailabilityProbe.IsOnMacStartupVolume(folder, mounts));
    }

    [Fact]
    public void MacStartupVolume_NoMountTable_IsNotAssumed() =>
        Assert.False(LocalFolderAvailabilityProbe.IsOnMacStartupVolume("/Users/me/Music", Array.Empty<string>()));

    /// <summary>The rule end to end with the real probe's answer for a fixed drive: every known
    /// song gone, other files there, no volume id: the folder is there and gets scanned.</summary>
    [Fact]
    public void AReorganisedFolderOnAFixedDrive_WithNoVolumeId_IsPresent()
    {
        var folder = Path.Combine(_root, "reorganised");
        Directory.CreateDirectory(Path.Combine(folder, "Sorted"));
        File.WriteAllText(Path.Combine(folder, "Sorted", "new.mp3"), "x");
        var known = new[] { Path.Combine(folder, "old-1.mp3"), Path.Combine(folder, "old-2.mp3") };

        var onMac = new VolumeProbe { Volume = null, Card = folder, Fixed = true };
        var before = new VolumeProbe { Volume = null, Card = folder, Fixed = false };

        Assert.Equal(FolderPresence.State.Present, FolderPresence.Check(onMac, folder, known));
        Assert.Equal(FolderPresence.State.Other, FolderPresence.Check(before, folder, known));
        if (OperatingSystem.IsMacOS())
            Assert.True(LocalFolderAvailabilityProbe.Instance.IsOnFixedDrive(folder));
    }
}
