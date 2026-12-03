using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its worktree, log paths, source and global cache key.
public sealed class WorkerBuildNuGetPrefetchIsolationTests
{
    [Fact]
    public void Run_RestoresOnlyFromHostFeed()
    {
        using var feed = new WorkerBuildNuGetPrefetchFeed();
        feed.AddPackage();
        var root = Directory.CreateDirectory(Path.Combine(feed.Root, "worktree")).FullName;
        var unavailable = Path.Combine(root, "unreachable-feed");
        new XElement("configuration", new XElement("packageSources", new XElement("clear"),
            new XElement("add", new XAttribute("key", "unreachable"), new XAttribute("value", unavailable))))
            .Save(Path.Combine(root, "NuGet.Config"));
        feed.WriteProject(Path.Combine(root, "candidate.csproj"));

        var logs = Restore(feed, root);

        Assert.Contains(feed.Folder, logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unavailable, logs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Run_LeavesWorktreeProjectAndPropsTargetsUnexecuted()
    {
        using var feed = new WorkerBuildNuGetPrefetchFeed();
        feed.AddPackage();
        var root = Directory.CreateDirectory(Path.Combine(feed.Root, "worktree")).FullName;
        var projectPath = Path.Combine(root, "candidate.csproj");
        var marker = Path.Combine(root, "msbuild-ran.txt");
        feed.WriteProject(projectPath);
        var project = XElement.Load(projectPath);
        project.SetAttributeValue("InitialTargets", "WriteMarker");
        project.Save(projectPath);
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"),
            """<Project><Import Project="Marker.props" /></Project>""");
        new XElement("Project", new XElement("Target", new XAttribute("Name", "WriteMarker"),
            new XElement("WriteLinesToFile", new XAttribute("File", marker), new XAttribute("Lines", "ran"))))
            .Save(Path.Combine(root, "Marker.props"));

        Restore(feed, root);

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Run_CachesLowerTransitiveVersionAlongsideSeededHigherVersion()
    {
        using var feed = new WorkerBuildNuGetPrefetchFeed();
        const string lowerVersion = WorkerBuildNuGetPrefetchFeed.Version;
        const string higherVersion = "2.0.0";
        var dependency = WorkerBuildNuGetPrefetchFeed.NewPackageId();
        feed.AddPackage(dependency, lowerVersion);
        feed.AddPackage(dependency, higherVersion);
        feed.AddPackage(feed.Id, WorkerBuildNuGetPrefetchFeed.Version, (dependency, lowerVersion));

        var root = Directory.CreateDirectory(Path.Combine(feed.Root, "worktree")).FullName;
        var transitive = Directory.CreateDirectory(Path.Combine(root, "transitive")).FullName;
        var direct = Directory.CreateDirectory(Path.Combine(root, "direct")).FullName;
        var transitiveProject = Path.Combine(transitive, "candidate.csproj");
        var directProject = Path.Combine(direct, "candidate.csproj");
        feed.WriteProject(transitiveProject);
        WorkerBuildNuGetPrefetchFeed.WriteProject(directProject, dependency, higherVersion);

        var artifacts = Directory.CreateDirectory(Path.Combine(feed.Root, "artifacts")).FullName;
        var lowerVersionDirectory = feed.CacheVersionDirectory(dependency, lowerVersion);
        var higherVersionDirectory = feed.CacheVersionDirectory(dependency, higherVersion);
        using var hangGuard = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var prefetch = new WorkerBuildNuGetPrefetch([feed.Folder]);

        Assert.False(Directory.Exists(higherVersionDirectory));
        var seed = prefetch.Run(root, [directProject], artifacts, artifacts, hangGuard.Token);
        Assert.True(seed.Restored, seed.Failure);
        Assert.True(Directory.Exists(higherVersionDirectory));
        Assert.False(Directory.Exists(lowerVersionDirectory));

        var result = prefetch.Run(root, [transitiveProject, directProject], artifacts, artifacts, hangGuard.Token);

        Assert.True(result.Restored, result.Failure);
        Assert.True(Directory.Exists(lowerVersionDirectory), $"Expected the lower transitive version in {lowerVersionDirectory}.");
        Assert.True(Directory.Exists(higherVersionDirectory));
    }

    private static string Restore(WorkerBuildNuGetPrefetchFeed feed, string root)
    {
        Assert.False(Directory.Exists(feed.PackageDirectory));
        var artifacts = Directory.CreateDirectory(Path.Combine(feed.Root, "artifacts")).FullName;
        using var hangGuard = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var result = new WorkerBuildNuGetPrefetch([feed.Folder])
            .Run(root, ["candidate.csproj"], artifacts, artifacts, hangGuard.Token);
        Assert.True(result.Restored, result.Failure);
        Assert.Null(result.Failure);
        Assert.True(Directory.Exists(feed.PackageVersionDirectory));
        return File.ReadAllText(Path.Combine(artifacts, WorkerBuildNuGetPrefetch.RestoreOutputLog)) +
            File.ReadAllText(Path.Combine(artifacts, WorkerBuildNuGetPrefetch.RestoreErrorLog));
    }
}
