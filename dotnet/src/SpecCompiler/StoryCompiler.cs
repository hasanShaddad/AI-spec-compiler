using System.Globalization;
using System.Numerics;

namespace SpecCompiler;

/// <summary>Lowers parsed sentences to IR nodes with IDs and provenance (compiler-logic.md, section 7).</summary>
internal static class StoryCompiler
{
    /// <summary>One story file to the IR fragment {story, rules, questions, diagnostics}.</summary>
    public static Map CompileStory(Model model, string fileName, Map raw)
    {
        string sid = raw.Str("id");
        string number = DigitsOf(sid).ToString("000", CultureInfo.InvariantCulture);
        string src = $"stories/{fileName}";
        List<object?> diags = [], questions = [];

        void Problem(SentenceException e, string span, object? sentence)
        {
            string text = PyText.Str(sentence);
            if (e is ParseException)
                questions.Add(new Map
                {
                    ["id"] = $"Q-{number}{questions.Count + 1:00}", ["about"] = sid, ["blocking"] = true,
                    ["text"] = $"Not in the controlled language ({e.Message}): {text}", ["provenance"] = Model.Provenance(span),
                });
            diags.Add(Diag(e.Code, sid, span, $"{e.Message} in: {text}"));
        }

        string actor = model.NameOf(raw.Need("actor"));
        if (!model.Actors.ContainsKey(actor))
            diags.Add(Diag("E-REF", sid, $"{src}#actor", $"unknown actor '{raw.Str("actor")}'"));
        List<string> uses = [.. raw.ListOrEmpty("uses").Select(model.NameOf)];
        foreach (string u in uses.Where(u => !model.Entities.ContainsKey(u)))
            diags.Add(Diag("E-REF", sid, $"{src}#uses", $"unknown entity '{u}'"));
        if (diags.Count > 0)
            return new Map { ["story"] = null, ["rules"] = new List<object?>(), ["questions"] = questions, ["diagnostics"] = diags };

        List<object?> ParseList(string key, Func<SentenceParser, object?, Map> parse)
        {
            var parsed = new List<object?>();
            var sentences = raw.ListOrEmpty(key);
            for (int i = 0; i < sentences.Count; i++)
                try { parsed.Add(parse(new SentenceParser(model, uses), sentences[i])); }
                catch (SentenceException e) { Problem(e, $"{src}#{key}[{i}]", sentences[i]); }
            return parsed;
        }

        var rules = new List<Map>();
        foreach (var (rid, value) in raw.MapOrEmpty("rules"))
        {
            var rows = new List<object?>();
            var inputs = new SortedSet<string>(CodePointComparer.Instance);
            Map? trigger = null;
            var sentences = Map.AsList(value, rid);
            for (int i = 0; i < sentences.Count; i++)
            {
                string span = $"{src}#rules/{rid}[{i}]";
                Map r;
                try { r = new SentenceParser(model, uses).Rule(sentences[i]); }
                catch (SentenceException e) { Problem(e, span, sentences[i]); continue; }
                if (rows.Count > 0 && !Value.Same(r["trigger"], trigger))
                {
                    diags.Add(Diag("E-RULE-TRIGGER", rid, span, "all sentences of one rule must share the same trigger"));
                    continue;
                }
                trigger = (Map?)r["trigger"];
                CollectPaths(r.Obj("when"), inputs);
                rows.Add(new Map { ["when"] = r["when"], ["then"] = r["then"], ["provenance"] = Model.Provenance(span) });
            }
            if (rows.Count == 0) continue;
            string entity = trigger?.Str("entity") ?? uses.FirstOrDefault()
                ?? throw new SourceException($"{rid} has no trigger, so the story must name an entity under 'uses'");
            var node = new Map
            {
                ["id"] = rid, ["entity"] = model.EntityId(entity), ["inputs"] = inputs.ToList<object?>(),
                ["rows"] = rows, ["provenance"] = Model.Provenance($"{src}#rules/{rid}"),
            };
            if (trigger is not null)
                node["trigger"] = new Map
                {
                    ["event"] = $"{entity}.{trigger.Str("event")}", ["actor"] = model.ActorId(trigger.Str("actor")),
                };
            rules.Add(node);
        }

        // Acceptance comes first: open questions are numbered in this order.
        var acceptance = ParseList("acceptance", (p, s) => p.Acceptance(s)).Select((a, i) =>
        {
            var ac = new Map { ["id"] = $"AC-{number}-{i + 1}" };
            foreach (var (k, v) in (Map)a!) ac[k] = v;
            return ac;
        }).ToList<object?>();
        var story = new Map
        {
            ["id"] = sid, ["title"] = raw.Str("title"), ["actor"] = model.ActorId(actor), ["goal"] = raw.Str("goal"),
            ["uses"] = new Map
            {
                ["entities"] = uses.Select(model.EntityId).ToList<object?>(),
                ["rules"] = Sorted(rules.Select(r => r.Str("id"))),
                ["flows"] = Sorted(model.Flows.Where(f => uses.Contains(f.Str("entity"))).Select(f => f.Str("id"))),
            },
            ["requires"] = ParseList("requires", (p, s) => p.Condition(s)),
            ["ensures"] = ParseList("ensures", (p, s) => p.Condition(s)),
            ["acceptance"] = acceptance,
            ["provenance"] = Model.Provenance(src),
        };
        if (Value.Truthy(raw.Get("covers"))) story["covers"] = Sorted(raw.Strings("covers"));
        if (Value.Truthy(raw.Get("non_goals"))) story["nonGoals"] = raw.Strings("non_goals").ToList<object?>();
        return new Map { ["story"] = story, ["rules"] = rules.ToList<object?>(), ["questions"] = questions, ["diagnostics"] = diags };
    }

