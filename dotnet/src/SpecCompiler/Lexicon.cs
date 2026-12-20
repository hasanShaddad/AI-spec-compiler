using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace SpecCompiler;

internal enum TokenKind { Keyword, Punctuation, Name, Number, End }

/// <summary>Value is a string, or a BigInteger or double for numbers, or null at the end.</summary>
internal readonly record struct Token(TokenKind Kind, object? Value);

/// <summary>
/// Phrase tables. English and Arabic sentences reduce to one token stream.
/// Both tables are applied together, so mixed sentences need no language switch.
/// </summary>
internal static partial class Lexicon
{
    private static readonly (string Token, string[] Phrases)[] En =
    [
        ("WHEN", ["when the", "when"]),
        ("IF", ["if", "while", "where"]),
        ("SHALL", ["then the system shall", "the system shall"]),
        ("THEN", ["then"]),
        ("GIVEN", ["given"]),
        ("SET", ["set"]),
        ("TO", ["to"]),
        ("NOTIFY", ["notify"]),
        ("CREATE", ["create an", "create a", "create"]),
        ("INCREASE", ["increase"]),
        ("DECREASE", ["decrease", "reduce"]),
        ("BY", ["by"]),
        ("DEDUCT", ["deduct", "subtract"]),
        ("FROM", ["from"]),
        ("ADD", ["add"]),
        ("AND", ["and"]),
        ("OR", ["or"]),
        ("IN", ["is one of"]),
        ("NE", ["is not"]),
        ("GE", ["is at least"]),
        ("GT", ["is greater than"]),
        ("LE", ["is at most"]),
        ("LT", ["is less than"]),
        ("NOTIFIED", ["is notified"]),
        ("ACTOR_IS", ["the actor is", "actor is"]),
        ("EQ", ["is"]),
    ];

    private static readonly (string Token, string[] Phrases)[] Ar =
    [
        ("WHEN", ["عندما يقوم", "عندما تقوم", "عند قيام", "عندما", "عند"]),
        ("IF", ["اذا كان", "اذا كانت", "في حال كان", "في حال كانت", "في حال", "اذا", "طالما", "حيث"]),
        ("SHALL", ["فيجب على النظام", "يجب على النظام"]),
        ("THEN", ["فان", "اذن", "عندئذ"]),
        ("GIVEN", ["بفرض ان", "بافتراض ان", "علما بان", "بفرض", "بافتراض"]),
        ("SET", ["تعيين", "ضبط", "جعل"]),
        ("TO", ["الى"]),
        ("NOTIFY", ["اشعار", "ابلاغ", "تنبيه"]),
        ("CREATE", ["انشاء"]),
        ("INCREASE", ["زيادة"]),
        ("DECREASE", ["تقليل", "انقاص"]),
        ("BY", ["بمقدار"]),
        ("DEDUCT", ["خصم", "طرح"]),
        ("FROM", ["من"]),
        ("ADD", ["اضافة"]),
        ("AND", ["و"]),
        ("OR", ["او"]),
        ("IN", ["احد القيم", "احدى القيم", "واحد من", "ضمن"]),
        ("NE", ["لا يساوي", "لا تساوي", "ليس", "ليست"]),
        ("GE", ["اكبر من او يساوي", "اكبر من او تساوي", "لا يقل عن", "لا تقل عن"]),
        ("GT", ["اكبر من", "يزيد عن", "تزيد عن", "يتجاوز", "تتجاوز"]),
        ("LE", ["اقل من او يساوي", "اقل من او تساوي", "لا يزيد عن", "لا تزيد عن", "لا يتجاوز", "لا تتجاوز"]),
        ("LT", ["اقل من", "يقل عن", "تقل عن"]),
        ("NOTIFIED", ["يتم اشعار", "تم اشعار", "يتم ابلاغ", "تم ابلاغ"]),
        ("ACTOR_IS", ["الفاعل هو", "المستخدم هو", "المنفذ هو"]),
        ("EQ", ["يساوي", "تساوي", "هو", "هي", "يكون", "تكون"]),
    ];

    /// <summary>Words with no meaning for the grammar: articles and detached Arabic particles.</summary>
    private static readonly HashSet<string> Dropped = ["a", "an", "the", "ب", "ل", "ف", "قد"];

    /// <summary>Phrase (words joined by one space) to token. The first table entry wins.</summary>
    private static readonly Dictionary<string, string> Phrases = [];
    private static readonly HashSet<string> ArabicFirstWords = [];
    private static readonly int MaxWords;

    static Lexicon()
    {
        // The tables go through the same normalization as the sentences they must match.
        foreach (var (token, phrases) in En.Concat(Ar))
            foreach (string p in phrases)
            {
                string[] words = PyText.Split(Normalizer.Normalize(p));
                Phrases.TryAdd(string.Join(' ', words), token);
                MaxWords = Math.Max(MaxWords, words.Length);
            }
        foreach (var (_, phrases) in Ar)
            foreach (string p in phrases)
                ArabicFirstWords.Add(PyText.Split(Normalizer.Normalize(p))[0]);
    }

    [GeneratedRegex("([،,;؛])")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\.(?=[" + PyText.Ws + "]|$)")]   // sentence stop, not the dot in Entity.attr
    private static partial Regex SentenceStop();

    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex NumberForm();

    /// <summary>Put spaces around punctuation so that it splits into its own words.</summary>
    public static string SpacePunctuation(string text) =>
        SentenceStop().Replace(Separators().Replace(text, " $1 "), " . ");

    public static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        foreach (string w in PyText.Split(SpacePunctuation(text)))
        {
            // Arabic "and" is written attached to the next word: وإشعار -> و + اشعار
            if (w.Length > 1 && w[0] == 'و' && ArabicFirstWords.Contains(w[1..]))
            {
                words.Add("و");
                words.Add(w[1..]);
            }
            else words.Add(w);
        }
        return words;
    }

    /// <summary>Text (already normalized, aliases applied) to tokens. The longest phrase wins.</summary>
    public static List<Token> Lex(string text)
    {
        var words = SplitWords(text);
        var lower = words.ConvertAll(w => w.ToLowerInvariant());
        var tokens = new List<Token>();
        for (int i = 0; i < words.Count;)
        {
            string w = words[i];
            if (w is "," or "،" or ";" or "؛") { tokens.Add(new(TokenKind.Punctuation, "COMMA")); i++; continue; }
            if (w == ".") { tokens.Add(new(TokenKind.Punctuation, "DOT")); i++; continue; }
            string? hit = null;
            int n = Math.Min(MaxWords, words.Count - i);
            while (n > 0 && !Phrases.TryGetValue(string.Join(' ', lower.GetRange(i, n)), out hit)) n--;
            if (hit != null) { tokens.Add(new(TokenKind.Keyword, hit)); i += n; continue; }
            i++;
            if (Dropped.Contains(lower[i - 1])) continue;
            tokens.Add(NumberForm().IsMatch(w) ? new(TokenKind.Number, Number(w)) : new(TokenKind.Name, w));
        }
        return tokens;
    }

    private static object Number(string w)
    {
        var ascii = new StringBuilder(w.Length);   // \d accepts the digits of every script
        for (int i = 0; i < w.Length; i++)
        {
            int digit = CharUnicodeInfo.GetDecimalDigitValue(w, i);
            if (digit >= 0) ascii.Append((char)('0' + digit)); else ascii.Append(w[i]);
        }
        string t = ascii.ToString();
        return t.Contains('.')
            ? double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture)
            : BigInteger.Parse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }
}
