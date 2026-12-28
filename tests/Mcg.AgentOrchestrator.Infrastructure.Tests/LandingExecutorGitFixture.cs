using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class LandingExecutorGitFixture
{
    private static readonly Lazy<string> GitRepositoryTemplate = new(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-landing-template", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            InfrastructureTestSupport.RunGitWithCommitPostcondition(root, ["init", "-b", "main"]);
            InfrastructureTestSupport.RunGitWithCommitPostcondition(root, ["config", "user.email", "tests@example.invalid"]);
            InfrastructureTestSupport.RunGitWithCommitPostcondition(root, ["config", "user.name", "Tests"]);
            File.AppendAllText(
                Path.Combine(root, ".git", "info", "exclude"),
                ".orchestrator-test-remotes/" + Environment.NewLine +
                ".orchestrator/" + Environment.NewLine);
            File.WriteAllText(Path.Combine(root, "README.md"), "initial" + Environment.NewLine);
            InfrastructureTestSupport.RunGitWithCommitPostcondition(root, ["add", "README.md"]);
            InfrastructureTestSupport.RunGitWithCommitPostcondition(root, ["commit", "-m", "Initial"]);
            return root;
        }
        catch (Exception exception)
        {
            TryDeleteDirectory(root);
            throw new InvalidOperationException("Landing repository template could not be created.", exception);
        }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static (AgentOrchestratorKernel Kernel, Goal Goal) CreateGoal(params AgentRole[] roles)
    {
        var kernel = new AgentOrchestratorKernel();
        var tasks = roles
            .Select(role => new TaskSpec(TaskId.New(), $"Run {role} task.", role))
            .ToArray();
        var goal = kernel.CreateGoal("Landing count test", tasks);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        return (kernel, goal);
    }

    internal static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Developer, string ApprovalPath, string NonApprovalPath)
        CreateVerifiedOwnershipApprovalGoal(string repo)
    {
        const string approvalPath = "src/Mcg.AgentOrchestrator.Infrastructure/OwnershipTouched.cs";
        const string nonApprovalPath = "src/Mcg.AgentOrchestrator.App/NonApprovalTouched.cs";
        var (kernel, goal) = CreateGoal(AgentRole.Developer, AgentRole.Tester, AgentRole.Reviewer);
        var developer = goal.Tasks[0];
        var tester = goal.Tasks[1];
        var reviewer = goal.Tasks[2];
        var baseCommit = FixtureRefFileReader.Read(repo, "main");
        Dispatch(kernel, goal, developer, "developer");
        Dispatch(kernel, goal, tester, "tester");
        Dispatch(kernel, goal, reviewer, "reviewer");
        kernel.RecordDispatchBaseCommit(goal.Id, developer.Id, baseCommit);
        var goalBranch = GoalWorktrees.BranchName(goal.Id);
        RunGit(repo, "checkout", "-b", goalBranch);
        AppendCommit(repo, approvalPath, "namespace TestInfra; internal sealed class OwnershipTouched;");
        var developerResultCommit = FixtureRefFileReader.Read(repo, "HEAD");
        AppendCommit(repo, nonApprovalPath, "namespace TestApp; internal sealed class NonApprovalTouched;");
        var testerResultCommit = FixtureRefFileReader.Read(repo, "HEAD");
        RunGit(repo, "checkout", "main");
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, developerResultCommit);
        kernel.RecordDispatchBaseCommit(goal.Id, tester.Id, developerResultCommit);
        kernel.RecordDispatchResultCommit(goal.Id, tester.Id, testerResultCommit);
        kernel.RecordDispatchBaseCommit(goal.Id, reviewer.Id, baseCommit);
        kernel.RecordDispatchResultCommit(goal.Id, reviewer.Id, testerResultCommit);
        kernel.RecordTaskVerification(
            goal.Id,
            developer.Id,
            ManualVerificationRecorder.Create(true, "Passed.", repo, DateTimeOffset.UtcNow));
        kernel.RecordTaskVerification(
            goal.Id,
            tester.Id,
            ManualVerificationRecorder.Create(true, "Passed.", repo, DateTimeOffset.UtcNow));
        kernel.RecordTaskVerification(
            goal.Id,
            reviewer.Id,
            ManualVerificationRecorder.Create(true, "Passed.", repo, DateTimeOffset.UtcNow));
        Assert.Equal(GoalStatus.Verified, goal.Status);
        return (kernel, goal, developer, approvalPath, nonApprovalPath);
    }

    internal static void Dispatch(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task, string command)
    {
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
            "test-worker",
            command,
            "C:\\repo",
            DateTimeOffset.UtcNow));
    }

    internal static (AgentOrchestratorKernel Kernel, Goal Goal) CreateVerifiedGoal(string repo)
    {
        var (kernel, goal) = CreateGoal(AgentRole.Developer);
        var task = goal.Tasks.Single();
        kernel.RecordTaskVerification(
            goal.Id,
            task.Id,
            ManualVerificationRecorder.Create(true, "Passed.", repo, DateTimeOffset.UtcNow));
        Assert.Equal(GoalStatus.Verified, goal.Status);
        return (kernel, goal);
    }

    internal static (OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel, Goal Goal)
        CreateAcceptedCandidate(string repo, string fileName, WorktreeSetupTemplate? setupTemplate = null)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var (kernel, goal) = CreateVerifiedGoal(repo);
        var goalBranch = GoalWorktrees.BranchName(goal.Id);
        if (setupTemplate is not null && fileName == "src/delivery.txt")
        {
            var key = setupTemplate.AddLandingCandidate(repo, goal.Id);
            RegisteredWorktreeSnapshot.TryInstallLanding(repo, goal.Id, key);
        }
        else
        {
            try
            {
                CreateGoalBranchCommitWithWriter(repo, goalBranch, fileName, "goal work");
            }
            catch (InvalidDataException)
            {
                AddGoalBranchCommit(repo, goalBranch, fileName, "goal work");
            }
        }
        var worktree = GoalWorktrees.Ensure(repo, goal.Id);
        var branchHead = FixtureRefFileReader.Read(worktree, "HEAD");
        var mainHead = FixtureRefFileReader.Read(repo, "main");
        GoalOperationJournal.AcceptancePassed(
            repo,
            goal,
            "conductor:acceptance",
            branchHead,
            mainHead,
            "passing acceptance for the candidate",
            DateTimeOffset.UtcNow.AddMinutes(-1));
        return (workspace, kernel, goal);
    }

    internal static void CreateGoalBranchCommitWithWriter(string repo, string goalBranch, string fileName, string content)
    {
        const string mainRef = "refs/heads/main";
        var branchRef = $"refs/heads/{goalBranch}";
        var writer = new FixtureRepositoryWriter(repo);
        if (writer.HeadReference() != mainRef || writer.IsLinkedWorktree ||
            InProcessGitFunnel.HasCommitInProgress(writer.GitDirectory, allowAutoMergeTree: true) ||
            File.Exists(Path.Combine(writer.CommonDirectory, "packed-refs")) || writer.ReadRef(branchRef) is not null)
            throw new InvalidDataException("Candidate creation requires main checked out and a new loose branch.");

        var parent = writer.ReadRef(mainRef) ?? throw new InvalidDataException("Candidate creation requires a seeded main.");
        Dictionary<string, string> files;
        try
        {
            files = writer.ReadCommitFiles(parent);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("Candidate creation requires loose commit and tree objects.", exception);
        }

        if (File.Exists(Path.Combine(writer.CommonDirectory, "info", "attributes")) ||
            files.Keys.Any(FixtureRepositoryWriter.IsAttributesFile))
            throw new InvalidDataException("Candidate creation requires a repository without Git attributes.");
        if (fileName.StartsWith('-') || files.ContainsKey(fileName) ||
            !writer.TryReadTracked([fileName], out var existingFiles) || existingFiles.Count != 0)
            throw new InvalidDataException("Candidate creation requires a new regular file path without Git attributes.");
        if (!writer.TryReadIndex(out var index) || index.Count != files.Count ||
            files.Any(file => !index.TryGetValue(file.Key, out var blob) || blob != file.Value))
            throw new InvalidDataException("Candidate creation requires an index matching main.");

        var newline = ReadCandidateLineEnding(writer.CommonDirectory);
        files.Add(fileName, writer.WriteBlob(System.Text.Encoding.UTF8.GetBytes(content + newline)));
        var identity = new FixtureRepositoryWriter.Identity("Tests", "tests@example.invalid", DateTimeOffset.Now);
        var commit = writer.WriteCommit(writer.WriteTree(files), [parent], $"Add {fileName}", identity, identity);
        // Publish last so a refusal leaves the refs, index and working tree ready for Git.
        writer.WriteRef(branchRef, commit);
    }

    private static string ReadCandidateLineEnding(string gitDirectory)
    {
        if (!OperatingSystem.IsWindows()) return Environment.NewLine;

        // AppendCommit stages through real Git on Windows. The seed's Git probe uses a different environment.
        var (_, environment) = InfrastructureTestSupport.CapturePreparedGitEnvironment();
        string? ReadEnvironment(string name) => environment.TryGetValue(name, out var value) ? value : null;
        if (ReadEnvironment("GIT_CONFIG_COUNT") is not (null or "0") ||
            !string.IsNullOrEmpty(ReadEnvironment("GIT_CONFIG_PARAMETERS")) ||
            !WorktreeDirtyTreeHasher.TryGetConfigurationSources(ReadEnvironment, out var configSources) ||
            !WorktreeDirtyTreeHasher.TryGetAttributeSources(gitDirectory, ReadEnvironment, out var attributeSources, out _))
            throw new InvalidDataException("Candidate creation could not resolve Git configuration sources.");

        var normalize = false;
        foreach (var source in configSources.Append(Path.Combine(gitDirectory, "config")))
        {
            if (source.Equals("NUL", StringComparison.OrdinalIgnoreCase) || source == "/dev/null") continue;
            if (!Path.IsPathFullyQualified(source)) throw new InvalidDataException("Expected an absolute Git config path.");
            if (!File.Exists(source)) continue;
            if (!GitScanConfigRelevance.TryReadAssignments(File.ReadAllText(source), out var assignments, out var error))
                throw new InvalidDataException(error);
            foreach (var assignment in assignments)
            {
                if (assignment.Kind == GitScanConfigRelevance.Setting.Include ||
                    assignment.Name.Equals("core.attributesfile", StringComparison.OrdinalIgnoreCase) ||
                    assignment.Name.Equals("core.safecrlf", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Candidate creation requires simple Git configuration.");
                if (assignment.Kind != GitScanConfigRelevance.Setting.AutoCrlf) continue;
                if (!assignment.TryParseValue(out var value)) throw new InvalidDataException("Invalid core.autocrlf value.");
                normalize = string.Equals(value, "input", StringComparison.OrdinalIgnoreCase) ||
                    (GitScanConfigRelevance.ParseBoolean(value) ?? throw new InvalidDataException("Invalid core.autocrlf value."));
            }
        }

        // Git for Windows ships diff-only system attributes, which do not affect the staged blob.
        if (attributeSources.Where(File.Exists).SelectMany(File.ReadLines).Any(line =>
            !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#') &&
            !line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .All(attribute => attribute.StartsWith("diff=", StringComparison.Ordinal))))
            throw new InvalidDataException("Candidate creation requires Git attributes that do not affect file content.");

        return normalize ? "\n" : Environment.NewLine;
    }


    internal static string CreateGitRepository()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-landing-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        DotnetBuildLandingFixtureLocks.RegisterCurrentLandingTestFixtureRoot(root);
        CopyDirectory(GitRepositoryTemplate.Value, root);
        _ = CreateMigratedStateRepository(
            OrchestratorWorkspace.ForDirectory(root).SqliteStatePath);
        return root;

        static void CopyDirectory(string source, string destination)
        {
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                File.Copy(file, target);
                // Match the cached setup index on Windows, just as the cohort copies do.
                if (OperatingSystem.IsWindows()) File.SetCreationTimeUtc(target, File.GetCreationTimeUtc(file));
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
        }
    }

    internal static void AddGoalBranchCommit(string repo, string goalBranch, string fileName, string content)
    {
        RunGit(repo, "checkout", "-b", goalBranch);
        AppendCommit(repo, fileName, content);
        RunGit(repo, "checkout", "main");
    }

    internal static void AppendCommit(string repo, string fileName, string content)
    {
        var path = Path.Combine(repo, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content + Environment.NewLine);
        // Stage the fixture's platform newline with Git's configured line-ending conversion.
        using (InProcessGitFunnel.Observe(realOnly: OperatingSystem.IsWindows()))
            RunGit(repo, "add", fileName);
        RunGit(repo, "commit", "-m", $"Add {fileName}");
    }

    internal static string ReadGit(string workingDirectory, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunFixtureGit(workingDirectory, arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {result.Error}");
        }

        return result.Output.Trim();
    }

    internal static void RunGit(string workingDirectory, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunFixtureGit(workingDirectory, arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {result.Error}");
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
