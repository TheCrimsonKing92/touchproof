using Mcg.AgentOrchestrator.Core;

// Parallel-safe: reads immutable declarations and tracked documentation.
[LiveTreeStructural]
public sealed class HumanWaitKindRegistryTests
{
    [Fact]
    public void CoversExactlyDeclaredKinds()
    {
        var kinds = Enum.GetValues<HumanWaitKind>();
        Assert.Equal(kinds, HumanWaitKindRegistry.Entries.Keys.Order().ToArray());
        foreach (var kind in kinds)
        {
            var entry = HumanWaitKindRegistry.Get(kind);
            Assert.Same(HumanWaitKindRegistry.Entries[kind], entry);
            Assert.Equal(kind, entry.Kind);
        }
    }

    [Fact]
    public void RejectsUndeclaredKind()
    {
        var unknown = (HumanWaitKind)(Enum.GetValues<HumanWaitKind>().Max(kind => (int)kind) + 1);
        Assert.False(Enum.IsDefined(unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => HumanWaitKindRegistry.Get(unknown));
    }

    [Fact]
    public void ProceduresResolveToRepositoryAnchors()
    {
        var root = VerifiedRepositoryRoot.Find();
        foreach (var procedure in HumanWaitKindRegistry.Entries.Values.Select(entry => entry.DecisionProcedure).Distinct())
        {
            var parts = procedure.Split('#');
            Assert.Equal(2, parts.Length);
            var path = parts[0];
            var anchor = parts[1];
            Assert.False(string.IsNullOrWhiteSpace(path));
            Assert.False(Path.IsPathRooted(path));
            Assert.DoesNotContain("..", path.Split('/', '\\'));
            Assert.False(string.IsNullOrWhiteSpace(anchor));

            var file = Path.Combine(root, path);
            Assert.True(File.Exists(file), procedure);
            Assert.Contains($"<a id=\"{anchor}\"></a>", File.ReadLines(file).Select(line => line.Trim()));
        }
    }

    [Fact]
    public void BoundsMatchPolicyDefaults()
    {
        foreach (var kind in Enum.GetValues<HumanWaitKind>())
        {
            var entry = HumanWaitKindRegistry.Get(kind);
            Assert.Equal(HumanWaitPolicyDefaults.IsAutoDefaultable(kind), entry.MayAutoDefault);
            Assert.Equal(HumanWaitPolicyDefaults.IsDismissible(kind), entry.MayDismiss);
        }
    }

    [Fact]
    public void OnlyReservedKindsRequireOwnerAction()
    {
        HumanWaitKind[] reserved = [HumanWaitKind.ExternalCredential, HumanWaitKind.ProviderAuth];
        var entries = HumanWaitKindRegistry.Entries.Values;
        Assert.Equal(reserved, entries.Where(entry => entry.Seat == HumanWaitOwnerSeat.Owner)
            .Select(entry => entry.Kind).Order().ToArray());
        foreach (var entry in entries)
        {
            if (entry.Seat == HumanWaitOwnerSeat.Owner)
                Assert.False(string.IsNullOrWhiteSpace(entry.OwnerReservationReason), entry.Kind.ToString());
            else
                Assert.Null(entry.OwnerReservationReason);
        }
    }

    [Theory]
    [InlineData(HumanWaitKind.SpecClarification, HumanWaitOwnerSeat.Author)]
    [InlineData(HumanWaitKind.PlannerPrerequisiteEvidence, HumanWaitOwnerSeat.Author)]
    [InlineData(HumanWaitKind.PlannerBriefAmendment, HumanWaitOwnerSeat.Author)]
    [InlineData(HumanWaitKind.OperatorApproval, HumanWaitOwnerSeat.Conductor)]
    [InlineData(HumanWaitKind.RiskReview, HumanWaitOwnerSeat.Conductor)]
    [InlineData(HumanWaitKind.Other, HumanWaitOwnerSeat.Conductor)]
    [InlineData(HumanWaitKind.RecoveryChoice, HumanWaitOwnerSeat.Conductor)]
    [InlineData(HumanWaitKind.ProspectiveAcceptanceEvidence, HumanWaitOwnerSeat.Conductor)]
    public void DefaultSeatFollowsRouting(HumanWaitKind kind, HumanWaitOwnerSeat expected)
    {
        Assert.Equal(expected, HumanWaitKindRegistry.Get(kind).Seat);
    }
}
