using System.Text.RegularExpressions;
using System.Xml.Linq;
using Noctis.Services.AudioAnalysis;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// #310 (smaller Windows download). Noctis.csproj leaves out of the payload: the libvlc copies for
/// the other Windows architectures in a RID build, Whisper libraries for other platforms, every
/// .pdb, the libvlc .lib files, and libvlc modules the app never names (_NoctisUnusedVlcFile).
/// These tests keep that list honest: no module on it may be named by the app, the one stream
/// output chain the app builds must still work without them, and installer.iss must remove
/// exactly those files from an upgraded install (a stale plugin DLL would force a plugins-cache
/// rebuild on the first start).
/// </summary>
public sealed class WindowsPayloadTests
{
    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Noctis.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private static XDocument Csproj() => XDocument.Load(Path.Combine(FindRepoRoot(), "src", "Noctis", "Noctis.csproj"));

    private static List<string> UnusedVlcFiles() => Csproj().Descendants("_NoctisUnusedVlcFile")
        .SelectMany(e => ((string)e.Attribute("Include")!).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .ToList();

    private static string AppSource()
    {
        var root = FindRepoRoot();
        var parts = new List<string>();
        foreach (var project in new[] { "Noctis", "Noctis.Core", "Noctis.UI", "Noctis.Plugins.Abstractions" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories))
                if (!file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                    parts.Add(File.ReadAllText(file));
        return string.Join('\n', parts);
    }

    [Fact]
    public void RidBuild_KeepsOnlyItsOwnLibvlc_AndABuildWithoutRidKeepsAll()
    {
        var groups = Csproj().Descendants("PropertyGroup").ToList();
        foreach (var (rid, keep) in new[] { ("win-x64", "X64"), ("win-arm64", "Arm64"), ("win-x86", "X86") })
        {
            var g = groups.Single(p => (string?)p.Attribute("Condition") == $"'$(RuntimeIdentifier)' == '{rid}'");
            foreach (var arch in new[] { "X64", "X86", "Arm64" }.Where(a => a != keep))
                Assert.Equal("false", (string?)g.Element($"VlcWindows{arch}Enabled"));
            Assert.Null(g.Element($"VlcWindows{keep}Enabled"));
        }
        // No unconditional switch: a local Debug build (no RID) keeps the package default (all three).
        Assert.DoesNotContain(groups.Where(p => p.Attribute("Condition") == null).SelectMany(p => p.Elements()),
            e => e.Name.LocalName.StartsWith("VlcWindows", StringComparison.Ordinal));
    }

    [Fact]
    public void UnusedVlcModules_AreNeverNamedByTheApp()
    {
        var files = UnusedVlcFiles();
        Assert.Contains("libvlc.lib", files);
        Assert.Contains("libvlccore.lib", files);
        var modules = files.Where(f => f.StartsWith("plugins\\", StringComparison.Ordinal)).ToList();
        Assert.Equal(33, modules.Count);
        // Only these module families are on the list; each is picked by libvlc by name only.
        Assert.All(modules, m => Assert.Matches(@"^plugins\\(access_output|stream_out|services_discovery|visualization|video_splitter)\\lib[a-z0-9_]+_plugin\.dll$", m));
        Assert.DoesNotContain(@"plugins\access_output\libaccess_output_file_plugin.dll", modules);
        Assert.DoesNotContain(@"plugins\stream_out\libstream_out_transcode_plugin.dll", modules);
        Assert.DoesNotContain(@"plugins\stream_out\libstream_out_standard_plugin.dll", modules);

        var src = AppSource();
        // The options that would start a visualization, a splitter or a discovery service.
        foreach (var option in new[] { "audio-visual", "effect-list", "video-splitter", "services-discovery", "MediaDiscoverer", "RendererDiscoverer", "--sout" })
            Assert.DoesNotContain(option, src);
        // The only stream output chain: VlcEdgeDecoder's transcode to a WAV file.
        var chains = Regex.Matches(src, @":sout=(#[^""]*)").Select(m => m.Groups[1].Value).ToList();
        var chain = Assert.Single(chains);
        var stages = Regex.Matches(chain, @"(?:^#|:)([a-z_]+)\{").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(new[] { "transcode", "std" }, stages);
        Assert.Contains("access=file", chain);
        Assert.Contains("mux=wav", chain);
    }

    [Fact]
    public void Installer_RemovesTheDroppedFiles_OnAnUpgrade()
    {
        var iss = File.ReadAllText(Path.Combine(FindRepoRoot(), "installer.iss")).Replace("\r\n", "\n");
        var start = iss.IndexOf("[InstallDelete]\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "installer.iss has no [InstallDelete] section");
        var end = iss.IndexOf("\n[", start + 1, StringComparison.Ordinal);
        var entries = iss[start..end].Split('\n').Where(l => l.StartsWith("Type:", StringComparison.Ordinal)).ToList();

        var expected = new List<string>
        {
            @"Type: filesandordirs; Name: ""{app}\libvlc\win-x86""",
            @"Type: filesandordirs; Name: ""{app}\libvlc\win-arm64""",
            @"Type: filesandordirs; Name: ""{app}\runtimes\win-x86""",
            @"Type: filesandordirs; Name: ""{app}\runtimes\win-arm64""",
            @"Type: filesandordirs; Name: ""{app}\runtimes\noavx\win-x86""",
            @"Type: filesandordirs; Name: ""{app}\runtimes\noavx\linux-x64""",
        };
        expected.AddRange(UnusedVlcFiles().Select(f => $@"Type: files; Name: ""{{app}}\libvlc\win-x64\{f}"""));
        Assert.Equal(expected, entries);
    }

    [Fact]
    public void BuildOutput_LeavesOutTheUnusedVlcFiles_AndKeepsTheStreamOutChain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the bundled libvlc is Windows-only");
        var dir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
        Assert.SkipUnless(Directory.Exists(dir), "no bundled libvlc in the test output");
        foreach (var f in UnusedVlcFiles())
            Assert.False(File.Exists(Path.Combine(dir, f)), f + " is still copied");
        foreach (var keep in new[] { "libvlc.dll", "libvlccore.dll", @"plugins\access_output\libaccess_output_file_plugin.dll",
                     @"plugins\stream_out\libstream_out_transcode_plugin.dll", @"plugins\stream_out\libstream_out_standard_plugin.dll",
                     @"plugins\mux\libmux_wav_plugin.dll", @"plugins\codec\libavcodec_plugin.dll" })
            Assert.True(File.Exists(Path.Combine(dir, keep)), keep + " is missing");
    }

    [Fact]
    public async Task SkipSilenceDecode_StillWorks_WithoutTheDroppedModules()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the bundled libvlc is Windows-only");
        Assert.SkipUnless(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64")), "no bundled libvlc");
        var wav = Path.Combine(Path.GetTempPath(), "noctis-payload-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            WriteTone(wav, seconds: 3);
            var peaks = await VlcEdgeDecoder.DecodePeaksAsync(wav, TimeSpan.FromSeconds(3), fromEnd: false, edgeSeconds: 2,
                TestContext.Current.CancellationToken);
            Assert.NotNull(peaks);
            Assert.NotEmpty(peaks!);
            Assert.True(peaks!.Max() > 0.1f, "the tone decoded as silence");
        }
        finally
        {
            try { File.Delete(wav); } catch { }
        }
    }

    private static void WriteTone(string path, int seconds)
    {
        const int rate = 44100;
        var samples = rate * seconds;
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8.ToArray()); w.Write(36 + samples * 4); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(samples * 4);
        for (var i = 0; i < samples; i++)
        {
            var s = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 16000);
            w.Write(s); w.Write(s);
        }
    }
}
