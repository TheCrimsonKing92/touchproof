using Mcg.AgentOrchestrator.Core;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkerContextSemanticSource = Mcg.AgentOrchestrator.Infrastructure.WorkerProfileDispatcher.WorkerContextSemanticSource;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Contributes current delivery views and their preserved authoritative sources.</summary>
internal static class WorkerSpecificationArtifacts
{
    internal const string RetryFeedbackIdentity = "task/criterion-retry-feedback.json";
    internal const string HeaderResidualIdentity = "brief/header-residual.md";
    internal const string SpecificationWithRetryIdentity = "goal/current-specification.md";
    private const string ObjectiveIdentity = "goal/objective.md";
    private const string AcceptedRetryNoteHeading = "## Accepted retry note (item 1)";
    private const string PlanItemPrefixPattern = @"[ \t]*(?:(?:[-+*]|[0-9]+[.)])[ \t]+)?";
    private static readonly Regex PlanItemPrefix = new(@"\A" + PlanItemPrefixPattern,
        RegexOptions.CultureInvariant);
    private static readonly Regex StandaloneCriterionReferenceLine = new(
        @"\Asee (current specification, acceptance criterion [0-9]+)\n", RegexOptions.CultureInvariant);

    internal static string AcceptedRetryNoteReference(string identity) =>
        $"See accepted retry note, item 1, in {identity}.";

    internal static byte[] ProjectTaskText(TaskSpec task, RefinedSpec? spec, string text, string? acceptedRetryNoteIdentity)
    {
        if (task.RequiredRole != AgentRole.Developer)
            return Encoding.UTF8.GetBytes(text);

        if (spec is not null)
            text = CurrentSpecificationProjection.ReferenceCriteria(text, spec.AcceptanceCriteria);

        return Encoding.UTF8.GetBytes(ReferenceAcceptedRetryNote(text, task.AcceptedRetryFeedback, acceptedRetryNoteIdentity));
    }

    internal static byte[] ProjectVerificationPlan(byte[] planBytes, WorkerContextArtifact objective, byte[] retryFeedback)
    {
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        var objectiveLines = Regex.Split(Encoding.UTF8.GetString(objective.AuthoritativeBytes!), @"\r\n|\r|\n");
        for (var index = 0; index < objectiveLines.Length; index++)
        {
            var item = objectiveLines[index][PlanItemPrefix.Match(objectiveLines[index]).Length..].TrimEnd();
            if (item.Length > 0 && !item.StartsWith('#') && !item.StartsWith("See ", StringComparison.OrdinalIgnoreCase))
                references.TryAdd(item, $"See {objective.Identity.Value}, line {index + 1}.");
        }

        var feedbackItems = JsonSerializer.Deserialize<string[]>(retryFeedback)!;
        for (var index = 0; index < feedbackItems.Length; index++)
        {
            var item = NormalizeLineEndings(feedbackItems[index]);
            if (!string.IsNullOrWhiteSpace(item) && (!item.StartsWith('#') || item.Contains('\n')) &&
                !item.StartsWith("See accepted retry note, item 1, in ", StringComparison.Ordinal))
            {
                var reference = $"See {RetryFeedbackIdentity}, item {index + 1}.";
                references.TryAdd(item, reference);
                // ReferenceCriteria renders an exact criterion on a list line with sentence casing and punctuation.
                var listItem = StandaloneCriterionReferenceLine.Replace(item, "See $1.\n");
                references.TryAdd(listItem, reference);
            }
        }

        var plan = Encoding.UTF8.GetString(planBytes);
        var multilineItems = string.Join("|", references.Keys.Where(item => item.Contains('\n'))
            .OrderByDescending(item => item.Length)
            .Select(item => string.Join(@"(?:\r\n|\r|\n)", item.Split('\n').Select(Regex.Escape))));
        // Match whole feedback blocks before individual lines, without consuming the following line ending.
        var pattern = multilineItems.Length == 0
            ? @"[^\r\n]+"
            : $@"(?<![^\r\n]){PlanItemPrefixPattern}(?<block>{multilineItems})(?=[^\S\r\n]*(?:[\r\n]|\z))|[^\r\n]+";
        var projected = Regex.Replace(plan, pattern, match =>
        {
            var block = match.Groups["block"];
            if (block.Success)
                return match.Value[..(block.Index - match.Index)] + references[NormalizeLineEndings(block.Value)];

            var prefixLength = PlanItemPrefix.Match(match.Value).Length;
            var item = match.Value[prefixLength..].TrimEnd();
            return references.TryGetValue(item, out var reference)
                ? match.Value[..prefixLength] + reference + match.Value[(prefixLength + item.Length)..]
                : match.Value;
        });
        return projected == plan ? planBytes : Encoding.UTF8.GetBytes(projected);
    }

    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static string ReferenceAcceptedRetryNote(
        string text, AcceptedRetryFeedback? acceptedRetryNote, string? acceptedRetryNoteIdentity)
    {
        if (acceptedRetryNote is null)
            return text;

        var reference = acceptedRetryNoteIdentity is null
            ? $"See the accepted retry note in {RetryFeedbackIdentity}."
            : AcceptedRetryNoteReference(acceptedRetryNoteIdentity);
        return text.Replace(acceptedRetryNote.Message, reference, StringComparison.Ordinal);
    }

