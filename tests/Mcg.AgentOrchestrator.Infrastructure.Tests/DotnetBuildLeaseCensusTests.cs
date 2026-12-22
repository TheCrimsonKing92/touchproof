using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using Mcg.AgentOrchestrator.TestSupport;

// Parallel-safe: reads the repository census and reflects over test metadata.
[LiveTreeStructural]
public sealed class DotnetBuildLeaseCensusTests
{
    [Fact]
    public void CapturedCensusCoversEverySerializedClassAndOnlyLeasingMembersRemain()
    {
        var records = ReadRepositoryCensus(InfrastructureTestSupport.FindRepositoryRoot());
        var members = DotnetBuildLeaseCensusRecorder.DiscoverClasses(
            typeof(DotnetBuildSlotsCollection).Assembly, TestCollections.DotnetBuildSlots);
        Assert.NotEmpty(members);
        Assert.Empty(MembershipErrors(records, members));
    }

    [Theory]
    [InlineData("missing", "Measured.Test is missing from the census.")]
    [InlineData("non-leasing", "Measured.Test took no lease but remains in DotnetBuildSlots.")]
    public void MembershipGuardRejectsMissingOrNonLeasingMembers(string scenario, string expected)
    {
        DotnetBuildLeaseCensusRecorder.ClassRecord[] records = scenario == "missing"
            ? []
            : [new("Measured.Test", TookLease: false, PeakHeldLeases: 0)];
        Assert.Equal(expected, Assert.Single(MembershipErrors(records, ["Measured.Test"])));
    }

    [Theory]
    [InlineData("incomplete", """[{"className":"Measured.Test","tookLease":true,"peakHeldLeases":1}]""")]
    [InlineData("complete", """[{"className":"Measured.Test","tookLease":true,"peakHeldLeases":1},{"className":"Measured.Test","tookLease":true,"peakHeldLeases":1}]""")]
    [InlineData("complete", """[{"className":"Measured.Test","peakHeldLeases":0}]""")]
    [InlineData("complete", """[{"className":"Measured.Test","tookLease":false,"peakHeldLeases":1}]""")]
    public void CaptureGuardRejectsIncompleteDuplicateOrMalformedRecords(string status, string records)
    {
        var json = $$"""
            {
                "metadata": {
                    "source": "DotnetBuildLeaseCensusRecorder",
                    "status": "{{status}}",
                    "capturedAtUtc": "2026-01-01T00:00:00Z",
                    "captureFilter": "Isolation=DotnetBuildSlots",
                    "captureHead": "0123456789abcdef0123456789abcdef01234567",
                    "unattributedLeaseEvents": 0,
                    "observerFailures": 0,
                    "outstandingLeases": 0,
                    "unexecutedClasses": []
                },
                "classes": {{records}}
            }
            """;

        Assert.Throws<InvalidDataException>(() => ReadCompleteCapture(json));
    }

    [Theory]
    [InlineData("Parallel.Test", 0)]
    [InlineData(null, 2)]
    public void OverlappingLeasesRequireBothOwnersButOnlyMeasureCollectionMembers(
        string? otherOwner, int unattributedEvents)
    {
        const string member = "Measured.Test";
        var recorder = new DotnetBuildLeaseCensusRecorder([member]);
        recorder.MarkExecuted(member);
        recorder.RecordLease(otherOwner, acquired: true, held: 1);
        recorder.RecordLease(member, acquired: true, held: 2);
        recorder.RecordLease(otherOwner, acquired: false, held: 1);
        recorder.RecordLease(member, acquired: false, held: 0);

        var directory = Directory.CreateTempSubdirectory("lease-census-");
        try
        {
            Assert.Equal(unattributedEvents == 0, recorder.WriteCapture(directory.FullName, new string('a', 40), 0));
            var capture = DotnetBuildLeaseCensusRecorder.ReadCapture(
                File.ReadAllText(Path.Combine(directory.FullName, DotnetBuildLeaseCensusRecorder.FileName)));
            Assert.Equal(unattributedEvents, capture.Metadata.UnattributedLeaseEvents);
            Assert.Equal(0, capture.Metadata.OutstandingLeases);
            Assert.Equal(new DotnetBuildLeaseCensusRecorder.ClassRecord(member, true, 2), Assert.Single(capture.Classes));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static DotnetBuildLeaseCensusRecorder.ClassRecord[] ReadRepositoryCensus(string root) =>
        ReadCompleteCapture(File.ReadAllText(Path.Combine(root, "docs", "triage", DotnetBuildLeaseCensusRecorder.FileName)));

    private static DotnetBuildLeaseCensusRecorder.ClassRecord[] ReadCompleteCapture(string json)
    {
        DotnetBuildLeaseCensusRecorder.Capture capture;
        try
        {
            capture = DotnetBuildLeaseCensusRecorder.ReadCapture(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Malformed dotnet build lease census.", exception);
        }

        if (capture.Metadata is not
            {
                Source: nameof(DotnetBuildLeaseCensusRecorder), Status: "complete",
                CaptureFilter: DotnetBuildLeaseCensusRecorder.CaptureFilter,
                UnattributedLeaseEvents: 0, ObserverFailures: 0, OutstandingLeases: 0,
                UnexecutedClasses.Length: 0
            } metadata || metadata.CapturedAtUtc == default ||
            metadata.CaptureHead is not { Length: 40 } head || !head.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("Dotnet build lease census requires complete recorder provenance.");
        }

        if (capture.Classes is not { Length: > 0 })
            throw new InvalidDataException("Dotnet build lease census contains no class records.");

        string? previous = null;
        foreach (var entry in capture.Classes)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.ClassName) ||
                StringComparer.Ordinal.Compare(previous, entry.ClassName) >= 0 ||
                entry.PeakHeldLeases < 0 || entry.TookLease != (entry.PeakHeldLeases > 0))
            {
                throw new InvalidDataException("Dotnet build lease census contains malformed, duplicate or unsorted class records.");
            }

            previous = entry.ClassName;
        }

        return capture.Classes;
    }

    private static IEnumerable<string> MembershipErrors(
        IReadOnlyList<DotnetBuildLeaseCensusRecorder.ClassRecord> records, IEnumerable<string> members)
    {
        var byName = records.ToDictionary(entry => entry.ClassName, StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (!byName.TryGetValue(member, out var record))
                yield return $"{member} is missing from the census.";
            else if (!record.TookLease)
                yield return $"{member} took no lease but remains in DotnetBuildSlots.";
        }
    }
}
