using Microsoft.Z3;

namespace SpecCompiler;

/// <summary>Validation passes (compiler-logic.md, section 8). Deterministic; no language model.</summary>
internal sealed class Validator
{
    private readonly Map _ir;
    private readonly IrIndex _ix;
    private readonly List<Map> _out = [];

    private Validator(Map ir) => (_ir, _ix) = (ir, new IrIndex(ir));

    /// <summary>Run the passes in order. A group runs only if the groups before it are clean.</summary>
    public static List<Map> Validate(Map ir)
    {
        var diags = SchemaValidator.ForIr().Validate(ir)
            .Select(e => Diag("E-SCHEMA", "ir", $"{e.Path}: {PyText.Truncate(e.Message, 160)}")).ToList();
        if (diags.Count > 0) return diags;

        var v = new Validator(ir);
        Action[][] groups =
        [
            [v.CheckReferencesAndTypes, v.CheckCoverage],
            [v.CheckRules, v.CheckFlows, v.CheckProvenance],
            [v.CheckEnsures, v.CheckAcceptance],
        ];
        foreach (var group in groups)
        {
            foreach (var pass in group) pass();
            if (v._out.Any(IsError)) break;
        }
        return v._out;
    }

    public static bool IsError(Map diag) => diag.Str("severity") == "error";

    private static Map Diag(string code, string node, string message, string? span = null, Map? example = null, string severity = "error")
    {
        var d = new Map { ["code"] = code, ["severity"] = severity, ["node_id"] = node, ["message"] = message };
        if (span is not null) d["source_span"] = span;
        if (example is not null) d["counter_example"] = example;
        return d;
    }

    private void Error(string code, string node, string message, string? span = null, Map? example = null) =>
        _out.Add(Diag(code, node, message, span, example));

    private void Warn(string code, string node, string message) => _out.Add(Diag(code, node, message, severity: "warning"));

    // ---- passes 2 and 3: references and types --------------------------
    private void CheckValue(string path, object? value, string node, string what)
    {
        if (_ix.Attribute(path) is not { } a) { Error("E-REF", node, $"{what}: unknown attribute {path}"); return; }
        string type = a.Str("type");
        if (IrIndex.RefOf(value) is { } other)
        {
            if (_ix.Attribute(other) is not { } b) Error("E-REF", node, $"{what}: unknown attribute {other}");
            else if (IrIndex.IsNumeric(type) != IrIndex.IsNumeric(b.Str("type")))
                Error("E-TYPE", node, $"{what}: {path} ({type}) compared with {other} ({b.Str("type")})");
            return;
        }
        if (IrIndex.IsNumeric(type))
        {
            if (!Value.IsNumber(value)) Error("E-TYPE", node, $"{what}: {path} is {type}, got '{PyText.Str(value)}'");
            else if ((a.ContainsKey("min") && Value.Compare(value, a["min"]) < 0) || (a.ContainsKey("max") && Value.Compare(value, a["max"]) > 0))
                Error("E-TYPE", node, $"{what}: {PyText.Str(value)} is outside the bounds of {path}");
        }
        else if (type == "bool" && value is not bool)
            Error("E-TYPE", node, $"{what}: {path} is bool, got '{PyText.Str(value)}'");
        else if (type == "enum" && !a.List("values").Any(x => Value.Same(x, value)))
            Error("E-TYPE", node, $"{what}: '{PyText.Str(value)}' is not a value of {path} ({string.Join(", ", a.Strings("values"))})");
    }

    private void CheckPredicate(Map pred, string node, string what)
    {
        foreach (var c in IrIndex.Comparisons(pred))
        {
            string left = c.Str("left"), op = c.Str("op");
            if (_ix.Attribute(left) is not { } a) { Error("E-REF", node, $"{what}: unknown attribute {left}"); continue; }
            if (op is "<" or "<=" or ">" or ">=" && !IrIndex.IsNumeric(a.Str("type")))
                Error("E-TYPE", node, $"{what}: '{op}' needs a number, {left} is {a.Str("type")}");
            if (op == "in")
                foreach (object? v in c.List("right")) CheckValue(left, v, node, what);
            else if (c.ContainsKey("right")) CheckValue(left, c["right"], node, what);
        }
    }

