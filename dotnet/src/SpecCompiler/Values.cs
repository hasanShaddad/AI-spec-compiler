using System.Numerics;

namespace SpecCompiler;

/// <summary>A source file does not have the expected shape. Reported as one clean message, exit code 1.</summary>
internal sealed class SourceException(string message) : Exception(message);

/// <summary>
/// A mapping that keeps insertion order, which is the order of keys in ir.json.
/// Loaded YAML, the IR and the manifest share one value model:
/// null, bool, BigInteger, double, string, List&lt;object?&gt; and Map.
/// </summary>
internal sealed class Map : OrderedDictionary<string, object?>
{
    public Map() { }

    public Map(Map other)
    {
        foreach (var (k, v) in other) this[k] = v;
    }

    /// <summary>The raw value, or null when the key is missing.</summary>
    public object? Get(string key) => TryGetValue(key, out var v) ? v : null;

    /// <summary>The raw value; a missing key is an error.</summary>
    public object? Need(string key) =>
        TryGetValue(key, out var v) ? v : throw new SourceException($"missing key '{key}'");

    /// <summary>The value of a required key as text.</summary>
    public string Str(string key) => PyText.Str(Need(key));

    public Map Obj(string key) => AsMap(Need(key), key);

    public List<object?> List(string key) => AsList(Need(key), key);

    /// <summary>The list under a key, or an empty list when it is missing or empty.</summary>
    public List<object?> ListOrEmpty(string key) => Value.Truthy(Get(key)) ? AsList(Get(key), key) : [];

    /// <summary>The mapping under a key, or an empty mapping when it is missing or empty.</summary>
    public Map MapOrEmpty(string key) => Value.Truthy(Get(key)) ? AsMap(Get(key), key) : new Map();

    public IEnumerable<Map> Maps(string key) => List(key).Select(x => AsMap(x, key));

    public IEnumerable<Map> MapsOrEmpty(string key) => ListOrEmpty(key).Select(x => AsMap(x, key));

    public IEnumerable<string> Strings(string key) => List(key).Select(PyText.Str);

    public IEnumerable<string> StringsOrEmpty(string key) => ListOrEmpty(key).Select(PyText.Str);

    public static Map AsMap(object? v, string what) =>
        v as Map ?? throw new SourceException($"'{what}' must be a mapping, found {PyText.Repr(v)}");

    public static List<object?> AsList(object? v, string what) =>
        v as List<object?> ?? throw new SourceException($"'{what}' must be a list, found {PyText.Repr(v)}");
}

/// <summary>Comparison rules for values, equal to those of the Python reference.</summary>
internal static class Value
{
    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        BigInteger i => !i.IsZero,
        double d => d != 0,
        string s => s.Length > 0,
        List<object?> l => l.Count > 0,
        Map m => m.Count > 0,
        _ => true,
    };

    public static bool IsNumber(object? v) => v is BigInteger or double;

    /// <summary>Deep equality. 2 equals 2.0; key order in a mapping does not matter.</summary>
    public static bool Same(object? a, object? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (null, _) or (_, null): return false;
            case (string x, string y): return string.Equals(x, y, StringComparison.Ordinal);
            case (List<object?> x, List<object?> y):
                return x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second));
            case (Map x, Map y):
                return x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var v) && Same(kv.Value, v));
        }
        return IsNumeric(a) && IsNumeric(b) && Compare(a, b) == 0;
    }

    /// <summary>Order of two numbers or two strings; null when they have no order (NaN).</summary>
    public static int? Compare(object? a, object? b)
    {
        if (a is string s && b is string t) return CodePointComparer.Instance.Compare(s, t);
        if (!IsNumeric(a) || !IsNumeric(b))
            throw new SourceException($"cannot order {PyText.Repr(a)} and {PyText.Repr(b)}");
        a = Unbool(a);
        b = Unbool(b);
        return (a, b) switch
        {
            (BigInteger x, BigInteger y) => x.CompareTo(y),
            (double x, double y) => double.IsNaN(x) || double.IsNaN(y) ? null : x.CompareTo(y),
            (BigInteger x, double y) => CompareExact(x, y),
            (double x, BigInteger y) => -CompareExact(y, x),
            _ => null,
        };
    }

    public static object Add(object? a, object? b, bool subtract)
    {
        if (a is BigInteger x && b is BigInteger y) return subtract ? x - y : x + y;
        if (!IsNumber(a) || !IsNumber(b))
            throw new SourceException($"cannot add {PyText.Repr(a)} and {PyText.Repr(b)}");
        double p = ToDouble(a), q = ToDouble(b);
        return subtract ? p - q : p + q;
    }

    private static double ToDouble(object? v) => v is BigInteger i ? (double)i : (double)v!;

    private static bool IsNumeric(object? v) => v is BigInteger or double or bool;

    private static object? Unbool(object? v) => v is bool b ? (b ? BigInteger.One : BigInteger.Zero) : v;

    private static int? CompareExact(BigInteger i, double d)
    {
        if (double.IsNaN(d)) return null;
        if (double.IsInfinity(d)) return d > 0 ? -1 : 1;
        double floor = Math.Floor(d);
        int c = i.CompareTo(new BigInteger(floor));
        return c != 0 ? c : floor < d ? -1 : 0;
    }
}

/// <summary>Orders strings by Unicode code point, as Python does. .NET ordinal order uses UTF-16 units.</summary>
internal sealed class CodePointComparer : IComparer<string>
{
    public static readonly CodePointComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i])
                return Rank(a[i]).CompareTo(Rank(b[i]));
        return a.Length.CompareTo(b.Length);
    }

    // Surrogates stand for code points above U+FFFF, so they rank after U+E000..U+FFFF.
    private static int Rank(char c) => char.IsSurrogate(c) ? c + 0x10000 : c;
}
