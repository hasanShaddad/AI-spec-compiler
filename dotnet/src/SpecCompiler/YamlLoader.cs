using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace SpecCompiler;

/// <summary>A YAML date. It has no JSON form, so it is an error as soon as it would be hashed.</summary>
internal sealed record YamlTimestamp(string Text, long Line);

/// <summary>
/// Loads YAML with the YAML 1.1 typing rules of the reference (PyYAML safe_load): bare yes/no/on/off are
/// booleans, 010 is octal, 1:30 is base 60. YamlDotNet supplies the events; the typing is done here.
/// </summary>
internal static partial class YamlLoader
{
    private const string TagPrefix = "tag:yaml.org,2002:";

    [GeneratedRegex(@"^(?:yes|Yes|YES|no|No|NO|true|True|TRUE|false|False|FALSE|on|On|ON|off|Off|OFF)\z")]
    private static partial Regex BoolForm();

    [GeneratedRegex(@"^(?:[-+]?(?:[0-9][0-9_]*)\.[0-9_]*(?:[eE][-+][0-9]+)?|\.[0-9][0-9_]*(?:[eE][-+][0-9]+)?|[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+\.[0-9_]*|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))\z")]
    private static partial Regex FloatForm();

    [GeneratedRegex(@"^(?:[-+]?0b[0-1_]+|[-+]?0[0-7_]+|[-+]?(?:0|[1-9][0-9_]*)|[-+]?0x[0-9a-fA-F_]+|[-+]?[1-9][0-9_]*(?::[0-5]?[0-9])+)\z")]
    private static partial Regex IntForm();

    [GeneratedRegex(@"^(?:~|null|Null|NULL|)\z")]
    private static partial Regex NullForm();

    [GeneratedRegex(@"^(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{4}-[0-9][0-9]?-[0-9][0-9]?(?:[Tt]|[ \t]+)[0-9][0-9]?:[0-9]{2}:[0-9]{2}(?:\.[0-9]*)?(?:[ \t]*(?:Z|[-+][0-9][0-9]?(?::[0-9][0-9])?))?)\z")]
    private static partial Regex TimestampForm();

    public static object? Load(string text)
    {
        try
        {
            return new Reader(new Parser(new StringReader(text))).Document();
        }
        catch (YamlException e)
        {
            throw new SourceException($"line {e.Start.Line}: {e.Message}");
        }
        catch (InvalidOperationException e)   // the scanner gives up on some malformed flow collections
        {
            throw new SourceException($"not valid YAML ({e.Message})");
        }
    }

    private sealed class Reader(IParser parser)
    {
        private const int MaxDepth = 100;   // a stack overflow cannot be caught and would end the host process
        private readonly Dictionary<AnchorName, object?> _anchors = [];
        private int _depth;

        public object? Document()
        {
            parser.Consume<StreamStart>();
            if (parser.Accept<StreamEnd>(out _)) return null;
            parser.Consume<DocumentStart>();
            object? value = Node();
            parser.Consume<DocumentEnd>();
            if (!parser.Accept<StreamEnd>(out _)) throw new SourceException("expected a single YAML document");
            return value;
        }

        private object? Node()
        {
            if (++_depth > MaxDepth) throw new SourceException($"line {parser.Current!.Start.Line}: nested more than {MaxDepth} levels deep");
            try { return NodeAtDepth(); }
            finally { _depth--; }
        }

        private object? NodeAtDepth()
        {
            if (parser.TryConsume<AnchorAlias>(out var alias))
                return _anchors.TryGetValue(alias.Value, out var known)
                    ? known
                    : throw new SourceException($"line {alias.Start.Line}: undefined alias '{alias.Value}'");
            if (parser.TryConsume<Scalar>(out var scalar))
                return Anchor(scalar, Typed(scalar));
            if (parser.TryConsume<SequenceStart>(out var seq))
            {
                CheckTag(seq, "seq");
                var list = new List<object?>();
                Anchor(seq, list);
                while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Node());
                return list;
            }
            var start = parser.Consume<MappingStart>();
            CheckTag(start, "map");
            var map = new Map();
            Anchor(start, map);
            Fill(map);
            return map;
        }

        private object? Anchor(NodeEvent e, object? value)
        {
            if (!e.Anchor.IsEmpty) _anchors[e.Anchor] = value;
            return value;
        }