    private void CheckReferencesAndTypes()
    {
        var seen = new HashSet<string>();
        foreach (string kind in (string[])["terms", "actors", "entities", "rules", "flows", "stories", "openQuestions"])
            foreach (var n in _ir.Maps(kind))
                if (!seen.Add(n.Str("id"))) Error("E-DUP-ID", n.Str("id"), "duplicate ID");

        var events = Actions();
        foreach (var a in _ir.Maps("actors"))
            foreach (string p in a.Strings("permissions").Where(p => !events.Contains(p)))
                Error("E-REF", a.Str("id"), $"permission {p} names no declared event");

        foreach (var r in _ir.Maps("rules"))
            foreach (var (i, row) in r.Maps("rows").Index())
            {
                string rid = r.Str("id"), what = $"row {i + 1}";
                CheckPredicate(row.Obj("when"), rid, what);
                foreach (var e in row.Maps("then"))
                {
                    if (e.ContainsKey("set")) CheckValue(e.Str("set"), e["value"], rid, what);
                    foreach (string k in (string[])["increase", "decrease"])
                    {
                        if (!e.ContainsKey(k)) continue;
                        if (!IsNumericAttribute(e.Str(k)))
                            Error("E-TYPE", rid, $"{what}: {k} needs a numeric attribute, got {e.Str(k)}");
                        if (IrIndex.RefOf(e["by"]) is { } by ? !IsNumericAttribute(by) : !Value.IsNumber(e["by"]))
                            Error("E-TYPE", rid, $"{what}: {k} needs a numeric amount");
                    }
                }
            }

        foreach (var f in _ir.Maps("flows"))
            foreach (var t in f.Maps("transitions").Where(t => t.ContainsKey("guard")))
                CheckPredicate(t.Obj("guard"), f.Str("id"), $"transition {t.Str("from")}->{t.Str("to")}");

        foreach (var s in _ir.Maps("stories"))
        {
            string sid = s.Str("id");
            foreach (string rid in s.Obj("uses").Strings("rules").Where(r => !_ix.Rule.ContainsKey(r)))
                Error("E-REF", sid, $"unknown rule {rid}");
            foreach (string key in (string[])["requires", "ensures"])
                foreach (var p in s.Maps(key)) CheckPredicate(p, sid, key);
            foreach (var ac in s.Maps("acceptance"))
            {
                foreach (var g in ac.Maps("given")) CheckValue(g.Str("path"), g["value"], ac.Str("id"), "given");
                foreach (var p in ac.Maps("then")) CheckPredicate(p, ac.Str("id"), "then");
            }
        }
    }

    private bool IsNumericAttribute(string path) => _ix.Attribute(path) is { } a && IrIndex.IsNumeric(a.Str("type"));

    /// <summary>Every "Entity.event" that some flow declares.</summary>
    private HashSet<string> Actions() =>
        [.. _ir.Maps("flows").SelectMany(f => f.Maps("transitions").Select(t => $"{_ix.EntityName(f.Str("entity"))}.{t.Str("event")}"))];

    // ---- passes 4 and 5: decision tables -------------------------------
    /// <summary>What is known when a rule fires: the owning story's 'requires' and the trigger's actor.</summary>
    private (List<BoolExpr> Known, List<Map> Requires) ContextOf(SmtEncoder enc, Context ctx, Map rule)
    {
        List<Map> requires = _ix.Owner.TryGetValue(rule.Str("id"), out var story) ? [.. story.Maps("requires")] : [];
        var known = requires.ConvertAll(p => enc.Predicate(p));
        var trigger = rule.MapOrEmpty("trigger");
        if (Value.Truthy(trigger.Get("actor"))) known.Add(ctx.MkEq(enc.ActorVar, enc.Code(trigger.Str("actor"))));
        return (known, requires);
    }

