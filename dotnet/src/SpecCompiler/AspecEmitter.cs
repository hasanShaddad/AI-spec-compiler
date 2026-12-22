namespace SpecCompiler;

/// <summary>Agent-language emitter (languages.md, section 2). Pure function of the IR.</summary>
internal sealed class AspecEmitter
{
    private readonly Map _ir;
    private readonly Dictionary<string, string> _entity;
    private readonly Dictionary<string, string> _actor;
    private readonly Dictionary<string, Map> _rules;

    public AspecEmitter(Map ir)
    {
        _ir = ir;
        _entity = ir.Maps("entities").ToDictionary(e => e.Str("id"), e => e.Str("name"));
        _actor = ir.Maps("actors").ToDictionary(a => a.Str("id"), a => a.Str("name"));
        _rules = ir.Maps("rules").ToDictionary(r => r.Str("id"));
    }

    /// <summary>STORY-014 gives S14, RULE-031 gives R31, FLOW-001 gives F1.</summary>
    public static string Short(string id)
    {
        string[] parts = id.Split('-');
        string kind = parts[0] switch { "STORY" => "S", "RULE" => "R", "FLOW" => "F", var other => other };
        return kind + PyText.Str(StoryCompiler.DigitsIn(parts[1]));
    }

    // ---- expressions ---------------------------------------------------
    private static string Path(string path, string home) =>
        home.Length > 0 && path.StartsWith(home + ".", StringComparison.Ordinal) ? path[(home.Length + 1)..] : path;

    private static string Operand(object? v, string home) => v switch
    {
        Map m => Path(m.Str("ref"), home),
        bool b => b ? "true" : "false",
        _ => PyText.Str(v),
    };

    private string Predicate(Map p, string home, bool nested = false)
    {
        if (p.ContainsKey("always")) return "always";
        if (p.ContainsKey("all")) return string.Join(" & ", p.Maps("all").Select(x => Predicate(x, home, true)));
        if (p.ContainsKey("any"))
        {
            string s = string.Join(" | ", p.Maps("any").Select(x => Predicate(x, home, true)));
            return nested ? $"({s})" : s;
        }
        if (p.ContainsKey("not")) return $"!({Predicate(p.Obj("not"), home)})";
        if (p.ContainsKey("actorIs")) return $"actor={_actor[p.Str("actorIs")]}";
        if (p.ContainsKey("notified")) return $"notified {_actor[p.Str("notified")]}";
        string left = Path(p.Str("left"), home), op = p.Str("op");
        return op switch
        {
            "in" => $"{left} in ({string.Join(',', p.List("right").Select(v => Operand(v, home)))})",
            "exists" => $"{left} exists",
            "==" => $"{left}={Operand(p["right"], home)}",
            "!=" => $"{left}!={Operand(p["right"], home)}",
            _ => $"{left} {op} {Operand(p["right"], home)}",
        };
    }

    private string Predicates(Map node, string key, string home) =>
        string.Join("; ", node.Maps(key).Select(p => Predicate(p, home)));

    private string Effect(Map e, string home)
    {
        if (e.ContainsKey("set")) return $"{Path(e.Str("set"), home)}={Operand(e["value"], home)}";
        if (e.ContainsKey("notify")) return $"notify {_actor[e.Str("notify")]}";
        if (e.ContainsKey("increase")) return $"{Path(e.Str("increase"), home)}+={Operand(e["by"], home)}";
        if (e.ContainsKey("decrease")) return $"{Path(e.Str("decrease"), home)}-={Operand(e["by"], home)}";
        return $"create {_entity[e.Str("create")]}";
    }

    // ---- shared prefix -------------------------------------------------
    private string PrefixBody()
    {
        var lines = new List<string>();
        foreach (var e in _ir.Maps("entities"))
        {
            lines.Add($"entity {e.Str("name")}");
            foreach (var a in e.Maps("attributes"))
            {
                string type = a.Str("type") switch
                {
                    "enum" => $"enum({string.Join(',', a.Strings("values"))})",
                    "ref" => $"ref({_entity[a.Str("target")]})",
                    var t => t,
                };
                string line = $"  {a.Str("name")}: {type}{(Value.Truthy(a["required"]) ? "!" : "")}";
                if (a.ContainsKey("min")) line += $" >={a.Str("min")}";
                if (a.ContainsKey("max")) line += $" <={a.Str("max")}";
                lines.Add(line);
            }
        }
        lines.Add("");
        foreach (var a in _ir.Maps("actors"))
        {
            string can = string.Join(", ", a.Strings("permissions"));
            lines.Add(can.Length > 0 ? $"actor {a.Str("name")} can {can}" : $"actor {a.Str("name")}");
        }
        foreach (var f in _ir.Maps("flows"))
        {
            string home = _entity[f.Str("entity")];
            lines.Add("");
            lines.Add($"flow {home}.{f.Str("stateAttribute")} from {f.Str("initial")} end {string.Join(',', f.Strings("terminal"))}");
            foreach (var t in f.Maps("transitions"))
            {
                string who = t.ContainsKey("actor") ? $"[{_actor[t.Str("actor")]}]" : "";
                string guard = t.ContainsKey("guard") ? $" if {Predicate(t.Obj("guard"), home)}" : "";
                lines.Add($"  {t.Str("from")} -{t.Str("event")}{who}-> {t.Str("to")}{guard}");
            }
        }
        var extra = Extra().ToList();
        if (extra.Count > 0) lines.Add("");
        return string.Join('\n', lines.Concat(extra)) + "\n";
    }

