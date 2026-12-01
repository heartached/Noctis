using System.Runtime.InteropServices;

namespace Noctis.Services;

/// <summary>
/// Runs a piece of synchronous background work in Windows' background mode: lowest CPU and disk
/// priority for the calling thread while it runs, so playback, the UI and a library scan go first
/// (as <see cref="SharedTrackCovers.StartInBackground"/> does for its own thread). GitHub #283: the
/// background lyrics lookup's reads of the music folders. Elsewhere it simply runs the work.
/// </summary>
internal static class BackgroundMode
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;

    /// <summary>The calling thread is inside <see cref="Run"/> (tests).</summary>
    [ThreadStatic] internal static bool Active;

    public static T Run<T>(Func<T> work)
    {
        var background = false;
        var wasActive = Active;
        try
        {
            Active = true;
            if (OperatingSystem.IsWindows())
                background = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
            return work();
        }
        finally
        {
            Active = wasActive;
            // A pool thread: it must leave background mode before it serves anything else.
            if (background) SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
        }
    }
}