    private void CheckRules()
    {
        using var ctx = new Context();
        List<Map> all = [.. _ir.Maps("rules")];
        foreach (var r in all)
        {
            string rid = r.Str("id");
            var enc = new SmtEncoder(_ix, ctx);
            List<Map> rows = [.. r.Maps("rows")];
            var whens = rows.ConvertAll(row => enc.Predicate(row.Obj("when")));
            var (known, requires) = ContextOf(enc, ctx, r);
            List<BoolExpr> domain = [.. enc.Domain(IrIndex.PathsOf(rows.Select(x => x.Obj("when")).Concat(requires))), .. known];
            for (int i = 0; i < rows.Count; i++)
                for (int j = i + 1; j < rows.Count; j++)
                {
                    if (Value.Same(rows[i]["then"], rows[j]["then"])) continue;
                    var (overlap, example) = enc.Solve([.. domain, whens[i], whens[j]]);
                    if (overlap == Status.SATISFIABLE)
                        Error("E-RULE-OVERLAP", rid, $"rows {i + 1} and {j + 1} both apply but give different results", example: example);
                    else if (overlap == Status.UNKNOWN)
                        Warn("W-UNKNOWN", rid, $"could not decide overlap of rows {i + 1} and {j + 1}");
                }
            var (gap, missing) = enc.Solve([.. domain, enc.Not(enc.Or(whens))]);
            if (gap == Status.SATISFIABLE) Error("E-RULE-GAP", rid, "no row covers this case", example: missing);
            else if (gap == Status.UNKNOWN) Warn("W-UNKNOWN", rid, "could not decide completeness");
        }

        // Two rules that answer the same event must not disagree.
        var triggered = all.Where(r => r.ContainsKey("trigger")).ToList();
        for (int a = 0; a < triggered.Count; a++)
            for (int b = a + 1; b < triggered.Count; b++)
                CheckConflict(ctx, triggered[a], triggered[b]);
    }

    private void CheckConflict(Context ctx, Map r1, Map r2)
    {
        string ev = r1.Obj("trigger").Str("event");
        if (ev != r2.Obj("trigger").Str("event")) return;
        var enc = new SmtEncoder(_ix, ctx);
        var (known1, requires1) = ContextOf(enc, ctx, r1);
        var (known2, requires2) = ContextOf(enc, ctx, r2);
        foreach (var (i, x) in r1.Maps("rows").Index())
            foreach (var (j, y) in r2.Maps("rows").Index())
            {
                if (Value.Same(x["then"], y["then"])) continue;
                Map p = x.Obj("when"), q = y.Obj("when");
                var domain = enc.Domain(IrIndex.PathsOf([p, q, .. requires1, .. requires2]));
                var (status, example) = enc.Solve([.. domain, .. known1, .. known2, enc.Predicate(p), enc.Predicate(q)]);
                string pair = $"row {i + 1} and {r2.Str("id")} row {j + 1}";
                if (status == Status.SATISFIABLE)
                    Error("E-RULE-CONFLICT", r1.Str("id"), $"{pair} both answer {ev} with different results", example: example);
                else if (status == Status.UNKNOWN)
                    Warn("W-UNKNOWN", r1.Str("id"), $"could not decide whether {pair} conflict");
            }
    }

    // ---- passes 6, 7, 8: flows and permissions -------------------------
    private void CheckFlows()
    {
        foreach (var f in _ir.Maps("flows"))
        {
            string fid = f.Str("id"), initial = f.Str("initial"), stateName = f.Str("stateAttribute");
            if (!_ix.Entity.TryGetValue(f.Str("entity"), out var entity)
                || entity.Maps("attributes").FirstOrDefault(a => a.Str("name") == stateName) is not { } attribute
                || attribute.Str("type") != "enum")
            {
                Error("E-FLOW-STATE", fid, $"state attribute {stateName} must be an enum attribute");
                continue;
            }
            string entityName = entity.Str("name");
            var states = f.Strings("states").ToHashSet();
            var terminal = f.Strings("terminal").ToHashSet();
            List<Map> transitions = [.. f.Maps("transitions")];

            foreach (string s in Ordered(states.Except(attribute.Strings("values"))))
                Error("E-FLOW-STATE", fid, $"state {s} is not a value of {entityName}.{stateName}");
            foreach (string s in f.Strings("terminal").Prepend(initial).Concat(transitions.SelectMany(t => new[] { t.Str("from"), t.Str("to") })))
                if (!states.Contains(s)) Error("E-FLOW-STATE", fid, $"undeclared state {s}");

            var reached = new HashSet<string> { initial };
            var todo = new Stack<string>(reached);
            while (todo.TryPop(out var cur))
                foreach (var t in transitions.Where(t => t.Str("from") == cur))
                    if (reached.Add(t.Str("to"))) todo.Push(t.Str("to"));
            foreach (string s in Ordered(states.Except(reached)))
                Error("E-FLOW-UNREACH", fid, $"state {s} can never be reached from {initial}");
            foreach (string s in Ordered(states.Except(terminal)).Where(s => transitions.All(t => t.Str("from") != s)))
                Error("E-FLOW-DEAD", fid, $"state {s} is not terminal but has no way out");

            foreach (var t in transitions)
            {
                string action = $"{entityName}.{t.Str("event")}";
                if (t.ContainsKey("actor") && !May(t.Str("actor"), action))
                    Error("E-PERM", fid, $"{_ix.Actor[t.Str("actor")].Str("name")} performs {action} without that permission");
                if (!_ix.Actor.Keys.Any(a => May(a, action)))
                    Error("E-PERM", fid, $"no actor may perform {action}");
            }
        }

        foreach (var r in _ir.Maps("rules").Where(r => r.ContainsKey("trigger")))
        {
            var trigger = r.Obj("trigger");
            string rid = r.Str("id"), action = trigger.Str("event");
            var (entityName, ev) = Model.SplitPath(action);
            if (trigger.ContainsKey("actor") && !May(trigger.Str("actor"), action))
                Error("E-PERM", rid, $"{_ix.Actor[trigger.Str("actor")].Str("name")} triggers {action} without that permission");
            foreach (var f in _ir.Maps("flows").Where(f => _ix.EntityName(f.Str("entity")) == entityName))
            {
                string statePath = $"{entityName}.{f.Str("stateAttribute")}";
                foreach (var (i, row) in r.Maps("rows").Index())
                    foreach (var e in row.Maps("then"))
                    {
                        if (e.Get("set") as string != statePath || e["value"] is Map) continue;
                        if (!f.Maps("transitions").Any(t => t.Str("event") == ev && Value.Same(t["to"], e["value"])))
                            Error("E-FLOW-RULE", rid, $"row {i + 1} sets {statePath} to {PyText.Str(e["value"])}, but {f.Str("id")} has no '{ev}' transition to it");
                    }
            }
        }
    }