    internal static void AddHeaderResidual(
        TaskBriefSource source,
        RefinedSpec? spec,
        string? acceptedRetryNoteIdentity,
        AcceptedRetryFeedback? acceptedRetryNote,
        Action<byte[], AcceptedRetryFeedback?> addHeader)
    {
        var header = WorkerContextRenderer.CreateHeaderResidual(source, acceptedRetryNote);
        if (source.Role == AgentRole.Developer)
        {
            header = ReferenceAcceptedRetryNote(header, acceptedRetryNote, acceptedRetryNoteIdentity);
            if (spec is not null)
                header = CurrentSpecificationProjection.ReferenceCriteria(header, spec.AcceptanceCriteria);
        }

        var headerNote = acceptedRetryNoteIdentity == HeaderResidualIdentity ? acceptedRetryNote : null;
        if (!string.IsNullOrWhiteSpace(header) || headerNote is not null)
            addHeader(Encoding.UTF8.GetBytes(header), headerNote);
    }

    internal static bool AddObjective(
        Goal goal,
        AgentRole role,
        AcceptedRetryFeedback? acceptedRetryNote,
        string? acceptedRetryNoteIdentity,
        Action<WorkerContextSemanticSource, string, ContextArtifactKind, byte[], ContextDeliveryMode?> addSource)
    {
        var projectedObjective = role == AgentRole.Developer
            ? ReferenceAcceptedRetryNote(goal.Objective, acceptedRetryNote, acceptedRetryNoteIdentity)
            : CurrentSpecificationProjection.ProjectObjective(goal.Objective, goal.RefinedSpec);
        if (role == AgentRole.Developer && goal.RefinedSpec is { } spec)
            projectedObjective = CurrentSpecificationProjection.ReferenceCriteria(projectedObjective, spec.AcceptanceCriteria);
        var objectiveChanged = !projectedObjective.Equals(goal.Objective, StringComparison.Ordinal);
        addSource(WorkerContextSemanticSource.GoalObjective, ObjectiveIdentity, ContextArtifactKind.TaskObjective,
            Encoding.UTF8.GetBytes(goal.Objective), objectiveChanged ? ContextDeliveryMode.OnDemandFile : null);
        if (objectiveChanged)
            addSource(WorkerContextSemanticSource.GoalObjective, "goal/current-objective.md", ContextArtifactKind.TaskObjective,
                Encoding.UTF8.GetBytes(projectedObjective), null);
        return objectiveChanged;
    }

