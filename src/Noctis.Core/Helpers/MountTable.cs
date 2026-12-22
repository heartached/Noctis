namespace Noctis.Helpers;

/// <summary>
/// <see cref="DriveInfo.GetDrives"/>, one caller at a time. On macOS it reads the mount table
/// with getmntinfo, which keeps its result in one buffer for the whole process and frees it on
/// the next call: two threads inside it at once free the same buffer and the process aborts
/// ("pointer being freed was not allocated", seen 12-21 with eight threads in it: the drives
/// monitor's poll, a folder check and a free-space read can all land together). Every read of
/// the drives goes through here.
/// </summary>
public static class MountTable
{
    private static readonly object Gate = new();

    public static DriveInfo[] Drives()
    {
        lock (Gate) return DriveInfo.GetDrives();
    }
}
