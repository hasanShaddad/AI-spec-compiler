using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SpecCompiler;

/// <summary>Text normalization and hashing, shared by the Merkle tree and the parser (compiler-logic.md, section 2).</summary>
internal static partial class Normalizer
{
    [GeneratedRegex("[\\u064B-\\u0652\\u0670\\u0640]")]   // harakat, dagger alef, tatweel
    private static partial Regex Diacritics();

    [GeneratedRegex("[ \\t\\u00A0\\u200E\\u200F]+")]
    private static partial Regex Spaces();

    /// <summary>A form in which cosmetic edits (spacing, diacritics, alef shapes) vanish.</summary>
    public static string Normalize(object? value)
    {
        string t = PyText.Str(value).Normalize(NormalizationForm.FormC);
        t = Diacritics().Replace(t, "");
        t = string.Create(t.Length, t, static (span, s) =>
        {
            for (int i = 0; i < s.Length; i++)
                span[i] = s[i] switch
                {
                    >= '\u0660' and <= '\u0669' => (char)('0' + (s[i] - '\u0660')),   // Arabic-Indic digits
                    >= '\u06F0' and <= '\u06F9' => (char)('0' + (s[i] - '\u06F0')),   // extended (Persian) digits
                    '\u0623' or '\u0625' or '\u0622' or '\u0671' => '\u0627',         // alef shapes
                    '\u0649' => '\u064A',                                             // alef maksura to yeh
                    _ => s[i],
                };
        });
        t = UnifyNewlines(t);
        return string.Join('\n', t.Split('\n').Select(ln => PyText.Strip(Spaces().Replace(ln, " "))).Where(ln => ln.Length > 0));
    }

    public static string UnifyNewlines(string t) =>
        t.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>SHA-256 over a length-prefixed encoding, so ("ab","c") and ("a","bc") differ.</summary>
    public static string Hash(params IEnumerable<string> parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        foreach (string p in parts)
        {
            byte[] b = SourceText.Utf8.GetBytes(p);
            BinaryPrimitives.WriteInt64BigEndian(length, b.Length);
            h.AppendData(length);
            h.AppendData(b);
        }
        return "sha256:" + Convert.ToHexStringLower(h.GetHashAndReset());
    }

    /// <summary>The 16 hex digits used in .aspec headers.</summary>
    public static string ShortHash(string text) => Hash(text)[7..23];

    /// <summary>Normalize every string inside a loaded structure, keys included.</summary>
    public static object? NormalizeTree(object? v)
    {
        switch (v)
        {
            case string s: return Normalize(s);
            case List<object?> l: return l.Select(NormalizeTree).ToList();
            case Map m:
                var copy = new Map();
                foreach (var (k, x) in m) copy[Normalize(k)] = NormalizeTree(x);
                return copy;
            default: return v;
        }
    }
}

/// <summary>Reading and writing files: UTF-8 without BOM, LF line endings on every platform.</summary>
internal static class SourceText
{
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Read(string path) => Normalizer.UnifyNewlines(File.ReadAllText(path, Utf8));

    public static void Write(string path, string text) => File.WriteAllText(path, text, Utf8);
}
