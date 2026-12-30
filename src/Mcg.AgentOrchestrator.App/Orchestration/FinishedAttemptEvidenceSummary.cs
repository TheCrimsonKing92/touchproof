using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FinishedAttemptEvidenceSummary
{
    internal const string ArtifactSuffix = ".finished-attempt-evidence-summary.json";
    internal const string FailureReason = "finished-attempt-evidence-summary-failed";
    private const int SchemaVersion = 1;

    private sealed record Summary(
        [property: JsonRequired] int SchemaVersion,
        [property: JsonRequired] string AttemptId,
        [property: JsonRequired] LanePlan LanePlan,
        [property: JsonRequired] Dictionary<string, long> CoveredFiles,
        [property: JsonRequired] Dictionary<string, TrxEvidence> Trx);

    private sealed record LanePlan(
        [property: JsonRequired] string State,
        [property: JsonRequired] string? Error,
        [property: JsonRequired] JsonElement? Scheduled,
        [property: JsonRequired] JsonElement? Skipped,
        [property: JsonRequired] JsonElement? SelectedExecution)
    {
        internal bool IsValid => State switch
        {
            "present" => Error is null && Scheduled?.ValueKind == JsonValueKind.Array &&
                Skipped?.ValueKind == JsonValueKind.Array &&
                SelectedExecution is null or { ValueKind: JsonValueKind.Object },
            "absent" => Error is null && Scheduled is null && Skipped is null && SelectedExecution is null,
            "malformed" => !string.IsNullOrWhiteSpace(Error) &&
                Scheduled is null && Skipped is null && SelectedExecution is null,
            _ => false
        };
    }

    private sealed record TrxEvidence(
        [property: JsonRequired] Dictionary<string, string> Counters,
        [property: JsonRequired] Failure[] Failures,
        [property: JsonRequired] Dictionary<string, double> ExecutedSecondsByClass,
        [property: JsonRequired] double UnattributedSeconds,
        [property: JsonRequired] bool DurationsComplete,
        string?[]? FatalTestIdentities = null,
        string[]? SkippedOnlyClasses = null);

    private sealed record Failure(
        [property: JsonRequired] string? Name,
        [property: JsonRequired] string? FailureMessage,
        [property: JsonRequired] string? TopStackFrame);

    internal readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc)
    {
        internal bool Matches(string directory, string path)
        {
            try { return this == MeasureFile(directory, path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    // The caller holds the attempt writer lease through publication and reclamation.
    internal static IReadOnlyDictionary<string, FileStamp>? TryEnsure(
        string directory, string attemptId, IEnumerable<string> reclaimablePaths,
        out string? failureExceptionType)
    {
        var summaryPath = Path.Combine(directory, attemptId + ArtifactSuffix);
        string? temporaryPath = null;
        try
        {
            var sources = reclaimablePaths.Order(StringComparer.Ordinal).ToDictionary(
                path => path, path => MeasureFile(directory, path), StringComparer.OrdinalIgnoreCase);
            var coveredFiles = sources.ToDictionary(item => RelativePath(directory, item.Key), item => item.Value.Length);
            var lanePlan = ReadLanePlan(directory, attemptId);
            var currentTrx = sources.Where(item => IsTrx(item.Key)).ToDictionary(
                item => RelativePath(directory, item.Key), item => ReadTrx(item.Key, item.Value));

            var previous = ReadSummary(directory, summaryPath, attemptId, out _);
            if (!CoversCurrentSources(previous))
            {
                if (previous is null && currentTrx.Count == 0)
                    throw new InvalidDataException("No full TRX is available to build the finished-attempt summary.");

                // A prior reduction may already have removed some originals. Preserve their evidence on refresh.
                var mergedFiles = previous is null ? new Dictionary<string, long>() : new(previous.CoveredFiles);
                var mergedTrx = previous is null ? new Dictionary<string, TrxEvidence>() : new(previous.Trx);
                foreach (var item in coveredFiles) mergedFiles[item.Key] = item.Value;
                foreach (var item in currentTrx) mergedTrx[item.Key] = item.Value;

                temporaryPath = summaryPath + $".{Guid.NewGuid():N}.tmp";
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, new Summary(SchemaVersion, attemptId, lanePlan, mergedFiles, mergedTrx),
                        AcceptanceGateLanePlan.JsonOptions);
                    output.Flush(flushToDisk: true);
                }

                var winner = ReadSummary(directory, summaryPath, attemptId, out var destinationExisted);
                if (!CoversCurrentSources(winner))
                {
                    try
                    {
                        File.Move(temporaryPath, summaryPath, overwrite: destinationExisted);
                    }
                    catch (IOException) when (CoversCurrentSources(ReadSummary(directory, summaryPath, attemptId, out _)))
                    {
                        // A concurrent create counts only when its evidence covers the current inventory.
                    }
                }

                if (!CoversCurrentSources(ReadSummary(directory, summaryPath, attemptId, out _)))
                    throw new InvalidDataException("The published finished-attempt summary does not cover its sources.");
            }

            if (!sources.All(item => item.Value.Matches(directory, item.Key)))
                throw new IOException("Attempt artifacts changed while preparing their finished-attempt summary.");

            failureExceptionType = null;
            return sources;

            bool CoversCurrentSources(Summary? summary) =>
                summary is not null &&
                SameJson(summary.LanePlan, lanePlan) &&
                coveredFiles.All(item => summary.CoveredFiles.TryGetValue(item.Key, out var length) && length == item.Value) &&
                currentTrx.All(item => summary.Trx.TryGetValue(item.Key, out var evidence) && SameJson(evidence, item.Value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or XmlException or JsonException)
        {
            failureExceptionType = ex.GetType().Name;
            return null;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static bool IsTrx(string path) => path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase);

    internal static FinishedAttemptSummaryReader.AttemptView? ReadValidatedView(string directory, string attemptId)
    {
        var summary = ReadSummary(directory, Path.Combine(directory, attemptId + ArtifactSuffix), attemptId, out _);
        if (summary is null)
            return null;

        var entries = summary.Trx.ToDictionary(item => item.Key.Replace('\\', '/'), item =>
            new FinishedAttemptSummaryReader.TrxEntry(
                new ReadOnlyDictionary<string, string>(item.Value.Counters),
                Array.AsReadOnly(item.Value.Failures.Select(failure => new FinishedAttemptSummaryReader.FailingTest(
                    failure.Name, failure.FailureMessage, failure.TopStackFrame)).ToArray()),
                new ReadOnlyDictionary<string, double>(item.Value.ExecutedSecondsByClass),
                item.Value.UnattributedSeconds, item.Value.DurationsComplete,
                item.Value.FatalTestIdentities is { } identities ? Array.AsReadOnly(identities) : null,
                item.Value.SkippedOnlyClasses is { } skipped ? Array.AsReadOnly(skipped) : null), StringComparer.OrdinalIgnoreCase);
        return new(attemptId,
            new ReadOnlyDictionary<string, FinishedAttemptSummaryReader.TrxEntry>(entries));
    }

    private static Summary? ReadSummary(string directory, string path, string attemptId, out bool exists)
    {
        exists = false;
        try
        {
            MeasureFile(directory, path);
            using var stream = File.OpenRead(path);
            exists = true;
            var summary = JsonSerializer.Deserialize<Summary>(stream, AcceptanceGateLanePlan.JsonOptions);
            return summary is { SchemaVersion: SchemaVersion, LanePlan.IsValid: true } &&
                string.Equals(summary.AttemptId, attemptId, StringComparison.OrdinalIgnoreCase) &&
                summary.Trx is { Count: > 0 } && summary.CoveredFiles is not null &&
                summary.CoveredFiles.All(item =>
                    item.Value >= 0 && StorageRetentionMaintenance.IsContainedRelativePath(item.Key) &&
                    (!IsTrx(item.Key) || summary.Trx.ContainsKey(item.Key))) &&
                summary.Trx.All(item => IsTrx(item.Key) && summary.CoveredFiles.ContainsKey(item.Key) &&
                    item.Value is { Counters: { Count: > 0 }, Failures: not null, ExecutedSecondsByClass: not null } &&
                    item.Value.Failures.All(failure => failure is not null) &&
                    item.Value.SkippedOnlyClasses?.All(name => name is not null) != false)
                ? summary
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or JsonException)
        {
            return null;
        }
    }

    private static LanePlan ReadLanePlan(string directory, string attemptId)
    {
        var path = Path.Combine(directory, attemptId + AcceptanceGateLanePlan.ArtifactSuffix);
        try
        {
            MeasureFile(directory, path);
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var plan = root.Deserialize<AcceptanceGateLanePlan>(AcceptanceGateLanePlan.JsonOptions);
            if (plan is not { SchemaVersion: AcceptanceGateLanePlan.CurrentSchemaVersion, Scheduled: not null, Skipped: not null } ||
                !string.Equals(attemptId, plan.AttemptId, StringComparison.OrdinalIgnoreCase))
                throw new JsonException("The lane plan has missing fields, an unsupported schema, or a mismatched attempt id.");

            return new LanePlan("present", null, root.GetProperty("scheduled").Clone(), root.GetProperty("skipped").Clone(),
                root.TryGetProperty("selectedExecution", out var selected) && selected.ValueKind != JsonValueKind.Null
                    ? selected.Clone() : null);
        }
        catch (FileNotFoundException)
        {
            return new LanePlan("absent", null, null, null, null);
        }
        catch (JsonException ex)
        {
            return new LanePlan("malformed", ex.Message, null, null, null);
        }
    }

    private static TrxEvidence ReadTrx(string path, FileStamp stamp)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != stamp.Length)
            throw new IOException("TRX length changed while preparing the attempt summary.");

        var document = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        var counters = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Counters");
        if (document.Root?.Name.LocalName != "TestRun" || counters is null || !counters.HasAttributes)
            throw new InvalidDataException("The TRX is missing its test run or counters.");

        var failures = document.Descendants()
            .Where(element => element.Name.LocalName == "UnitTestResult" &&
                string.Equals(element.Attribute("outcome")?.Value, "Failed", StringComparison.OrdinalIgnoreCase))
            .Select(result =>
            {
                var error = result.Descendants().FirstOrDefault(element => element.Name.LocalName == "ErrorInfo");
                var message = error?.Descendants().FirstOrDefault(element => element.Name.LocalName == "Message")?.Value;
                var frame = error?.Descendants().FirstOrDefault(element => element.Name.LocalName == "StackTrace")?.Value
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                return new Failure(result.Attribute("testName")?.Value, message, frame);
            }).ToArray();
        var fatal = AcceptanceTrxFailureReader.Read(document, path).Failures
            .Where(failure => AcceptanceTrxOutcomeTaxonomy.IsFatal(failure.Outcome))
            .Select(failure => failure.TestName).ToArray();
        var (durations, complete) = ImpactReplayTrxDurations.ReadDocument(document, [], out var skippedOnlyClasses);
        var secondsByClass = durations.Where(result => result.ClassName is not null && result.Seconds is not null)
            .GroupBy(result => result.ClassName!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(result => result.Seconds!.Value), StringComparer.Ordinal);
        return new TrxEvidence(counters.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration)
                .ToDictionary(attribute => attribute.Name.ToString(), attribute => attribute.Value),
            failures, secondsByClass,
            durations.Where(result => result.ClassName is null).Sum(result => result.Seconds ?? 0), complete,
            fatal, skippedOnlyClasses);
    }

    private static bool SameJson<T>(T left, T right) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(left, AcceptanceGateLanePlan.JsonOptions),
        JsonSerializer.SerializeToElement(right, AcceptanceGateLanePlan.JsonOptions));

    private static FileStamp MeasureFile(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        if (!StorageRetentionMaintenance.IsContainedRelativePath(relative))
            throw new IOException("An attempt summary source is outside its goal directory.");

        // Do not read through links even if their names are inside the goal directory.
        var file = new FileInfo(path);
        for (FileSystemInfo? entry = file; entry is not null;
            entry = entry is FileInfo info ? info.Directory : ((DirectoryInfo)entry).Parent)
        {
            var attrs = File.GetAttributes(entry.FullName);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException("An attempt summary source is a reparse point or has a reparse-point ancestor.");
            if (entry.FullName.Equals(directory, StringComparison.OrdinalIgnoreCase))
                break;
        }
        return new FileStamp(file.Length, file.LastWriteTimeUtc);
    }

    private static string RelativePath(string directory, string path) =>
        Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
}
