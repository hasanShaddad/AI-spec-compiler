using System.Text.RegularExpressions;

namespace SpecCompiler;

/// <summary>
/// The shared model (model.yaml): actors, entities, flows, terms, and Arabic aliases. Read <see cref="Errors"/> after
/// <see cref="IrEntities"/>: with one entry the model must not be used.
/// </summary>
internal sealed partial class Model
{
    private readonly OrderedDictionary<string, string> _aliases = [];
    private readonly List<(Regex Pattern, string Canonical)> _patterns;

    /// <summary>Contradictions inside the model, with their place. Reported as E-MODEL.</summary>
    public List<(string Place, string Message)> Errors { get; } = [];

    public Map Project { get; }
    public OrderedDictionary<string, Map> Actors { get; } = [];
    public OrderedDictionary<string, Map> Entities { get; } = [];
    public List<Map> Flows { get; }
    public List<Map> Terms { get; }
    public Map Constants { get; }

    /// <summary>Event name to the names of the entities that declare it.</summary>
    public Dictionary<string, HashSet<string>> Events { get; } = [];

    public Model(Map raw)
    {
        Project = raw.Obj("project");
        foreach (var a in raw.MapsOrEmpty("actors")) Actors[a.Str("name")] = a;
        foreach (var e in raw.MapsOrEmpty("entities")) Entities[e.Str("name")] = e;
        Flows = [.. raw.MapsOrEmpty("flows")];
        Terms = [.. raw.MapsOrEmpty("terms")];
        Constants = raw.MapOrEmpty("constants");
        foreach (var f in Flows)
        {
            string entity = f.Str("entity");
            if (!Entities.ContainsKey(entity))
            {
                Errors.Add(($"model.yaml#flows/{f.Str("id")}", $"flow {f.Str("id")}: unknown entity {entity}"));
                continue;
            }
            foreach (string ev in f.MapOrEmpty("events").Keys)
            {
                if (!Events.TryGetValue(ev, out var owners)) Events[ev] = owners = [];
                owners.Add(entity);
            }
        }
        CollectAliases();
        // Longest alias first, so that "طلب إجازة جديد" wins over "طلب إجازة". OrderBy keeps ties in file order.
        _patterns = [.. _aliases.OrderByDescending(a => PyText.Length(a.Key)).Select(a => (Compile(a.Key), a.Value))];
    }

    public static Map Provenance(string source) => new() { ["source"] = source, ["kind"] = "stated" };

    public string EntityId(string name) => Entities[name].Str("id");

    public string ActorId(string name) => Actors[name].Str("id");

    // ---- aliases -------------------------------------------------------
    private void Add(string alias, string canonical)
    {
        string[] words = PyText.Split(Normalizer.Normalize(alias));
        if (words.Length == 0) { Errors.Add(("model.yaml", $"empty alias for {canonical}")); return; }
        if (words[0].StartsWith("ال", StringComparison.Ordinal) && words[0].Length > 3) words[0] = words[0][2..];
        string key = string.Join(' ', words);
        if (_aliases.TryGetValue(key, out var known) && known != canonical)
            Errors.Add(("model.yaml", $"alias '{alias}' maps to both {known} and {canonical}"));
        else _aliases[key] = canonical;
    }

    private void CollectAliases()
    {
        foreach (var (name, a) in Actors)
            foreach (string x in a.StringsOrEmpty("ar")) Add(x, name);
        foreach (var (name, e) in Entities)
        {
            foreach (string x in e.StringsOrEmpty("ar")) Add(x, name);
            foreach (var at in e.Maps("attributes"))
            {
                foreach (string x in at.StringsOrEmpty("ar")) Add(x, $"{name}.{at.Str("name")}");
                var values = at.MapOrEmpty("values_ar");
                foreach (string value in values.Keys)
                    foreach (string x in values.Strings(value)) Add(x, value);
            }
        }
        foreach (var f in Flows) AddNamed(f.MapOrEmpty("events"));
        AddNamed(Constants);

        void AddNamed(Map named)
        {
            foreach (string name in named.Keys)
                foreach (string x in named.MapOrEmpty(name).StringsOrEmpty("ar")) Add(x, name);
        }
    }

