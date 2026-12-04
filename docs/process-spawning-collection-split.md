# Process-spawning collection split

The [per-class exclusivity record](../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProcessSpawningExclusivityRecord.cs)
covers the 70 classes audited in the original \`ProcessSpawning\` collection. It records each
decision, the resource involved, and the mean per-gate duration from the December 3, 2026 gate data.

The 52 classes with no shared resource move to \`IsolatedProcessSpawning\`. The manifest selects
them only through \`Process spawning parallel\`, and the gate distributes them through the balanced
lane pool. Both collections use \`IsolatedDotnetRootFixture\`. The isolated collection can overlap
other xUnit collections, and classes in the same collection run sequentially within a test host.

The 18 classes that need exclusivity remain in the parallel-disabled \`ProcessSpawning\` collection.
Their recorded durations sum to 449.7 seconds, the estimate for the \`Process spawning\` lane.
The managed project rebuild class runs in its dedicated lane, which also takes
\`xunit:ProcessSpawning\`. It contributed zero seconds because it had no rows in the measured gates.

The [exclusivity tests](../tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ProcessSpawningExclusivityRecordTests.cs)
check the original collection membership, current lane assignments, and the serial estimate against the record.
