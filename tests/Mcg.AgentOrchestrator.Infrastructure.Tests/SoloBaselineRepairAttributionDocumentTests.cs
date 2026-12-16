[LiveTreeStructural]
public sealed class SoloBaselineRepairAttributionDocumentTests
{
    [Fact]
    public void M3_documents_the_attribution_writer_bounds_and_completion()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md");
        var doc = File.ReadAllText(path);
        var start = doc.IndexOf("## M3.", StringComparison.Ordinal);
        var end = doc.IndexOf("## M4.", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var section = doc[start..end];
        var rows = section.Split('\n');
        const string writer = "| `SoloBaselineRepairTransitions.Apply` |";
        Assert.Contains(rows, row => row.StartsWith("| AttributionWaiting, FocusedPassedOnUnmovedPair or ProofUnresolved |",
            StringComparison.Ordinal) && row.Contains(writer) && row.Contains("next owning tick") &&
            row.Contains("already at least 60 minutes old") && row.Contains("fresh 60-minute budget"));
        Assert.Contains(rows, row => row.StartsWith("| FocusedPassedOnUnmovedPair |", StringComparison.Ordinal) &&
            row.Contains(writer) && row.Contains("1 tick") && row.Contains("AttributionEscalated"));
        Assert.Contains(rows, row => row.StartsWith("| AttributionWaiting or ProofUnresolved |", StringComparison.Ordinal) &&
            row.Contains(writer) && row.Contains("60 minutes from first wait recorded for this pair") &&
            row.Contains("Preparation and focused execution share the pair's deadline") &&
            row.Contains("AttributionEscalated"));

        var attributionRows = rows.SkipWhile(row => !row.StartsWith("| Absent attribution |", StringComparison.Ordinal))
            .TakeWhile(row => !row.StartsWith("| Reserved, Bound, Linked,", StringComparison.Ordinal)).ToArray();
        Assert.Contains(attributionRows, row => row.StartsWith("| AttributionEscalated | Pair changes |", StringComparison.Ordinal) &&
            row.Contains("fresh classification") && row.Contains("readable for audit") &&
            row.Contains("original first-wait time in evidence"));
        Assert.Contains(attributionRows, row => row.Contains("test identity absent at both candidate and main through complete scans") &&
            row.Contains("Finding retired before focused attribution") && row.Contains("`SoloBaselineRepairStore.Retire`") &&
            row.Contains("Retirement writes no attribution row"));
        var resolution = Assert.Single(attributionRows, row => row.StartsWith("| AttributionEscalated | Operator ", StringComparison.Ordinal));
        Assert.DoesNotContain("| Unassigned |", resolution);
        Assert.Contains("`resolve-attribution` intent for the current pair", resolution);
        Assert.Contains("an explanation and at least one evidence reference", resolution);
        Assert.Contains("inherited opens a repair obligation", resolution);
        Assert.Contains("introduced retains the admission block", resolution);
        Assert.Contains("retired retires the finding", resolution);
        Assert.Contains("`OperatorIntentAttributionResolutionApplier`", resolution);
        Assert.Contains("conductor tick that applies the intent ends this escalation", resolution);
        var fromStates = attributionRows.SelectMany(row => row.Split('|')[1]
            .Replace(" or ", ",", StringComparison.Ordinal).Split(',', StringSplitOptions.TrimEntries)).ToArray();
        foreach (var state in new[]
                 {
                     "Absent attribution", "AttributionWaiting", "FocusedPassedOnUnmovedPair", "ProofUnresolved",
                     "Superseded", "AttributionAccepted", "AttributionEscalated"
                 })
            Assert.Contains(state, fromStates);

        Assert.DoesNotContain("Attribution disposition remains pending", section);
        Assert.DoesNotContain("| Pending follow-up |", section);

        var gapsStart = doc.IndexOf("## Gaps", StringComparison.Ordinal);
        var followUpsStart = doc.IndexOf("## Enforcement follow-ups", StringComparison.Ordinal);
        Assert.True(gapsStart > end && followUpsStart > gapsStart);
        var gaps = doc[gapsStart..followUpsStart].Split('\n');
        var gapTwo = Assert.Single(gaps, line => line.StartsWith("2. **48c5ef66", StringComparison.Ordinal));
        Assert.Contains("first observation", gapTwo);
        Assert.DoesNotContain("no producer is guaranteed", gapTwo);
        Assert.DoesNotContain("Apply the", gapTwo);
        var gapTwelve = Assert.Single(gaps, line => line.StartsWith("12. **M3 Requested", StringComparison.Ordinal));
        Assert.Contains("after 60 minutes reconciles qualifying recovered or staged proof", gapTwelve);
        Assert.DoesNotContain("none has a guaranteed deadline", gapTwelve);
        Assert.DoesNotContain("Use the", gapTwelve);
        var followUp = Assert.Single(doc[followUpsStart..].Split('\n'),
            line => line.StartsWith("3. **Solo baseline repair groups", StringComparison.Ordinal));
        Assert.Contains("M3 enforcement is complete", followUp);
        Assert.DoesNotContain("remaining slice", followUp);
    }
}
