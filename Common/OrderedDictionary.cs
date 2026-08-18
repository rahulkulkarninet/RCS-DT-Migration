using System.Collections;

namespace RcsDtMigration.Common;

/// <summary>Insertion-ordered dictionary, matching Python's collections.OrderedDict semantics used throughout the SQL migration engine.</summary>
public class OrderedDictionary<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>> where TKey : notnull
{
    private readonly List<TKey> _order = new();
    private readonly Dictionary<TKey, TValue> _map = new();

    public int Count => _order.Count;
    public IReadOnlyList<TKey> Keys => _order;
    public IEnumerable<TValue> Values => _order.Select(k => _map[k]);

    public TValue this[TKey key]
    {
        get => _map[key];
        set
        {
            if (!_map.ContainsKey(key)) _order.Add(key);
            _map[key] = value;
        }
    }

    public bool ContainsKey(TKey key) => _map.ContainsKey(key);

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out var v)) { value = v; return true; }
        value = default!;
        return false;
    }

    /// <summary>Snapshot as a positionally-indexable list (for Python's list(od.items())[i:] slicing pattern).</summary>
    public List<KeyValuePair<TKey, TValue>> ToList()
        => _order.Select(k => new KeyValuePair<TKey, TValue>(k, _map[k])).ToList();

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
    {
        foreach (var k in _order) yield return new KeyValuePair<TKey, TValue>(k, _map[k]);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