    internal static void AddSpecification(
        Goal goal,
        AgentRole role,
        bool objectiveChanged,
        IReadOnlyList<HumanInputRequest> humanInputRequests,
        AcceptedRetryFeedback? specificationRetryNote,
        Func<WorkerContextSemanticSource, string, ContextArtifactKind, byte[], ContextDeliveryMode?, string?, AcceptedRetryFeedback?, string?> addSource)
    {
        var projectionChanged = false;
        string? fullSourcePath = null;
        byte[]? historyBytes = null;
        if (goal.RefinedSpec is { } refinedSpec)
        {
            var sourceBytes = CurrentSpecificationProjection.SourceBytes(refinedSpec);
            var showFullSourcePath = role == AgentRole.Developer &&
                refinedSpec.ClarificationAnswerHistory.Count > 0;
            if (showFullSourcePath)
            {
                fullSourcePath = addSource(WorkerContextSemanticSource.RefinedSpec,
                    CriterionWaiverProjection.SpecificationHistoryArtifactIdentity, ContextArtifactKind.RegisteredContext,
                    CriterionWaiverProjection.SerializeSpecificationHistory(goal), ContextDeliveryMode.OnDemandFile, null, null)
                    ?? throw new InvalidOperationException("The on-demand specification history was not materialized.");
            }
            var projectedBytes = CurrentSpecificationProjection.Project(refinedSpec);
            if (role == AgentRole.Developer)
            {
                var contract = ReferenceObjectiveInContract(refinedSpec.BehavioralContract, goal.Objective);
                if (contract != refinedSpec.BehavioralContract)
                {
                    var projectedSpec = JsonNode.Parse(projectedBytes)!.AsObject();
                    projectedSpec[nameof(RefinedSpec.BehavioralContract)] = contract;
                    projectedBytes = JsonSerializer.SerializeToUtf8Bytes(projectedSpec);
                }
            }
            projectionChanged = showFullSourcePath || specificationRetryNote is not null ||
                !sourceBytes.AsSpan().SequenceEqual(projectedBytes);
            addSource(
                WorkerContextSemanticSource.RefinedSpec,
                CriterionWaiverProjection.RefinedSpecArtifactIdentity,
                ContextArtifactKind.AcceptanceCriteria,
                sourceBytes,
                projectionChanged ? ContextDeliveryMode.OnDemandFile : null,
                null, null);
            if (projectionChanged)
            {
                var identity = specificationRetryNote is null ? "goal/current-specification.json" : SpecificationWithRetryIdentity;
                addSource(WorkerContextSemanticSource.RefinedSpec, identity, ContextArtifactKind.AcceptanceCriteria,
                    projectedBytes, null, fullSourcePath, specificationRetryNote);
            }
            // Redact the waiver text before serialization so artifact references retain their exact spelling.
            if (CriterionWaiverProjection.ProjectForDelivery(goal, content =>
                HumanInputRetractionPolicy.Apply(content, humanInputRequests, refinedSpec.ClarificationAnswerHistory)) is { } waiverDelivery)
            {
                addSource(WorkerContextSemanticSource.RefinedSpec, CriterionWaiverProjection.ArtifactIdentity,
                    ContextArtifactKind.AcceptanceCriteria, waiverDelivery.Projection, null, null, null);
                historyBytes = waiverDelivery.RequiredHistory;
            }
        }
        // Actual stored versions and supersession relationships, never reconstructed history.
        if (fullSourcePath is null &&
            (historyBytes is not null || objectiveChanged || goal.BriefVersions.Count > 1 || goal.RefinedSpecVersions.Count > 1 || projectionChanged))
            addSource(WorkerContextSemanticSource.RefinedSpec, CriterionWaiverProjection.SpecificationHistoryArtifactIdentity,
                ContextArtifactKind.RegisteredContext, historyBytes ?? CriterionWaiverProjection.SerializeSpecificationHistory(goal),
                ContextDeliveryMode.OnDemandFile, null, null);
    }