    private static Regex Compile(string alias)
    {
        string body = string.Join($"[{PyText.Ws}]+", alias.Split(' ').Select(Regex.Escape));
        // optional conjunction, then an optional preposition and/or definite article
        return new Regex($"(?<![^{PyText.Ws}])(?<w>[وف]?)(?:لل|[بلك]?(?:ال)?)?{body}(?![^{PyText.Ws}])", RegexOptions.CultureInvariant);
    }

    [GeneratedRegex("[" + PyText.Ws + "]+")]
    private static partial Regex WhiteSpace();

    public string ApplyAliases(string text)
    {
        string t = Lexicon.SpacePunctuation(text);
        foreach (var (pattern, canonical) in _patterns)
            t = pattern.Replace(t, m => (m.Groups["w"].Value == "و" ? " و " : " ") + canonical + " ");
        return PyText.Strip(WhiteSpace().Replace(t, " "));
    }

    /// <summary>Resolve a bare field value (actor, entity) that may be an alias.</summary>
    public string NameOf(object? text) => ApplyAliases(Normalizer.Normalize(text));

    // ---- lookups -------------------------------------------------------
    public Map? Attribute(string path)
    {
        var (entity, name) = SplitPath(path);
        return Entities.TryGetValue(entity, out var e)
            ? e.Maps("attributes").FirstOrDefault(a => a.Str("name") == name)
            : null;
    }

    /// <summary>Split "Entity.attribute" at the first dot.</summary>
    public static (string Head, string Tail) SplitPath(string path)
    {
        int dot = path.IndexOf('.');
        return dot < 0 ? (path, "") : (path[..dot], path[(dot + 1)..]);
    }

    // ---- IR for the shared model ---------------------------------------
    public List<object?> IrTerms() => SortById(Terms.Select(t =>
    {
        var node = new Map
        {
            ["id"] = t.Need("id"), ["name"] = t.Need("name"), ["definition"] = t.Need("definition"),
            ["provenance"] = Provenance($"model.yaml#terms/{t.Str("id")}"),
        };
        if (t.ListOrEmpty("ar") is { Count: > 0 } ar) node["aliases"] = ar;
        return node;
    }));

    public List<object?> IrActors() => SortById(Actors.Values.Select(a => new Map
    {
        ["id"] = a.Need("id"), ["name"] = a.Need("name"),
        ["permissions"] = a.StringsOrEmpty("can").Order(CodePointComparer.Instance).ToList<object?>(),
        ["provenance"] = Provenance($"model.yaml#actors/{a.Str("name")}"),
    }));

    public List<object?> IrEntities() => SortById(Entities.Values.Select(e =>
    {
        var attributes = new List<object?>();
        foreach (var at in e.Maps("attributes"))
        {
            var a = new Map
            {
                ["name"] = at.Need("name"), ["type"] = at.Need("type"), ["required"] = Value.Truthy(at.Get("required")),
            };
            foreach (string k in (string[])["values", "min", "max", "pattern"])
                if (at.ContainsKey(k)) a[k] = at[k];
            if (at.Str("type") == "ref")
            {
                string target = PyText.Str(at.Get("target"));
                if (!Entities.ContainsKey(target))
                {
                    Errors.Add(($"model.yaml#entities/{e.Str("name")}", $"{e.Str("name")}.{at.Str("name")}: unknown target {target}"));
                    continue;
                }
                a["target"] = Entities[target].Need("id");
            }
            attributes.Add(a);
        }
        return new Map
        {
            ["id"] = e.Need("id"), ["name"] = e.Need("name"), ["attributes"] = attributes,
            ["provenance"] = Provenance($"model.yaml#entities/{e.Str("name")}"),
        };
    }));

    public static List<object?> SortById(IEnumerable<Map> nodes) =>
        nodes.OrderBy(n => n.Str("id"), CodePointComparer.Instance).ToList<object?>();
}
