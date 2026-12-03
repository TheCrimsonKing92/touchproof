namespace Mcg.ConductorHeapOwnerReport;

internal sealed class DuplicateStringGroup(long firstSize, string firstOwner)
{
    private long total = firstSize;
    private long keptSize = firstSize;
    private SortedSet<string>? owners;

    public int RedundantInstances { get; private set; }
    public long RedundantBytes => total - keptSize;
    public IEnumerable<string> Owners => owners ?? throw new InvalidOperationException("Expected a duplicate group.");

    public void Add(long size, string owner)
    {
        total = checked(total + size);
        keptSize = Math.Min(keptSize, size);
        RedundantInstances++;
        owners ??= new SortedSet<string>(StringComparer.Ordinal) { firstOwner };
        owners.Add(owner);
    }
}
