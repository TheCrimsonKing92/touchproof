using System.Text;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class CliBriefExportQueryCommandTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = CreateTempDirectory();

    [Fact]
    public void ExportsOnlyCurrentBriefBytesAndRoundTripsThroughRevise()
    {
        const string currentText = "Third brief — café\r\n  Indented text  \nMixed endings without a final newline";
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("First superseded brief");
        kernel.ReviseGoalBrief(goal.Id, "Second superseded brief");
        kernel.ReviseGoalBrief(goal.Id, currentText);
        Assert.Equal(3, goal.AuthoritativeBrief.Version);
        Assert.Equal(currentText, goal.AuthoritativeBrief.Text);

        var destination = Path.Combine(_root, "exported brief.md");
        var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), destination);
        var output = ExecuteReadOnly(new ProbeStateRepository(kernel), workspace,
            "brief-export", goal.Id.Value[..8], "--file", relativePath);
        Assert.Contains(destination, output);
        var bytes = File.ReadAllBytes(destination);
        Assert.Equal(new UTF8Encoding(false).GetBytes(currentText), bytes);
        Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        Assert.DoesNotContain("superseded brief", Encoding.UTF8.GetString(bytes));

        kernel.ReviseGoalBrief(goal.Id, "Fourth brief");
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        CaptureConsole(() => Assert.True(CliCommandDispatcher.ExecuteCommand(
            ["revise", goal.Id.Value[..8], "--brief-file", destination], kernel, workspace, ref agents,
            new InMemoryModelProviderRegistry([]), ref profiles, ref currentGoal)));
        Assert.Equal(5, goal.AuthoritativeBrief.Version);
        Assert.Equal(currentText, goal.AuthoritativeBrief.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingFileOrDirectoryIsLeftUntouched(bool directory)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Current brief");
        var destination = Path.Combine(_root, "existing");
        var preservedFile = destination;
        if (directory)
        {
            Directory.CreateDirectory(destination);
            preservedFile = Path.Combine(destination, "preserved");
        }

        byte[] original = [0xff, 0x00, 0x0d, 0x0a];
        File.WriteAllBytes(preservedFile, original);
        var error = Assert.Throws<InvalidOperationException>(() => ExecuteReadOnly(
            new ProbeStateRepository(kernel), workspace, "brief-export", goal.Id.Value, "--file", destination));
        Assert.Contains("destination already exists", error.Message);
        Assert.Equal(original, File.ReadAllBytes(preservedFile));
        Assert.Equal([preservedFile], Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void SelectionFailureAndMissingParentDoNotCreateDestination()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(new GoalId("abc10000aaaaaaaaaaaaaaaaaaaaaaaa"), "Current brief");
        kernel.CreateGoal(new GoalId("abc20000bbbbbbbbbbbbbbbbbbbbbbbb"), "Other brief");
        var repository = new ProbeStateRepository(kernel);
        var destination = Path.Combine(_root, "export.md");
        Assert.Throws<KeyNotFoundException>(() => ExecuteReadOnly(
            repository, workspace, "brief-export", "deadbeef", "--file", destination));
        Assert.Throws<InvalidOperationException>(() => ExecuteReadOnly(
            repository, workspace, "brief-export", "abc", "--file", destination));
        Assert.False(Path.Exists(destination));

        var parent = Path.Combine(_root, "missing");
        var error = Assert.Throws<InvalidOperationException>(() => ExecuteReadOnly(
            repository, workspace, "brief-export", goal.Id.Value, "--file", Path.Combine(parent, "export.md")));
        Assert.Contains("parent directory does not exist", error.Message);
        Assert.False(Path.Exists(parent));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
