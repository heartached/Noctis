namespace Noctis.Helpers;

/// <summary>
/// Writes a file that readers may open at any moment so they only ever see the old bytes or
/// the new ones (GitHub #224). The cached covers (<c>artwork/&lt;albumId&gt;.jpg</c>) used
/// <see cref="File.WriteAllBytes(string, byte[])"/>, which truncates the file and writes it
/// over in place while sharing reads; the covers are decoded through Skia's own file open,
/// which shares writes, so a decode that started during the write read a half-written JPEG.
/// SkiaSharp decodes a truncated JPEG without complaint (the rest of the picture is grey), and
/// that picture was what the grid kept showing.
/// </summary>
public static class AtomicFileWriter
{
    // Waits between replace attempts: a decode holding the old file open (Skia opens without
    // sharing delete, so the rename is refused until it closes) takes a few ms to ~100 ms.
    private static readonly int[] RetryDelaysMs = [25, 50, 100, 200, 400, 800];

    /// <summary>Writes <paramref name="bytes"/> beside <paramref name="path"/> and renames it into place.
    /// Throws when the file could not be written or replaced; nothing is left behind then.</summary>
    public static void WriteAllBytes(string path, byte[] bytes) => Write(path, temp => File.WriteAllBytes(temp, bytes));

    /// <summary>As <see cref="WriteAllBytes(string, byte[])"/>, for bytes held in part of a buffer.</summary>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        // A lambda cannot capture a span, so this one writes its temp file itself.
        var temp = TempBeside(path);
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
                output.Write(bytes);
            MoveIntoPlace(temp, path);
        }
        finally
        {
            DeleteLeftover(temp);
        }
    }

    /// <summary>As <see cref="WriteAllBytes(string, byte[])"/>, with <paramref name="writeTemp"/> writing the new
    /// content to the path it is given (a file that does not exist yet, beside <paramref name="path"/>).</summary>
    public static void Write(string path, Action<string> writeTemp) =>
        StageAndCommit(path, writeTemp, replaceExisting: false);

    /// <summary>Replace an existing file while readers that allow delete sharing
    /// keep their original handles. The destination must already exist.</summary>
    public static void ReplaceExisting(string path, byte[] bytes) =>
        StageAndCommit(path, temp => File.WriteAllBytes(temp, bytes), replaceExisting: true);

    private static void StageAndCommit(string path, Action<string> writeTemp, bool replaceExisting)
    {
        var temp = TempBeside(path);
        try
        {
            writeTemp(temp);
            MoveIntoPlace(temp, path, replaceExisting);
        }
        finally
        {
            DeleteLeftover(temp);
        }
    }

    /// <summary>As <see cref="Write"/>, when <paramref name="writeTemp"/> may decline: false from it
    /// leaves <paramref name="path"/> as it was (and nothing behind), and is returned.</summary>
    public static bool TryWrite(string path, Func<string, bool> writeTemp)
    {
        var temp = TempBeside(path);
        try
        {
            if (!writeTemp(temp)) return false;
            MoveIntoPlace(temp, path);
            return true;
        }
        finally
        {
            DeleteLeftover(temp);
        }
    }

    private static string TempBeside(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) dir = ".";
        return Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    }

    private static void DeleteLeftover(string temp)
    {
        try { if (File.Exists(temp)) File.Delete(temp); }
        catch { /* best effort */ }
    }

    private static void MoveIntoPlace(string temp, string path, bool replaceExisting = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Windows may deny overwrite by rename even when an open reader
                // explicitly permits replacement through FileShare.Delete.
                if (replaceExisting)
                    File.Replace(temp, path, destinationBackupFileName: null);
                else
                    File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && ex is not FileNotFoundException and not DirectoryNotFoundException
                                       && attempt < RetryDelaysMs.Length)
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }
}