    public static (List<object?> Flows, List<Map> Diagnostics) CompileFlows(Model model)
    {
        var flows = new List<Map>();
        var diags = new List<Map>();
        foreach (var f in model.Flows)
        {
            string fid = f.Str("id"), entity = f.Str("entity");
            var transitions = new List<object?>();
            foreach (var (i, t) in f.Maps("transitions").Index())
            {
                string span = $"model.yaml#flows/{fid}/transitions[{i}]";
                var node = new Map { ["from"] = t.Need("from"), ["to"] = t.Need("to"), ["event"] = t.Need("event") };
                if (Value.Truthy(t.Get("actor")))
                {
                    string a = model.NameOf(t["actor"]);
                    if (!model.Actors.ContainsKey(a))
                    {
                        diags.Add(Diag("E-REF", fid, span, $"unknown actor '{t.Str("actor")}'"));
                        continue;
                    }
                    node["actor"] = model.ActorId(a);
                }
                if (Value.Truthy(t.Get("if")))
                {
                    IEnumerable<string> scope = [entity, .. model.Entities.Keys.Where(e => e != entity)];
                    try { node["guard"] = new SentenceParser(model, scope).Condition(t["if"]); }
                    catch (SentenceException e)
                    {
                        diags.Add(Diag(e.Code, fid, span, $"{e.Message} in: {t.Str("if")}"));
                        continue;
                    }
                }
                transitions.Add(node);
            }
            flows.Add(new Map
            {
                ["id"] = f.Need("id"), ["entity"] = model.EntityId(entity), ["stateAttribute"] = f.Need("state"),
                ["states"] = f.List("states"), ["initial"] = f.Need("initial"), ["terminal"] = f.List("terminal"),
                ["transitions"] = transitions, ["provenance"] = Model.Provenance($"model.yaml#flows/{fid}"),
            });
        }
        return (Model.SortById(flows), diags);
    }

    /// <summary>The number in an ID: STORY-014 gives 14.</summary>
    public static BigInteger DigitsOf(string id)
    {
        string digits = string.Concat(id.Where(char.IsAsciiDigit));
        return digits.Length > 0
            ? BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture)
            : throw new SourceException($"ID '{id}' has no number");
    }

    private static void CollectPaths(Map pred, ISet<string> paths)
    {
        if (pred.ContainsKey("left"))
        {
            paths.Add(pred.Str("left"));
            if (pred.Get("right") is Map r) paths.Add(r.Str("ref"));
        }
        foreach (string k in (string[])["all", "any"])
            foreach (var p in pred.MapsOrEmpty(k)) CollectPaths(p, paths);
    }

    private static List<object?> Sorted(IEnumerable<string> items) => items.Order(CodePointComparer.Instance).ToList<object?>();

    private static Map Diag(string code, string node, string span, string message) => new()
    {
        ["code"] = code, ["severity"] = "error", ["node_id"] = node, ["source_span"] = span, ["message"] = message,
    };
}
