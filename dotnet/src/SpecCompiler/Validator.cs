using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Z3;

namespace SpecCompiler;

/// <summary>Validation passes (compiler-logic.md, section 8). Deterministic; no language model.</summary>
internal sealed partial class Validator
{
    private readonly Map _ir;
    private readonly IrIndex _ix;
    private readonly List<Map> _out = [];

    private readonly List<Map> _notes = [];
    private readonly Known _known;

    private Validator(Map ir, Known known) => (_ir, _known, _ix) = (ir, known, new IrIndex(ir, known));

    /// <summary>Run every pass on the parts of the IR that are sound. What was left out is reported as W-NOT-CHECKED.</summary>
    public static List<Map> Validate(Map ir, Known known)
    {
        var (schema, clean, sound) = CheckSchema(ir, known);
        var kept = clean.Maps("stories").Select(s => s.Str("id")).ToHashSet();
        known.Uncompiled.AddRange(ir.Maps("stories").Where(s => !kept.Contains(s.Str("id")))
            .Select(s => new Uncompiled(s.Str("id"), [.. s.StringsOrEmpty("covers")], IrIndex.At(s))));

        var v = new Validator(clean, known);
        v._out.AddRange(schema);
        foreach (string rid in ir.Maps("rules").Select(r => r.Str("id")).Where(r => !v._ix.Rule.ContainsKey(r))) v._ix.BadRules[rid] = v._ix.OwnerOf(rid);
        if (!v.CheckIds() || !sound)
        {
            known.Model = false;
            v.Note("model", "the stories, rules and flows, until the shared model is corrected", "model.yaml");
        }
        if (known.Model) v.CheckReferencesAndTypes();
        v.CheckCoverage([.. ir.MapsOrEmpty("requirements")]);
        if (known.Model)
        {
            v.CheckRules();
            v.CheckFlows();
        }
        v.CheckProvenance();
        if (known.Model)
        {
            v.CheckEnsures();
            v.CheckAcceptance();
            v.NoteSkipped();
        }
        return [.. v._out, .. v._notes];
    }

    public static bool IsError(Map diag) => diag.Str("severity") == "error";

    private void Report(string code, string node, string message, string? span, Map? example = null) =>
        _out.Add(Feedback.Diagnostic(code, node, message, span, example));

    private void Note(string node, string message, string? span)
    {
        var d = Feedback.Diagnostic(Feedback.NotChecked, node, message, span);
        if (!_notes.Any(n => Value.Same(n, d))) _notes.Add(d);
    }

    private static string At(Map node) => IrIndex.At(node);

    /// <summary>One note for each part whose checks did not run.</summary>
    private void NoteSkipped()
    {
        foreach (var u in _known.Uncompiled) Note(u.Id, "its rules, contracts and acceptance, until the errors of the story are corrected", u.Place);
        foreach (var f in _ir.Maps("flows").Where(f => _ix.BadFlows.Contains(f.Str("id"))))
            Note(f.Str("id"), "its states and transitions, until its errors are corrected", At(f));
        foreach (var s in _ir.Maps("stories"))
        {
            string sid = s.Str("id");
            if (_ix.NoRequires.Contains(sid))
            {
                Note(sid, "its rules, contracts and acceptance, until 'requires' is corrected", At(s));
                continue;
            }
            var uses = s.Obj("uses").Strings("rules").ToHashSet();
            foreach (string rid in Ordered(_ix.BadRules.Where(r => r.Value == sid || uses.Contains(r.Key)).Select(r => r.Key)))
                Note(rid, "its conflicts, gaps and contracts, and the acceptance items that use it, until its errors are corrected", $"{At(s)}#rules/{rid}");
        }
    }

