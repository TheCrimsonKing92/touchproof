namespace Mcg.ConductorHeapOwnerReport;

internal readonly record struct AddressRange(ulong Start, ulong End)
{
    public ulong Length => End - Start;
}
