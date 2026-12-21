using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Find Duplicates (the plain mode) grouped an explicit copy with a clean copy of the same song
/// (the key is artist, title and album edition only) and pre-ticked every copy but the best one
/// for deletion: the clean MP3 a user kept next to the explicit FLAC was one click from the
/// Recycle Bin. A group that mixes explicit and clean copies now pre-ticks nothing across that
/// difference; within the same explicitness the best copy stays and the rest are pre-ticked.
/// </summary>
public class DuplicateExplicitPreTickTests
{
    private static Track Copy(string file, string codec, int kbps, bool isExplicit, long size) => new()
    {
        Id = Guid.NewGuid(), Title = "Calm Song", Artist = "Band", Album = "Album",
        Duration = TimeSpan.FromSeconds(200), FilePath = "C:/Music/" + file, Codec = codec,
        Bitrate = kbps, SampleRate = 44100, FileSize = size, IsExplicit = isExplicit,
    };

    private sealed class StubDuplicates(IReadOnlyList<DuplicateGroup> groups) : IDuplicateFinderService
    {
        public List<Guid> Deleted { get; } = new();
        public Task<IReadOnlyList<DuplicateGroup>> FindAsync(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
            CancellationToken ct = default) => Task.FromResult(groups);
        public Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default)
        {
            Deleted.AddRange(trackIds);
            return Task.FromResult(trackIds.Count);
        }
    }

    [Fact]
    public void ExplicitAndCleanCopy_GroupTogether_ButNeitherIsPreTicked()
    {
        var explicitFlac = Copy("explicit.flac", "FLAC", 900, isExplicit: true, 30_000_000);
        var cleanMp3 = Copy("clean.mp3", "MP3", 320, isExplicit: false, 8_000_000);
        var groups = DuplicateMatcher.FindDuplicates(new[] { explicitFlac, cleanMp3 });
        Assert.Single(groups); // the matcher does put them in one group
        Assert.Equal(explicitFlac.Id, groups[0].SuggestedKeepId);

        var vm = new DuplicateFinderViewModel(new StubDuplicates(groups));
        var rows = vm.Groups.Single().Rows;
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.False(r.Delete));
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public async Task MixedGroup_PreTicksOnlyWithinTheSameExplicitness_AndHandsPlacesToTheSameSide()
    {
        var explicitFlac = Copy("explicit.flac", "FLAC", 900, isExplicit: true, 30_000_000);
        var explicitMp3 = Copy("explicit.mp3", "MP3", 320, isExplicit: true, 8_000_000);
        var cleanMp3 = Copy("clean.mp3", "MP3", 320, isExplicit: false, 8_000_000);
        var cleanSmall = Copy("clean-128.mp3", "MP3", 128, isExplicit: false, 3_000_000);
        var groups = DuplicateMatcher.FindDuplicates(new[] { cleanSmall, explicitMp3, cleanMp3, explicitFlac });
        Assert.Single(groups);

        var service = new StubDuplicates(groups);
        var vm = new DuplicateFinderViewModel(service) { Confirm = _ => Task.FromResult(true) };
        IReadOnlyDictionary<Guid, Guid>? handed = null;
        vm.RepointPlaylists = remap => { handed = remap; return Task.CompletedTask; };
        var rows = vm.Groups.Single().Rows;
        bool Ticked(Track t) => rows.Single(r => r.TrackId == t.Id).Delete;

        Assert.False(Ticked(explicitFlac)); // the best copy stays
        Assert.True(Ticked(explicitMp3));   // a lesser explicit copy of the explicit one
        Assert.False(Ticked(cleanMp3));     // the best clean copy stays
        Assert.True(Ticked(cleanSmall));    // a lesser clean copy of the clean one
        Assert.Equal(2, vm.SelectedCount);

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        Assert.Equal(new HashSet<Guid> { explicitMp3.Id, cleanSmall.Id }, service.Deleted.ToHashSet());
        Assert.NotNull(handed);
        Assert.Equal(explicitFlac.Id, handed![explicitMp3.Id]);
        Assert.Equal(cleanMp3.Id, handed[cleanSmall.Id]); // not the explicit FLAC
    }

    [Fact]
    public void SameExplicitness_KeepsTheExistingRule()
    {
        var flac = Copy("a.flac", "FLAC", 900, isExplicit: true, 30_000_000);
        var mp3 = Copy("a.mp3", "MP3", 320, isExplicit: true, 8_000_000);
        var vm = new DuplicateFinderViewModel(new StubDuplicates(DuplicateMatcher.FindDuplicates(new[] { mp3, flac })));
        var rows = vm.Groups.Single().Rows;
        Assert.False(rows.Single(r => r.TrackId == flac.Id).Delete);
        Assert.True(rows.Single(r => r.TrackId == mp3.Id).Delete);
    }
}
