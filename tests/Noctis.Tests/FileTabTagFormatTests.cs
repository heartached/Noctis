using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-06, Edit Info ▸ File: the page names the kind of tag the file holds ("tag format")
/// and says when the file is not where the library has it. Temp copies of the silence fixtures.
/// </summary>
public class FileTabTagFormatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "filetab-" + Guid.NewGuid().ToString("N"));

    public FileTabTagFormatTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A copy of the fixture with a title written, so it holds a tag for certain.</summary>
    private string Tagged(string ext)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "." + ext);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "Silence", "silence." + ext), path, true);
        using var file = TagLib.File.Create(path);
        file.Tag.Title = "Tagged";
        TestTagFiles.Save(file);
        return path;
    }

    [Theory]
    [InlineData("flac", "Vorbis Comments")]
    [InlineData("ogg", "Vorbis Comments")]
    [InlineData("opus", "Vorbis Comments")]
    [InlineData("m4a", "MP4")]
    [InlineData("wma", "ASF")]
    [InlineData("wv", "APEv2")]
    public void FileInfo_NamesTheFormatsOwnTag(string ext, string expected) =>
        Assert.Equal(expected, new MetadataService().ReadFileInfo(Tagged(ext))!.TagFormat);

    [Fact]
    public void FileInfo_NamesTheId3VersionOfAnMp3()
    {
        var path = Tagged("mp3");
        byte version;
        using (var file = TagLib.File.Create(path))
            version = ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, false)).Version;

        var format = new MetadataService().ReadFileInfo(path)!.TagFormat;

        Assert.Contains(version, new byte[] { 3, 4 });
        Assert.StartsWith($"ID3v2.{version}", format);
    }

    [Fact]
    public void FileInfo_ListsEveryTagOfTheFile_TheFormatsOwnFirst()
    {
        var path = Tagged("flac");
        using (var file = TagLib.File.Create(path))
        {
            file.GetTag(TagLib.TagTypes.Id3v1, true).Title = "Tagged";
            TestTagFiles.Save(file);
        }

        Assert.Equal("Vorbis Comments, ID3v1", new MetadataService().ReadFileInfo(path)!.TagFormat);
    }

    [Fact]
    public async Task Editor_ShowsTheTagFormat_AndNoMissingNote_ForAFileOnDisk()
    {
        var path = Tagged("flac");
        var vm = Open(path);

        await vm.InitializeAsync();

        Assert.Equal("Vorbis Comments", vm.TagFormat);
        Assert.False(vm.IsFileMissing);
    }

    [Fact]
    public async Task Editor_SaysTheFileIsMissing_WhenItIsGone()
    {
        var path = Tagged("flac");
        var vm = Open(path);
        File.Delete(path);

        await vm.InitializeAsync();

        Assert.True(vm.IsFileMissing);
        Assert.Equal(string.Empty, vm.TagFormat);
        // The path the library has is still shown, so the owner can see where it was.
        Assert.Equal(Path.GetFileName(path), vm.FileName);
        Assert.Equal(Path.GetDirectoryName(path), vm.FolderName);
        // And what the library knows of the file, in place of bare labels.
        Assert.Equal("FLAC", vm.FileFormat);
        Assert.Equal("FLAC", vm.Codec);
        Assert.EndsWith("kHz", vm.SampleRate);
        Assert.NotEqual(string.Empty, vm.Duration);
        Assert.NotEqual(string.Empty, vm.FileSize);
        Assert.NotEqual(string.Empty, vm.DateModified);
        Assert.Equal(string.Empty, vm.Channels); // the file's alone
    }

    private static MetadataViewModel Open(string path)
    {
        var track = new MetadataService().ReadTrackMetadata(path)!;
        var library = new FakeLibraryService();
        library.TrackList.Add(track);
        return new MetadataViewModel(track, new MetadataService(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
    }
}
