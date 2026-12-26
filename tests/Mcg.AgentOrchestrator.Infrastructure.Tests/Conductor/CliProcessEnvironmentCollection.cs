// Linked GoalWorktree tests change process-wide hooks and capture console output.
[Xunit.CollectionDefinition(TestCollections.CliProcessEnvironment, DisableParallelization = true)]
[ProcessLocalTestCollection("The hooks and console capture are process-local and each fixture owns its repository and build storage.")]
public sealed class CliProcessEnvironmentCollection;
