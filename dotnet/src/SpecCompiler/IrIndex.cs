namespace SpecCompiler;

/// <summary>What is compiled: a whole project, or one story or BRD alone (compiler-logic.md, section 12.1).</summary>
internal enum Scope { Project, Story, Brd }

/// <summary>A story that was read, but is not in the IR.</summary>
internal sealed record Uncompiled(string Id, List<string> Covers, string Place);

/// <summary>What the stages before validation found. It decides which checks still make sense.</summary>
internal sealed class Known
{
    public Scope Scope { get; init; }

    /// <summary>The shared model can be used.</summary>
    public bool Model { get; set; } = true;

    /// <summary>Story ID to its rules and keys that hold a bad sentence.</summary>
    public Dictionary<string, List<string>> Broken { get; } = [];

    /// <summary>Story ID to {key: positions in the source}.</summary>
    public Dictionary<string, Map> Kept { get; } = [];

    /// <summary>Flows with a transition that was left out.</summary>
    public HashSet<string> BrokenFlows { get; } = [];

    public List<Uncompiled> Uncompiled { get; } = [];

    /// <summary>Story files that could not be read.</summary>
    public List<string> Unreadable { get; } = [];

    /// <summary>Places that already have an E-FREE-TEXT.</summary>
    public HashSet<string> Reported { get; } = [];
}

/// <summary>Lookups over the IR, what the passes learn about its nodes, and walks over its predicates and effects.</summary>
internal sealed class IrIndex
{
    private readonly Dictionary<string, Map> _entityByName;

    public Map Ir { get; }
    public Dictionary<string, Map> Entity { get; }
    public Dictionary<string, Map> Actor { get; }
    public Dictionary<string, Map> Rule { get; }

    /// <summary>Rule ID to the story that contains it.</summary>
    public Dictionary<string, Map> Owner { get; } = [];

    public Known Known { get; }

    /// <summary>Stories with an error in 'requires'.</summary>
    public HashSet<string> NoRequires { get; } = [];

    /// <summary>Rules with an error, and the story of each.</summary>
    public Dictionary<string, string?> BadRules { get; } = [];

    public HashSet<string> BadFlows { get; }

    /// <summary>IDs of more than one rule.</summary>
    public HashSet<string> Repeated { get; } = [];

    /// <summary>IDs of acceptance items with an error, and "story#n" for condition n of 'ensures'.</summary>
    public HashSet<string> BadItems { get; } = [];

    public HashSet<string> Overlaps { get; } = [];

    public HashSet<string> Gaps { get; } = [];

    public IrIndex(Map ir, Known known)
    {
        Ir = ir;
        Known = known;
        BadFlows = [.. known.BrokenFlows];
        foreach (var (sid, parts) in known.Broken)
            foreach (string part in parts)
                if (part == "requires") NoRequires.Add(sid);
                else if (part is not ("ensures" or "acceptance")) BadRules[part] = sid;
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

    /// <summary>The rule and all that is assumed when it fires are sound.</summary>
    public bool Usable(string rule) =>
        Rule.ContainsKey(rule) && !BadRules.ContainsKey(rule) && !(OwnerOf(rule) is { } sid && NoRequires.Contains(sid));

    public string? OwnerOf(string rule) => Owner.GetValueOrDefault(rule)?.Str("id");

    /// <summary>The place of a node in the sources.</summary>
    public static string At(Map node) => node.Obj("provenance").Str("source");

    /// <summary>The source of condition number i under 'requires' or 'ensures'.</summary>
    public string Place(Map story, string key, int i)
    {
        object? position = Known.Kept.GetValueOrDefault(story.Str("id"))?.List(key)[i] ?? i;
        return $"{At(story)}#{key}[{position}]";
    }

    /// <summary>The source of an acceptance item: its number is its place.</summary>
    public static string PlaceOf(Map story, Map acceptance) =>
        $"{At(story)}#acceptance[{int.Parse(acceptance.Str("id").Split('-')[^1], System.Globalization.CultureInfo.InvariantCulture) - 1}]";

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
