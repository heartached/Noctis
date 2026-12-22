using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// macOS 12-21: the full suite's process aborted inside getmntinfo ("pointer being freed was not
/// allocated") with eight threads in DriveInfo.GetDrives() at once; the app reads the drives from
/// its drives monitor, its folder checks and its free-space rows. Every read goes through
/// <see cref="MountTable"/>, one at a time.
/// </summary>
public class MountTableTests
{
    [Fact]
    public async Task ManyThreadsReadingTheDrives_AllGetTheTable()
    {
        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var least = int.MaxValue;
            for (var i = 0; i < 200; i++) least = Math.Min(least, MountTable.Drives().Length);
            return least;
        })));

        Assert.All(counts, c => Assert.True(c > 0));
    }

    [Fact]
    public void NoCodeReadsTheDrivesPastTheGate()
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "Noctis.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var offenders = new[] { "src", "plugins" }
            .Select(d => Path.Combine(root!, d))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && Path.GetFileName(f) != "MountTable.cs")
            .Where(f => File.ReadLines(f).Any(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                && (line.Contains("DriveInfo.GetDrives(") || line.Contains("Environment.GetLogicalDrives("))))
            .Select(f => Path.GetRelativePath(root!, f))
            .ToList();

        Assert.Empty(offenders);
    }
}
