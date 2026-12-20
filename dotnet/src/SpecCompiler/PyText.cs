using System.Globalization;
using System.Numerics;
using System.Text;

namespace SpecCompiler;

/// <summary>
/// Text forms of values. The golden files were written by the Python reference, so
/// numbers, booleans and quoted values in outputs and messages follow its formatting.
/// </summary>
internal static class PyText
{
    /// <summary>Whitespace for use inside a regex character class. .NET \s lacks U+001C to U+001F.</summary>
    public const string Ws = @"\s\x1c-\x1f";

    public static bool IsSpace(char c) => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f';

    public static string Strip(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && IsSpace(s[a])) a++;
        while (b > a && IsSpace(s[b - 1])) b--;
        return s[a..b];
    }

    public static string[] Split(string s)
    {
        var words = new List<string>();
        int start = -1;
        for (int i = 0; i <= s.Length; i++)
        {
            bool space = i == s.Length || IsSpace(s[i]);
            if (space && start >= 0) { words.Add(s[start..i]); start = -1; }
            else if (!space && start < 0) start = i;
        }
        return [.. words];
    }

    /// <summary>Length in code points.</summary>
    public static int Length(string s) => s.Length - s.Count(char.IsLowSurrogate);

    /// <summary>The first <paramref name="max"/> code points.</summary>
    public static string Truncate(string s, int max)
    {
        int i = 0;
        for (int n = 0; i < s.Length && n < max; n++)
            i += char.IsSurrogatePair(s, i) ? 2 : 1;
        return s[..i];
    }

    public static string Str(object? v) => v as string ?? Repr(v);

    public static string Repr(object? v) => v switch
    {
        null => "None",
        bool b => b ? "True" : "False",
        BigInteger i => i.ToString(CultureInfo.InvariantCulture),
        double d => Float(d),
        string s => Quote(s),
        List<object?> l => "[" + string.Join(", ", l.Select(Repr)) + "]",
        Map m => "{" + string.Join(", ", m.Select(kv => Quote(kv.Key) + ": " + Repr(kv.Value))) + "}",
        YamlTimestamp t => t.Text,
        _ => throw new InvalidOperationException($"unexpected value type {v.GetType()}"),
    };

    /// <summary>Shortest text that reads back to the same number: 99.5, 2.0, 1e+16, 1e-05.</summary>
    public static string Float(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        var (negative, digits, point) = Digits(d);
        string sign = negative ? "-" : "";
        if (point is > -4 and <= 16)
        {
            if (point <= 0) return sign + "0." + new string('0', -point) + digits;
            if (digits.Length <= point) return sign + digits.PadRight(point, '0') + ".0";
            return sign + digits[..point] + "." + digits[point..];
        }
        int exp = point - 1;
        string mantissa = digits.Length == 1 ? digits : digits[..1] + "." + digits[1..];
        return sign + mantissa + (exp < 0 ? "e-" : "e+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>Shortest round-trip digits, with value = 0.DIGITS * 10^Point.</summary>
    public static (bool Negative, string Digits, int Point) Digits(double d)
    {
        string r = d.ToString("R", CultureInfo.InvariantCulture);
        bool negative = r[0] == '-';
        if (negative) r = r[1..];
        int exp = 0, e = r.IndexOf('E');
        if (e >= 0)
        {
            exp = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..e];
        }
        int dot = r.IndexOf('.');
        int point = (dot < 0 ? r.Length : dot) + exp;
        string digits = r.Replace(".", "", StringComparison.Ordinal);
        string trimmed = digits.TrimStart('0');
        point -= digits.Length - trimmed.Length;
        trimmed = trimmed.TrimEnd('0');
        return trimmed.Length == 0 ? (negative, "0", 1) : (negative, trimmed, point);
    }

    private static string Quote(string s)
    {
        char q = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(q);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == q || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else
            {
                int cp = char.IsSurrogatePair(s, i) ? char.ConvertToUtf32(s, i) : c;
                if (IsPrintable(s, i)) sb.Append(s, i, cp > 0xFFFF ? 2 : 1);
                else if (cp < 0x100) sb.Append("\\x").Append(cp.ToString("x2", CultureInfo.InvariantCulture));
                else if (cp < 0x10000) sb.Append("\\u").Append(cp.ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append("\\U").Append(cp.ToString("x8", CultureInfo.InvariantCulture));
                if (cp > 0xFFFF) i++;
            }
        }
        return sb.Append(q).ToString();
    }

    private static bool IsPrintable(string s, int i) => s[i] == ' ' || CharUnicodeInfo.GetUnicodeCategory(s, i) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
        or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        or UnicodeCategory.SpaceSeparator);
}
