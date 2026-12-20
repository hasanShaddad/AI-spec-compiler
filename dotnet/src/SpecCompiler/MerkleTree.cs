namespace SpecCompiler;

/// <summary>Merkle tree over the sources (compiler-logic.md, sections 3 to 6).</summary>
internal sealed class MerkleTree
{
    private static readonly string[] Groups = ["requires", "rules", "ensures", "acceptance"];

    public string Root { get; }

    /// <summary>Hash of every section, requirement, actor, entity, flow, term and story.</summary>
    public Map Units { get; } = [];

    /// <summary>Hash of every sentence, and of the remaining fields of every story ("#meta").</summary>
    public Map Leaves { get; } = [];

    public MerkleTree(Map model, IEnumerable<Map> stories, Map? brd)
    {
        var sections = new List<string>();
        if (brd is not null)
        {
            var hashes = new List<string>();
            foreach (string kind in (string[])["sections", "requirements"]) hashes.AddRange(UnitsOf(brd, kind));
            sections.Add(Normalizer.Hash(["brd", UnitHash("brd", brd.Str("id"), Without(brd, "sections", "requirements")), .. hashes]));
        }
        foreach (string kind in (string[])["actors", "entities", "flows", "terms"])
            sections.Add(Normalizer.Hash([kind, .. UnitsOf(model, kind)]));
        sections.Add(Normalizer.Hash("constants", Content(model.MapOrEmpty("constants"))));

        var storyHashes = new List<string>();
        foreach (var s in stories.OrderBy(s => s.Str("id"), CodePointComparer.Instance)) storyHashes.Add(AddStory(s));
        sections.Add(Normalizer.Hash(["stories", .. storyHashes]));
        Root = Normalizer.Hash(["project", .. sections]);
    }

    public static string Content(object? raw) => Json.Canonical(Normalizer.NormalizeTree(raw));

    private static string UnitHash(string kind, string id, object? raw) => Normalizer.Hash(kind, id, Content(raw));

    private static Map Without(Map m, params string[] keys)
    {
        var rest = new Map(m);
        foreach (string k in keys) rest.Remove(k);
        return rest;
    }

    private List<string> UnitsOf(Map source, string kind)
    {
        var hashes = new List<string>();
        foreach (var u in source.MapsOrEmpty(kind).OrderBy(u => u.Str("id"), CodePointComparer.Instance))
        {
            string id = u.Str("id"), h = UnitHash(kind, id, u);
            Units[id] = h;
            hashes.Add(h);
        }
        return hashes;
    }

    private string AddStory(Map story)
    {
        string sid = story.Str("id");
        string meta = UnitHash("meta", sid, Without(story, Groups));
        Leaves[$"{sid}#meta"] = meta;
        var parts = new List<string> { "story", sid, meta };
        foreach (string g in Groups)
        {
            var group = new List<string> { g };
            foreach (var (leaf, sentence) in Sentences(story, g))
            {
                string h = UnitHash("sentence", leaf, sentence);
                Leaves[$"{sid}#{leaf}"] = h;
                group.Add(h);
            }
            parts.Add(Normalizer.Hash(group));
        }
        string unit = Normalizer.Hash(parts);
        Units[sid] = unit;
        return unit;
    }

    private static IEnumerable<(string Leaf, object? Sentence)> Sentences(Map story, string group) => group == "rules"
        ? story.MapOrEmpty(group).SelectMany(r => Map.AsList(r.Value, r.Key).Select((s, i) => ($"{group}/{r.Key}[{i}]", s)))
        : story.ListOrEmpty(group).Select((s, i) => ($"{group}[{i}]", s));

    public Map ToManifest() => new() { ["units"] = Units, ["leaves"] = Leaves };

    /// <summary>IDs whose hash differs from the tree of the previous manifest.</summary>
    public List<string> ChangedSince(Map old)
    {
        var before = Merge(old.MapOrEmpty("units"), old.MapOrEmpty("leaves"));
        var now = Merge(Units, Leaves);
        return [.. before.Keys.Union(now.Keys).Where(k => !Value.Same(before.Get(k), now.Get(k))).Order(CodePointComparer.Instance)];
    }

    private static Map Merge(Map a, Map b)
    {
        var all = new Map(a);
        foreach (var (k, v) in b) all[k] = v;
        return all;
    }

    /// <summary>Hashes of every shared unit a story can depend on.</summary>
    public IEnumerable<string> DependenciesOf(Model model, Map story)
    {
        var uses = story.ListOrEmpty("uses").Select(model.NameOf).ToHashSet();
        IEnumerable<Map> shared =
        [
            .. model.Entities.Where(e => uses.Contains(e.Key)).Select(e => e.Value),
            .. model.Flows.Where(f => uses.Contains(f.Str("entity"))),
            .. model.Actors.Values,
            .. model.Terms,
        ];
        return shared.Select(u => Units.Str(u.Str("id"))).Order(CodePointComparer.Instance)
            .Append(Normalizer.Hash(Content(model.Constants)));
    }
}