    private bool May(string actorId, string action) => _ix.Actor[actorId].Strings("permissions").Contains(action);

    private static IEnumerable<string> Ordered(IEnumerable<string> xs) => xs.Order(CodePointComparer.Instance);

    // ---- pass 9: contracts ---------------------------------------------
    private void CheckEnsures()
    {
        using var ctx = new Context();
        foreach (var s in _ir.Maps("stories"))
            foreach (string rid in s.Obj("uses").Strings("rules"))
                foreach (var (i, row) in _ix.Rule[rid].Maps("rows").Index())
                {
                    var enc = new SmtEncoder(_ix, ctx);
                    Map when = row.Obj("when");
                    List<Map> then = [.. row.Maps("then")], ensures = [.. s.Maps("ensures")];
                    var (known, requires) = ContextOf(enc, ctx, _ix.Rule[rid]);
                    var after = enc.Apply(then);
                    var paths = IrIndex.PathsOf([.. requires, .. ensures, when]).Concat(IrIndex.EffectPaths(then));
                    List<BoolExpr> given = [.. enc.Domain(paths), .. known, enc.Predicate(when)];

                    var (status, example) = enc.Solve([.. given, enc.Not(enc.And(ensures.Select(p => enc.Predicate(p, after))))]);
                    if (status == Status.SATISFIABLE)
                        Error("E-ENSURES", s.Str("id"), $"'ensures' does not hold after {rid} row {i + 1}", example: example);
                    else if (status == Status.UNKNOWN)
                        Warn("W-UNKNOWN", s.Str("id"), $"could not decide 'ensures' for {rid} row {i + 1}");

                    foreach (var (path, value) in after.Values)   // a result must stay inside the attribute's bounds
                    {
                        var violations = enc.Violations(path, value);
                        if (violations.Count == 0) continue;
                        (status, example) = enc.Solve([.. given, enc.Or(violations)]);
                        if (status == Status.SATISFIABLE)
                            Error("E-BOUND", rid, $"row {i + 1} can push {path} outside its bounds", example: example);
                        else if (status == Status.UNKNOWN)
                            Warn("W-UNKNOWN", rid, $"could not decide whether row {i + 1} keeps {path} inside its bounds");
                    }
                }
    }

    // ---- pass 10: acceptance, by direct evaluation ---------------------
    private void CheckAcceptance()
    {
        foreach (var s in _ir.Maps("stories"))
        {
            var rules = s.Obj("uses").Strings("rules").Select(rid => _ix.Rule[rid]).ToList();
            if (s.List("acceptance").Count == 0) Error("E-NO-AC", s.Str("id"), "story has no acceptance criteria");
            foreach (var ac in s.Maps("acceptance"))
            {
                string id = ac.Str("id"), ev = ac.Str("when");
                var run = new AcceptanceRun(ac);
                List<object?> contradicted;
                try
                {
                    foreach (var r in rules.Where(r => r.MapOrEmpty("trigger").Get("event") as string == ev)) run.Fire(r);
                    if (!run.Fired)
                    {
                        Error("E-AC-CONTRA", id, $"no rule row fires for {ev} with the given values");
                        continue;
                    }
                    contradicted = [.. ac.Maps("then").Where(p => !run.Holds(p, strict: false))];
                }
                catch (MissingInputException e)
                {
                    Error("E-AC-INCOMPLETE", id, $"'Given' must also set {e.Message}");
                    continue;
                }
                if (contradicted.Count > 0)
                    Error("E-AC-CONTRA", id, "expected result contradicts the rules", example: new Map
                    {
                        ["expected"] = contradicted, ["actual"] = run.State, ["notified"] = run.Notified.ToList<object?>(),
                    });
            }
        }
    }

