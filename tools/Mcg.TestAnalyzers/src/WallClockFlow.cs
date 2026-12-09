using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Mcg.TestAnalyzers;

internal sealed class WallClockFlow(WallClockSymbols symbols, CancellationToken cancellationToken)
{
    private const string TimingAssertion = "assertion uses a timing-derived value";
    private const string TimingThrow = "throw is controlled by a timing-derived condition";
    private const string FixedWait = "fixed wait can reach an assertion";
    private const string BooleanWait = "timed boolean wait requires Assert.True with an event-naming failure message";

    internal Dictionary<SyntaxNode, string> Findings { get; } = new();

    internal void Analyze(ControlFlowGraph graph) => Analyze(graph, new WallClockFlowState());

    private ClockValue Analyze(ControlFlowGraph graph, WallClockFlowState entry)
    {
        var continuations = new Dictionary<(int, Route?), Route>();
        Route Intern(int block, Route? next = null)
        {
            var key = (block, next);
            if (!continuations.TryGetValue(key, out var route))
                continuations[key] = route = new Route(block, next);
            return route;
        }

        // Include the continuation when entering a finally. A return through a finally
        // must never acquire the continuation of a different path through that finally.
        Route? Follow(ControlFlowBranch branch, Route? continuation)
        {
            if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
                return continuation;

            Route? target = branch.Destination is { } destination
                ? Intern(destination.Ordinal, continuation)
                : null;
            for (var index = branch.FinallyRegions.Length - 1; index >= 0; index--)
                target = Intern(branch.FinallyRegions[index].FirstBlockOrdinal, target ?? Intern(-1));
            return target;
        }

        var queue = new Queue<Route>();
        var states = new Dictionary<Route, WallClockFlowState>();
        void Enqueue(Route route, WallClockFlowState state)
        {
            if (states.TryGetValue(route, out var previous))
            {
                if (previous.Merge(state))
                    queue.Enqueue(route);
            }
            else
            {
                states.Add(route, state.Clone());
                queue.Enqueue(route);
            }
        }

        Enqueue(Intern(0), entry);
        var handlers = HandlerEntries(graph.Root).ToArray();
        foreach (var handler in handlers)
            Enqueue(Intern(handler.FirstBlockOrdinal), entry);

        while (queue.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var route = queue.Dequeue();
            if (route.Block < 0)
                continue;

            var block = graph.Blocks[route.Block];
            var state = states[route].Clone();
            Transfer(graph, block, state, report: false);
            foreach (var branch in Successors(block))
            {
                if (Follow(branch, route.Next) is { } destination)
                    Enqueue(destination, state);
            }

            // Roslyn represents exceptional entry to handlers through regions, not
            // regular successor edges. Explicit throws in protected regions can reach them.
            if (Successors(block).Any(branch =>
                    branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow))
            {
                foreach (var handler in handlers.Where(handler => Protects(handler, block.Ordinal)))
                    Enqueue(Intern(handler.FirstBlockOrdinal), state);
            }
        }

        var returns = ClockValue.None;
        var timingConditions = new HashSet<SyntaxNode>();
        var throws = new List<(SyntaxNode Syntax, WallClockFlowState State)>();
        foreach (var pair in states)
        {
            var route = pair.Key;
            var state = pair.Value.Clone();
            if (route.Block < 0)
            {
                ReportPending(state);
                continue;
            }

            var block = graph.Blocks[route.Block];
            var value = Transfer(graph, block, state, report: true);
            if (block.BranchValue is { } branchValue)
            {
                if (block.ConditionKind != ControlFlowConditionKind.None && IsDuration(value))
                    MarkTimingConditions(branchValue.Syntax, timingConditions);
                if (Successors(block).Any(branch => branch.Semantics == ControlFlowBranchSemantics.Return))
                    returns |= value.Clock;
                if (Successors(block).Any(branch => branch.Semantics == ControlFlowBranchSemantics.Throw) &&
                    branchValue.Syntax.AncestorsAndSelf().FirstOrDefault(node =>
                        node is ThrowStatementSyntax or ThrowExpressionSyntax) is { } syntax)
                    throws.Add((syntax, state));
            }

            if (block.Kind == BasicBlockKind.Exit ||
                (Successors(block).Any(branch => Follow(branch, route.Next) is null &&
                    branch.Semantics != ControlFlowBranchSemantics.StructuredExceptionHandling) &&
                 !handlers.Any(handler => Protects(handler, block.Ordinal))))
                ReportPending(state);
        }

        foreach (var (syntax, state) in throws)
        {
            if (syntax.Ancestors().Any(timingConditions.Contains))
            {
                Findings[syntax] = TimingThrow;
                ReportFixedWaits(state);
            }
        }

        // Roslyn lowers a bare throw to a Rethrow edge with no branch value or syntax.
        // Recover its location from the timing conditions in this body.
        foreach (var condition in timingConditions)
        {
            foreach (var statement in condition.DescendantNodes(node =>
                         node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                     .OfType<ThrowStatementSyntax>())
            {
                if (statement.Expression is null &&
                    graph.OriginalOperation.SemanticModel?.AnalyzeControlFlow(statement) is { Succeeded: true, StartPointIsReachable: true })
                    Findings[statement] = TimingThrow;
            }
        }

        foreach (var localFunction in graph.LocalFunctions)
            Analyze(graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken), new WallClockFlowState());

        return returns;
    }

