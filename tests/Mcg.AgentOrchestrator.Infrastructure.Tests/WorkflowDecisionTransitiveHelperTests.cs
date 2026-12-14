using static WorkflowDecisionCoverageRatchetTests;

// Parallel-safe: scans in-memory sources only.
public sealed class WorkflowDecisionTransitiveHelperTests
{
    [Fact]
    public void DecidedReturns_ClearDirectAndLocalHelperCallers()
    {
        const string helpers = """
            class Helpers
            {
                internal static ConductorAdvanceOutcome? Direct() => flag ? Decided() : null;

                internal static ConductorAdvanceOutcome ViaLocal()
                {
                    return First();

                    ConductorAdvanceOutcome First() => Second();
                    ConductorAdvanceOutcome Second()
                    {
                        return flag ? Decided() : new ConductorAdvanceOutcome.Executed(state, "executed");
                    }
                    ConductorAdvanceOutcome Unused(ConductorAdvanceOutcome unknown) { return unknown; }
                }

                private static ConductorAdvanceOutcome.Held Decided() => new(state, "held") { Decision = policy.ToRecord() };
            }
            """;
        const string callers = """
            class Callers
            {
                private ConductorAdvanceResult RunDirect() => MakeResult(Helpers.Direct());
                private ConductorAdvanceResult RunLocal() => MakeResult(Helpers.ViaLocal());
                private ConductorAdvanceResult RunPending() => MakeResult(new ConductorAdvanceOutcome.Held(state, "pending"));
            }
            """;

        Assert.Equal(new[] { "Callers.cs : RunPending" }, Scan([("Helpers.cs", helpers), ("Callers.cs", callers)]));
    }

    [Fact]
    public void MixedAndUnknownReturns_KeepUndecidedSitesAndCallers()
    {
        const string source = """
            class Fixture
            {
                private ConductorAdvanceOutcome.Held Pending() => new(state, "pending");
                private ConductorAdvanceOutcome.Held Decided() => new(state, "decided") { Decision = policy.ToRecord() };
                private ConductorAdvanceOutcome.Held Wrapper() => Decided();
                private ConductorAdvanceOutcome.Held OutsideInput() => External.Decided();

                private ConductorAdvanceOutcome.Held Mixed() => state switch
                {
                    First => new(state, "decided branch") { Decision = policy.ToRecord() },
                    _ => Pending()
                };

                private ConductorAdvanceOutcome.Held Unresolved(ConductorAdvanceOutcome.Held value)
                {
                    var other = new ConductorAdvanceOutcome.Held(state, "unrelated") { Decision = policy.ToRecord() };
                    return Decided() ?? value;
                }

                private ConductorAdvanceResult RunMixed() => MakeResult(Mixed());
                private ConductorAdvanceResult RunOutsideInput() => MakeResult(OutsideInput());
                private ConductorAdvanceResult RunPending() => MakeResult(Pending());
                private ConductorAdvanceResult RunUnrelated() => Service.Mixed();
                private ConductorAdvanceResult RunUnresolved() => MakeResult(Unresolved(value));
                private ConductorAdvanceResult RunWrapper() => MakeResult(Wrapper());
            }
            """;

        Assert.Equal(new[]
        {
            "Fixture.cs : Mixed",
            "Fixture.cs : Pending",
            "Fixture.cs : RunMixed",
            "Fixture.cs : RunOutsideInput",
            "Fixture.cs : RunPending",
            "Fixture.cs : RunUnresolved"
        }, Scan("Fixture.cs", source));
    }

    [Fact]
    public void QualifiedHelperCall_RequiresDeclarationInScannedNamespace()
    {
        const string helpers = """
            namespace Known;

            internal static class Helpers
            {
                internal static ConductorAdvanceOutcome.Held Decided() => new(state, "held") { Decision = policy.ToRecord() };
            }
            """;
        const string callers = """
            using KnownHelpers = Known.Helpers;

            namespace Callers;

            class Fixture
            {
                private ConductorAdvanceOutcome.Held ViaAlias() => KnownHelpers.Decided();
                private ConductorAdvanceOutcome.Held ViaKnown() => global::Known.Helpers.Decided();
                private ConductorAdvanceOutcome.Held ViaOutside() => global::Outside.Helpers.Decided();
                private ConductorAdvanceResult RunAlias() => MakeResult(ViaAlias());
                private ConductorAdvanceResult RunKnown() => MakeResult(ViaKnown());
                private ConductorAdvanceResult RunOutside() => MakeResult(ViaOutside());
            }
            """;

        Assert.Equal(new[] { "Callers.cs : RunOutside" }, Scan([("Helpers.cs", helpers), ("Callers.cs", callers)]));
    }

