using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// The standing criterion, worker guidance and recognition rule for one target stack.
internal sealed class AuthorBriefDraftStackCriteria
{
    private readonly Toolchain? _stack;

    private AuthorBriefDraftStackCriteria(Toolchain? stack) => _stack = stack;

    internal static AuthorBriefDraftStackCriteria For(Toolchain? stack) => new(stack);

    private bool UsesHouseConvention => _stack is null or Toolchain.Dotnet;

    internal string Introduction => UsesHouseConvention
        ? "The last acceptance criterion is one single-sentence Reviewer criterion."
        : "The last two acceptance criteria are the following standing Developer acceptance-manifest criterion, copied character for character, followed by one single-sentence Reviewer criterion:";

    internal string? Criterion => _stack switch
    {
        null or Toolchain.Dotnet => null,
        Toolchain.Go =>
            "The acceptance manifest checks pass: go build -buildvcs=false ./..., go vet ./... and go test -count=1 ./.... Developer owns; Acceptance executes. TEST-VERIFIABLE.",
        _ => $"The acceptance manifest checks pass using {GoalIntakeTargetStack.NeutralBuildTestTool}. Developer owns; Acceptance executes. TEST-VERIFIABLE."
    };

    internal string? WorkerNote => _stack switch
    {
        null or Toolchain.Dotnet => null,
        Toolchain.Go => "Workers run go build, go vet and go test themselves and never report test classes.",
        _ => "Workers follow the target repository’s build and test instructions and report evidence using that stack’s conventions."
    };

    internal bool Matches(string criterion) =>
        criterion.Trim().Equals(Criterion, StringComparison.OrdinalIgnoreCase);

    internal string PassDetail => UsesHouseConvention
        ? "The conductor derives pre-Tester test selections from the candidate diff."
        : "Developer acceptance-manifest criterion present.";

    internal string FailureDetail(int count) =>
        $"Observed {count} declared criteria; expected standing criterion: {Criterion}";
}