    private Provenance Transfer(ControlFlowGraph graph, BasicBlock block, WallClockFlowState state, bool report)
    {
        foreach (var operation in block.Operations)
            Evaluate(graph, operation, state, report);
        return block.BranchValue is { } branch ? Evaluate(graph, branch, state, report) : Provenance.Empty;
    }

    private Provenance Evaluate(ControlFlowGraph graph, IOperation operation, WallClockFlowState state, bool report)
    {
        Provenance Read(IOperation value) => Evaluate(graph, value, state, report);
        Provenance CompleteTask(Provenance task)
        {
            state.FixedWaits = state.FixedWaits.Union(task.Delays);
            return task.AwaitedResult();
        }

        switch (operation)
        {
            case ILocalReferenceOperation local:
                return state.Get(local.Local);
            case IParameterReferenceOperation parameter:
                return state.Get(parameter.Parameter);
            case IFlowCaptureReferenceOperation capture:
                return state.Get(capture.Id);
            case IFlowCaptureOperation capture:
                state.Set(capture.Id, Read(capture.Value));
                return Provenance.Empty;
            case ISimpleAssignmentOperation assignment:
                var assigned = Read(assignment.Value);
                Assign(assignment.Target, assigned, state);
                return assigned;
            case ICompoundAssignmentOperation assignment:
                var compound = Arithmetic(assignment.OperatorKind, Read(assignment.Target), Read(assignment.Value));
                Assign(assignment.Target, compound, state);
                return compound;
            case IIncrementOrDecrementOperation increment:
                var incremented = new Provenance(Read(increment.Target).Clock);
                Assign(increment.Target, incremented, state);
                return incremented;
            case IInvocationOperation call:
                return Invoke(graph, call, state, report);
            case IPropertyReferenceOperation property:
                var receiver = property.Instance is null ? Provenance.Empty : Read(property.Instance);
                if (symbols.IsTaskResult(property.Property))
                    return CompleteTask(receiver);
                var indexClock = property.Arguments.Aggregate(ClockValue.None, (clock, argument) => clock | Read(argument.Value).Clock);
                return new Provenance(symbols.PropertyOrigin(property.Property) | receiver.Clock | indexClock);
            case IFieldReferenceOperation field:
                if (field.Instance is not null)
                    Read(field.Instance);
                return Provenance.Empty;
            case IAwaitOperation awaitOperation:
                return CompleteTask(Read(awaitOperation.Operation));
            case IConversionOperation conversion:
                var converted = Read(conversion.Operand);
                return conversion.OperatorMethod is null ? converted : new Provenance(converted.Clock);
            case IParenthesizedOperation parentheses:
                return Read(parentheses.Operand);
            case IBinaryOperation binary:
                return Arithmetic(binary.OperatorKind, Read(binary.LeftOperand), Read(binary.RightOperand));
            case IDelegateCreationOperation creation:
                return Read(creation.Target);
            case IFlowAnonymousFunctionOperation lambda:
                return report
                    ? new Provenance(Analyze(graph.GetAnonymousFunctionControlFlowGraph(lambda, cancellationToken), state.ForNestedBody()))
                    : Provenance.Empty;
            case IObjectCreationOperation creation:
                foreach (var child in creation.ChildOperations)
                    Read(child);
                return Provenance.Empty;
            default:
                var clock = ClockValue.None;
                foreach (var child in operation.ChildOperations)
                    clock |= Read(child).Clock;
                return new Provenance(clock);
        }
    }

