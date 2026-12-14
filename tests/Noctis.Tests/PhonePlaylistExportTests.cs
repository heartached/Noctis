using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Noctis.Mobile.Services;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// DendyAly 11-22 (#mobile-beta): "a way to import playlists". Import was on the Playlists page's
/// ⋯ since 11-04; Export Playlist, which the desktop has, was not on the phone. A playlist's menu
/// now saves an .m3u8 with the desktop's writer (PlaylistM3uWriter), each song's line its path on
/// the phone, so other players read it and Noctis's own Import matches it again.
/// </summary>
public class PhonePlaylistExportTests
{
    private sealed class SavePicker(bool save = true) : IPlaylistFilePicker
    {
        public string? Name;
        public byte[]? Content;

        public Task<IReadOnlyList<PickedPlaylistFile>> PickPlaylistFilesAsync() =>
            Task.FromResult<IReadOnlyList<PickedPlaylistFile>>(Array.Empty<PickedPlaylistFile>());

        public Task<bool> SavePlaylistFileAsync(string suggestedName, byte[] content)
        {
            if (!save) return Task.FromResult(false);
            Name = suggestedName;
            Content = content;
            return Task.FromResult(true);
        }
    }

    [Theory]
    [InlineData("content://com.android.externalstorage.documents/tree/primary%3AMusic/document/primary%3AMusic%2FBand%2FAlbum%2F01%20One.flac",
        "/storage/emulated/0/Music/Band/Album/01 One.flac")]
    [InlineData("content://com.android.externalstorage.documents/tree/1A2B-3C4D%3AMusic/document/1A2B-3C4D%3AMusic%2Fa.mp3",
        "/storage/1A2B-3C4D/Music/a.mp3")]
    [InlineData("content://media/external/audio/media/42", "content://media/external/audio/media/42")]
    [InlineData("noctis-remote://tr-0123", "noctis-remote://tr-0123")]
    [InlineData("/storage/emulated/0/Music/a.mp3", "/storage/emulated/0/Music/a.mp3")]
    public void AndroidStoragePath_DocumentUrisBecomeTheirPathOnThePhone(string path, string expected) =>
        Assert.Equal(expected, PlaylistM3uWriter.AndroidStoragePath(path));

    [Fact]
    public void Writer_KeepsEachSongOnItsTwoLines_EvenWithLineBreaksInTagsOrNames()
    {
        var song = new Track { Title = "Two\nLines", Artist = "#Band", Duration = TimeSpan.FromSeconds(61.6), FilePath = "x" };
        var text = PlaylistM3uWriter.Write(new[] { song }, _ => "/a\r\nb.mp3");
        Assert.Equal(new[] { "#EXTM3U", "#EXTINF:62,Band - TwoLines", "/ab.mp3" },
            text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task ExportPlaylist_SavesAnM3u8OfItsSongsInOrder_ThatImportMatchesAgain()
    {
        var a = MobileFixtures.Song("Alpha");
        a.FilePath = "content://com.android.externalstorage.documents/tree/primary%3AMusic/document/primary%3AMusic%2FBand%2FAlbum%2F01%20Alpha.flac";
        var b = MobileFixtures.Song("Beta");
        b.FilePath = "content://com.android.externalstorage.documents/tree/primary%3AMusic/document/primary%3AMusic%2FBand%2FAlbum%2F02%20Beta.flac";
        var mix = new Playlist { Name = "Night: Drive", TrackIds = { b.Id, a.Id } };
        using var rig = MobileFixtures.MakeRig(new[] { a, b }, seed: p => p.SavePlaylistsAsync(new List<Playlist> { mix }));
        var picker = new SavePicker();
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Marshal = x => x(),
            TintFactory = rig.Shell.TintFactory,
            PlaylistFiles = picker,
        };
        var playlist = shell.Library.Playlists.Single();

        // No picker (tests, hosts without one): no Export Playlist.
        rig.Shell.OpenPlaylistSheetCommand.Execute(playlist);
        Assert.False(rig.Shell.Sheet!.CanExportPlaylist);
        rig.Shell.CloseSheet();

        shell.OpenPlaylistSheetCommand.Execute(playlist);
        Assert.True(shell.Sheet!.CanExportPlaylist);
        await shell.Sheet.ExportPlaylistCommand.ExecuteAsync(null);

        Assert.False(shell.IsSheetOpen);
        Assert.Equal("Night_ Drive.m3u8", picker.Name);
        var text = Encoding.UTF8.GetString(picker.Content!);
        Assert.False(picker.Content!.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));   // no BOM, as the desktop writes
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.StartsWith("#EXTINF:", lines[1]);
        Assert.EndsWith(" - Beta", lines[1]);
        Assert.Equal("/storage/emulated/0/Music/Band/Album/02 Beta.flac", lines[2]);
        Assert.Equal("/storage/emulated/0/Music/Band/Album/01 Alpha.flac", lines[4]);
        Assert.False(string.IsNullOrEmpty(shell.Player.Notice));

        // Imported again (this phone, or another device with the same songs): the same songs in order.
        var again = PhonePlaylistImport.Analyze(picker.Name!, picker.Content!, new[] { a, b });
        Assert.Equal(new[] { b.Id, a.Id }, again.Matched.Select(t => t.Id));
        Assert.Empty(again.Unmatched);
    }

    [Fact]
    public async Task ExportPlaylist_BackedOutOfThePicker_SaysNothing()
    {
        var a = MobileFixtures.Song("Alpha");
        var mix = new Playlist { Name = "Mix", TrackIds = { a.Id } };
        using var rig = MobileFixtures.MakeRig(new[] { a }, seed: p => p.SavePlaylistsAsync(new List<Playlist> { mix }));
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Marshal = x => x(),
            TintFactory = rig.Shell.TintFactory,
            PlaylistFiles = new SavePicker(save: false),
        };

        Assert.False(await shell.ExportPlaylistAsync(shell.Library.Playlists.Single()));
        Assert.True(string.IsNullOrEmpty(shell.Player.Notice));
    }
}
