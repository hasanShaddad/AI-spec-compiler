using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace SpecCompiler;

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

    // Limits for text that may come from outside, equal to those of the reference. A stack overflow cannot be
    // caught and would end the host process, so a value that contains itself must never leave this class.
    public const int MaxChars = 1_000_000, MaxNodes = 200_000, MaxDepth = 100;

    public static string TooLong => $"longer than {MaxChars} characters";

    public static object? Load(string text)
    {
        if (text.Length > MaxChars && PyText.Length(text) > MaxChars) throw new SourceException(TooLong);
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
        /// <summary>What an anchor stands for, and its size when written out. Closed is false while it is being read.</summary>
        private sealed record Anchored(object? Value, int Nodes, int Height, bool Closed);

        private readonly Dictionary<AnchorName, Anchored> _anchors = [];
        private int _depth, _nodes;
        private int _height;   // of the tallest child read so far in the current collection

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
            long line = parser.Current!.Start.Line;
            if (parser.TryConsume<AnchorAlias>(out var alias))
            {
                if (!_anchors.TryGetValue(alias.Value, out var known))
                    throw new SourceException($"line {line}: undefined alias '{alias.Value}'");
                if (!known.Closed)
                    throw new SourceException($"line {line}: alias '{alias.Value}' refers to a collection that contains it");
                Count(line, known.Nodes, known.Height);
                _height = Math.Max(_height, known.Height);
                return known.Value;
            }
            int before = _nodes, siblings = _height;
            Count(line, 1, 1);
            var anchor = ((NodeEvent)parser.Current!).Anchor;
            var open = new Anchored(null, 0, 0, Closed: false);
            if (!anchor.IsEmpty) _anchors[anchor] = open;   // YAML allows an anchor again: it then stands for the later value
            _depth++;
            _height = 0;
            object? value = Content();
            _depth--;
            int height = _height + 1;
            _height = Math.Max(siblings, height);
            if (!anchor.IsEmpty && ReferenceEquals(_anchors[anchor], open)) _anchors[anchor] = new(value, _nodes - before, height, Closed: true);
            return value;
        }

        /// <summary>An alias counts as if its value were written out.</summary>
        private void Count(long line, int nodes, int height)
        {
            if (_depth + height > MaxDepth) throw new SourceException($"line {line}: nested more than {MaxDepth} levels deep");
            _nodes += nodes;   // both are at most MaxNodes, so this cannot overflow
            if (_nodes > MaxNodes) throw new SourceException($"line {line}: more than {MaxNodes} values, counting each use of an alias");
        }

        private object? Content()
        {
            if (parser.TryConsume<Scalar>(out var scalar)) return Typed(scalar);
            if (parser.TryConsume<SequenceStart>(out var seq))
            {
                CheckTag(seq, "seq");
                var list = new List<object?>();
                while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Node());
                return list;
            }
            CheckTag(parser.Consume<MappingStart>(), "map");
            var map = new Map();
            Fill(map);
            return map;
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
                if (TimestampForm().IsMatch(v)) throw new SourceException($"line {line}: YAML reads {v} as a date; put it in quotes");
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
