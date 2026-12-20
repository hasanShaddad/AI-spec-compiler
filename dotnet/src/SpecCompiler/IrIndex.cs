namespace SpecCompiler;

/// <summary>Lookups over the IR, and walks over its predicates and effects.</summary>
internal sealed class IrIndex
{
    private readonly Dictionary<string, Map> _entityByName;

    public Map Ir { get; }
    public Dictionary<string, Map> Entity { get; }
    public Dictionary<string, Map> Actor { get; }
    public Dictionary<string, Map> Rule { get; }

    /// <summary>Rule ID to the story that contains it.</summary>
    public Dictionary<string, Map> Owner { get; } = [];

    public IrIndex(Map ir)
    {
        Ir = ir;
        Entity = ById("entities", "id");
        _entityByName = ById("entities", "name");
        Actor = ById("actors", "id");
        Rule = ById("rules", "id");
        foreach (var s in ir.Maps("stories"))
            foreach (string rid in s.Obj("uses").Strings("rules")) Owner[rid] = s;
    }

    // Duplicates are reported by the reference pass, so the last one may win here.
    private Dictionary<string, Map> ById(string kind, string key)
    {
        var d = new Dictionary<string, Map>();
        foreach (var n in Ir.Maps(kind)) d[n.Str(key)] = n;
        return d;
    }

    public bool HasEntityName(string name) => _entityByName.ContainsKey(name);

    public string EntityName(string id) => Entity[id].Str("name");

    public Map? Attribute(string path)
    {
        var (entity, name) = Model.SplitPath(path);
        return _entityByName.TryGetValue(entity, out var e)
            ? e.Maps("attributes").FirstOrDefault(a => a.Str("name") == name)
            : null;
    }

    /// <summary>The declared type of an attribute. An undeclared one counts as a string.</summary>
    public string TypeOf(string path) => Attribute(path)?.Str("type") ?? "string";

    public static bool IsNumeric(string type) => type is "int" or "decimal";

    /// <summary>The path behind {"ref": path}, or null for a literal.</summary>
    public static string? RefOf(object? operand) => (operand as Map)?.Str("ref");

    /// <summary>Every comparison inside a predicate.</summary>
    public static IEnumerable<Map> Comparisons(Map pred)
    {
        if (pred.ContainsKey("left")) yield return pred;
        foreach (string k in (string[])["all", "any"])
            foreach (var p in pred.MapsOrEmpty(k))
                foreach (var c in Comparisons(p)) yield return c;
        if (pred.ContainsKey("not"))
            foreach (var c in Comparisons(pred.Obj("not"))) yield return c;
    }

    public static IEnumerable<string> PathsOf(IEnumerable<Map> preds)
    {
        foreach (var c in preds.SelectMany(Comparisons))
        {
            yield return c.Str("left");
            if (RefOf(c.Get("right")) is { } r) yield return r;
        }
    }

    public static IEnumerable<string> EffectPaths(IEnumerable<Map> effects)
    {
        foreach (var e in effects)
            foreach (string k in (string[])["set", "increase", "decrease"])
                if (e.ContainsKey(k))
                {
                    yield return e.Str(k);
                    if (RefOf(e.Get("value") ?? e.Get("by")) is { } r) yield return r;
                }
    }
}
