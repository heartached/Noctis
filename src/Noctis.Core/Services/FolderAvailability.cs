namespace Noctis.Services;

/// <summary>
/// What the drive check may touch (Discord, jfoifs: a music folder on an SD card or USB drive that
/// is not always there). The real one asks the file system; tests rename folders or swap it.
/// Every call may block (an offline network share): callers time-limit them
/// (<see cref="FolderPresence.CheckAsync"/>).
/// </summary>
public interface IFolderAvailabilityProbe
{
    bool FolderExists(string folder);
    bool FileExists(string path);

    /// <summary>The volumes mounted right now (drive letters on Windows, mount points on Linux and
    /// macOS). Read from the system's table, no disk is touched, so it may be asked every few
    /// seconds: a drive plugged in or pulled out changes it.</summary>
    IReadOnlyCollection<string> MountedVolumes();

    /// <summary>The folder is on a removable drive (an SD card, a USB stick: nothing that spins
    /// down), so a slow look now and then cannot wake a sleeping disk.</summary>
    bool IsOnRemovableDrive(string folder);
}

/// <summary>The file system as it is.</summary>
public sealed class LocalFolderAvailabilityProbe : IFolderAvailabilityProbe
{
    public static readonly LocalFolderAvailabilityProbe Instance = new();

    public bool FolderExists(string folder) => Directory.Exists(folder);

    public bool FileExists(string path) => File.Exists(path);

    // Windows: GetLogicalDrives (the letters, nothing more is asked of a drive here; a mapped
    // network letter stays while its share is down). Linux: /proc/self/mountinfo. macOS: getmntinfo.
    public IReadOnlyCollection<string> MountedVolumes()
    {
        try { return DriveInfo.GetDrives().Select(d => d.Name).ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    // GetDriveType: answered by the volume manager, the drive itself is not asked. Windows only
    // (elsewhere the mount table already changes when a card leaves).
    public bool IsOnRemovableDrive(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var root = Path.GetPathRoot(folder);
            return !string.IsNullOrEmpty(root) && !root.StartsWith(@"\", StringComparison.Ordinal)
                   && new DriveInfo(root).DriveType == DriveType.Removable;
        }
        catch { return false; }
    }
}

/// <summary>Whether a music folder is there, and whether it is the same folder as before.</summary>
public static class FolderPresence
{
    public enum State
    {
        /// <summary>The folder is there (and holds songs the library knows from it, when it knew any).</summary>
        Present,
        /// <summary>Not there, or no answer in time (an offline network share).</summary>
        Missing,
        /// <summary>A folder by that name is there but none of the songs the library knows from it
        /// are: another card in the same slot, an empty card, or an empty Linux mount point
        /// whose drive is not mounted. Counted as not there: never a reason to drop songs.</summary>
        Other,
    }

    /// <summary>Known songs looked for. Spread over the folder's songs, so a card whose songs
    /// were partly deleted on another computer still counts as the same card.</summary>
    public const int SampleSize = 8;

    /// <summary>
    /// The folder, then up to <see cref="SampleSize"/> of <paramref name="knownFiles"/> (the songs
    /// the library has from it). The folder alone decides when the library knows none of its songs.
    /// Blocking: see <see cref="CheckAsync"/>.
    /// </summary>
    public static State Check(IFolderAvailabilityProbe probe, string folder, IReadOnlyList<string> knownFiles)
    {
        if (!probe.FolderExists(folder)) return State.Missing;
        if (knownFiles.Count == 0) return State.Present;
        foreach (var path in Sample(knownFiles))
            if (probe.FileExists(path)) return State.Present;
        return State.Other;
    }

    /// <summary><see cref="Check"/> on the thread pool, given up after <paramref name="timeout"/>
    /// (Missing then: Directory.Exists on an offline share can hang for many seconds). The check
    /// itself runs on; <paramref name="started"/> receives it so a caller can avoid asking again
    /// while it still hangs.</summary>
    public static async Task<State> CheckAsync(IFolderAvailabilityProbe probe, string folder, IReadOnlyList<string> knownFiles,
        TimeSpan timeout, Action<Task<State>>? started = null)
    {
        var check = Task.Run(() =>
        {
            try { return Check(probe, folder, knownFiles); }
            catch { return State.Missing; }
        });
        started?.Invoke(check);
        try { return await check.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { return State.Missing; }
    }

    /// <summary>Up to <see cref="SampleSize"/> paths spread evenly over <paramref name="paths"/>.</summary>
    internal static IEnumerable<string> Sample(IReadOnlyList<string> paths)
    {
        if (paths.Count <= SampleSize)
        {
            foreach (var p in paths) yield return p;
            yield break;
        }
        for (var i = 0; i < SampleSize; i++)
            yield return paths[(int)((long)i * paths.Count / SampleSize)];
    }
}