    /// <summary>Project-wide limits: NFRs, constraints and what is out of scope.</summary>
    private IEnumerable<string> Extra()
    {
        List<Map> reqs = [.. _ir.MapsOrEmpty("requirements")];
        foreach (var r in reqs.Where(r => r.Str("status") == "active"))
        {
            if (r.Str("type") == "nfr" && r.ContainsKey("measure"))
            {
                var m = r.Obj("measure");
                string on = Value.Truthy(m.Get("applies_to")) ? $" on {m.Str("applies_to")}" : "";
                yield return $"nfr {r.Str("id")} {m.Str("metric")} {m.Str("op")} {m.Str("value")} {m.Str("unit")}{on}";
            }
            else if (r.Str("type") == "constraint") yield return $"constraint {r.Str("id")} \"{r.Str("text")}\"";
        }
        foreach (string x in _ir.MapOrEmpty("brd").StringsOrEmpty("outOfScope")) yield return $"out \"{x}\"";
        foreach (var r in reqs.Where(r => r.Str("status") == "deferred")) yield return $"out {r.Str("id")} \"{r.Str("text")}\"";
    }

    public (string Text, string Hash) Prefix()
    {
        string body = PrefixBody(), hash = Normalizer.ShortHash(body);
        return ($"aspec 1.0 prefix {hash}\n\n{body}", hash);
    }

    // ---- a BRD on its own ----------------------------------------------
    /// <summary>The BRD without stories (languages.md, section 2.3).</summary>
    public string Brd()
    {
        var brd = _ir.Obj("brd");
        string version = brd.Str("version");
        List<string> lines = [$"brd {brd.Str("id")} \"{brd.Str("title")}\"" + (version.Length > 0 ? $" version \"{version}\"" : "")];
        lines.AddRange(brd.Maps("sections").Select(x => $"section {x.Str("id")} \"{x.Str("title")}\""));
        List<string> requirements =
        [
            .. _ir.Maps("requirements").Where(r => r.Str("status") == "active" && r.Str("type") is not ("nfr" or "constraint")).Select(r =>
                $"req {r.Str("id")} {r.Str("type")}"
                + (r.ContainsKey("priority") ? $" {r.Str("priority")}" : "")
                + (r.ContainsKey("section") ? $" in {r.Str("section")}" : "")
                + $" \"{string.Join(' ', PyText.Split(r.Str("text")))}\""),
        ];
        foreach (var group in (List<string>[])[requirements, [.. Extra()]])
            if (group.Count > 0) lines.AddRange(["", .. group]);
        string body = string.Join('\n', lines) + "\n";
        return $"aspec 1.0 brd {Normalizer.ShortHash(body)}\n\n{body}";
    }

    // ---- one story -----------------------------------------------------
    private IEnumerable<string> RuleLines(Map r)
    {
        string home = _entity[r.Str("entity")];
        string head = $"rule {Short(r.Str("id"))} on {home}";
        var trigger = r.MapOrEmpty("trigger");
        if (trigger.Count > 0)
        {
            head += $" when {trigger.Str("event").Split('.')[1]}";
            if (Value.Truthy(trigger.Get("actor"))) head += $"[{_actor[trigger.Str("actor")]}]";
        }
        yield return head;
        foreach (var row in r.Maps("rows"))
            yield return $"  {Predicate(row.Obj("when"), home)} -> {string.Join("; ", row.Maps("then").Select(e => Effect(e, home)))}";
    }

    public string Story(Map s, string prefixHash)
    {
        var uses = s.Obj("uses");
        List<string> entities = [.. uses.Strings("entities").Select(e => _entity[e])], rules = [.. uses.Strings("rules")];
        string home = entities.FirstOrDefault() ?? "";
        var lines = new List<string>();
        foreach (string rid in rules)
        {
            lines.AddRange(RuleLines(_rules[rid]));
            lines.Add("");
        }
        lines.Add($"story {Short(s.Str("id"))} \"{s.Str("title")}\" as {_actor[s.Str("actor")]}");
        lines.Add($"  uses {string.Join(", ", entities.Concat(rules.Select(Short)))}");
        if (Value.Truthy(s.Get("covers"))) lines.Add($"  covers {string.Join(", ", s.Strings("covers"))}");
        if (s.List("requires").Count > 0) lines.Add($"  requires {Predicates(s, "requires", home)}");
        lines.Add($"  ensures {Predicates(s, "ensures", home)}");
        foreach (var ac in s.Maps("acceptance"))
        {
            string given = string.Join(", ", ac.Maps("given").Select(g => $"{Path(g.Str("path"), home)}={Operand(g["value"], home)}"));
            lines.Add($"  accept AC{ac.Str("id").Split('-')[^1]}: {given}; {ac.Str("when").Split('.')[1]} => {Predicates(ac, "then", home)}");
        }
        if (Value.Truthy(s.Get("nonGoals"))) lines.Add($"  out {string.Join(", ", s.Strings("nonGoals"))}");
        string body = string.Join('\n', lines) + "\n";
        return $"aspec 1.0 story {Normalizer.ShortHash(body)} needs {prefixHash}\n\n{body}";
    }
}
