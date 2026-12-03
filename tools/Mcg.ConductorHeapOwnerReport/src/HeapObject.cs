namespace Mcg.ConductorHeapOwnerReport;

public readonly record struct HeapObject(
    string TypeName, long ShallowBytes, int FirstReference = 0, int ReferenceCount = 0,
    string? StringContents = null, GoalRetention GoalRetention = GoalRetention.Unknown);