    private static string? ReferenceObjectiveInContract(string? contract, string objective)
    {
        if (string.IsNullOrEmpty(contract) || string.IsNullOrWhiteSpace(objective))
            return contract;

        var normalizedObjective = NormalizeLineEndings(objective);
        var normalizedContract = NormalizeLineEndings(contract);
        var lines = normalizedObjective.Split('\n');
        if (normalizedContract.Contains(normalizedObjective, StringComparison.Ordinal))
        {
            var lineCount = normalizedObjective.EndsWith('\n') ? lines.Length - 1 : lines.Length;
            var location = lineCount == 1
                ? $"{ObjectiveIdentity}, line 1"
                : FormattableString.Invariant($"{ObjectiveIdentity}, lines 1-{lineCount}");
            if (normalizedContract == normalizedObjective)
                return $"See {location}.";

            // Preserve the shorter range reference for complete quotations embedded in prose.
            var pattern = string.Join(@"(?>\r\n|\r|\n)", lines.Select(Regex.Escape));
            contract = Regex.Replace(contract, pattern, match =>
            {
                var text = match.Value;
                var leadingBreaks = text.Length - text.TrimStart('\r', '\n').Length;
                var trailingStart = text.TrimEnd('\r', '\n').Length;
                return text[..leadingBreaks] + $"see {location}" + text[trailingStart..];
            }, RegexOptions.CultureInvariant);
        }

        // A contract can quote only part of the objective or use different list markers.
        var objectiveFactLines = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Length; index++)
        {
            var content = lines[index].Trim();
            var fact = content[PlanItemPrefix.Match(content).Length..];
            if (fact.Length > 0 && !fact.StartsWith('#'))
                objectiveFactLines.TryAdd(fact, index + 1);
        }