        private void Fill(Map map)
        {
            var own = new List<(string Key, object? Value)>();
            var firstLine = new Dictionary<string, long>();   // of each own key
            object? merge = null;
            long mergeLine = 0;
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                long line = parser.Current!.Start.Line;
                if (parser.Accept<Scalar>(out var s) && s.Style == ScalarStyle.Plain && s.Tag.IsEmpty && s.Value == "<<")
                {
                    if (mergeLine > 0) throw Repeated("<<", line, mergeLine);
                    parser.MoveNext();
                    merge = Node();
                    mergeLine = line;
                    continue;
                }
                object? key = Node();
                if (key is not string name)
                    throw new SourceException($"line {line}: YAML reads this key as {Describe(key)}, not as text; put the key in quotes");
                if (!firstLine.TryAdd(name, line)) throw Repeated(name, line, firstLine[name]);
                own.Add((name, Node()));
            }
            // Merged keys come first; the mapping's own keys override them.
            if (mergeLine > 0)
                foreach (object? source in merge is List<object?> several ? several.AsEnumerable().Reverse() : [merge])
                    foreach (var (k, v) in source as Map ?? throw new SourceException("'<<' must refer to a mapping"))
                        map[k] = v;
            foreach (var (k, v) in own) map[k] = v;
        }

        /// <summary>Keeping one of the two would drop a part of the source without a word.</summary>
        private static SourceException Repeated(string key, long line, long first) =>
            new($"line {line}: key '{key}' is repeated, first used on line {first}");

        private static string Describe(object? key) => key switch
        {
            null => "null",
            bool b => b ? "the boolean true" : "the boolean false",
            BigInteger or double => "the number " + PyText.Str(key),
            YamlTimestamp => "a date",
            _ => "a collection",
        };

        private static void CheckTag(NodeEvent e, string expected)
        {
            if (!e.Tag.IsEmpty && e.Tag.Value != "!" && e.Tag.Value != TagPrefix + expected)
                throw new SourceException($"line {e.Start.Line}: unsupported YAML tag '{e.Tag.Value}'");
        }

        private static object? Typed(Scalar s)
        {
            string v = s.Value;
            long line = s.Start.Line;
            if (s.Tag.IsEmpty || s.Tag.Value == "!")
            {
                if (s.Style != ScalarStyle.Plain) return v;
                // YamlDotNet accepts these as text. The reference rejects them or reads "a:" as a mapping.
                if (v is "=" or "<<" || v.EndsWith(':') || (v.Length > 0 && v[0] is '@' or '`' or '%'))
                    throw new SourceException($"line {line}: '{v}' has a special meaning in YAML; put it in quotes");
                if (NullForm().IsMatch(v)) return null;
                if (BoolForm().IsMatch(v)) return ToBool(v);
                if (FloatForm().IsMatch(v)) return ToFloat(v);
                if (IntForm().IsMatch(v)) return ToInt(v, line);
                if (TimestampForm().IsMatch(v)) return new YamlTimestamp(v, line);
                return v;
            }
            string tag = s.Tag.Value;
            if (tag == TagPrefix + "str") return v;
            return tag switch
            {
                TagPrefix + "null" => null,
                TagPrefix + "bool" when BoolForm().IsMatch(v) => ToBool(v),
                TagPrefix + "int" when IntForm().IsMatch(v) => ToInt(v, line),
                TagPrefix + "float" when FloatForm().IsMatch(v) || DecimalDigits().IsMatch(v) => ToFloat(v),
                _ => throw new SourceException($"line {line}: cannot read '{v}' as {tag}"),
            };
        }

        private static bool ToBool(string v) => v.ToLowerInvariant() is "yes" or "true" or "on";

        private static (bool Negative, string Body) Sign(string v)
        {
            v = v.Replace("_", "", StringComparison.Ordinal);
            return v[0] is '-' or '+' ? (v[0] == '-', v[1..]) : (false, v);
        }

        private static object ToInt(string text, long line)
        {
            var (negative, v) = Sign(text);
            BigInteger n;
            if (v.StartsWith("0b", StringComparison.Ordinal)) n = Radix(v[2..], 2);
            else if (v.StartsWith("0x", StringComparison.Ordinal)) n = Radix(v[2..], 16);
            else if (v[0] == '0') n = Radix(v, 8);
            else if (v.Contains(':')) n = v.Split(':').Aggregate(BigInteger.Zero, (acc, p) => acc * 60 + Whole(p));
            else n = Whole(v);
            return negative ? -n : n;

            static BigInteger Whole(string p) => BigInteger.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture);

            BigInteger Radix(string digits, int radix) => digits.Length == 0
                ? throw new SourceException($"line {line}: '{text}' has no digits")
                : digits.Aggregate(BigInteger.Zero, (acc, c) => acc * radix + Convert.ToInt32(c.ToString(), 16));
        }

        private static object ToFloat(string text)
        {
            var (negative, v) = Sign(text);
            v = v.ToLowerInvariant();
            double d;
            if (v == ".inf") d = double.PositiveInfinity;
            else if (v == ".nan") return double.NaN;
            else if (v.Contains(':'))
            {
                d = 0;
                double unit = 1;
                foreach (string p in v.Split(':').AsEnumerable().Reverse()) { d += Number(p) * unit; unit *= 60; }
            }
            else d = Number(v);
            return negative ? -d : d;

            static double Number(string p) => double.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }

    [GeneratedRegex(@"^[-+]?[0-9][0-9_]*\z")]
    private static partial Regex DecimalDigits();
}
