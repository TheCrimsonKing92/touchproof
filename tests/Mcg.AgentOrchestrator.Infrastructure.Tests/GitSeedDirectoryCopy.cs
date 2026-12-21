internal static class GitSeedDirectoryCopy
{
    internal static void CopyDirectory(DirectoryInfo source, DirectoryInfo destination, string label)
    {
        RequireIndependentEntry(source, label);
        RequireIndependentEntry(destination, label);
        foreach (var file in source.EnumerateFiles())
        {
            RequireIndependentEntry(file, label);
            var target = new FileInfo(Path.Combine(destination.FullName, file.Name));
            if (target.Exists)
            {
                RequireIndependentEntry(target, label);
                var attributes = target.Attributes;
                var writable = attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden);
                if (writable != attributes) target.Attributes = writable;
            }

            var copy = file.CopyTo(target.FullName, overwrite: true);
            PreserveMetadata(file, copy, label);
        }

        foreach (var child in source.EnumerateDirectories())
        {
            CopyDirectory(child, destination.CreateSubdirectory(child.Name), label);
        }

        PreserveMetadata(source, destination, label);
    }

    internal static void RequireIndependentEntry(FileSystemInfo entry, string label)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new SeedCopyException($"{label} encountered a reparse point.");
    }

    private static void PreserveMetadata(FileSystemInfo source, FileSystemInfo destination, string label)
    {
        // The source metadata was cached when its attributes were read, before copying its contents.
        var attributes = source.Attributes;
        var creation = source.CreationTimeUtc;
        var lastWrite = source.LastWriteTimeUtc;
        var lastAccess = source.LastAccessTimeUtc;
        var destinationAttributes = destination.Attributes;
        if ((destinationAttributes & FileAttributes.ReadOnly) != 0)
            destination.Attributes = destinationAttributes & ~FileAttributes.ReadOnly;

        destination.CreationTimeUtc = creation;
        destination.LastWriteTimeUtc = lastWrite;
        destination.LastAccessTimeUtc = lastAccess;
        destination.Attributes = attributes;
        destination.Refresh();
        if (destination.Attributes != attributes || destination.CreationTimeUtc != creation ||
            destination.LastWriteTimeUtc != lastWrite || destination.LastAccessTimeUtc != lastAccess)
        {
            throw new SeedCopyException($"{label} could not preserve filesystem metadata.");
        }
    }

    internal sealed class SeedCopyException(string message) : IOException(message);
}
