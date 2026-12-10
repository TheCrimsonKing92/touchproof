using System.Text;

namespace Mcg.AgentOrchestrator.Core;

/// <summary>Writes a temporary sibling file and publishes it with a single overwrite rename.</summary>
public static class AtomicFile
{
    internal const int MaxRenameAttempts = 11;
    internal const int RenameRetryDelayMilliseconds = 100;
    internal const int MaxTotalRetryWaitMilliseconds = 1000;

    private const int ErrorAccessDenied = 5;
    private const int AccessDeniedHResult = unchecked((int)0x80070005);
    private const int ErrorSharingViolation = 32;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private const int UnixFileExists = 17;
    private static readonly Encoding Utf8WithoutBom = new UTF8Encoding(false, true);

    public static void WriteAllText(string path, string? contents) =>
        WriteAllText(path, contents, Utf8WithoutBom);

    public static void WriteAllText(string path, string? contents, Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        Write(path, stream =>
        {
            using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
            writer.Write(contents);
        });
    }

    public static void WriteAllBytes(
        string path, byte[] bytes, bool flushToDisk = false, Action<string>? validateTemporary = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Write(path, stream => stream.Write(bytes), flushToDisk, validateTemporary, retryObserver: null);
    }

    public static void Write(string path, Action<Stream> write) =>
        Write(path, write, flushToDisk: false, validateTemporary: null, retryObserver: null);

    internal static void Write(
        string path, Action<Stream> write, bool flushToDisk, Action<string>? validateTemporary, Action<int>? retryObserver)
    {
        ArgumentNullException.ThrowIfNull(write);
        var targetPath = Path.GetFullPath(path);
        if (Path.GetFileName(targetPath).Length == 0)
            throw new ArgumentException("The target must name a file.", nameof(path));
        var directory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(directory);
        var (temporaryPath, stream) = CreateTemporaryFile(directory, targetPath);
        try
        {
            try
            {
                write(stream);
                if (flushToDisk)
                    stream.Flush(flushToDisk: true);
            }
            catch (Exception error)
            {
                TryCleanup(error, "AtomicFile.DisposeFailure", stream.Dispose);
                throw;
            }

            stream.Dispose();
            validateTemporary?.Invoke(temporaryPath);
            Rename(temporaryPath, targetPath, retryObserver);
        }
        catch (Exception error)
        {
            TryCleanup(error, "AtomicFile.DeleteFailure", () => File.Delete(temporaryPath));
            throw;
        }
    }

    private static (string Path, FileStream Stream) CreateTemporaryFile(string directory, string targetPath)
    {
        while (true)
        {
            var temporaryPath = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            if (string.Equals(temporaryPath, targetPath, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                return (temporaryPath, new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            }
            catch (IOException error) when (OperatingSystem.IsWindows()
                ? (error.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists
                : error.HResult == UnixFileExists)
            {
                // That name belongs to another file. Allocate a different one.
            }
        }
    }

    private static void Rename(string temporaryPath, string targetPath, Action<int>? retryObserver)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                MoveOverwriting(temporaryPath, targetPath);
                return;
            }
            catch (IOException error) when (
                OperatingSystem.IsWindows() &&
                ((error.HResult & 0xFFFF) is ErrorSharingViolation or ErrorAccessDenied) &&
                attempt < MaxRenameAttempts &&
                attempt <= MaxTotalRetryWaitMilliseconds / RenameRetryDelayMilliseconds)
            {
                retryObserver?.Invoke(attempt);
                Thread.Sleep(RenameRetryDelayMilliseconds);
            }
        }
    }

    private static void MoveOverwriting(string temporaryPath, string targetPath)
    {
        try
        {
            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch (UnauthorizedAccessException error) when (
            OperatingSystem.IsWindows() && error.HResult == AccessDeniedHResult)
        {
            // Windows can report a destination held without delete sharing as access denied.
            throw new IOException(error.Message, error) { HResult = error.HResult };
        }
    }

    private static void TryCleanup(Exception primary, string key, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception failure)
        {
            var diagnostics = primary.Data;
            if (!diagnostics.IsReadOnly)
                diagnostics[key] = failure;
        }
    }
}
