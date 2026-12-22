using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace SpecCompiler;

/// <summary>
/// JSON in the exact form of the reference. System.Text.Json reads; writing is done here
/// because hashes depend on every byte (raw non-ASCII, key order, number format).
/// </summary>
internal static class Json
{
    /// <summary>Sorted keys, no spaces. This is the form that gets hashed.</summary>
    public static string Canonical(object? v) => Write(v, ",", ":", sort: true, indent: false);

    /// <summary>Two-space indent, keys in insertion order.</summary>
    public static string Indented(object? v) => Write(v, ",", ": ", sort: false, indent: true);

    /// <summary>One line with spaces, for messages.</summary>
    public static string Inline(object? v) => Write(v, ", ", ": ", sort: false, indent: false);

    public static object? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 512 });
        return FromElement(doc.RootElement);
    }

    /// <summary>A file of spec/ that was compiled into the assembly.</summary>
    public static Map Resource(string name)
    {
        using var stream = typeof(Json).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, SourceText.Utf8);
        return (Map)Parse(reader.ReadToEnd())!;
    }

    private static object? FromElement(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var map = new Map();
                foreach (var p in e.EnumerateObject()) map[p.Name] = FromElement(p.Value);
                return map;
            case JsonValueKind.Array: return e.EnumerateArray().Select(FromElement).ToList();
            case JsonValueKind.String: return e.GetString();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                string raw = e.GetRawText();
                return raw.AsSpan().IndexOfAny('.', 'e', 'E') >= 0
                    ? double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture)
                    : BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            default: return null;
        }
    }

    private static string Write(object? v, string comma, string colon, bool sort, bool indent)
    {
        var sb = new StringBuilder();
        Emit(v, 0);
        return sb.ToString();

        void Line(int depth)
        {
            if (indent) sb.Append('\n').Append(' ', depth * 2);
        }

        void Emit(object? x, int depth)
        {
            switch (x)
            {
                case null: sb.Append("null"); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case BigInteger i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); break;
                case double d:
                    sb.Append(double.IsNaN(d) ? "NaN" : double.IsInfinity(d) ? (d > 0 ? "Infinity" : "-Infinity") : PyText.Float(d));
                    break;
                case string s: Text(s); break;
                case List<object?> { Count: 0 }: sb.Append("[]"); break;
                case Map { Count: 0 }: sb.Append("{}"); break;
                case List<object?> l:
                    sb.Append('[');
                    for (int n = 0; n < l.Count; n++)
                    {
                        if (n > 0) sb.Append(comma);
                        Line(depth + 1);
                        Emit(l[n], depth + 1);
                    }
                    Line(depth);
                    sb.Append(']');
                    break;
                case Map m:
                    sb.Append('{');
                    bool first = true;
                    foreach (var (k, value) in sort ? m.OrderBy(kv => kv.Key, CodePointComparer.Instance) : m.AsEnumerable())
                    {
                        if (!first) sb.Append(comma);
                        first = false;
                        Line(depth + 1);
                        Text(k);
                        sb.Append(colon);
                        Emit(value, depth + 1);
                    }
                    Line(depth);
                    sb.Append('}');
                    break;
                default: throw new InvalidOperationException($"not a JSON value: {x.GetType()}");
            }
        }

        void Text(string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\b': sb.Append("\\b"); break;
                    case < ' ': sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                    default: sb.Append(c); break;
                }
            }
            sb.Append('"');
        }
    }
}
