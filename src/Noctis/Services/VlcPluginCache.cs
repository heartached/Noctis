using System.Runtime.InteropServices;

namespace Noctis.Services;

/// <summary>
/// Keeps libvlc's plugins cache (plugins/plugins.dat) built for the bundled Windows plugins.
///
/// The VideoLAN.LibVLC.Windows package ships no plugins.dat. Without it libvlc's module
/// bank loads every plugin DLL to read its descriptor and keeps them all mapped: 324 of the
/// 330 plugin DLLs sat in the process at idle on Home (552 modules), costing private bytes
/// and startup time. With the cache only the modules actually used are loaded (3 at idle).
/// Measured 11-03, Debug, same data copy, idle on Home after 60 s: private bytes
/// 336 -> 303 MB, modules 552 -> 218, startup "libvlc-warm" 262 -> 132 ms; after playing a
/// FLAC, an MP3 and an ALAC file 58 plugins were loaded instead of 323 (468 -> 441 MB).
///
/// libvlc writes the cache itself when started with --reset-plugins-cache. A fingerprint
/// of the plugin files (relative path, size, write time) kept beside the cache says when it
/// must be rebuilt: first run, or an update that changed the plugins. A stale cache is
/// still safe (libvlc checks every entry's size and write time and loads a mismatched
/// plugin directly), it just stops saving memory. A plugin folder that is not writable
/// (an elevated install under Program Files) only means libvlc fails to save the cache and
/// keeps loading every plugin, which is how it always ran.
/// </summary>
internal static class VlcPluginCache
{
    internal const string CacheFileName = "plugins.dat";
    internal const string StampFileName = "plugins.dat.noctis";
    internal const string ResetArg = "--reset-plugins-cache";

    /// <summary>The Windows publish's switch (Noctis.csproj, target BuildVlcPluginCache): build the
    /// cache in the published folder and exit. "--no-reset" after it only times a start.</summary>
    internal const string PublishSwitch = "--build-vlc-plugin-cache";

    /// <summary>
    /// Builds the cache in the app's own plugins folder and records its fingerprint, as the first
    /// start would (12-13: the first start after an update rebuilt it, about 13 s on a slow disk,
    /// loading every plugin DLL). The publish runs it, so an installed copy (the installer keeps the
    /// files' write times, so the fingerprint still matches) starts with the cache. Touches nothing
    /// outside the plugins folder. Exit code: 0 built and recorded, 1 libvlc did not save it, 2 no
    /// bundled plugins folder or libvlc failed. With <paramref name="reset"/> off it only times a
    /// start on the cache as it is.
    /// </summary>
    internal static int BuildForPublish(TextWriter output, bool reset = true)
    {
        var dir = BundledPluginsDirectory();
        if (dir == null)
        {
            output.WriteLine("libvlc plugins cache: no bundled plugins folder");
            return 2;
        }
        try
        {
            var fingerprint = Fingerprint(dir);
            var started = DateTime.UtcNow;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            LibVLCSharp.Shared.Core.Initialize();
            var args = new List<string> { "--quiet", "--aout=none", "--no-video-title-show" };
            if (reset) args.Add(ResetArg);
            using (new LibVLCSharp.Shared.LibVLC(args.ToArray())) { }
            var ms = clock.ElapsedMilliseconds;
            if (!reset)
            {
                output.WriteLine($"libvlc start in {ms} ms, cache {(NeedsRebuild(dir, fingerprint) ? "missing or stale" : "up to date")}");
                return 0;
            }
            var built = RecordBuilt(dir, fingerprint, started);
            output.WriteLine($"libvlc plugins cache {(built ? "built" : "NOT saved")} in {ms} ms: {Path.Combine(dir, CacheFileName)}");
            return built ? 0 : 1;
        }
        catch (Exception ex)
        {
            output.WriteLine("libvlc plugins cache failed: " + ex.Message);
            return 2;
        }
    }

    /// <summary>The bundled plugins folder on Windows, or null (other platforms, or not found).</summary>
    internal static string? BundledPluginsDirectory()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => null,
        };
        if (arch == null) return null;
        var dir = Path.Combine(AppContext.BaseDirectory, "libvlc", arch, "plugins");
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>A string that changes whenever any plugin DLL is added, removed or replaced.</summary>
    internal static string Fingerprint(string pluginsDir)
    {
        var entries = new List<string>();
        foreach (var file in new DirectoryInfo(pluginsDir).EnumerateFiles("*.dll", SearchOption.AllDirectories))
            entries.Add($"{Path.GetRelativePath(pluginsDir, file.FullName)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join('\n', entries);
    }

    /// <summary>True when libvlc should rebuild the cache on this start.</summary>
    internal static bool NeedsRebuild(string pluginsDir, string fingerprint)
    {
        try
        {
            if (!File.Exists(Path.Combine(pluginsDir, CacheFileName))) return true;
            var stamp = Path.Combine(pluginsDir, StampFileName);
            return !File.Exists(stamp) || File.ReadAllText(stamp) != fingerprint;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// After a rebuild: records the fingerprint once libvlc has written a cache at or after
    /// <paramref name="rebuildStartedUtc"/>. Nothing is recorded when the save failed, so the
    /// next start tries again.
    /// </summary>
    internal static bool RecordBuilt(string pluginsDir, string fingerprint, DateTime rebuildStartedUtc)
    {
        try
        {
            var cache = new FileInfo(Path.Combine(pluginsDir, CacheFileName));
            // Write times can round to the filesystem's resolution; allow a couple of seconds.
            if (!cache.Exists || cache.LastWriteTimeUtc < rebuildStartedUtc.AddSeconds(-2)) return false;
            File.WriteAllText(Path.Combine(pluginsDir, StampFileName), fingerprint);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
