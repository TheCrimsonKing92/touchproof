using System.Collections;

namespace Mcg.AgentOrchestrator.Core;

// Retain the scanner's first-occurrence order for enumeration. Large sets keep
// a sorted lookup array, while small sets need only the enumeration array.
internal sealed class CompactIdentifierSet<T> : IReadOnlySet<T>
{
    private const int BinarySearchThreshold = 16;
    private static readonly IComparer<T> Order = typeof(T) == typeof(string)
        ? (IComparer<T>)(object)StringComparer.Ordinal
        : Comparer<T>.Default;
    private static readonly CompactIdentifierSet<T> Empty = new([]);
    private readonly T[] _items;
    private readonly T[]? _sorted;

    private CompactIdentifierSet(T[] items)
    {
        _items = items;
        if (items.Length >= BinarySearchThreshold && typeof(T) != typeof(int))
        {
            _sorted = (T[])items.Clone();
            Array.Sort(_sorted, Order);
        }
    }

    internal static CompactIdentifierSet<T> Copy(HashSet<T> items) =>
        items.Count == 0 ? Empty : new(items.ToArray());

    internal long EstimatedBytes => _items.Length == 0 ? 0 :
        32L + ArrayBytes(_items) + (_sorted is null ? 0 : ArrayBytes(_sorted));

    private static long ArrayBytes(T[] items) => 24L + (typeof(T) == typeof(int) ? 4L : 8L) * items.Length;

    public int Count => _items.Length;
    public bool Contains(T item) => _items.Length < BinarySearchThreshold
        ? Array.IndexOf(_items, item) >= 0
        : Array.BinarySearch(_sorted ?? _items, item, Order) >= 0;

    public bool Overlaps(IEnumerable<T> other) => Count > 0 && other.Any(Contains);
    public bool IsProperSubsetOf(IEnumerable<T> other) => new HashSet<T>(_items).IsProperSubsetOf(other);
    public bool IsProperSupersetOf(IEnumerable<T> other) => new HashSet<T>(_items).IsProperSupersetOf(other);
    public bool IsSubsetOf(IEnumerable<T> other) => new HashSet<T>(_items).IsSubsetOf(other);
    public bool IsSupersetOf(IEnumerable<T> other) => other.All(Contains);
    public bool SetEquals(IEnumerable<T> other) => new HashSet<T>(_items).SetEquals(other);
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
