using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Per-song covers share one file between the songs with the same picture (NTFS hard links,
/// <see cref="Noctis.Services.SharedTrackCovers"/>). Writing a new cover in place through one song's
/// name would change every song sharing the file; a cover is only ever replaced by renaming a new
/// file over the name (<see cref="Noctis.Helpers.AtomicFileWriter"/>, which leaves the other names on
/// the old file). This guard fails when source code opens a cover path for writing in place: a write
/// call whose target is a cover path expression (<c>GetTrackArtworkPath(...)</c>,
/// <c>GetArtworkPath(...)</c>, <c>AlbumArtworkPath</c>) or a local assigned from one.
/// </summary>
public class CoverFileInPlaceWriteGuardTests
{
    private static readonly Regex CoverPath = new(@"GetTrackArtworkPath\(|GetArtworkPath\(|AlbumArtworkPath\b", RegexOptions.CultureInvariant);

    private static readonly Regex CoverLocal = new(
        @"(?:var|string\??)\s+(?<name>\w+)\s*=\s*[^;]*?(?:GetTrackArtworkPath\(|GetArtworkPath\(|AlbumArtworkPath\b)",
        RegexOptions.CultureInvariant);

    /// <summary>In-place writes: the first argument is the file written.</summary>
    private static readonly Regex WriteCall = new(
        @"(?<!AtomicFileWriter\.)\b(?:File\.(?:WriteAllBytes(?:Async)?|WriteAllText(?:Async)?|AppendAllText(?:Async)?|OpenWrite|Create|Open)|new\s+FileStream)\s*\(\s*(?<target>[^,)]+)(?<rest>[^;]*)",
        RegexOptions.CultureInvariant);

    /// <summary>The offending write calls in <paramref name="source"/>.</summary>
    internal static List<string> InPlaceCoverWrites(string source)
    {
        var locals = CoverLocal.Matches(source).Select(m => m.Groups["name"].Value).ToHashSet();
        var found = new List<string>();
        foreach (Match m in WriteCall.Matches(source))
        {
            var target = m.Groups["target"].Value.Trim();
            var call = m.Value;
            // File.Open / new FileStream only write with a write mode or access.
            if ((call.StartsWith("File.Open(") || call.StartsWith("new")) && !Regex.IsMatch(call, @"FileMode\.(Create|CreateNew|OpenOrCreate|Truncate|Append)|FileAccess\.(Write|ReadWrite)"))
                continue;
            if (CoverPath.IsMatch(target) || locals.Contains(target))
                found.Add(call.Length > 120 ? call[..120] : call);
        }
        return found;
    }

    [Fact]
    public void TheGuard_CatchesAnInPlaceCoverWrite_AndAllowsTheAtomicOne()
    {
        Assert.NotEmpty(InPlaceCoverWrites("var own = p.GetTrackArtworkPath(t.Id); File.WriteAllBytes(own, bytes);"));
        Assert.NotEmpty(InPlaceCoverWrites("using var s = new FileStream(GetArtworkPath(id), FileMode.Open, FileAccess.Write);"));
        Assert.NotEmpty(InPlaceCoverWrites("using var s = File.OpenWrite(track.AlbumArtworkPath);"));
        Assert.Empty(InPlaceCoverWrites("var own = p.GetTrackArtworkPath(t.Id); Helpers.AtomicFileWriter.WriteAllBytes(own, bytes);"));
        Assert.Empty(InPlaceCoverWrites("var own = p.GetTrackArtworkPath(t.Id); using var s = new FileStream(own, FileMode.Open, FileAccess.Read);"));
    }

    [Fact]
    public void NoSourceFile_WritesACoverFileInPlace()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}"))
            .ToList();
        var touching = 0;
        var offenders = new List<string>();
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            if (!CoverPath.IsMatch(source)) continue;
            touching++;
            offenders.AddRange(InPlaceCoverWrites(source).Select(w => $"{Path.GetFileName(file)}: {w}"));
        }
        Assert.True(touching > 10, "the scan found no cover code: it is broken");
        Assert.True(offenders.Count == 0, "cover files written in place: " + string.Join(" | ", offenders));
    }
}
