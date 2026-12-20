using System.Text.RegularExpressions;

namespace SpecCompiler;

/// <summary>
/// The part of JSON Schema 2020-12 that spec/ir.schema.json uses. Written in-house because the licence of
/// JsonSchema.Net is neither MIT nor Apache 2.0. An unknown keyword is an error, never ignored, so the
/// schema cannot grow past what is checked here. Order and text of errors follow Python's jsonschema.
/// </summary>
internal sealed class SchemaValidator
{
    public sealed record Error(string Path, string Message);

    private static readonly HashSet<string> Annotations = ["$schema", "$id", "$defs", "title", "description"];
    private readonly Map _root;
    private readonly Dictionary<string, Regex> _patterns = [];

    public SchemaValidator(Map schema)
    {
        _root = schema;
        CheckKeywords(schema);
        foreach (var d in schema.MapOrEmpty("$defs").Values) CheckKeywords((Map)d!);
    }

    /// <summary>The schema that was compiled into the executable.</summary>
    public static SchemaValidator ForIr()
    {
        using var stream = typeof(SchemaValidator).Assembly.GetManifestResourceStream("ir.schema.json")!;
        using var reader = new StreamReader(stream, SourceText.Utf8);
        return new SchemaValidator((Map)Json.Parse(reader.ReadToEnd())!);
    }

    public IEnumerable<Error> Validate(object? instance) => Check(instance, _root, "$");

    private static void CheckKeywords(Map schema)
    {
        foreach (var (k, v) in schema)
        {
            if (Annotations.Contains(k)) continue;
            switch (k)
            {
                case "$ref" or "type" or "const" or "enum" or "pattern" or "minLength" or "minItems" or "uniqueItems" or "required":
                    break;
                case "additionalProperties" when v is false: break;
                case "items" or "if" or "then": CheckKeywords((Map)v!); break;
                case "properties":
                    foreach (var p in ((Map)v!).Values) CheckKeywords((Map)p!);
                    break;
                case "oneOf" or "allOf":
                    foreach (var p in (List<object?>)v!) CheckKeywords((Map)p!);
                    break;
                default: throw new NotSupportedException($"JSON Schema keyword '{k}' is not implemented");
            }
        }
    }

    private bool IsValid(object? x, Map schema) => !Check(x, schema, "").Any();

    private IEnumerable<Error> Check(object? x, Map schema, string path)
    {
        foreach (var (keyword, v) in schema)
        {
            switch (keyword)
            {
                case "$ref":
                    foreach (var e in Check(x, Resolve((string)v!), path)) yield return e;
                    break;
                case "type":
                    List<object?> types = v as List<object?> ?? [v];
                    if (!types.Any(t => IsType(x, (string)t!)))
                        yield return new(path, $"{PyText.Repr(x)} is not of type {string.Join(", ", types.Select(PyText.Repr))}");
                    break;
                case "const" when !Same(x, v):
                    yield return new(path, $"{PyText.Repr(v)} was expected");
                    break;
                case "enum" when !((List<object?>)v!).Any(e => Same(e, x)):
                    yield return new(path, $"{PyText.Repr(x)} is not one of {PyText.Repr(v)}");
                    break;
                case "pattern" when x is string s && !Pattern((string)v!).IsMatch(s):
                    yield return new(path, $"{PyText.Repr(x)} does not match {PyText.Repr(v)}");
                    break;
                case "minLength" when x is string s && Value.Compare((System.Numerics.BigInteger)PyText.Length(s), v) < 0:
                    yield return new(path, TooShort(x, v));
                    break;
                case "minItems" when x is List<object?> l && Value.Compare((System.Numerics.BigInteger)l.Count, v) < 0:
                    yield return new(path, TooShort(x, v));
                    break;
                case "uniqueItems" when v is true && x is List<object?> l && l.Index().Any(a => l.Take(a.Index).Any(b => Same(a.Item, b))):
                    yield return new(path, $"{PyText.Repr(x)} has non-unique elements");
                    break;
                case "required" when x is Map m:
                    foreach (string p in ((List<object?>)v!).Cast<string>())
                        if (!m.ContainsKey(p)) yield return new(path, $"{PyText.Repr(p)} is a required property");
                    break;
                case "properties" when x is Map m:
                    foreach (var (name, sub) in (Map)v!)
                        if (m.TryGetValue(name, out var child))
                            foreach (var e in Check(child, (Map)sub!, Join(path, name))) yield return e;
                    break;
                case "additionalProperties" when x is Map m:
                    var known = schema.MapOrEmpty("properties");
                    var extras = m.Keys.Where(k => !known.ContainsKey(k)).Order(CodePointComparer.Instance).Select(PyText.Repr).ToList();
                    if (extras.Count > 0)
                        yield return new(path, $"Additional properties are not allowed ({string.Join(", ", extras)} {(extras.Count == 1 ? "was" : "were")} unexpected)");
                    break;
                case "items" when x is List<object?> l:
                    for (int i = 0; i < l.Count; i++)
                        foreach (var e in Check(l[i], (Map)v!, $"{path}[{i}]")) yield return e;
                    break;
                case "allOf":
                    foreach (var sub in (List<object?>)v!)
                        foreach (var e in Check(x, (Map)sub!, path)) yield return e;
                    break;
                case "oneOf":
                    var valid = ((List<object?>)v!).Where(sub => IsValid(x, (Map)sub!)).ToList();
                    if (valid.Count == 0)
                        yield return new(path, $"{PyText.Repr(x)} is not valid under any of the given schemas");
                    else if (valid.Count > 1)
                        yield return new(path, $"{PyText.Repr(x)} is valid under each of {string.Join(", ", valid.Skip(1).Append(valid[0]).Select(PyText.Repr))}");
                    break;
                case "if" when schema.ContainsKey("then") && IsValid(x, (Map)v!):
                    foreach (var e in Check(x, schema.Obj("then"), path)) yield return e;
                    break;
            }
        }
    }

    private static string TooShort(object? x, object? limit) =>
        $"{PyText.Repr(x)} {(Value.Same(limit, System.Numerics.BigInteger.One) ? "should be non-empty" : "is too short")}";

    private Map Resolve(string reference)
    {
        const string prefix = "#/$defs/";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal)) throw new NotSupportedException($"$ref '{reference}'");
        return _root.Obj("$defs").Obj(reference[prefix.Length..]);
    }

    private Regex Pattern(string pattern)
    {
        if (!_patterns.TryGetValue(pattern, out var r)) _patterns[pattern] = r = new Regex(pattern, RegexOptions.CultureInvariant);
        return r;
    }

    private static bool IsType(object? x, string type) => type switch
    {
        "object" => x is Map,
        "array" => x is List<object?>,
        "string" => x is string,
        "number" => Value.IsNumber(x),
        "boolean" => x is bool,
        "null" => x is null,
        _ => throw new NotSupportedException($"JSON Schema type '{type}'"),
    };

    /// <summary>Like <see cref="Value.Same"/>, but true is not 1.</summary>
    private static bool Same(object? a, object? b) => (a, b) switch
    {
        (bool x, bool y) => x == y,
        (bool, _) or (_, bool) => false,
        (List<object?> x, List<object?> y) => x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second)),
        (Map x, Map y) => x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var v) && Same(kv.Value, v)),
        _ => Value.Same(a, b),
    };

    private static string Join(string path, string name) =>
        name.Length > 0 && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? $"{path}.{name}"
            : $"{path}['{name.Replace("\\", "\\\\").Replace("'", "\\'")}']";
}
