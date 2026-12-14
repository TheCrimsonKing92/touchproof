using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core.Conductor;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit.Sdk;

public sealed class WorkflowDecisionCoverageRatchetTests
{
    // Read-only inventory of 5f55ee9fa. Keys are file/member pairs, not line numbers;
    // any undecided sibling keeps its member here until the last site is decided.
    internal static readonly string[] AllowList =
    [
        "AcceptanceCriterionEvidence.cs : RecordAndCreateHold : Criterion evidence diagnostic becomes an undecided hold.",
        "ConductorBatchLoop.ActivationAdmissionProbe.cs : RecordActivationAdmissionWaitingForProbe : Name-only helper scanning treats the unrelated probe Waiting callback as an outcome helper.",
        "ConductorBatchLoop.ParallelAcceptanceCompletion.cs : CompleteParallelAcceptanceRun : Completion recovery holds lack typed attribution.",
        "ConductorBatchLoop.ParallelAcceptanceCompletion.cs : ParallelAcceptanceHeld : Parallel acceptance hold factory sets only ownership.",
        "ConductorBatchLoop.cs : EscalateParallelAcceptanceSafely : Exception fallback escalation has no policy decision.",
        "ConductorDriver.DeferredNoChangeEvidence.cs : TryRunDeferredNoChangeEvidence : Deferred evidence escalation and pending hold lack attribution.",
        "ConductorDriver.DeveloperCompletionStructuralPreflight.cs : TryRunDeveloperCompletionStructuralPreflight : Conflict integration validation failure escalates without a typed decision.",
        "ConductorDriver.FindingEvidenceDeveloperHandoff.cs : TryRouteDeliveredFindingEvidenceToDeveloper : Developer evidence handoff hold has no decision.",
        "ConductorDriver.FindingEvidenceRequests.cs : FocusedEvidencePendingHeld : Target-typed pending evidence hold sets ownership only.",
        "ConductorDriver.GitAndLeaseHelpers.cs : ReplacementEvidenceMutationHeld : Replacement mutation hold factory leaves attribution to callers.",
        "ConductorDriver.PreDispatchIntegration.cs : TryIntegrateMainBeforeReadOnlyDispatch : Integration refusal escalations have no decisions.",
        "ConductorDriver.PreReviewEvidence.cs : TryRunPreReviewEvidenceStage : Evidence failure escalation branches have no decisions.",
        "ConductorDriver.PreReviewEvidenceRouting.cs : TryStopRepeatedPreReviewMappingRetry : Mapping retry hold and escalation have no decisions.",
        "ConductorDriver.PreReviewEvidenceTimeout.cs : TryHoldPreReviewEvidenceTimeout : Evidence timeout hold and escalation have no decisions.",
        "ConductorDriver.PreReviewRepeatedFailure.cs : TryHoldRepeatedPreReviewFailure : Repeated evidence failure escalates without attribution.",
        "ConductorDriver.PreTesterDeferredEvidence.cs : TryEscalatePreTesterRedLoop : Repeated pre-tester red evidence escalates without attribution.",
        "ConductorDriver.PreTesterDeferredEvidence.cs : TryRunPreTesterDeferredEvidence : Pending focused evidence helper returns an undecided hold.",
        "ConductorDriver.WorkerBuildCheckRecovery.cs : TryHoldWorkerBuildEvidence : Relaunch recovery can return a hold without a decision.",
        "ConductorDriver.cs : AdvanceCore : Awaiting verification and unknown lifecycle outcomes lack decisions.",
        "ConductorDriver.cs : ExecuteDispatchAndStart : Failed dispatch recovery escalates without a decision.",
        "ConductorParallelAcceptanceAttempts.cs : FromArtifact : Rehydrated held and escalated outcomes do not restore decisions.",
        "MultiRepositoryAcceptanceGate.cs : MultiRepositoryAcceptanceGate : Primary-constructor attribution covers repository receipt waiting holds without decisions."
    ];

    private static readonly Regex MemberDeclaration = new(
        @"(?m)^[ \t]*(?:(?:public|private|protected|internal|static|async|sealed|override|virtual|new|unsafe|partial)\s+)+(?<signature>[^;{}=]*?)\b(?<name>\w+)\s*(?:<[^;{}()]+>)?\s*(?<open>\()",
        RegexOptions.CultureInvariant);
    private static readonly Regex DecisionMarker = new(@"\bDecision\s*=(?!=)|\.\s*ToRecord\s*\(", RegexOptions.CultureInvariant);
    private static readonly Regex CallsAndConstructions = new(
        @"\bnew\s+ConductorAdvanceOutcome\s*\.\s*(?:Held|Escalated)\s*\(|\b(?<call>\w+)\s*\(",
        RegexOptions.CultureInvariant);

