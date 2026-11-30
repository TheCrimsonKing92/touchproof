namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceGateLaunchIntegrityVerifier
{
    internal static void Verify(string artifactsPath, IEnumerable<string>? managedImagePaths, string? managedOutputRoot)
    {
        var labeler = AcceptanceGateIntegrityNormalizer.ResolveLabeler();
        if (labeler is null)
            return;

        var path = artifactsPath;
        try
        {
            var root = new DirectoryInfo(artifactsPath);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new AcceptanceGateIntegrityPreparationException(path);

            VerifyEntry(path, directory: true, labeler);
            var pending = new Stack<DirectoryInfo>();
            pending.Push(root);
            while (pending.TryPop(out var parent))
            {
                path = parent.FullName;
                foreach (var child in parent.EnumerateFileSystemInfos())
                {
                    path = child.FullName;
                    var attributes = child.Attributes;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (managedOutputRoot is not null && DotnetBuildLeaseInspection.PathIsUnderDirectory(path, managedOutputRoot))
                            throw new AcceptanceGateIntegrityPreparationException(path);
                        continue;
                    }

                    var directory = (attributes & FileAttributes.Directory) != 0;
                    VerifyEntry(path, directory, labeler);
                    if (directory)
                        pending.Push((DirectoryInfo)child);
                }
            }

            path = artifactsPath;
            foreach (var managedImagePath in managedImagePaths ?? [])
            {
                path = managedImagePath;
                VerifyManagedImage(root.FullName, managedImagePath, labeler);
            }
        }
        catch (AcceptanceGateIntegrityPreparationException) { throw; }
        catch (Exception error)
        {
            throw new AcceptanceGateIntegrityPreparationException(path, error);
        }
    }

    private static void VerifyManagedImage(string artifactsRoot, string managedImagePath, IWorkerIntegrityLabeler labeler)
    {
        // Inspect each component of a selected image path so a skipped reparse point
        // never leads to a label query on its target.
        var relativePath = Path.GetRelativePath(artifactsRoot, managedImagePath);
        var path = artifactsRoot;
        FileAttributes attributes = default;
        foreach (var component in relativePath.Split(Path.DirectorySeparatorChar))
        {
            path = Path.Combine(path, component);
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Leave missing output to the existing command diagnostics.
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new AcceptanceGateIntegrityPreparationException(path);
        }

        VerifyEntry(managedImagePath, (attributes & FileAttributes.Directory) != 0, labeler);
    }

    private static void VerifyEntry(string path, bool directory, IWorkerIntegrityLabeler labeler)
    {
        var state = labeler.Query(path);
        if (!state.Exists || state.NativeQueryError is not null)
            throw new AcceptanceGateIntegrityPreparationException(path);

        if (AcceptanceGateIntegritySelection.NeedsRelabel(state, directory))
            AcceptanceGateIntegrityNormalizer.SetAndConfirm(path, recursive: false, directory, labeler);
    }
}
