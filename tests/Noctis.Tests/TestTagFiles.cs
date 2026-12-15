using System.IO;
using System.Threading;

namespace Noctis.Tests;

/// <summary>
/// Saving the tags of a fixture file the test has just written. An antivirus scans a new file
/// as it closes, and for a few ms its scan refuses the write open TagLib's save makes: "The
/// process cannot access the file because it is being used by another process", 3 to 10 file
/// tests a wide run (12-13). A probe that wrote and tagged 3000 fresh files alone in its process
/// hit it 3 times, with Restart Manager naming no process holding the file (it names this one
/// for a file the probe holds), and each was free again within 21-48 ms.
/// </summary>
internal static class TestTagFiles
{
    private static readonly int[] DelaysMs = [50, 100, 200, 400, 800];

    public static void Save(TagLib.File file)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // The write open comes first in TagLib's save: refused, nothing was written.
                file.Save();
                return;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) && attempt < DelaysMs.Length) // ERROR_SHARING_VIOLATION
            {
                Thread.Sleep(DelaysMs[attempt]);
            }
        }
    }
}