    [Fact]
    public void UnboundReturnedCall_KeepsWrapperCallerUndecided()
    {
        const string helpers = """
            internal static partial class Helpers
            {
                internal static ConductorAdvanceOutcome.Held Decided() => new(state, "held") { Decision = policy.ToRecord() };
            }
            """;
        const string callers = """
            class Callers
            {
                private ConductorAdvanceOutcome.Held Bound() => Helpers.Decided();
                private ConductorAdvanceOutcome.Held MissingOverload() => Helpers.Decided(1);
                private ConductorAdvanceOutcome.Held MissingLocalOverload()
                {
                    ConductorAdvanceOutcome.Held Local() => Helpers.Decided();
                    return Local(1);
                }

                private ConductorAdvanceResult RunBound() => MakeResult(Bound());
                private ConductorAdvanceResult RunMissingOverload() => MakeResult(MissingOverload());
                private ConductorAdvanceResult RunMissingLocalOverload() => MakeResult(MissingLocalOverload());
            }
            """;

        Assert.Equal(new[] { "Callers.cs : RunMissingLocalOverload", "Callers.cs : RunMissingOverload" },
            Scan([("Helpers.cs", helpers), ("Callers.cs", callers)]));
    }

    [Fact]
    public void FixedPoint_ClearsReversedChainAndKeepsMixedOverloads()
    {
        const string wrappers = """
            class Wrappers
            {
                internal static ConductorAdvanceOutcome.Escalated First() => Second();
                internal static ConductorAdvanceOutcome.Escalated Second() => Factories.Last();
                internal static ConductorAdvanceOutcome.Escalated ViaOverload() => Factories.Pick(1);
            }
            """;
        const string factories = """
            class Factories
            {
                internal static ConductorAdvanceOutcome.Escalated Pick(int code) => Last();
                internal static ConductorAdvanceOutcome.Escalated Pick(string reason) => new(state, reason);
                internal static ConductorAdvanceOutcome.Escalated Last() => new(state, "last") { Decision = policy.ToRecord() };
            }
            """;
        const string callers = """
            class Callers
            {
                private ConductorAdvanceResult RunChain() => MakeResult(Wrappers.First());
                private ConductorAdvanceResult RunOverload() => MakeResult(Wrappers.ViaOverload());
            }
            """;

        Assert.Equal(new[] { "Callers.cs : RunOverload", "Factories.cs : Pick", "Wrappers.cs : ViaOverload" },
            Scan([("Wrappers.cs", wrappers), ("Factories.cs", factories), ("Callers.cs", callers)]));
    }

    [Fact]
    public void RecursiveHelpersAndLocalFunctions_KeepCallersUndecided()
    {
        const string source = """
            class Fixture
            {
                private ConductorAdvanceOutcome.Held First() => Second();
                private ConductorAdvanceOutcome.Held Second() => flag ? First() : Decided();
                private ConductorAdvanceOutcome.Held ViaLocal()
                {
                    ConductorAdvanceOutcome.Held Decided() => Decided();
                    return Decided();
                }
                private ConductorAdvanceOutcome.Held Decided() => new(state, "decided") { Decision = policy.ToRecord() };
                private ConductorAdvanceResult RunCycle() => MakeResult(First());
                private ConductorAdvanceResult RunLocal() => MakeResult(ViaLocal());
            }
            """;

        Assert.Equal(new[] { "Fixture.cs : First", "Fixture.cs : RunCycle", "Fixture.cs : RunLocal", "Fixture.cs : Second" },
            Scan("Fixture.cs", source));
    }

    [Fact]
    public void TransitiveHelper_DoesNotSupplyDecisionForItsArgument()
    {
        const string source = """
            class Fixture
            {
                private ConductorAdvanceOutcome.Held Pending() => new(state, "pending");
                private ConductorAdvanceOutcome.Held Decided() => new(state, "decided") { Decision = policy.ToRecord() };
                private ConductorAdvanceOutcome.Held Wrapper(ConductorAdvanceOutcome.Held ignored) => Decided();
                private ConductorAdvanceResult Run() => MakeResult(Wrapper(Pending()));
            }
            """;

        Assert.Equal(new[] { "Fixture.cs : Pending", "Fixture.cs : Run" }, Scan("Fixture.cs", source));
    }
}