    // ---- pass 11: provenance -------------------------------------------
    private void CheckProvenance()
    {
        Visit(_ir, "ir");
        foreach (var q in _ir.Maps("openQuestions").Where(q => q["blocking"] is true))
            Error("E-FREE-TEXT", q.Str("about"), q.Str("text"), q.Obj("provenance").Str("source"));

        void Visit(object? node, string owner)
        {
            if (node is Map m)
            {
                if (m.Get("id") is string id) owner = id;
                if (m.Get("provenance") is Map p && p.Get("kind") as string == "inferred" && !Value.Truthy(p.Get("confirmedBy")))
                    Error("E-INFERRED", owner, "inferred node needs confirmation", p.Str("source"));
                foreach (object? v in m.Values) Visit(v, owner);
            }
            else if (node is List<object?> l)
                foreach (object? v in l) Visit(v, owner);
        }
    }

    // ---- BRD coverage and traceability ---------------------------------
    private void CheckCoverage()
    {
        if (!_ir.ContainsKey("requirements")) return;
        List<Map> reqs = [.. _ir.Maps("requirements")], stories = [.. _ir.Maps("stories")];
        var known = reqs.Select(r => r.Str("id")).ToHashSet();
        var covered = new Dictionary<string, List<string>>();
        foreach (var s in stories)
        {
            string sid = s.Str("id");
            List<string> covers = [.. s.StringsOrEmpty("covers")];
            if (covers.Count == 0) Warn("W-STORY-NO-REQ", sid, "story covers no requirement of the BRD");
            foreach (string rid in covers)
            {
                if (!known.Contains(rid)) Error("E-REF", sid, $"covers unknown requirement {rid}");
                if (!covered.TryGetValue(rid, out var by)) covered[rid] = by = [];
                by.Add(sid);
            }
        }

        var sections = _ir.MapOrEmpty("brd").MapsOrEmpty("sections").Select(x => x.Str("id")).ToHashSet();
        var actions = Actions();
        foreach (var r in reqs)
        {
            string id = r.Str("id"), type = r.Str("type");
            if (Value.Truthy(r.Get("section")) && !sections.Contains(r.Str("section")))
                Error("E-REF", id, $"unknown section {r.Str("section")}");
            if (r.Str("status") == "deferred")
            {
                if (covered.TryGetValue(id, out var by)) Warn("W-DEFERRED-COVERED", id, $"deferred, yet covered by {string.Join(", ", by)}");
                continue;
            }
            if (type is "functional" or "business_rule" && !covered.ContainsKey(id))
                Error("E-REQ-UNCOVERED", id, $"no story covers this {type.Replace('_', ' ')} requirement: {r.Str("text")}");
            if (type != "nfr") continue;
            if (!r.ContainsKey("measure"))
                Error("E-NFR-UNMEASURABLE", id, "a non-functional requirement needs a measure (metric, op, value, unit)");
            else if (r.Obj("measure").Get("applies_to") is string { Length: > 0 } target && !actions.Contains(target) && !_ix.HasEntityName(target))
                Error("E-REF", id, $"measure applies to unknown '{target}'");
        }

        var used = stories.SelectMany(s => s.Obj("uses").Strings("entities")).ToHashSet();
        foreach (var e in _ir.Maps("entities").Where(e => !used.Contains(e.Str("id"))))
            Warn("W-UNUSED-ENTITY", e.Str("id"), $"no story uses {e.Str("name")}");
        var triggered = _ir.Maps("rules").Where(r => r.ContainsKey("trigger")).Select(r => r.Obj("trigger").Str("event"));
        foreach (string a in Ordered(actions.Except(triggered)))
            Warn("W-EVENT-NO-STORY", "flows", $"no story says what happens on {a}");
    }
}