    private Provenance Invoke(ControlFlowGraph graph, IInvocationOperation call, WallClockFlowState state, bool report)
    {
        var receiver = call.Instance is null ? Provenance.Empty : Evaluate(graph, call.Instance, state, report);
        var arguments = call.Arguments.Select(argument => Evaluate(graph, argument.Value, state, report)).ToArray();
        if (symbols.IsAssertion(call))
        {
            if (report)
                ReportFixedWaits(state);
            for (var index = 0; index < call.Arguments.Length; index++)
            {
                if (WallClockSymbols.IsMessage(call.Arguments[index].Parameter))
                    continue;

                var value = arguments[index];
                if (report && IsDuration(value))
                    Findings[call.Syntax] = TimingAssertion;

                if (call.TargetMethod.Name == "True" && call.Arguments.Any(argument =>
                        WallClockSymbols.IsMessage(argument.Parameter) && WallClockSymbols.NamesEvent(argument)))
                    state.PendingBooleanWaits = state.PendingBooleanWaits.Except(value.BooleanWaits);
                else if (report)
                    foreach (var wait in value.BooleanWaits)
                        Findings[wait] = BooleanWait;
            }
        }

        if (symbols.IsFixedSleep(call))
            state.FixedWaits = state.FixedWaits.Add(call.Syntax);
        if (symbols.IsTaskWait(call.TargetMethod) || WallClockSymbols.IsTaskGetResult(call.TargetMethod))
            state.FixedWaits = state.FixedWaits.Union(receiver.Delays);
        if (symbols.IsTimedBooleanWait(call))
        {
            if (report && state.PendingBooleanWaits.Contains(call.Syntax))
                Findings[call.Syntax] = BooleanWait;
            state.PendingBooleanWaits = state.PendingBooleanWaits.Add(call.Syntax);
            return call.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean
                ? Provenance.BooleanWait(call.Syntax)
                : Provenance.BooleanWaitTask(call.Syntax);
        }

        if (symbols.IsFixedDelay(call))
            return Provenance.Delay(call.Syntax);
        if (symbols.CarriesTaskProvenance(call.TargetMethod))
            return receiver;
        if (symbols.IsClockDifference(call.TargetMethod))
            return Arithmetic(BinaryOperatorKind.Subtract, receiver, arguments[0]);

        foreach (var argument in call.Arguments)
        {
            if (argument.Parameter?.RefKind is RefKind.Out or RefKind.Ref)
                Assign(argument.Value, Provenance.Empty, state);
        }

        return new Provenance(symbols.CallOrigin(call.TargetMethod));
    }

    private static void Assign(IOperation target, Provenance value, WallClockFlowState state)
    {
        switch (target)
        {
            case ILocalReferenceOperation local:
                state.Set(local.Local, value);
                break;
            case IParameterReferenceOperation parameter:
                state.Set(parameter.Parameter, value);
                break;
            case IFlowCaptureReferenceOperation capture:
                state.Set(capture.Id, value);
                break;
        }
    }

    private static Provenance Arithmetic(BinaryOperatorKind kind, Provenance left, Provenance right)
    {
        var clock = left.Clock | right.Clock;
        if (kind == BinaryOperatorKind.Subtract && (clock & ClockValue.Instant) != 0)
            clock = ClockValue.Duration;
        return new Provenance(clock);
    }

    private static bool IsDuration(Provenance value) => (value.Clock & ClockValue.Duration) != 0;

    private static IEnumerable<ControlFlowBranch> Successors(BasicBlock block)
    {
        var constant = block.BranchValue?.ConstantValue;
        var conditional = constant is { HasValue: true, Value: bool value }
            ? value == (block.ConditionKind == ControlFlowConditionKind.WhenTrue)
            : (bool?)null;

        if (block.ConditionalSuccessor is { } alternate && conditional != false)
            yield return alternate;
        if (block.FallThroughSuccessor is { } onward && (block.ConditionalSuccessor is null || conditional != true))
            yield return onward;
    }

    private static IEnumerable<ControlFlowRegion> HandlerEntries(ControlFlowRegion region)
    {
        foreach (var nested in region.NestedRegions)
        {
            if (nested.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler &&
                nested.EnclosingRegion?.Kind == ControlFlowRegionKind.TryAndCatch)
                yield return nested;
            foreach (var child in HandlerEntries(nested))
                yield return child;
        }
    }

    private static bool Protects(ControlFlowRegion handler, int block) =>
        handler.EnclosingRegion!.NestedRegions.Any(region =>
            region.Kind == ControlFlowRegionKind.Try &&
            block >= region.FirstBlockOrdinal && block <= region.LastBlockOrdinal);

    private static void MarkTimingConditions(SyntaxNode branch, HashSet<SyntaxNode> conditions)
    {
        foreach (var current in branch.AncestorsAndSelf())
        {
            var condition = current switch
            {
                IfStatementSyntax statement => statement.Condition,
                ConditionalExpressionSyntax expression => expression.Condition,
                _ => null
            };
            if (condition is not null && condition.Span.Contains(branch.Span))
                conditions.Add(current);
        }
    }

    private void ReportPending(WallClockFlowState state)
    {
        foreach (var wait in state.PendingBooleanWaits)
            Findings[wait] = BooleanWait;
    }

    private void ReportFixedWaits(WallClockFlowState state)
    {
        foreach (var wait in state.FixedWaits)
            Findings[wait] = FixedWait;
    }

    private sealed class Route(int block, Route? next)
    {
        internal int Block { get; } = block;
        internal Route? Next { get; } = next;
    }
}