    private static readonly SyntaxTree BindingUsings = CSharpSyntaxTree.ParseText("""
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        """);

    private static readonly MetadataReference[] BindingReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
        MetadataReference.CreateFromFile(typeof(ConductorAdvanceOutcome).Assembly.Location)
    ];

    [Xunit.Fact]
    public void EveryUndecidedSite_IsAllowListedByFileAndMember() => AssertCoverage(Scan(ReadSources()), AllowList);

    [Xunit.Fact]
    public void EveryAllowListEntry_StillNamesAnUndecidedSite() => AssertNoStaleEntries(Scan(ReadSources()), AllowList);

    [Xunit.Fact]
    public void AllowList_HasUniqueSortedKeysAndNonemptyReasons()
    {
        var keys = AllowList.Select(EntryKey).ToArray();
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(AllowList.Order(StringComparer.Ordinal), AllowList);
        foreach (var entry in AllowList)
        {
            var parts = entry.Split(" : ", 3, StringSplitOptions.None);
            Assert.True(parts.Length == 3 && parts.All(part => !string.IsNullOrWhiteSpace(part)), $"Invalid allow-list entry: {entry}");
        }
    }

    [Xunit.Fact]
    public void AddedHeldInUnlistedMethod_FailsCoverageAndNamesMethod()
    {
        const string source = "class Fixture {\nprivate object Existing() { return null; }\n}";
        var added = source.Replace("private object Existing()", "private object Unlisted() { return new ConductorAdvanceOutcome.Held(state, \"x\"); }\nprivate object Existing()", StringComparison.Ordinal);
        var failure = Assert.Throws<XunitException>(() => AssertCoverage(Scan("Fixture.cs", added), []));
        Assert.Contains("Fixture.cs : Unlisted", failure.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RemovingListedMethod_FailsStaleEntryAndNamesEntry()
    {
        const string entry = "Fixture.cs : Listed : Existing undecided hold.";
        const string method = "private object Listed() { return new ConductorAdvanceOutcome.Held(state, \"x\"); }";
        var source = $"class Fixture {{\n{method}\n}}";
        AssertNoStaleEntries(Scan("Fixture.cs", source), [entry]);
        var failure = Assert.Throws<XunitException>(() => AssertNoStaleEntries(Scan("Fixture.cs", source.Replace(method, "", StringComparison.Ordinal)), [entry]));
        Assert.Contains(entry, failure.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void DecidedSibling_DoesNotHideUndecidedTernaryOrSwitchArm()
    {
        const string source = """
            class Fixture
            {
                private object Ternary() => flag
                    ? new ConductorAdvanceOutcome.Held(state, "x") { Decision = policy.ToRecord() }
                    : new ConductorAdvanceOutcome.Held(state, "y");
                private object Switch() => state switch
                {
                    First => new ConductorAdvanceOutcome.Held(state, "x") { Decision = policy.ToRecord() },
                    _ => new ConductorAdvanceOutcome.Escalated(state, "y")
                };
            }
            """;
        Assert.Equal(new[] { "Fixture.cs : Switch", "Fixture.cs : Ternary" }, Scan("Fixture.cs", source));
    }

    [Xunit.Fact]
    public void ConsumingStatement_AttachesDecisionOnlyToItsOwnResult()
    {
        const string source = """
            partial class ConductorDriver
            {
                private object Mixed()
                {
                    var first = Escalate(state, "x");
                    var second = Escalate(state, "y");
                    return first with { Outcome = first.Outcome with { Decision = policy.ToRecord() } };
                }
                private object Covered()
                {
                    var result = flag ? Escalate(state, "x") : new ConductorAdvanceOutcome.Escalated(state, "y");
                    return result with { Outcome = result.Outcome with { Decision = policy.ToRecord() } };
                }
                private object TupleSibling()
                {
                    var first = Escalate(state, "x");
                    var second = Escalate(state, "y");
                    return (first, second with { Decision = policy.ToRecord() });
                }
                private object Reassigned()
                {
                    var result = Escalate(state, "x");
                    result = AlreadyDecided();
                    return result with { Decision = policy.ToRecord() };
                }
                private object CoveredSwitch()
                {
                    var result = state switch
                    {
                        First => new ConductorAdvanceOutcome.Held(state, "x") { Decision = policy.ToRecord() },
                        _ => new ConductorAdvanceOutcome.Held(state, "y")
                    };
                    return result with { Decision = policy.ToRecord() };
                }
                private object ReturnedConsumer() =>
                    MakeResult(new ConductorAdvanceOutcome.Held(state, "x")) with { Decision = policy.ToRecord() };
            }
            """;
        Assert.Equal(new[] { "Fixture.cs : Mixed", "Fixture.cs : Reassigned", "Fixture.cs : TupleSibling" }, Scan("Fixture.cs", source));
    }

    [Xunit.Fact]
    public void Helpers_AreDiscoveredAcrossFilesAndAttachingConsumerIsRecognized()
    {
        const string helpers = """
            class Helpers
            {
                internal static ConductorAdvanceOutcome.Held Pending() => new(state, "x");
                internal static ConductorAdvanceOutcome.Held Attach(ConductorAdvanceOutcome.Held hold) => hold with { Decision = policy.ToRecord() };
            }
            """;
        const string callers = """
            class Caller
            {
                private object Missing() => Helpers.Pending();
                private object Covered()
                {
                    var hold = Helpers.Pending();
                    return Helpers.Attach(hold);
                }
                private object Inline() => Helpers.Attach(Helpers.Pending());
            }
            """;
        Assert.Equal(new[] { "Caller.cs : Missing", "Helpers.cs : Pending" }, Scan([("Helpers.cs", helpers), ("Caller.cs", callers)]));
    }

    [Xunit.Fact]
    public void LineStartingConstructionWithInitializer_IsNotAMemberDeclaration()
    {
        const string source = """
            class Fixture
            {
                private static object HeldFactory() =>
                    new(
                        new ConductorAdvanceOutcome.Held(state, "x") { Owner = owner });
                private static object EscalatedFactory() =>
                    new ConductorAdvanceOutcome.Escalated(state, "x") { Owner = owner };
            }
            """;
        Assert.Equal(new[] { "Fixture.cs : EscalatedFactory", "Fixture.cs : HeldFactory" }, Scan("Fixture.cs", source));
    }

    [Xunit.Fact]
    public void LiteralsCommentsAndLocalFunctions_DoNotCorruptMemberAttribution()
    {
        const string source = """"
            class Fixture
            {
                private object Outer()
                {
                    var text = $"literal {string.Join("}", values)} new ConductorAdvanceOutcome.Held(state, \"x\")";
                    var verbatim = @"braces { } and ""quotes""";
                    var raw = """ new ConductorAdvanceOutcome.Escalated(state, "x") { } """;
                    var character = '}';
                    // new ConductorAdvanceOutcome.Held(state, "x")
                    /* } new ConductorAdvanceOutcome.Escalated(state, "x") */
                    object Local() => new ConductorAdvanceOutcome.Held(state, "x");
                    return Local();
                }
                private object Next() => new ConductorAdvanceOutcome.Held(state, "x") { Decision = policy.ToRecord() };
            }
            """";
        Assert.Equal(new[] { "Fixture.cs : Outer" }, Scan("Fixture.cs", source));
    }

    [Xunit.Fact]
    public void UnrelatedEscalateAndDeclaration_AreNotDriverCalls()
    {
        const string source = """
            class Other
            {
                private void Escalate() { }
                private object Run() { Escalate(); return new LandingDecision.Escalate("x"); }
            }
            partial class ConductorDriver
            {
                private object Qualified() => this.Escalate(state, "x");
                private object OtherOutcome() => new LandingDecision.Escalate("x");
            }
            """;
        // Keep the unrelated class in a separate file, as in the real author host.
        var split = source.IndexOf("partial class ConductorDriver", StringComparison.Ordinal);
        Assert.Empty(Scan("Other.cs", source[..split]));
        Assert.Equal(new[] { "Driver.cs : Qualified" }, Scan("Driver.cs", source[split..]));
    }

    [Xunit.Fact]
    public void Enumeration_RequiresSourcesAndKnownFiles()
    {
        var sources = ReadSources();
        Assert.NotEmpty(sources);
        Assert.ThrowsAny<XunitException>(() => AssertSourceFiles([]));
        var failure = Assert.ThrowsAny<XunitException>(() => AssertSourceFiles(["ConductorDriver.cs"]));
        Assert.Contains("ConductorBatchLoop.cs", failure.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MalformedSource_FailsLoudly() =>
        Assert.Throws<XunitException>(() => Scan("Broken.cs", "class Broken { private object Run() { return new ConductorAdvanceOutcome.Held(state, \"x\");"));

    [Xunit.Fact]
    public void EscalateFactoryDecisionArgument_ClassifiesOmittedAndSuppliedDecision()
    {
        const string source = """
            partial class ConductorDriver
            {
                private object Missing() => Escalate(goal, prefix, policy, state, "x");
                private object KindOnly() => Escalate(goal, prefix, policy, state, "x", kind: k);
                private object Positional() => Escalate(goal, prefix, policy, state, Format(a, b), null, decision);
                private object GenericPositional() => Escalate(goal, prefix, policy, state, Format<int, string>(), null, decision);
                private object GenericPositionalNull() => Escalate(goal, prefix, policy, state, Format<int, string>(), k, null);
                private object Named() => Escalate(goal, prefix, policy, state, "x", decision: decision);
                private object NamedNull() => Escalate(goal, prefix, policy, state, "x", decision: null);
                private object PositionalDefault() => Escalate(goal, prefix, policy, state, "x", k, default);
                private object NamedTypedDefault() => Escalate(goal, prefix, policy, state, "x", decision: default(PolicyDecisionRecord));
                private object ParenthesizedNull() => Escalate(goal, prefix, policy, state, "x", decision: (null));
                private object ParenthesizedDefault() => Escalate(goal, prefix, policy, state, "x", k, (default));
                private object ParenthesizedTypedDefault() => Escalate(goal, prefix, policy, state, "x", decision: (default(PolicyDecisionRecord)));
                private object SuppressedNull() => Escalate(goal, prefix, policy, state, "x", k, null!);
                private object NestedSuppressedNull() => Escalate(goal, prefix, policy, state, "x", decision: ((null!)));
                private object WrappedDecision() => Escalate(goal, prefix, policy, state, "x", decision: ((decision))!);
                private object DefaultWithFallback() => Escalate(goal, prefix, policy, state, "x", decision: default(PolicyDecisionRecord) ?? Build());
                private object NestedComma() => Escalate(goal, prefix, policy, state, "x", decision: Build(a, b));
                private object IncidentalMarker() => Escalate(goal, prefix, policy, state, Format(other.ToRecord()), decision: null);
            }
            """;
        Assert.Equal(new[]
        {
            "Driver.cs : GenericPositionalNull", "Driver.cs : IncidentalMarker", "Driver.cs : KindOnly", "Driver.cs : Missing",
            "Driver.cs : NamedNull", "Driver.cs : NamedTypedDefault", "Driver.cs : NestedSuppressedNull",
            "Driver.cs : ParenthesizedDefault", "Driver.cs : ParenthesizedNull", "Driver.cs : ParenthesizedTypedDefault",
            "Driver.cs : PositionalDefault", "Driver.cs : SuppressedNull"
        }, Scan("Driver.cs", source));
    }

    internal static string[] Scan(string fileName, string text) => Scan([(fileName, text)]);

    internal static string[] Scan(IEnumerable<(string FileName, string Text)> sources)
        => ScanSites(sources).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    internal static string[] ScanSites(
        IEnumerable<(string FileName, string Text)> sources, bool requireEscalationDecisionArgument = false)
    {
        var files = sources.Select(source => Parse(source.FileName, source.Text)).ToArray();
        // Resolve argument types for binding. Only declarations in the scanned files can supply decision evidence.
        var compilation = CSharpCompilation.Create("WorkflowDecisionScan",
            files.Select(file => file.Syntax.SyntaxTree).Append(BindingUsings), BindingReferences);
        var models = compilation.SyntaxTrees.ToDictionary(tree => tree, tree => compilation.GetSemanticModel(tree));
        var helpers = ClassifyHelpers(files, models);
        var markedBodies = files.SelectMany(file => file.Members.Where(member => ReturnsOutcome(member.Signature)))
            .GroupBy(member => member.Name, StringComparer.Ordinal)
            .Where(group => group.All(member => DecisionMarker.IsMatch(member.Body)))
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        // A transitive return proof alone supplies no marker for a separate outcome passed as an argument.
        var attaching = markedBodies.Where(name => helpers.TryGetValue(name, out var group) && group.Decided)
            .ToHashSet(StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var file in files)
        {
            var driver = Regex.IsMatch(file.Code, @"\bpartial\s+class\s+ConductorDriver\b");
            foreach (Match site in CallsAndConstructions.Matches(file.Code))
            {
                var open = file.Code.IndexOf('(', site.Index, site.Length);
                if (file.Members.Any(member => member.ParameterOpen == open)) continue;
                var member = file.Members.Where(candidate => candidate.Start <= site.Index && candidate.End > site.Index)
                    .OrderBy(candidate => candidate.Start).FirstOrDefault();
                var call = site.Groups["call"].Value;
                var direct = call.Length == 0;
                var escalation = driver && call == "Escalate" &&
                    !Regex.IsMatch(file.Code[..site.Index], @"\bnew\s+(?:\w+\s*\.\s*)*$");
                // Keep the established name-only inventory. Newly exposed calls still need an outcome-helper owner.
                var helper = helpers.TryGetValue(call, out var group) && !group.Decided &&
                    (!markedBodies.Contains(call) || CallsOutcomeHelper(file, site.Index, open, group, models[file.Syntax.SyntaxTree]));
                var targetTyped = call == "new" && member is not null && Regex.IsMatch(member.Signature, @"\bConductorAdvanceOutcome\s*\.\s*(?:Held|Escalated)\??\s*$");
                if (!direct && !escalation && !helper && !targetTyped) continue;
                if (member is null) throw new XunitException($"Cannot attribute outcome site in {file.Name} at offset {site.Index} to a member.");
                if (escalation && HasEscalationDecision(file, open)) continue;
                var end = ExpressionEnd(file.Code, file.Pairs, open);
                var markerStart = escalation ? file.Pairs[open] + 1 : site.Index;
                if ((escalation && requireEscalationDecisionArgument) ||
                    !IsDecided(file, member, site.Index, markerStart, end, attaching))
                    found.Add($"{file.Name} : {member.Name}");
            }
        }
        return found.Order(StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, HelperGroup> ClassifyHelpers(Source[] files,
        IReadOnlyDictionary<SyntaxTree, SemanticModel> models)
    {
        var groups = files.SelectMany(file => file.Syntax.DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(method => ReturnsOutcome(method.ReturnType.ToString()))
            .GroupBy(method => method.Identifier.ValueText, StringComparer.Ordinal).ToArray();
        var helpers = groups.ToDictionary(group => group.Key, group => new HelperGroup(group
            .Select(method => models[method.SyntaxTree].GetDeclaredSymbol(method))
            .OfType<IMethodSymbol>().ToHashSet<IMethodSymbol>(SymbolEqualityComparer.Default)), StringComparer.Ordinal);
        var decidedCount = 0;
        int previousCount;
        do
        {
            previousCount = decidedCount;
            // Start without assumptions. Every overload must prove its returns before its name can supply evidence.
            foreach (var group in groups)
            {
                var helper = helpers[group.Key];
                if (helper.Decided || !group.All(method =>
                    ReturnsAreDecided(method.Body, method.ExpressionBody, helpers, models[method.SyntaxTree], []))) continue;
                helper.Decided = true;
                decidedCount++;
            }
        } while (decidedCount != previousCount);

        return helpers;
    }

    private static bool ReturnsAreDecided(BlockSyntax? body, ArrowExpressionClauseSyntax? expressionBody,
        Dictionary<string, HelperGroup> helpers, SemanticModel model, HashSet<int> visitingLocals)
    {
        if (expressionBody is not null) return ReturnIsDecided(expressionBody.Expression, helpers, model, visitingLocals);
        // Nested functions can supply evidence through a call. Their returns belong to their own bodies.
        var returns = body?.DescendantNodes(node => node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            .OfType<ReturnStatementSyntax>().ToArray();
        return returns is { Length: > 0 } && returns.All(statement =>
            ReturnIsDecided(statement.Expression, helpers, model, visitingLocals));
    }

    private static bool ReturnIsDecided(ExpressionSyntax? expression, Dictionary<string, HelperGroup> helpers,
        SemanticModel model, HashSet<int> visitingLocals)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax { IsMissing: false } or DefaultExpressionSyntax or ThrowExpressionSyntax:
                return true;
            case ParenthesizedExpressionSyntax parenthesized:
                return ReturnIsDecided(parenthesized.Expression, helpers, model, visitingLocals);
            case PostfixUnaryExpressionSyntax suppression when suppression.Kind() == SyntaxKind.SuppressNullableWarningExpression:
                return ReturnIsDecided(suppression.Operand, helpers, model, visitingLocals);
            case ConditionalExpressionSyntax conditional:
                return ReturnIsDecided(conditional.WhenTrue, helpers, model, visitingLocals) &&
                       ReturnIsDecided(conditional.WhenFalse, helpers, model, visitingLocals);
            case SwitchExpressionSyntax selection:
                return selection.Arms.Count > 0 &&
                       selection.Arms.All(arm => ReturnIsDecided(arm.Expression, helpers, model, visitingLocals));
            case BinaryExpressionSyntax coalesce when coalesce.Kind() == SyntaxKind.CoalesceExpression:
                return ReturnIsDecided(coalesce.Left, helpers, model, visitingLocals) &&
                       ReturnIsDecided(coalesce.Right, helpers, model, visitingLocals);
            case ObjectCreationExpressionSyntax { Type: QualifiedNameSyntax type } creation
                when type.Left.GetLastToken().ValueText == "ConductorAdvanceOutcome":
                return type.Right.Identifier.ValueText is "Executed" or "Done" ||
                       (type.Right.Identifier.ValueText is "Held" or "Escalated" && ConstructionHasDecision(creation));
            case ImplicitObjectCreationExpressionSyntax targetTyped:
                return ConstructionHasDecision(targetTyped);
            case WithExpressionSyntax copy:
                return InitializerHasDecision(copy.Initializer) || ReturnIsDecided(copy.Expression, helpers, model, visitingLocals);
            case InvocationExpressionSyntax invocation:
                return ReturnedCallIsDecided(invocation, helpers, model, visitingLocals);
            default:
                return false;
        }
    }

    private static bool ConstructionHasDecision(BaseObjectCreationExpressionSyntax creation) =>
        InitializerHasDecision(creation.Initializer) || creation.ArgumentList?.Arguments.Any(argument =>
            argument.Expression is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ToRecord" }
            }) == true;

    private static bool InitializerHasDecision(InitializerExpressionSyntax? initializer) =>
        initializer?.Expressions.Any(expression => expression is AssignmentExpressionSyntax
        {
            Left: IdentifierNameSyntax { Identifier.ValueText: "Decision" }
        }) == true;

    private static bool ReturnedCallIsDecided(InvocationExpressionSyntax invocation, Dictionary<string, HelperGroup> helpers,
        SemanticModel model, HashSet<int> visitingLocals)
    {
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
        var declaration = method.OriginalDefinition;
        if (method.MethodKind != MethodKind.LocalFunction)
            return helpers.TryGetValue(method.Name, out var group) && group.Decided && group.Methods.Contains(declaration);

        if (declaration.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not LocalFunctionStatementSyntax local)
            return false;
        if (!visitingLocals.Add(local.SpanStart)) return false;
        var result = ReturnsAreDecided(local.Body, local.ExpressionBody, helpers, model, visitingLocals);
        visitingLocals.Remove(local.SpanStart);
        return result;
    }

    private static bool CallsOutcomeHelper(Source file, int start, int open, HelperGroup group, SemanticModel model)
    {
        var invocation = file.Syntax.FindToken(start).Parent?.AncestorsAndSelf().OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(call => call.ArgumentList.OpenParenToken.SpanStart == open);
        return invocation is not null && MatchesScannedHelper(invocation, group, model);
    }

    private static bool MatchesScannedHelper(InvocationExpressionSyntax invocation, HelperGroup group, SemanticModel model)
    {
        // A method group can identify a site to report even when overload resolution failed.
        var candidates = model.GetMemberGroup(invocation.Expression);
        return !candidates.IsEmpty && candidates.All(candidate =>
            candidate is IMethodSymbol method && group.Methods.Contains(method.OriginalDefinition));
    }

    internal static void AssertCoverage(IEnumerable<string> found, IEnumerable<string> entries)
    {
        var missing = found.Except(entries.Select(EntryKey), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length != 0) throw new XunitException("Unlisted undecided sites:\n" + string.Join('\n', missing));
    }

    internal static void AssertNoStaleEntries(IEnumerable<string> found, IEnumerable<string> entries)
    {
        var keys = found.ToHashSet(StringComparer.Ordinal);
        var stale = entries.Where(entry => !keys.Contains(EntryKey(entry))).Order(StringComparer.Ordinal).ToArray();
        if (stale.Length != 0) throw new XunitException("Stale allow-list entries:\n" + string.Join('\n', stale));
    }

    internal static string EntryKey(string entry) => string.Join(" : ", entry.Split(" : ", 3, StringSplitOptions.None).Take(2));

    internal static (string FileName, string Text)[] ReadSources()
    {
        var root = VerifiedRepositoryRoot.Find();
        Assert.True(Directory.Exists(Path.Combine(root, "src")) && Directory.Exists(Path.Combine(root, "tests")), $"Invalid source root: {root}");
        var folder = Path.Combine(root, "src", "Mcg.AgentOrchestrator.App", "Orchestration");
        Assert.True(Directory.Exists(folder), $"Missing orchestration folder: {folder}");
        var paths = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        AssertSourceFiles(paths.Select(Path.GetFileName).Select(name => name!));
        return paths.Select(path => (Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllText(path))).ToArray();
    }

    private static void AssertSourceFiles(IEnumerable<string> names)
    {
        var files = names.ToHashSet(StringComparer.Ordinal);
        Assert.True(files.Count > 0, "Orchestration source scan found zero .cs files.");
        foreach (var required in new[] { "ConductorDriver.cs", "ConductorBatchLoop.cs", "ConductorDriver.LandingCompletion.cs" })
            Assert.True(files.Contains(required), $"Orchestration source scan omitted {required}.");
    }

    private static bool ReturnsOutcome(string signature) => Regex.IsMatch(signature, @"\bConductorAdvanceOutcome(?:\s*\.\s*(?:Held|Escalated))?\??\s*$");

    private static bool HasEscalationDecision(Source file, int open)
    {
        const int decisionPosition = 6;
        var arguments = SyntaxFactory.ParseArgumentList(file.Text[open..(file.Pairs[open] + 1)]).Arguments;
        var argument = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "decision");
        if (argument is null && arguments.Count > decisionPosition && arguments[decisionPosition].NameColon is null)
            argument = arguments[decisionPosition];

        var expression = argument?.Expression;
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case PostfixUnaryExpressionSyntax suppression when suppression.Kind() == SyntaxKind.SuppressNullableWarningExpression:
                    expression = suppression.Operand;
                    break;
                default:
                    return expression is { IsMissing: false } &&
                        expression.Kind() is not (SyntaxKind.NullLiteralExpression or SyntaxKind.DefaultLiteralExpression or SyntaxKind.DefaultExpression);
            }
        }
    }

    private static bool IsDecided(Source file, Member member, int start, int markerStart, int end, HashSet<string> attaching)
    {
        if (DecisionMarker.IsMatch(file.Code[markerStart..end])) return true;
        // A decision-attaching wrapper consumes this expression directly.
        foreach (var pair in file.Pairs.Where(pair => file.Code[pair.Key] == '(' && pair.Key < start && pair.Value >= end))
        {
            var name = Regex.Match(file.Code[..pair.Key], @"(?<name>\w+)\s*$").Groups["name"].Value;
            if (attaching.Contains(name)) return true;
            var consumedEnd = ExpressionEnd(file.Code, file.Pairs, pair.Key);
            if (DecisionMarker.IsMatch(file.Code[(pair.Value + 1)..consumedEnd])) return true;
        }
        var statementStart = file.Code.LastIndexOf(';', start - 1, start - member.Start) + 1;
        statementStart = Math.Max(statementStart, member.Start);
        var assignment = Regex.Matches(file.Code[statementStart..start], @"\b(?<name>\w+)\s*=(?!=|>)").Cast<Match>()
            .LastOrDefault(match => !file.Pairs.Any(pair => pair.Key < statementStart + match.Index && pair.Value > statementStart + match.Index && pair.Value < start));
        if (assignment is null) return false;
        var variable = assignment.Groups["name"].Value;
        var statementEnd = file.Code.IndexOf(';', end, member.End - end);
        if (statementEnd < 0) return false;
        var cursor = statementEnd + 1;
        foreach (var statement in file.Code[cursor..member.End].Split(';'))
        {
            if (Regex.IsMatch(statement, $@"\b{Regex.Escape(variable)}\b"))
            {
                foreach (Match with in Regex.Matches(statement, @"\bwith\s*\{"))
                {
                    var receiverEnd = cursor + with.Index;
                    var receiverStart = ReceiverStart(file, receiverEnd);
                    var initializer = file.Code.IndexOf('{', receiverEnd);
                    if (Regex.IsMatch(file.Code[receiverStart..receiverEnd], $@"\b{Regex.Escape(variable)}\b") &&
                        DecisionMarker.IsMatch(file.Code[initializer..(file.Pairs[initializer] + 1)])) return true;
                }
                foreach (var helper in attaching)
                    foreach (Match call in Regex.Matches(statement, $@"\b{Regex.Escape(helper)}\s*\("))
                    {
                        var open = cursor + call.Index + call.Length - 1;
                        if (Regex.IsMatch(file.Code[open..(file.Pairs[open] + 1)], $@"\b{Regex.Escape(variable)}\b")) return true;
                    }
                // Reassignment ends the result's lifetime; a later unrelated decision is not evidence.
                if (Regex.IsMatch(statement, $@"\b{Regex.Escape(variable)}\s*=(?!=|>)")) break;
            }
            cursor += statement.Length + 1;
        }
        return false;
    }

    private static int ReceiverStart(Source file, int end)
    {
        var cursor = end - 1;
        while (cursor >= 0 && char.IsWhiteSpace(file.Code[cursor])) cursor--;
        while (cursor >= 0)
        {
            if (file.Code[cursor] is ')' or ']')
            {
                cursor = file.Pairs.Single(pair => pair.Value == cursor).Key - 1;
                continue;
            }
            if (char.IsLetterOrDigit(file.Code[cursor]) || file.Code[cursor] is '_' or '.') { cursor--; continue; }
            break;
        }
        return cursor + 1;
    }

    private static int ExpressionEnd(string code, Dictionary<int, int> pairs, int open)
    {
        var end = pairs[open] + 1;
        var next = SkipWhitespace(code, end);
        if (next + 4 <= code.Length && code.AsSpan(next, 4).SequenceEqual("with")) next = SkipWhitespace(code, next + 4);
        return next < code.Length && code[next] == '{' ? pairs[next] + 1 : end;
    }

    private static Source Parse(string name, string text)
    {
        var code = MaskNonCode(text);
        var pairs = new Dictionary<int, int>();
        var stack = new Stack<int>();
        for (var i = 0; i < code.Length; i++)
        {
            if (code[i] is '(' or '{' or '[') stack.Push(i);
            if (code[i] is not (')' or '}' or ']')) continue;
            if (stack.Count == 0) throw new XunitException($"Unbalanced source in {name} at offset {i}.");
            var open = stack.Pop();
            if ((code[open], code[i]) is not (('(', ')') or ('{', '}') or ('[', ']')))
                throw new XunitException($"Mismatched source delimiters in {name} at offset {i}.");
            pairs.Add(open, i);
        }
        if (stack.Count > 0) throw new XunitException($"Unbalanced source in {name}.");
        var members = new List<Member>();
        foreach (Match match in MemberDeclaration.Matches(code))
        {
            // A qualified construction at the start of a line can match the
            // declaration regex, but a method's return type cannot end in a dot.
            if (match.Groups["signature"].Value.TrimEnd().EndsWith(".", StringComparison.Ordinal)) continue;
            var open = match.Groups["open"].Index;
            var bodyStart = SkipWhitespace(code, pairs[open] + 1);
            int end;
            if (bodyStart < code.Length && code[bodyStart] == '{') end = pairs[bodyStart] + 1;
            else if (bodyStart + 2 <= code.Length && code.AsSpan(bodyStart, 2).SequenceEqual("=>"))
            {
                end = bodyStart + 2;
                while (end < code.Length && code[end] != ';')
                {
                    if (pairs.TryGetValue(end, out var close)) end = close;
                    end++;
                }
                end++;
            }
            else continue;
            members.Add(new(match.Groups["name"].Value, match.Groups["signature"].Value, open, bodyStart, end, code[bodyStart..end]));
        }
        return new(name, text, code, pairs, members, CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot());
    }

    private static int SkipWhitespace(string text, int start)
    {
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        return start;
    }

    private static string MaskNonCode(string text)
    {
        var masked = text.ToCharArray();
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i = text.IndexOf('\n', i);
                if (i < 0) i = text.Length;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) throw new XunitException("Unterminated source comment.");
                i = close + 2;
            }
            else if (text[i] is '"' or '\'') i = LiteralEnd(text, i);
            else { i++; continue; }
            for (var j = start; j < i; j++) if (masked[j] is not ('\r' or '\n')) masked[j] = ' ';
        }
        return new string(masked);
    }

    private static int LiteralEnd(string text, int start)
    {
        var quote = text[start];
        var quotes = 1;
        while (quote == '"' && start + quotes < text.Length && text[start + quotes] == '"') quotes++;
        // A verbatim string can start with doubled quotes; it is not a raw literal.
        var prefix = start;
        while (prefix > 0 && text[prefix - 1] is '@' or '$') prefix--;
        var verbatim = text[prefix..start].Contains('@');
        var interpolated = text[prefix..start].Contains('$');
        if (quotes >= 3 && !verbatim)
        {
            var close = text.IndexOf(new string('"', quotes), start + quotes, StringComparison.Ordinal);
            if (close < 0) throw new XunitException("Unterminated raw source string.");
            return close + quotes;
        }
        for (var i = start + 1; i < text.Length; i++)
        {
            if (!verbatim && text[i] == '\\') { i++; continue; }
            if (interpolated && text[i] == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{') { i++; continue; }
                var depth = 1;
                while (++i < text.Length && depth > 0)
                {
                    if (text[i] is '"' or '\'') { i = LiteralEnd(text, i) - 1; continue; }
                    if (text[i] == '{') depth++;
                    if (text[i] == '}') depth--;
                }
                i--;
                continue;
            }
            if (text[i] != quote) continue;
            if (verbatim && i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
            return i + 1;
        }
        throw new XunitException("Unterminated source literal.");
    }

    private sealed record Source(string Name, string Text, string Code, Dictionary<int, int> Pairs, List<Member> Members,
        CompilationUnitSyntax Syntax);
    private sealed record Member(string Name, string Signature, int ParameterOpen, int Start, int End, string Body);

    private sealed record HelperGroup(HashSet<IMethodSymbol> Methods)
    {
        public bool Decided { get; set; }
    }
}