        return Regex.Replace(contract, @"[^\r\n]+", match =>
        {
            var trimmedStart = match.Value.TrimStart();
            var content = trimmedStart.TrimEnd();
            var markerLength = PlanItemPrefix.Match(content).Length;
            if (!objectiveFactLines.TryGetValue(content[markerLength..], out var lineNumber))
                return match.Value;

            var indentationLength = match.Length - trimmedStart.Length;
            var reference = FormattableString.Invariant($"See {ObjectiveIdentity}, line {lineNumber}.");
            return match.Value[..(indentationLength + markerLength)] + reference +
                match.Value[(indentationLength + content.Length)..];
        });
    }

    internal static string? AcceptedRetryNoteArtifactIdentity(TaskSpec task, RefinedSpec? spec)
    {
        if (task.RequiredRole != AgentRole.Developer || task.AcceptedRetryFeedback is not { } accepted)
            return null;

        // Keep verbatim criterion quotations in the section that owns the criteria.
        if (spec is not null &&
            (CurrentSpecificationProjection.ReferenceCriteria(accepted.Message, spec.AcceptanceCriteria) != accepted.Message ||
             spec.AcceptanceCriteria.Any(criterion => criterion.Contains(accepted.Message, StringComparison.Ordinal))))
            return SpecificationWithRetryIdentity;

        return accepted.Obligation is not null ||
            JsonSerializer.Serialize(accepted.Message)[1..^1] != accepted.Message
            ? HeaderResidualIdentity
            : null;
    }

    internal static string RenderAcceptedRetryNote(AcceptedRetryFeedback accepted, string body) =>
        AcceptedRetryNoteHeading + Environment.NewLine +
        (accepted.Obligation is { } obligation
            ? RenderVerbatimObligation(obligation, body)
            : body);

    internal static string AcceptedRetryNoteBody(string message, RefinedSpec? spec)
    {
        if (spec is null)
            return message;

        var prefix = string.Empty;
        var suffix = string.Empty;
        // Start with the longest criterion, then align shorter criteria at the same note.
        // A shared passage preserves literals when their text on either side is compatible.
        foreach (var criterion in spec.AcceptanceCriteria.OrderByDescending(criterion => criterion.Length))
        {
            var start = criterion.IndexOf(message, StringComparison.Ordinal);
            if (start < 0 || start != criterion.LastIndexOf(message, StringComparison.Ordinal))
                continue;

            var beforeNote = criterion[..start];
            var afterNote = criterion[(start + message.Length)..];
            if ((!prefix.EndsWith(beforeNote, StringComparison.Ordinal) &&
                 !beforeNote.EndsWith(prefix, StringComparison.Ordinal)) ||
                (!suffix.StartsWith(afterNote, StringComparison.Ordinal) &&
                 !afterNote.StartsWith(suffix, StringComparison.Ordinal)))
                continue;

            if (beforeNote.Length > prefix.Length)
                prefix = beforeNote;
            if (afterNote.Length > suffix.Length)
                suffix = afterNote;
        }

        return prefix.Length == 0 && suffix.Length == 0 ? message :
            $"Item 1 occupies {message.Length} UTF-16 code units starting at offset {prefix.Length} (zero-based) in the criterion passage below." +
            Environment.NewLine + prefix + message + suffix;
    }

    internal static string RenderVerbatimObligation(RetryCorrectionObligation obligation, string message) =>
        RetryCorrectionObligationBriefSection.Projection(obligation, string.Empty) + message;

    internal static byte[] AttachAcceptedRetryNote(string identity, byte[] bytes, AcceptedRetryFeedback accepted, RefinedSpec? spec)
    {
        var content = Encoding.UTF8.GetString(bytes);
        var note = RenderAcceptedRetryNote(accepted, AcceptedRetryNoteBody(accepted.Message, spec));
        var separator = Environment.NewLine + Environment.NewLine;
        if (identity == HeaderResidualIdentity)
            return Encoding.UTF8.GetBytes(content.Length == 0 ? note : note + separator + content);

        // The note passage owns the verbatim occurrence. Matching JSON strings still
        // decode to the complete criteria, including any text before or after the note.
        if (content.Contains(accepted.Message, StringComparison.Ordinal))
        {
            content = Regex.Replace(content, "\"(?:\\\\.|[^\"\\\\])*\"", token =>
                token.Value.Contains(accepted.Message, StringComparison.Ordinal)
                    ? "\"" + string.Concat(JsonSerializer.Deserialize<string>(token.Value)!
                        .Select(character => FormattableString.Invariant($@"\u{(int)character:x4}"))) + "\""
                    : token.Value);
        }
        return Encoding.UTF8.GetBytes(string.Join(Environment.NewLine,
            "## Current specification", string.Empty, "~~~json", content, "~~~", string.Empty, note));
    }

    internal static byte[] SerializeRetryFeedback(
        TaskSpec task, RefinedSpec? spec, string? acceptedRetryNoteIdentity)
    {
        if (acceptedRetryNoteIdentity is not null)
            return JsonSerializer.SerializeToUtf8Bytes(new[] { AcceptedRetryNoteReference(acceptedRetryNoteIdentity) });

        var retryFeedback = task.CriterionRetryFeedback;
        if (task.RequiredRole == AgentRole.Developer && task.AcceptedRetryFeedback is null &&
            retryFeedback.Count > 0 && spec is not null)
        {
            retryFeedback = retryFeedback.Select(item =>
                CurrentSpecificationProjection.ReferenceCriteria(item, spec.AcceptanceCriteria)).ToArray();
        }
        return JsonSerializer.SerializeToUtf8Bytes(retryFeedback);
    }

    internal static byte[] PrepareDeliveryBytes(
        byte[] bytes,
        IReadOnlyList<HumanInputRequest> requests,
        IReadOnlyList<HumanInputAnswerRecord> clarificationAnswerHistory,
        string? fullSpecificationSourcePath)
    {
        string content;
        try
        {
            content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return bytes;
        }

        var filtered = HumanInputRetractionPolicy.Apply(content, requests, clarificationAnswerHistory);
        if (!string.Equals(content, filtered, StringComparison.Ordinal))
            bytes = Encoding.UTF8.GetBytes(filtered);

        // Attach the generated path after filtering prose so the reference remains usable.
        return fullSpecificationSourcePath is null
            ? bytes
            : CurrentSpecificationProjection.ProjectDeveloperView(bytes, fullSpecificationSourcePath);
    }
}
