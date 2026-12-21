using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class AdjudicationEvidenceResolver(string? orchestratorDirectory = null)
{
    public bool TryResolve(
        string reference,
        Goal goal,
        AdjudicateOperatorIntentPayload payload,
        out EvidenceManifestEntry entry) =>
        TryResolve(reference, goal, payload, out entry, out _);

    public bool TryResolve(
        string reference,
        Goal goal,
        AdjudicateOperatorIntentPayload payload,
        out EvidenceManifestEntry entry,
        out string? rejectionDetail)
    {
        rejectionDetail = null;
        var colon = reference.IndexOf(':');
        var kind = colon > 0 ? reference[..colon].ToLowerInvariant() : string.Empty;
        var value = colon > 0 ? reference[(colon + 1)..] : string.Empty;
        try
        {
            switch (kind)
            {
                case "trx":
                case "operator-evidence":
                {
                    if (TryResolveFile(reference, kind, value, payload.WorkingDirectory,
                            allowLineSuffix: false, out entry)) return true;
                    break;
                }
                case "focused-evidence":
                {
                    var preReviewReceipts = goal.Tasks.SelectMany(task => task.PreReviewEvidenceHistory);
                    var testerReceipts = goal.Tasks.SelectMany(task => task.VerificationHistory)
                        .SelectMany(verification => verification.FindingEvidenceReceipts ?? []);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var preReviewReceipt = preReviewReceipts.FirstOrDefault(item =>
                            string.Equals(item.EvidencePointer, value, StringComparison.Ordinal) ||
                            string.Equals(item.CandidateSha, value, StringComparison.OrdinalIgnoreCase));
                        if (preReviewReceipt is not null)
                        {
                            entry = new EvidenceManifestEntry(reference,
                                Hash(JsonSerializer.SerializeToUtf8Bytes(preReviewReceipt)));
                            return true;
                        }

                        var testerReceipt = testerReceipts.FirstOrDefault(item =>
                            string.Equals(item.ReceiptId, value, StringComparison.Ordinal) ||
                            string.Equals(item.CandidateSha, value, StringComparison.OrdinalIgnoreCase));
                        if (testerReceipt is not null)
                        {
                            entry = new EvidenceManifestEntry(reference,
                                Hash(JsonSerializer.SerializeToUtf8Bytes(testerReceipt)));
                            return true;
                        }
                    }

                    rejectionDetail = FocusedEvidenceMissDetail(goal.Id, value,
                        preReviewReceipts.Select(item => item.EvidencePointer)
                            .Concat(testerReceipts.Select(item => item.ReceiptId)));
                    break;
                }
                case "acceptance-attempt":
                {
                    if (string.IsNullOrWhiteSpace(orchestratorDirectory) || string.IsNullOrWhiteSpace(value)) break;
                    var attempt = GoalTerminalReconciliationEvidenceResolver.ResolveForGoal(
                            Path.Combine(orchestratorDirectory, "acceptance-gate-attempts"), goal.Id)
                        .FirstOrDefault(item => string.Equals(item.AttemptId, value, StringComparison.Ordinal) &&
                            item.State is GoalTerminalReconciliationEvidenceState.Present or
                                GoalTerminalReconciliationEvidenceState.MissingByInProcessProtocol);
                    if (attempt is null) break;
                    entry = new EvidenceManifestEntry(reference, Hash(File.ReadAllBytes(attempt.AttemptMetadataPath)));
                    return true;
                }
                case "control-receipt":
                {
                    if (string.IsNullOrWhiteSpace(orchestratorDirectory)) break;
                    var snapshot = new OperatorControlReceiptStore(orchestratorDirectory).Read(value);
                    if (snapshot is not { } stored || !string.Equals(stored.Receipt.GoalId, goal.Id.Value, StringComparison.Ordinal)) break;
                    entry = new EvidenceManifestEntry(reference, Hash(stored.Bytes));
                    return true;
                }
                default:
                {
                    if (colon > 1 && kind.All(ch => char.IsLetterOrDigit(ch) || ch == '-')) break;
                    var separator = reference.IndexOf('=');
                    if (separator > 0 && separator < reference.Length - 1 &&
                        reference.IndexOf('=', separator + 1) < 0)
                        entry = new EvidenceManifestEntry(reference[..separator], reference[(separator + 1)..]);
                    else
                        entry = new EvidenceManifestEntry(reference, Hash(Encoding.UTF8.GetBytes(reference)));
                    return true;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (System.Xml.XmlException) { }
        entry = new EvidenceManifestEntry(reference, Hash(Encoding.UTF8.GetBytes(reference)));
        return false;
    }

    private static string FocusedEvidenceMissDetail(GoalId goalId, string value, IEnumerable<string?> knownIds)
    {
        const int knownIdLimit = 10;
        var keyKind = value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit) ? "candidate sha" : "receipt id";
        var ids = knownIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var known = ids.Length == 0 ? "none" : string.Join(", ", ids.Take(knownIdLimit));
        var omitted = ids.Length > knownIdLimit ? $"; omitted: {ids.Length - knownIdLimit}" : string.Empty;
        return $"no focused-evidence receipt for {keyKind} {value} on goal {goalId.Value}; known: {known}{omitted}";
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
