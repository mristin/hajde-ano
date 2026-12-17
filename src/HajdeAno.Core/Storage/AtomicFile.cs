namespace HajdeAno.Core.Storage;

/// <summary>
/// Writes files so that they are never left half-written: the data goes into a temporary
/// file next to the target, is flushed to the disk and is then renamed over the target. A
/// crash or a full disk leaves either the old or the new file, never a mix.
/// </summary>
public static class AtomicFile
{
    /// <summary>The suffix of the temporary files (removed when a session is opened).</summary>
    public const string TemporarySuffix = ".tmp";

    /// <summary>Write <paramref name="data"/> to <paramref name="path"/>, replacing it.</summary>
    /// <param name="path">The target.</param>
    /// <param name="data">The new content.</param>
    /// <param name="ownerOnly">Make the file readable by the user only (Linux and macOS).</param>
    /// <param name="overwrite">Replace an existing file; otherwise fail if it exists.</param>
    public static void Write(string path, byte[] data, bool ownerOnly, bool overwrite = true)
    {
        // A unique name: two writers (e.g. two windows) never share the temporary file.
        var tmp = $"{path}.{Guid.NewGuid():N}{TemporarySuffix}";
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (ownerOnly && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var fs = new FileStream(tmp, options))
            {
                fs.Write(data);
                fs.Flush(true);
            }

            File.Move(tmp, path, overwrite);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>The same as <see cref="Write"/>, off the calling thread.</summary>
    public static Task WriteAsync(
        string path,
        byte[] data,
        bool ownerOnly,
        bool overwrite = true
    ) => Task.Run(() => Write(path, data, ownerOnly, overwrite));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left over; removed when the session is opened next time.
        }
    }
}
