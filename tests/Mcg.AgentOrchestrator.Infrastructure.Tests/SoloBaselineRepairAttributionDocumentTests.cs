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
            StringComparison.Ordinal) && row.Contains(writer) && row.Contains("next owning tick"));
        Assert.Contains(rows, row => row.StartsWith("| FocusedPassedOnUnmovedPair |", StringComparison.Ordinal) &&
            row.Contains(writer) && row.Contains("1 tick") && row.Contains("AttributionEscalated"));
        Assert.Contains(rows, row => row.StartsWith("| AttributionWaiting or ProofUnresolved |", StringComparison.Ordinal) &&
            row.Contains(writer) && row.Contains("60 minutes from first wait") && row.Contains("AttributionEscalated"));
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
