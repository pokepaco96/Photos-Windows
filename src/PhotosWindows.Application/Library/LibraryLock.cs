namespace PhotosWindows.Application.Library;

/// <summary>
/// Held while a library is open, so that two copies of the app never work on it at once: the second one took the first
/// one's import for an interrupted job. It is an open file handle, not a mark: Windows closes it even if the
/// app crashes, so a leftover file can never block a library. Others can read it: copying the folder in Explorer still works.
/// </summary>
internal sealed class LibraryLock : IDisposable
{
    private readonly FileStream _stream;

    private LibraryLock(string root, FileStream stream)
    {
        Root = root;
        _stream = stream;
    }

    public string Root { get; }

    /// <summary>Null when another process has it. (Outside Windows, where only the tests run, sharing to read would let others write.)</summary>
    public static LibraryLock? TryTake(string root)
    {
        var path = Path.Combine(root, LibraryManager.LockFileName);
        try
        {
            return new LibraryLock(root, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None, 1));
        }
        catch (IOException) when (File.Exists(path))
        {
            return null;
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        try
        {
            File.Delete(_stream.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Already taken by another copy of the app, or the drive is gone.
        }
    }
}
