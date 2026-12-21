using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A language switch left two cached strings in the old language: a playlist row's "31 songs ·
/// 1 hr 47 min" line (PlaylistNavItem.MetaText, built once per playlist, shown on the Add to
/// Playlist and Edit Playlist dialogs' tiles) and the album Edit Info header's quality badge
/// (MetadataViewModel caches the whole album's badge and never told the view it changed).
/// </summary>
[Collection("Localization")]
public class LanguageSwitchPlaylistAndBadgeTests
{
    private sealed class PlaylistsPersistence(List<Playlist> playlists) : TestPersistenceService
    {
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(playlists);
    }

    [AvaloniaFact]
    public async Task PlaylistTileMeta_FollowsTheLanguage()
    {
        try
        {
            Loc.Instance.SetCulture("en");
            var lib = new FakeLibraryService();
            var songs = Enumerable.Range(1, 3).Select(i => new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = "A", Album = "B",
                Duration = TimeSpan.FromMinutes(4), FilePath = TestPaths.Primary("langswitch", $"{i}.mp3"),
            }).ToList();
            lib.TrackList.AddRange(songs);
            var pl = new Playlist { Id = Guid.NewGuid(), Name = "Drive", TrackIds = songs.Select(s => s.Id).ToList() };
            using var persistence = new PlaylistsPersistence(new List<Playlist> { pl });
            var sidebar = new SidebarViewModel(persistence, lib);
            await sidebar.LoadPlaylistsAsync();
            var row = sidebar.PlaylistItems.Single(p => p.PlaylistId == pl.Id);
            var english = row.MetaText;
            Assert.StartsWith(Loc.Plural("Count.Songs", 3), english);

            Loc.Instance.SetCulture("fr");
            Assert.StartsWith(Loc.Plural("Count.Songs", 3), row.MetaText);
            Assert.NotEqual(english, row.MetaText);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    [AvaloniaFact]
    public void AlbumEditInfoBadge_FollowsTheLanguage_WhileOpen()
    {
        try
        {
            Loc.Instance.SetCulture("en");
            var id = Guid.NewGuid();
            var tracks = Enumerable.Range(1, 2).Select(i => new Track
            {
                Id = Guid.NewGuid(), Title = $"S{i}", Artist = "A", AlbumArtist = "A", Album = "Album", AlbumId = id,
                TrackNumber = i, Duration = TimeSpan.FromSeconds(200), FilePath = TestPaths.Primary("langbadge", $"{i:00}.flac"),
                Codec = "Flac Audio", Bitrate = 1411, SampleRate = 44100, BitsPerSample = 16, FileSize = 30_000_000,
            }).ToList();
            var lib = new FakeLibraryService();
            lib.TrackList.AddRange(tracks);
            var vm = new MetadataViewModel(tracks[0], new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
                new FakeAnimatedCoverService(), albumScoped: true, albumTracks: tracks,
                metadataSearch: new MetadataSearchPanelTests.FakeSearch());
            Assert.Equal("Lossless", vm.HeaderAudioQualityBadge);
            var raised = new List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            Loc.Instance.SetCulture("de");
            Assert.Equal(Loc.T("Statistics.Lossless"), vm.HeaderAudioQualityBadge);
            Assert.NotEqual("Lossless", vm.HeaderAudioQualityBadge);
            Assert.Contains(nameof(MetadataViewModel.HeaderAudioQualityBadge), raised);
            Assert.Contains(nameof(MetadataViewModel.HeaderAudioQualityDescription), raised);

            // Closed: the window's Closed hook lets go of the language event.
            vm.ReleaseAlbumFile();
            raised.Clear();
            Loc.Instance.SetCulture("fr");
            Assert.DoesNotContain(nameof(MetadataViewModel.HeaderAudioQualityBadge), raised);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
