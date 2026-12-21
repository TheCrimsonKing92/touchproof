using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CliMainFixCommandTests
{
    [Fact]
    public async Task Startup_MainFix_QueuesWorkspaceIntent()
    {
        using var git = new InProcessGitFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(git.Repository);
        var target = git.Git("rev-parse", "trunk");
        git.Git("switch", "topic");
        git.Git("branch", "-m", "main");
        var originalMain = git.Git("rev-parse", "refs/heads/main");
        var textPath = Path.Combine(git.Repository, "operator note.txt");
        const string note = "Queue this fix.\n";
        File.WriteAllText(textPath, note);
        AgentCatalogStore.TryCreateNew(workspace.AgentCatalogPath, AgentCatalog.Default());

        var startInfo = new ProcessStartInfo(InfrastructureTestSupport.ResolveDotnetHostPath())
        {
            WorkingDirectory = git.Repository,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = git.Repository;
        startInfo.Environment[OrchestratorProjectSelection.ProjectEnvironmentVariable] = OrchestratorWorkspace.DefaultProjectName;
        startInfo.Environment[OrchestratorTenantSelection.TenantEnvironmentVariable] = OrchestratorWorkspace.DefaultTenantName;
        startInfo.Environment[OrchestratorDataRoot.EnvironmentVariable] = Path.Combine(git.Repository, ".orchestrator", "test-data");
        startInfo.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] =
            Path.Combine(git.Repository, ".orchestrator", "test-dotnet");
        foreach (var arg in new[]
        {
            "exec", Path.Combine(AppContext.BaseDirectory, "Mcg.AgentOrchestrator.App.dll"),
            "--expected-state-directory", workspace.OrchestratorDirectory,
            "main-fix", target, "--text-file", textPath
        })
            startInfo.ArgumentList.Add(arg);

        var result = await CliChildProcessRunner.RunAsync(startInfo);

        Assert.True(result.ExitCode == 0, result.StandardError + result.StandardOutput);
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intent = Assert.Single(await store.ListForGoalAsync(OperatorIntentScopes.Workspace));
        Assert.Equal("main-fix", intent.Verb);
        Assert.Equal(OperatorIntentScopes.Workspace, intent.GoalId);
        Assert.Null(intent.TaskId);
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        Assert.Equal(new MainFixOperatorIntentPayload(target, note),
            JsonSerializer.Deserialize<MainFixOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options));
        Assert.Equal(originalMain, git.Git("rev-parse", "refs/heads/main"));
    }

    [Theory]
    [InlineData("  operator note\r\n")]
    [InlineData("")]
    public async Task Submit_ValidRequest_QueuesWorkspaceIntent(string note)
    {
        using var git = new InProcessGitFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(git.Repository);
        var target = git.Git("rev-parse", "trunk");
        var previous = git.Git("rev-parse", "topic");
        git.Git("switch", "topic");
        git.Git("branch", "-m", "main");
        var textPath = Path.Combine(git.Repository, "note.txt");
        File.WriteAllText(textPath, note);
        using var output = new StringWriter();

        Assert.Equal(0, CliMainFixCommand.Run(["main-fix", "trunk", "--text-file", textPath], workspace, output: output));

        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intent = Assert.Single(await store.ListForGoalAsync(OperatorIntentScopes.Workspace));
        Assert.Equal("main-fix", intent.Verb);
        Assert.Equal(OperatorIntentScopes.Workspace, intent.GoalId);
        Assert.Null(intent.TaskId);
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        Assert.Equal(new MainFixOperatorIntentPayload(target, note),
            JsonSerializer.Deserialize<MainFixOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options));
        Assert.Equal(previous, git.Git("rev-parse", "refs/heads/main"));
    }

    [Theory]
    [InlineData("missing-commit")]
    [InlineData("missing-option")]
    [InlineData("missing-value")]
    [InlineData("missing-file")]
    public async Task Submit_MissingCommitOrTextFile_RejectsWithUsage(string missing)
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var textPath = Path.Combine(root, "note.txt");
            File.WriteAllText(textPath, "note");
            string[] args = missing switch
            {
                "missing-commit" => ["main-fix", "--text-file", textPath],
                "missing-option" => ["main-fix", "HEAD"],
                "missing-value" => ["main-fix", "HEAD", "--text-file"],
                _ => ["main-fix", "HEAD", "--text-file", Path.Combine(root, "missing.txt")]
            };
            var exit = -1;

            var error = InfrastructureTestSupport.CaptureConsoleError(() => exit = CliMainFixCommand.Run(args, workspace));

            Assert.Equal(1, exit);
            Assert.Contains("Usage: main-fix <commit> --text-file <path>", error);
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            Assert.Empty(await store.ListForGoalAsync(OperatorIntentScopes.Workspace));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }
}