    // ---- pass 1: schema ------------------------------------------------
    [GeneratedRegex(@"^\$\.(\w+)(?:\[([0-9]+)\])?(.*)\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex SchemaPlace();

    /// <summary>Wrong, but the node can still be read.</summary>
    [GeneratedRegex(@"^\.(?:id|title|goal|covers|acceptance|ensures|text|priority|section)\z")]
    private static partial Regex Harmless();

    /// <summary>IDs copied from another node: the error is reported there.</summary>
    [GeneratedRegex(@"^\.(?:actor|entity|trigger\.actor|uses\.\w+\[[0-9]+\]|transitions\[[0-9]+\]\.actor|attributes\[[0-9]+\]\.target)\z")]
    private static partial Regex Copied();

    /// <summary>The errors, the IR without the nodes that cannot be read, and whether the shared model is sound.</summary>
    private static (List<Map> Errors, Map Clean, bool Sound) CheckSchema(Map ir, Known known)
    {
        List<(string Kind, Map Error)> shared = [], own = [];
        var dropped = new HashSet<(string, int)>();
        foreach (var e in SchemaValidator.ForIr().Validate(ir))
        {
            var m = SchemaPlace().Match(e.Path);
            string kind = m.Groups[1].Value, rest = m.Groups[3].Value;
            int i = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : -1;
            var node = i >= 0 && ir.Get(kind) is List<object?> nodes ? (Map)nodes[i]! : null;
            var (name, span) = node is not null ? (node.Str("id"), At(node)) : kind switch
            {
                "project" => ("project", "model.yaml#project"),
                "brd" => (ir.Obj("brd").Str("id"), "brd.yaml"),
                _ => ("ir", (string?)null),
            };
            if (kind == "openQuestions" && known.Reported.Count > 0) continue;   // follows from a sentence or an ID that is reported already
            if (kind == "stories" && rest is ".acceptance" or ".ensures" && node!.List(rest[1..]).Count == 0
                && (rest == ".acceptance" || (known.Broken.TryGetValue(name, out var parts) && parts.Contains("ensures"))))
                continue;                                                        // E-NO-AC says it better; or the sentences are there, but wrong
            if (kind == "flows" && rest == ".transitions" && known.BrokenFlows.Contains(name)) continue;
            if (node is not null && Copied().IsMatch(rest)) continue;
            if (kind == "stories" && rest.StartsWith(".covers[", StringComparison.Ordinal) && ir.ContainsKey("requirements")) continue;   // CheckCoverage says it better
            var d = Feedback.Diagnostic("E-SCHEMA", name, $"{e.Path}: {PyText.Truncate(e.Message, 160)}", span);
            (kind is "actors" or "entities" or "flows" ? shared : own).Add((kind, d));
            if (kind == "rules" || (kind is "stories" or "requirements" && !Harmless().IsMatch(rest))) dropped.Add((kind, i));
        }
        if (shared.Count > 0) own.RemoveAll(e => e.Kind is "rules" or "stories" or "openQuestions");   // every use of a wrong name would be reported again
        var clean = new Map(ir);
        foreach (string kind in (string[])["rules", "stories", "requirements"])
            if (ir.ContainsKey(kind)) clean[kind] = ir.List(kind).Where((_, i) => !dropped.Contains((kind, i))).ToList();
        return ([.. shared.Concat(own).Select(e => e.Error)], clean, shared.Count == 0);
    }

    // ---- passes 2 and 3: references and types --------------------------
    /// <summary>Where a check looks: the node, a word for the message, and the place.</summary>
    private readonly record struct Spot(string Node, string What, string Span);

    private void Error(string code, Spot at, string message) => Report(code, at.Node, $"{at.What}: {message}", at.Span);

    private void CheckValue(string path, object? value, Spot at)
    {
        if (_ix.Attribute(path) is not { } a) { Error("E-REF", at, $"unknown attribute {path}"); return; }
        string type = a.Str("type");
        if (IrIndex.RefOf(value) is { } other)
        {
            if (_ix.Attribute(other) is not { } b) Error("E-REF", at, $"unknown attribute {other}");
            else if (IrIndex.IsNumeric(type) != IrIndex.IsNumeric(b.Str("type")))
                Error("E-TYPE", at, $"{path} ({type}) compared with {other} ({b.Str("type")})");
            return;
        }
        if (IrIndex.IsNumeric(type))
        {
            if (!Value.IsNumber(value)) Error("E-TYPE", at, $"{path} is {type}, got '{PyText.Str(value)}'");
            else if ((a.ContainsKey("min") && Value.Compare(value, a["min"]) < 0) || (a.ContainsKey("max") && Value.Compare(value, a["max"]) > 0))
                Error("E-TYPE", at, $"{PyText.Str(value)} is outside the bounds of {path}");
        }
        else if (type == "bool" && value is not bool)
            Error("E-TYPE", at, $"{path} is bool, got '{PyText.Str(value)}'");
        else if (type == "enum" && !a.List("values").Any(x => Value.Same(x, value)))
            Error("E-TYPE", at, $"'{PyText.Str(value)}' is not a value of {path} ({string.Join(", ", a.Strings("values"))})");
    }

    /// <summary>True when the predicate has no error.</summary>
    private bool CheckPredicate(Map pred, Spot at)
    {
        int before = _out.Count;
        foreach (var c in IrIndex.Comparisons(pred))
        {
            string left = c.Str("left"), op = c.Str("op");
            if (_ix.Attribute(left) is not { } a) { Error("E-REF", at, $"unknown attribute {left}"); continue; }
            if (op is "<" or "<=" or ">" or ">=" && !IrIndex.IsNumeric(a.Str("type")))
                Error("E-TYPE", at, $"'{op}' needs a number, {left} is {a.Str("type")}");
            if (op == "in")
                foreach (object? v in c.List("right")) CheckValue(left, v, at);
            else if (c.ContainsKey("right")) CheckValue(left, c["right"], at);
        }
        return _out.Count == before;
    }

    /// <summary>False when an ID of the shared model is repeated.</summary>
    private bool CheckIds()
    {
        var seen = new HashSet<string>();
        bool sound = true;
        foreach (string kind in (string[])["terms", "actors", "entities", "rules", "flows", "stories", "openQuestions"])
            foreach (var n in _ir.Maps(kind))
            {
                string id = n.Str("id");
                if (seen.Add(id)) continue;
                Report("E-DUP-ID", id, "duplicate ID", At(n));
                if (kind is "actors" or "entities" or "flows") sound = false;
                if (kind != "rules") continue;
                _ix.Repeated.Add(id);
                _ix.BadRules[id] = _ix.OwnerOf(id);
            }
        return sound;
    }

    private void CheckReferencesAndTypes()
    {
        HashSet<string> events = Actions(), open = OpenEntities();
        foreach (var a in _ir.Maps("actors"))
            foreach (string p in a.Strings("permissions").Where(p => !events.Contains(p) && !open.Contains(Model.SplitPath(p).Head)))
                Report("E-REF", a.Str("id"), $"permission {p} names no declared event", At(a));

        foreach (var r in _ir.Maps("rules"))
        {
            string rid = r.Str("id");
            int before = _out.Count;
            foreach (var (i, row) in r.Maps("rows").Index())
            {
                var at = new Spot(rid, $"row {i + 1}", At(row));
                CheckPredicate(row.Obj("when"), at);
                foreach (var e in row.Maps("then"))
                {
                    if (e.ContainsKey("set")) CheckValue(e.Str("set"), e["value"], at);
                    foreach (string k in (string[])["increase", "decrease"])
                    {
                        if (!e.ContainsKey(k)) continue;
                        if (!IsNumericAttribute(e.Str(k)))
                            Error("E-TYPE", at, $"{k} needs a numeric attribute, got {e.Str(k)}");
                        if (IrIndex.RefOf(e["by"]) is { } by ? !IsNumericAttribute(by) : !Value.IsNumber(e["by"]))
                            Error("E-TYPE", at, $"{k} needs a numeric amount");
                    }
                }
            }
            if (_out.Count > before) _ix.BadRules.TryAdd(rid, _ix.OwnerOf(rid));
        }

        foreach (var f in _ir.Maps("flows"))
            foreach (var (i, t) in f.Maps("transitions").Index().Where(t => t.Item.ContainsKey("guard")))
            {
                string fid = f.Str("id");
                // A transition that was left out moves the others, so then the place is the flow.
                string span = _known.BrokenFlows.Contains(fid) ? At(f) : $"{At(f)}/transitions[{i}]";
                if (!CheckPredicate(t.Obj("guard"), new(fid, $"transition {t.Str("from")}->{t.Str("to")}", span))) _ix.BadFlows.Add(fid);
            }

        foreach (var s in _ir.Maps("stories"))
        {
            string sid = s.Str("id");
            foreach (var (i, p) in s.Maps("requires").Index())
                if (!CheckPredicate(p, new(sid, "requires", _ix.Place(s, "requires", i)))) _ix.NoRequires.Add(sid);
            foreach (var (i, p) in s.Maps("ensures").Index())
                if (!CheckPredicate(p, new(sid, "ensures", _ix.Place(s, "ensures", i)))) _ix.BadItems.Add($"{sid}#{i}");
            foreach (var ac in s.Maps("acceptance"))
            {
                string id = ac.Str("id"), span = IrIndex.PlaceOf(s, ac);
                int before = _out.Count;
                foreach (var g in ac.Maps("given")) CheckValue(g.Str("path"), g["value"], new(id, "given", span));
                foreach (var p in ac.Maps("then")) CheckPredicate(p, new(id, "then", span));
                if (_out.Count > before) _ix.BadItems.Add(id);
            }
        }
    }

    private bool IsNumericAttribute(string path) => _ix.Attribute(path) is { } a && IrIndex.IsNumeric(a.Str("type"));

    /// <summary>Every "Entity.event" that some flow declares.</summary>
    private HashSet<string> Actions() =>
        [.. _ir.Maps("flows").SelectMany(f => f.Maps("transitions").Select(t => $"{_ix.EntityName(f.Str("entity"))}.{t.Str("event")}"))];

    /// <summary>Names of entities whose flow lost a transition, so the list of their events may be incomplete.</summary>
    private HashSet<string> OpenEntities() =>
        [.. _ir.Maps("flows").Where(f => _known.BrokenFlows.Contains(f.Str("id"))).Select(f => _ix.EntityName(f.Str("entity")))];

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
        List<Map> all = [.. _ir.Maps("rules").Where(r => _ix.Usable(r.Str("id")))];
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
                    {
                        _ix.Overlaps.Add(rid);
                        Report("E-RULE-OVERLAP", rid, $"rows {i + 1} and {j + 1} both apply but give different results", At(r), example);
                    }
                    else if (overlap == Status.UNKNOWN)
                        Report("W-UNKNOWN", rid, $"could not decide overlap of rows {i + 1} and {j + 1}", At(r));
                }
            var (gap, missing) = enc.Solve([.. domain, enc.Not(enc.Or(whens))]);
            if (gap == Status.SATISFIABLE)
            {
                _ix.Gaps.Add(rid);
                Report("E-RULE-GAP", rid, "no row covers this case", At(r), missing);
            }
            else if (gap == Status.UNKNOWN) Report("W-UNKNOWN", rid, "could not decide completeness", At(r));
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
                    Report("E-RULE-CONFLICT", r1.Str("id"), $"{pair} both answer {ev} with different results", At(x), example);
                else if (status == Status.UNKNOWN)
                    Report("W-UNKNOWN", r1.Str("id"), $"could not decide whether {pair} conflict", At(x));
            }
    }

    // ---- passes 6, 7, 8: flows and permissions -------------------------
    private void CheckFlows()
    {
        foreach (var f in _ir.Maps("flows").Where(f => !_ix.BadFlows.Contains(f.Str("id"))))
        {
            string fid = f.Str("id"), initial = f.Str("initial"), stateName = f.Str("stateAttribute");
            if (!_ix.Entity.TryGetValue(f.Str("entity"), out var entity)
                || entity.Maps("attributes").FirstOrDefault(a => a.Str("name") == stateName) is not { } attribute
                || attribute.Str("type") != "enum")
            {
                Report("E-FLOW-STATE", fid, $"state attribute {stateName} must be an enum attribute", At(f));
                _ix.BadFlows.Add(fid);
                continue;
            }
            string entityName = entity.Str("name");
            var states = f.Strings("states").ToHashSet();
            var terminal = f.Strings("terminal").ToHashSet();
            List<Map> transitions = [.. f.Maps("transitions")];

            foreach (string s in Ordered(states.Except(attribute.Strings("values"))))
                Report("E-FLOW-STATE", fid, $"state {s} is not a value of {entityName}.{stateName}", At(f));
            foreach (string s in f.Strings("terminal").Prepend(initial).Concat(transitions.SelectMany(t => new[] { t.Str("from"), t.Str("to") })))
                if (!states.Contains(s)) Report("E-FLOW-STATE", fid, $"undeclared state {s}", At(f));

            var reached = new HashSet<string> { initial };
            var todo = new Stack<string>(reached);
            while (todo.TryPop(out var cur))
                foreach (var t in transitions.Where(t => t.Str("from") == cur))
                    if (reached.Add(t.Str("to"))) todo.Push(t.Str("to"));
            foreach (string s in Ordered(states.Except(reached)))
                Report("E-FLOW-UNREACH", fid, $"state {s} can never be reached from {initial}", At(f));
            foreach (string s in Ordered(states.Except(terminal)).Where(s => transitions.All(t => t.Str("from") != s)))
                Report("E-FLOW-DEAD", fid, $"state {s} is not terminal but has no way out", At(f));

            foreach (var (i, t) in transitions.Index())
            {
                string action = $"{entityName}.{t.Str("event")}", span = $"{At(f)}/transitions[{i}]";
                if (t.ContainsKey("actor") && !May(t.Str("actor"), action))
                    Report("E-PERM", fid, $"{_ix.Actor[t.Str("actor")].Str("name")} performs {action} without that permission", span);
                if (!_ix.Actor.Keys.Any(a => May(a, action)))
                    Report("E-PERM", fid, $"no actor may perform {action}", span);
            }
        }

        foreach (var r in _ir.Maps("rules").Where(r => r.ContainsKey("trigger") && !_ix.BadRules.ContainsKey(r.Str("id"))))
        {
            var trigger = r.Obj("trigger");
            string rid = r.Str("id"), action = trigger.Str("event");
            var (entityName, ev) = Model.SplitPath(action);
            if (trigger.ContainsKey("actor") && !May(trigger.Str("actor"), action))
                Report("E-PERM", rid, $"{_ix.Actor[trigger.Str("actor")].Str("name")} triggers {action} without that permission", At(r));
            foreach (var f in _ir.Maps("flows").Where(f => !_ix.BadFlows.Contains(f.Str("id")) && _ix.EntityName(f.Str("entity")) == entityName))
            {
                string statePath = $"{entityName}.{f.Str("stateAttribute")}";
                foreach (var (i, row) in r.Maps("rows").Index())
                    foreach (var e in row.Maps("then"))
                    {
                        if (e.Get("set") as string != statePath || e["value"] is Map) continue;
                        if (!f.Maps("transitions").Any(t => t.Str("event") == ev && Value.Same(t["to"], e["value"])))
                            Report("E-FLOW-RULE", rid, $"row {i + 1} sets {statePath} to {PyText.Str(e["value"])}, but {f.Str("id")} has no '{ev}' transition to it", At(row));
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
        {
            List<Map> ensures = [.. s.Maps("ensures").Where((_, i) => !_ix.BadItems.Contains($"{s.Str("id")}#{i}"))];
            foreach (string rid in s.Obj("uses").Strings("rules").Where(_ix.Usable))
                foreach (var (i, row) in _ix.Rule[rid].Maps("rows").Index())
                {
                    var enc = new SmtEncoder(_ix, ctx);
                    Map when = row.Obj("when");
                    List<Map> then = [.. row.Maps("then")];
                    var (known, requires) = ContextOf(enc, ctx, _ix.Rule[rid]);
                    var after = enc.Apply(then);
                    var paths = IrIndex.PathsOf([.. requires, .. ensures, when]).Concat(IrIndex.EffectPaths(then));
                    List<BoolExpr> given = [.. enc.Domain(paths), .. known, enc.Predicate(when)];

                    var (status, example) = enc.Solve([.. given, enc.Not(enc.And(ensures.Select(p => enc.Predicate(p, after))))]);
                    if (status == Status.SATISFIABLE)
                        Report("E-ENSURES", s.Str("id"), $"'ensures' does not hold after {rid} row {i + 1}", $"{At(s)}#ensures", example);
                    else if (status == Status.UNKNOWN)
                        Report("W-UNKNOWN", s.Str("id"), $"could not decide 'ensures' for {rid} row {i + 1}", $"{At(s)}#ensures");

                    foreach (var (path, value) in after.Values)   // a result must stay inside the attribute's bounds
                    {
                        var violations = enc.Violations(path, value);
                        if (violations.Count == 0) continue;
                        (status, example) = enc.Solve([.. given, enc.Or(violations)]);
                        if (status == Status.SATISFIABLE)
                            Report("E-BOUND", rid, $"row {i + 1} can push {path} outside its bounds", At(row), example);
                        else if (status == Status.UNKNOWN)
                            Report("W-UNKNOWN", rid, $"could not decide whether row {i + 1} keeps {path} inside its bounds", At(row));
                    }
                }
        }
    }

    // ---- pass 10: acceptance, by direct evaluation ---------------------
    private void CheckAcceptance()
    {
        foreach (var s in _ir.Maps("stories"))
        {
            string sid = s.Str("id");
            List<string> uses = [.. s.Obj("uses").Strings("rules")];
            if (s.List("acceptance").Count == 0 && !(_known.Broken.TryGetValue(sid, out var parts) && parts.Contains("acceptance")))
                Report("E-NO-AC", sid, "story has no acceptance criteria", At(s));
            if (_ix.NoRequires.Contains(sid)) continue;
            var related = uses.Concat(_ix.BadRules.Where(r => r.Value == sid).Select(r => r.Key)).ToHashSet();
            foreach (var ac in s.Maps("acceptance").Where(ac => !_ix.BadItems.Contains(ac.Str("id"))))
            {
                string id = ac.Str("id"), ev = ac.Str("when"), span = IrIndex.PlaceOf(s, ac);
                bool Answers(Map rule) => rule.MapOrEmpty("trigger").Get("event") as string == ev;
                if (related.Any(r => !_ix.Rule.TryGetValue(r, out var rule) || _ix.Repeated.Contains(r) || (_ix.BadRules.ContainsKey(r) && Answers(rule))))
                    continue;   // the note on the rule says so
                var run = new AcceptanceRun(ac);
                List<object?> contradicted;
                try
                {
                    if (uses.Where(r => Answers(_ix.Rule[r])).FirstOrDefault(r => !run.Fire(_ix.Rule[r], _ix.Gaps.Contains(r), _ix.Overlaps.Contains(r))) is { } open)
                    {
                        Note(id, $"the expected result, because {open} gives no single answer for these values", span);
                        continue;
                    }
                    if (!run.Fired)
                    {
                        Report("E-AC-CONTRA", id, $"no rule row fires for {ev} with the given values", span);
                        continue;
                    }
                    contradicted = [.. ac.Maps("then").Where(p => !run.Holds(p, strict: false))];
                }
                catch (MissingInputException e)
                {
                    Report("E-AC-INCOMPLETE", id, $"'Given' must also set {e.Message}", span);
                    continue;
                }
                if (contradicted.Count > 0)
                    Report("E-AC-CONTRA", id, "expected result contradicts the rules", span, new Map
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
        foreach (var q in _ir.Maps("openQuestions").Where(q => q["blocking"] is true && !_known.Reported.Contains(At(q))))
            Report("E-FREE-TEXT", q.Str("about"), q.Str("text"), At(q));

        void Visit(object? node, string owner)
        {
            if (node is Map m)
            {
                if (m.Get("id") is string id) owner = id;
                if (m.Get("provenance") is Map p && p.Get("kind") as string == "inferred" && !Value.Truthy(p.Get("confirmedBy")))
                    Report("E-INFERRED", owner, "inferred node needs confirmation", p.Str("source"));
                foreach (object? v in m.Values) Visit(v, owner);
            }
            else if (node is List<object?> l)
                foreach (object? v in l) Visit(v, owner);
        }
    }

    // ---- BRD coverage and traceability ---------------------------------
    /// <param name="all">Also the requirements that broke the schema, so that a link to one is not called unknown.</param>
    private void CheckCoverage(List<Map> all)
    {
        if (!_ir.ContainsKey("requirements")) return;
        bool project = _known.Scope == Scope.Project;
        List<Map> stories = [.. _ir.Maps("stories")];
        var declared = all.Select(r => r.Str("id")).ToHashSet();
        var covered = new Dictionary<string, List<string>>();
        foreach (var s in stories.Select(s => new Uncompiled(s.Str("id"), [.. s.StringsOrEmpty("covers")], At(s))).Concat(_known.Uncompiled))
        {
            if (s.Covers.Count == 0) Report("W-STORY-NO-REQ", s.Id, "story covers no requirement of the BRD", s.Place);
            foreach (string rid in s.Covers)
            {
                if (!declared.Contains(rid)) Report("E-REF", s.Id, $"covers unknown requirement {rid}", $"{s.Place}#covers");
                if (!covered.TryGetValue(rid, out var by)) covered[rid] = by = [];
                by.Add(s.Id);
            }
        }

        var sections = _ir.MapOrEmpty("brd").MapsOrEmpty("sections").Select(x => x.Str("id")).ToHashSet();
        HashSet<string> actions = _known.Model ? Actions() : [], open = _known.Model ? OpenEntities() : [];
        var undecided = new List<string>();
        foreach (var r in _ir.Maps("requirements"))
        {
            string id = r.Str("id"), type = r.Str("type");
            if (Value.Truthy(r.Get("section")) && !sections.Contains(r.Str("section")))
                Report("E-REF", id, $"unknown section {r.Str("section")}", At(r));
            if (r.Str("status") == "deferred")
            {
                if (covered.TryGetValue(id, out var by)) Report("W-DEFERRED-COVERED", id, $"deferred, yet covered by {string.Join(", ", by)}", At(r));
                continue;
            }
            if (project && type is "functional" or "business_rule" && !covered.ContainsKey(id))
            {
                if (_known.Unreadable.Count > 0) undecided.Add(id);
                else Report("E-REQ-UNCOVERED", id, $"no story covers this {type.Replace('_', ' ')} requirement: {r.Str("text")}", At(r));
            }
            if (type != "nfr") continue;
            if (!r.ContainsKey("measure"))
                Report("E-NFR-UNMEASURABLE", id, "a non-functional requirement needs a measure (metric, op, value, unit)", At(r));
            else if (r.Obj("measure").Get("applies_to") is string { Length: > 0 } target)
            {
                if (!_known.Model) Note(id, $"whether '{target}' exists, because there is no usable model", At(r));
                else if (!actions.Contains(target) && !_ix.HasEntityName(target) && !open.Contains(Model.SplitPath(target).Head))
                    Report("E-REF", id, $"measure applies to unknown '{target}'", At(r));
            }
        }
        if (undecided.Count > 0)
            Note("brd", $"whether a story covers {string.Join(", ", undecided)}, because {string.Join(", ", _known.Unreadable)} cannot be read", "brd.yaml");
        if (!_known.Model || !project) return;

        var used = stories.SelectMany(s => s.Obj("uses").Strings("entities")).ToHashSet();
        var triggered = _ir.Maps("rules").Where(r => r.ContainsKey("trigger")).Select(r => r.Obj("trigger").Str("event"));
        List<Map> unused =
        [
            .. _ir.Maps("entities").Where(e => !used.Contains(e.Str("id")))
                .Select(e => Feedback.Diagnostic("W-UNUSED-ENTITY", e.Str("id"), $"no story uses {e.Str("name")}", At(e))),
            .. Ordered(actions.Except(triggered))
                .Select(a => Feedback.Diagnostic("W-EVENT-NO-STORY", "flows", $"no story says what happens on {a}", "model.yaml#flows")),
        ];
        if (unused.Count == 0) return;
        if (_known.Unreadable.Count > 0 || _known.Uncompiled.Count > 0 || _ix.BadRules.Count > 0)
            Note("model", "which entities and events have no story, because some stories have errors", "model.yaml");
        else _out.AddRange(unused);
    }
}
