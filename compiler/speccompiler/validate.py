"""Validation passes (compiler-logic.md, section 8). Deterministic; no model calls."""
import json
import operator
import re
from dataclasses import dataclass, field
from pathlib import Path

import z3
from jsonschema import Draft202012Validator

SCHEMA_PATH = Path(__file__).resolve().parents[2] / "spec" / "ir.schema.json"
NUMERIC = ("int", "decimal")
ORDER_OPS = ("<", "<=", ">", ">=")
# Looked up, then applied: booleans and text have equality but no order.
COMPARE = {"==": operator.eq, "!=": operator.ne, "<": operator.lt, "<=": operator.le, ">": operator.gt, ">=": operator.ge}


@dataclass
class Known:
    """What the stages before validation found. It decides which checks still make sense."""
    model: bool = True                                # model.yaml can be used
    broken: dict = field(default_factory=dict)        # story ID -> its rules and keys that hold a bad sentence
    kept: dict = field(default_factory=dict)          # story ID -> {key: positions in the source}
    broken_flows: set = field(default_factory=set)    # flows with a transition that was left out
    uncompiled: list = field(default_factory=list)    # [(story ID, covers)]: read, but not in the IR
    unreadable: list = field(default_factory=list)    # story files that could not be read
    reported: set = field(default_factory=set)        # places that already have an E-FREE-TEXT


def diag(code, node, message, span=None, counter_example=None, severity="error"):
    d = {"code": code, "severity": severity, "node_id": node, "message": message}
    if span:
        d["source_span"] = span
    if counter_example is not None:
        d["counter_example"] = counter_example
    return d


class Index:
    """Lookups over the IR, and what the passes learn about its nodes."""

    def __init__(self, ir, known=None):
        self.ir, self.known = ir, known or Known()
        self.entity = {e["id"]: e for e in ir["entities"]}
        self.entity_by_name = {e["name"]: e for e in ir["entities"]}
        self.actor = {a["id"]: a for a in ir["actors"]}
        self.rule = {r["id"]: r for r in ir["rules"]}
        self.flow = {f["id"]: f for f in ir["flows"]}
        self.owner = {rid: s for s in ir["stories"] for rid in s["uses"]["rules"]}
        stories = self.known.broken.items()
        self.no_requires = {sid for sid, parts in stories if "requires" in parts}
        self.bad_rules = {part: sid for sid, parts in stories for part in parts if part not in ("requires", "ensures", "acceptance")}
        self.bad_flows = set(self.known.broken_flows)
        self.repeated = set()               # IDs of more than one rule
        self.bad_items = set()              # acceptance IDs, and (story ID, position) of a condition in 'ensures'
        self.overlaps, self.gaps = set(), set()
        self.notes = []

    def note(self, node, message, span=None):
        d = diag("W-NOT-CHECKED", node, message, span, severity="warning")
        if d not in self.notes:
            self.notes.append(d)

    def usable(self, rid):
        """The rule and all that is assumed when it fires are sound."""
        return rid in self.rule and rid not in self.bad_rules and self.owner.get(rid, {}).get("id") not in self.no_requires

    def place(self, story, key, i):
        """The source of condition number i under 'requires' or 'ensures'."""
        kept = self.known.kept.get(story["id"], {}).get(key)
        return f"{at(story)}#{key}[{kept[i] if kept else i}]"

    def attr(self, path):
        ent, _, name = path.partition(".")
        e = self.entity_by_name.get(ent)
        return next((a for a in e["attributes"] if a["name"] == name), None) if e else None


def at(node):
    return node["provenance"]["source"]


def at_item(story, ac):
    """The source of an acceptance item: its number is its place."""
    return f"{at(story)}#acceptance[{int(ac['id'].rpartition('-')[2]) - 1}]"


def walk(pred):
    """Yield every comparison inside a predicate."""
    if "left" in pred:
        yield pred
    for k in ("all", "any"):
        for p in pred.get(k, []):
            yield from walk(p)
    if "not" in pred:
        yield from walk(pred["not"])


# ---- pass 1: schema ----------------------------------------------------
_SCHEMA_PLACE = re.compile(r"\$\.(\w+)(?:\[(\d+)\])?(.*)", re.S)
_HARMLESS = re.compile(r"\.(?:id|title|goal|covers|acceptance|ensures|text|priority|section)")   # wrong, but the node can still be read
# IDs copied from another node: the error is reported there.
_COPIED = re.compile(r"\.(?:actor|entity|trigger\.actor|uses\.\w+\[\d+\]|transitions\[\d+\]\.actor|attributes\[\d+\]\.target)", re.S)


def check_schema(ir, known):
    """Return (diagnostics, the IR without the nodes that cannot be read, whether the shared model is sound)."""
    schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    shared, own, dropped = [], [], set()
    for e in Draft202012Validator(schema).iter_errors(ir):
        m = _SCHEMA_PLACE.fullmatch(e.json_path)
        kind, i, rest = m.groups() if m else (None, None, "")
        node = ir[kind][int(i)] if i is not None and isinstance(ir.get(kind), list) else None
        name, span = "ir", None
        if node is not None:
            name, span = str(node["id"]), at(node)
        elif kind == "project":
            name, span = "project", "model.yaml#project"
        elif kind == "brd":
            name, span = str(ir["brd"]["id"]), "brd.yaml"
        if kind == "openQuestions" and known.reported:
            continue                                   # follows from a sentence or an ID that is reported already
        if kind == "stories" and rest in (".acceptance", ".ensures") and not node[rest[1:]]:
            if rest == ".acceptance" or "ensures" in known.broken.get(node["id"], []):
                continue                               # E-NO-AC says it better; or the sentences are there, but wrong
        if kind == "flows" and rest == ".transitions" and node["id"] in known.broken_flows:
            continue
        if node is not None and _COPIED.fullmatch(rest):
            continue
        if kind == "stories" and rest.startswith(".covers[") and "requirements" in ir:
            continue                                   # check_coverage says it better
        d = diag("E-SCHEMA", name, f"{e.json_path}: {e.message[:160]}", span)
        (shared if kind in ("actors", "entities", "flows") else own).append((kind, d))
        if kind in ("rules", "stories", "requirements") and not (kind != "rules" and _HARMLESS.fullmatch(rest)):
            dropped.add((kind, int(i)))
    if shared:                                         # every use of a wrong name in a story would be reported again
        own = [(kind, d) for kind, d in own if kind not in ("rules", "stories", "openQuestions")]
    clean = {**ir, **{k: [n for i, n in enumerate(ir[k]) if (k, i) not in dropped]
                      for k in ("rules", "stories", "requirements") if k in ir}}
    return [d for _, d in shared + own], clean, not shared


# ---- passes 2 and 3: references and types -------------------------------
def _check_value(ix, path, value, node, out, what, span):
    def error(code, message):
        out.append(diag(code, node, f"{what}: {message}", span))

    a = ix.attr(path)
    if a is None:
        error("E-REF", f"unknown attribute {path}"); return
    if isinstance(value, dict):  # {"ref": path}
        b = ix.attr(value["ref"])
        if b is None:
            error("E-REF", f"unknown attribute {value['ref']}")
        elif (a["type"] in NUMERIC) != (b["type"] in NUMERIC):
            error("E-TYPE", f"{path} ({a['type']}) compared with {value['ref']} ({b['type']})")
        return
    t = a["type"]
    if t in NUMERIC:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            error("E-TYPE", f"{path} is {t}, got '{value}'"); return
        if "min" in a and value < a["min"] or "max" in a and value > a["max"]:
            error("E-TYPE", f"{value} is outside the bounds of {path}")
    elif t == "bool" and not isinstance(value, bool):
        error("E-TYPE", f"{path} is bool, got '{value}'")
    elif t == "enum" and value not in a["values"]:
        error("E-TYPE", f"'{value}' is not a value of {path} ({', '.join(a['values'])})")


def _check_pred(ix, pred, node, out, what, span):
    """True when the predicate has no error."""
    before = len(out)
    for c in walk(pred):
        a = ix.attr(c["left"])
        if a is None:
            out.append(diag("E-REF", node, f"{what}: unknown attribute {c['left']}", span)); continue
        if c["op"] in ORDER_OPS and a["type"] not in NUMERIC:
            out.append(diag("E-TYPE", node, f"{what}: '{c['op']}' needs a number, {c['left']} is {a['type']}", span))
        if c["op"] == "in":
            for v in c["right"]:
                _check_value(ix, c["left"], v, node, out, what, span)
        elif "right" in c:
            _check_value(ix, c["left"], c["right"], node, out, what, span)
    return len(out) == before


def check_ids(ix):
    """Return (diagnostics, whether the IDs of the shared model are unique)."""
    out, seen, sound = [], set(), True
    for kind in ("terms", "actors", "entities", "rules", "flows", "stories", "openQuestions"):
        for n in ix.ir[kind]:
            if n["id"] in seen:
                out.append(diag("E-DUP-ID", n["id"], "duplicate ID", at(n)))
                sound &= kind not in ("actors", "entities", "flows")
                if kind == "rules":
                    ix.repeated.add(n["id"])
                    ix.bad_rules[n["id"]] = ix.owner[n["id"]]["id"] if n["id"] in ix.owner else None
            seen.add(n["id"])
    return out, sound


def check_refs_types(ix):
    out, ir = [], ix.ir
    events = {(ix.entity[f["entity"]]["name"], t["event"]) for f in ir["flows"] if f["entity"] in ix.entity
              for t in f["transitions"]}
    for a in ir["actors"]:
        for p in a["permissions"]:
            ent, _, ev = p.partition(".")
            if (ent, ev) not in events and ent not in _open_entities(ix):
                out.append(diag("E-REF", a["id"], f"permission {p} names no declared event", at(a)))
    for r in ir["rules"]:
        before = len(out)
        for i, row in enumerate(r["rows"]):
            what, span = f"row {i + 1}", at(row)
            _check_pred(ix, row["when"], r["id"], out, what, span)
            for e in row["then"]:
                if "set" in e:
                    _check_value(ix, e["set"], e["value"], r["id"], out, what, span)
                for k in ("increase", "decrease"):
                    if k in e:
                        a = ix.attr(e[k])
                        if a is None or a["type"] not in NUMERIC:
                            out.append(diag("E-TYPE", r["id"], f"{what}: {k} needs a numeric attribute, got {e[k]}", span))
                        by = e["by"]
                        b = ix.attr(by["ref"]) if isinstance(by, dict) else None
                        if (isinstance(by, dict) and (b is None or b["type"] not in NUMERIC)) or \
                           (not isinstance(by, dict) and (isinstance(by, bool) or not isinstance(by, (int, float)))):
                            out.append(diag("E-TYPE", r["id"], f"{what}: {k} needs a numeric amount", span))
        if len(out) > before and r["id"] not in ix.bad_rules:
            ix.bad_rules[r["id"]] = ix.owner[r["id"]]["id"] if r["id"] in ix.owner else None
    for f in ir["flows"]:
        for i, t in enumerate(f["transitions"]):
            # A transition that was left out moves the others, so then the place is the flow.
            span = at(f) if f["id"] in ix.known.broken_flows else f"{at(f)}/transitions[{i}]"
            if "guard" in t and not _check_pred(ix, t["guard"], f["id"], out, f"transition {t['from']}->{t['to']}", span):
                ix.bad_flows.add(f["id"])
    for s in ir["stories"]:
        for i, p in enumerate(s["requires"]):
            if not _check_pred(ix, p, s["id"], out, "requires", ix.place(s, "requires", i)):
                ix.no_requires.add(s["id"])
        for i, p in enumerate(s["ensures"]):
            if not _check_pred(ix, p, s["id"], out, "ensures", ix.place(s, "ensures", i)):
                ix.bad_items.add((s["id"], i))
        for ac in s["acceptance"]:
            before, span = len(out), at_item(s, ac)
            for g in ac["given"]:
                _check_value(ix, g["path"], g["value"], ac["id"], out, "given", span)
            for p in ac["then"]:
                _check_pred(ix, p, ac["id"], out, "then", span)
            if len(out) > before:
                ix.bad_items.add(ac["id"])
    return out


def _open_entities(ix):
    """Names of entities whose flow lost a transition, so the list of their events may be incomplete."""
    return {ix.entity[f["entity"]]["name"] for f in ix.ir["flows"] if f["id"] in ix.known.broken_flows and f["entity"] in ix.entity}


# ---- SMT encoding ------------------------------------------------------
class Enc:
    """Predicates -> Z3. Strings and enum values are interned as integers."""

    def __init__(self, ix):
        self.ix, self.codes, self.vars = ix, {}, {}

    def code(self, s):
        return self.codes.setdefault(s, len(self.codes) + 1)

    def decode(self, n):
        return next((k for k, v in self.codes.items() if v == n), n)

    def var(self, path):
        if path not in self.vars:
            t = (self.ix.attr(path) or {}).get("type", "string")
            self.vars[path] = z3.Real(path) if t == "decimal" else z3.Bool(path) if t == "bool" else z3.Int(path)
        return self.vars[path]

    def const(self, path, v):
        t = (self.ix.attr(path) or {}).get("type", "string")
        if t == "bool":
            return z3.BoolVal(bool(v))
        if t == "decimal":
            return z3.RealVal(v)
        if t == "int":
            return z3.IntVal(v) if v == int(v) else z3.RealVal(v)   # IntVal(2.5) would silently become 2
        return z3.IntVal(self.code(str(v)))

    def domain(self, paths):
        cs = []
        for p in paths:
            a = self.ix.attr(p) or {}
            v = self.var(p)
            if a.get("type") in NUMERIC:
                if "min" in a: cs.append(v >= a["min"])
                if "max" in a: cs.append(v <= a["max"])
            elif a.get("type") == "enum":
                cs.append(z3.Or([v == self.code(x) for x in a["values"]]))
        return cs

    def term(self, env, path):
        return env.get(path, self.var(path))

    def pred(self, p, env=None, notified=None, actor=None):
        env, notified = env or {}, notified or {}
        if "always" in p:
            return z3.BoolVal(True)
        if "all" in p:
            return z3.And([self.pred(x, env, notified, actor) for x in p["all"]])
        if "any" in p:
            return z3.Or([self.pred(x, env, notified, actor) for x in p["any"]])
        if "not" in p:
            return z3.Not(self.pred(p["not"], env, notified, actor))
        if "actorIs" in p:
            a = actor if actor is not None else z3.Int("$actor")
            return a == self.code(p["actorIs"])
        if "notified" in p:
            return notified.get(p["notified"], z3.Bool(f"$notified:{p['notified']}"))
        left, op = self.term(env, p["left"]), p["op"]
        if op == "exists":
            return z3.BoolVal(True)
        if op == "in":
            return z3.Or([left == self.const(p["left"], v) for v in p["right"]])
        r = p["right"]
        right = self.term(env, r["ref"]) if isinstance(r, dict) else self.const(p["left"], r)
        return COMPARE[op](left, right)

    def example(self, model):
        out = {}
        for path, v in sorted(self.vars.items()):
            val = model.eval(v, model_completion=True)
            t = (self.ix.attr(path) or {}).get("type", "string")
            if t == "int":
                out[path] = val.as_long()
            elif t == "decimal":
                out[path] = float(val.as_fraction())
            elif t == "bool":
                out[path] = z3.is_true(val)
            else:
                out[path] = self.decode(val.as_long())
        return out


def _solve(constraints, timeout_ms=5000):
    s = z3.Solver()
    s.set("timeout", timeout_ms)
    s.add(*constraints)
    r = s.check()
    return r, (s.model() if r == z3.sat else None)


def _paths(preds):
    acc = set()
    for p in preds:
        for c in walk(p):
            acc.add(c["left"])
            if isinstance(c.get("right"), dict):
                acc.add(c["right"]["ref"])
    return acc


def _effect_paths(effects):
    acc = set()
    for e in effects:
        for k in ("set", "increase", "decrease"):
            if k in e:
                acc.add(e[k])
                v = e.get("value", e.get("by"))
                if isinstance(v, dict):
                    acc.add(v["ref"])
    return acc


def _apply(enc, ix, effects):
    """Symbolic state after a row fires: ({path: expr}, {actor id: Bool})."""
    env, notified = {}, {a["id"]: z3.BoolVal(False) for a in ix.ir["actors"]}
    for e in effects:
        if "set" in e:
            v = e["value"]
            env[e["set"]] = enc.term(env, v["ref"]) if isinstance(v, dict) else enc.const(e["set"], v)
        elif "notify" in e:
            notified[e["notify"]] = z3.BoolVal(True)
        else:
            k = "increase" if "increase" in e else "decrease" if "decrease" in e else None
            if k:
                by = e["by"]
                amount = enc.term(env, by["ref"]) if isinstance(by, dict) else enc.const(e[k], by)
                cur = enc.term(env, e[k])
                env[e[k]] = cur + amount if k == "increase" else cur - amount
    return env, notified


def _context(enc, ix, rule):
    """What is known when a rule fires: the owning story's 'requires' and the trigger's actor."""
    actor = z3.Int("$actor")
    story = ix.owner.get(rule["id"])
    requires = story["requires"] if story else []
    pre = [enc.pred(p, actor=actor) for p in requires]
    if rule.get("trigger", {}).get("actor"):
        pre.append(actor == enc.code(rule["trigger"]["actor"]))
    return pre, requires, actor


# ---- passes 4 and 5: decision tables -------------------------------------
def check_rules(ix):
    out = []
    sound = [r for r in ix.ir["rules"] if ix.usable(r["id"])]
    for r in sound:
        enc = Enc(ix)
        whens = [enc.pred(row["when"]) for row in r["rows"]]
        pre, requires, _ = _context(enc, ix, r)
        dom = enc.domain(_paths([row["when"] for row in r["rows"]] + requires)) + pre
        for i in range(len(whens)):
            for j in range(i + 1, len(whens)):
                if r["rows"][i]["then"] == r["rows"][j]["then"]:
                    continue
                res, m = _solve(dom + [whens[i], whens[j]])
                if res == z3.sat:
                    ix.overlaps.add(r["id"])
                    out.append(diag("E-RULE-OVERLAP", r["id"], f"rows {i + 1} and {j + 1} both apply but give different results",
                                    at(r), enc.example(m)))
                elif res == z3.unknown:
                    out.append(diag("W-UNKNOWN", r["id"], f"could not decide overlap of rows {i + 1} and {j + 1}", at(r), severity="warning"))
        res, m = _solve(dom + [z3.Not(z3.Or(whens))])
        if res == z3.sat:
            ix.gaps.add(r["id"])
            out.append(diag("E-RULE-GAP", r["id"], "no row covers this case", at(r), enc.example(m)))
        elif res == z3.unknown:
            out.append(diag("W-UNKNOWN", r["id"], "could not decide completeness", at(r), severity="warning"))
    # two rules that answer the same event must not disagree
    rules = [r for r in sound if r.get("trigger")]
    for a in range(len(rules)):
        for b in range(a + 1, len(rules)):
            r1, r2 = rules[a], rules[b]
            if r1["trigger"]["event"] != r2["trigger"]["event"]:
                continue
            enc = Enc(ix)
            pre1, req1, _ = _context(enc, ix, r1)
            pre2, req2, _ = _context(enc, ix, r2)
            for i, x in enumerate(r1["rows"]):
                for j, y in enumerate(r2["rows"]):
                    if x["then"] == y["then"]:
                        continue
                    dom = enc.domain(_paths([x["when"], y["when"]] + req1 + req2))
                    res, m = _solve(dom + pre1 + pre2 + [enc.pred(x["when"]), enc.pred(y["when"])])
                    if res == z3.sat:
                        out.append(diag("E-RULE-CONFLICT", r1["id"],
                                        f"row {i + 1} and {r2['id']} row {j + 1} both answer {r1['trigger']['event']} with different results",
                                        at(x), enc.example(m)))
    return out


# ---- passes 6, 7, 8: flows and permissions -------------------------------
def check_flows(ix):
    out = []
    for f in ix.ir["flows"]:
        if f["id"] in ix.bad_flows:
            continue
        ent = ix.entity.get(f["entity"])
        attr = next((a for a in ent["attributes"] if a["name"] == f["stateAttribute"]), None) if ent else None
        if not attr or attr["type"] != "enum":
            out.append(diag("E-FLOW-STATE", f["id"], f"state attribute {f['stateAttribute']} must be an enum attribute", at(f)))
            ix.bad_flows.add(f["id"]); continue
        states = set(f["states"])
        for s in sorted(states - set(attr["values"])):
            out.append(diag("E-FLOW-STATE", f["id"], f"state {s} is not a value of {ent['name']}.{attr['name']}", at(f)))
        for s in [f["initial"], *f["terminal"]] + [x for t in f["transitions"] for x in (t["from"], t["to"])]:
            if s not in states:
                out.append(diag("E-FLOW-STATE", f["id"], f"undeclared state {s}", at(f)))
        reach, todo = {f["initial"]}, [f["initial"]]
        while todo:
            cur = todo.pop()
            for t in f["transitions"]:
                if t["from"] == cur and t["to"] not in reach:
                    reach.add(t["to"]); todo.append(t["to"])
        for s in sorted(states - reach):
            out.append(diag("E-FLOW-UNREACH", f["id"], f"state {s} can never be reached from {f['initial']}", at(f)))
        for s in sorted(states - set(f["terminal"])):
            if not any(t["from"] == s for t in f["transitions"]):
                out.append(diag("E-FLOW-DEAD", f["id"], f"state {s} is not terminal but has no way out", at(f)))
        for i, t in enumerate(f["transitions"]):
            span = f"{at(f)}/transitions[{i}]"
            action = f"{ent['name']}.{t['event']}"
            if "actor" in t and action not in ix.actor[t["actor"]]["permissions"]:
                out.append(diag("E-PERM", f["id"], f"{ix.actor[t['actor']]['name']} performs {action} without that permission", span))
            if not any(action in a["permissions"] for a in ix.ir["actors"]):
                out.append(diag("E-PERM", f["id"], f"no actor may perform {action}", span))
    for r in ix.ir["rules"]:
        trig = r.get("trigger")
        if not trig or r["id"] in ix.bad_rules:
            continue
        ent_name, _, event = trig["event"].partition(".")
        if "actor" in trig and trig["event"] not in ix.actor[trig["actor"]]["permissions"]:
            out.append(diag("E-PERM", r["id"], f"{ix.actor[trig['actor']]['name']} triggers {trig['event']} without that permission", at(r)))
        for f in ix.ir["flows"]:
            if f["id"] in ix.bad_flows or ix.entity[f["entity"]]["name"] != ent_name:
                continue
            state_path = f"{ent_name}.{f['stateAttribute']}"
            for i, row in enumerate(r["rows"]):
                for e in row["then"]:
                    if e.get("set") == state_path and not isinstance(e["value"], dict):
                        if not any(t["event"] == event and t["to"] == e["value"] for t in f["transitions"]):
                            out.append(diag("E-FLOW-RULE", r["id"],
                                            f"row {i + 1} sets {state_path} to {e['value']}, but {f['id']} has no '{event}' transition to it", at(row)))
    return out


# ---- pass 9: contracts ---------------------------------------------------
def check_ensures(ix):
    out = []
    for s in ix.ir["stories"]:
        ensures = [p for i, p in enumerate(s["ensures"]) if (s["id"], i) not in ix.bad_items]
        for rid in s["uses"]["rules"]:
            if not ix.usable(rid):
                continue
            r = ix.rule[rid]
            for i, row in enumerate(r["rows"]):
                enc = Enc(ix)
                pre, requires, actor = _context(enc, ix, r)
                pre.append(enc.pred(row["when"]))
                env, notified = _apply(enc, ix, row["then"])
                dom = enc.domain(_paths(requires + ensures + [row["when"]]) | _effect_paths(row["then"]))
                post = [enc.pred(p, env, notified, actor) for p in ensures]
                res, m = _solve(dom + pre + [z3.Not(z3.And(post))])
                if res == z3.sat:
                    out.append(diag("E-ENSURES", s["id"], f"'ensures' does not hold after {rid} row {i + 1}",
                                    f"{at(s)}#ensures", enc.example(m)))
                elif res == z3.unknown:
                    out.append(diag("W-UNKNOWN", s["id"], f"could not decide 'ensures' for {rid} row {i + 1}", f"{at(s)}#ensures", severity="warning"))
                for path, expr in env.items():   # a result must stay inside the attribute's bounds
                    a = ix.attr(path) or {}
                    if a.get("type") not in NUMERIC:
                        continue
                    viol = ([expr < a["min"]] if "min" in a else []) + ([expr > a["max"]] if "max" in a else [])
                    if viol:
                        res, m = _solve(dom + pre + [z3.Or(viol)])
                        if res == z3.sat:
                            out.append(diag("E-BOUND", rid, f"row {i + 1} can push {path} outside its bounds",
                                            at(row), enc.example(m)))
    return out


# ---- pass 10: acceptance, by direct evaluation ---------------------------
class Missing(Exception):
    pass


def _eval(p, state, notified, actor, strict=True):
    """strict: a missing input is an error (rule conditions). Otherwise it is 'not set' (expected results)."""
    if "always" in p:
        return True
    if "all" in p:
        return all(_eval(x, state, notified, actor, strict) for x in p["all"])
    if "any" in p:
        return any(_eval(x, state, notified, actor, strict) for x in p["any"])
    if "not" in p:
        return not _eval(p["not"], state, notified, actor, strict)
    if "actorIs" in p:
        return actor == p["actorIs"]
    if "notified" in p:
        return p["notified"] in notified

    def get(path):
        if path not in state:
            if strict:
                raise Missing(path)
            return None
        return state[path]

    left, op = get(p["left"]), p["op"]
    if op == "exists":
        return left is not None or strict
    if op == "in":
        return left in p["right"]
    r = p["right"]
    right = get(r["ref"]) if isinstance(r, dict) else r
    if left is None or right is None:
        return op == "!=" and left != right
    return COMPARE[op](left, right)


def check_acceptance(ix):
    out = []
    for s in ix.ir["stories"]:
        failed = ix.known.broken.get(s["id"], [])
        if not s["acceptance"] and "acceptance" not in failed:
            out.append(diag("E-NO-AC", s["id"], "story has no acceptance criteria", at(s)))
        if s["id"] in ix.no_requires:
            continue
        for ac in s["acceptance"]:
            if ac["id"] in ix.bad_items:
                continue
            unsound = [rid for rid in sorted({*s["uses"]["rules"], *(p for p, sid in ix.bad_rules.items() if sid == s["id"])})
                       if rid not in ix.rule or rid in ix.repeated or (rid in ix.bad_rules and ix.rule[rid].get("trigger", {}).get("event") == ac["when"])]
            if unsound:
                continue                              # the note on the rule says so
            state, span = {g["path"]: g["value"] for g in ac["given"]}, at_item(s, ac)
            notified, fired, actor, open_rule = set(), 0, None, None
            try:
                for rid in s["uses"]["rules"]:
                    r = ix.rule[rid]
                    if r.get("trigger", {}).get("event") != ac["when"]:
                        continue
                    actor = r["trigger"].get("actor")
                    hits = [row for row in r["rows"] if _eval(row["when"], state, notified, actor)]
                    if (not hits and rid in ix.gaps) or (rid in ix.overlaps and any(h["then"] != hits[0]["then"] for h in hits)):
                        open_rule = rid
                        break
                    for row in hits[:1]:
                        fired += 1
                        for e in row["then"]:
                            if "set" in e:
                                v = e["value"]
                                if isinstance(v, dict) and v["ref"] not in state:
                                    raise Missing(v["ref"])
                                state[e["set"]] = state[v["ref"]] if isinstance(v, dict) else v
                            elif "notify" in e:
                                notified.add(e["notify"])
                            else:
                                k = "increase" if "increase" in e else "decrease" if "decrease" in e else None
                                if k:
                                    for need in [e[k]] + ([e["by"]["ref"]] if isinstance(e["by"], dict) else []):
                                        if need not in state:
                                            raise Missing(need)
                                    amount = state[e["by"]["ref"]] if isinstance(e["by"], dict) else e["by"]
                                    state[e[k]] += amount if k == "increase" else -amount
                if open_rule:
                    ix.note(ac["id"], f"the expected result, because {open_rule} gives no single answer for these values", span); continue
                if not fired:
                    out.append(diag("E-AC-CONTRA", ac["id"], f"no rule row fires for {ac['when']} with the given values", span)); continue
                bad = [p for p in ac["then"] if not _eval(p, state, notified, actor, strict=False)]
            except Missing as m:
                out.append(diag("E-AC-INCOMPLETE", ac["id"], f"'Given' must also set {m}", span)); continue
            if bad:
                out.append(diag("E-AC-CONTRA", ac["id"], "expected result contradicts the rules", span,
                                {"expected": bad, "actual": state, "notified": sorted(notified)}))
    return out


# ---- pass 11: provenance -------------------------------------------------
def check_provenance(ix):
    out = []

    def visit(node, owner):
        if isinstance(node, dict):
            owner = node.get("id", owner)
            p = node.get("provenance")
            if p and p["kind"] == "inferred" and not p.get("confirmedBy"):
                out.append(diag("E-INFERRED", owner, "inferred node needs confirmation", span=p["source"]))
            for v in node.values():
                visit(v, owner)
        elif isinstance(node, list):
            for v in node:
                visit(v, owner)

    visit(ix.ir, "ir")
    for q in ix.ir["openQuestions"]:
        if q["blocking"] and q["provenance"]["source"] not in ix.known.reported:
            out.append(diag("E-FREE-TEXT", q["about"], q["text"], span=q["provenance"]["source"]))
    return out


# ---- BRD coverage and traceability ---------------------------------------
def check_coverage(ix, all_requirements):
    """all_requirements: also those that broke the schema, so that a link to one is not called unknown."""
    ir, known, out = ix.ir, ix.known, []
    if "requirements" not in ir:
        return out
    reqs = {r["id"] for r in all_requirements}
    covered = {}
    links = [(s["id"], s.get("covers", []), at(s)) for s in ir["stories"]] + known.uncompiled
    for sid, covers, span in links:
        if not covers:
            out.append(diag("W-STORY-NO-REQ", sid, "story covers no requirement of the BRD", span, severity="warning"))
        for rid in covers:
            if rid not in reqs:
                out.append(diag("E-REF", sid, f"covers unknown requirement {rid}", f"{span}#covers"))
            covered.setdefault(rid, []).append(sid)
    sections = {x["id"] for x in ir.get("brd", {}).get("sections", [])}
    actions = {f"{ix.entity[f['entity']]['name']}.{t['event']}" for f in ir["flows"] for t in f["transitions"]
               if f["entity"] in ix.entity} if known.model else set()
    undecided = []
    for r in ir["requirements"]:
        if r.get("section") and r["section"] not in sections:
            out.append(diag("E-REF", r["id"], f"unknown section {r['section']}", at(r)))
        if r["status"] == "deferred":
            if r["id"] in covered:
                out.append(diag("W-DEFERRED-COVERED", r["id"], f"deferred, yet covered by {', '.join(covered[r['id']])}", at(r), severity="warning"))
            continue
        if r["type"] in ("functional", "business_rule") and r["id"] not in covered:
            if known.unreadable:
                undecided.append(r["id"])
            else:
                out.append(diag("E-REQ-UNCOVERED", r["id"], f"no story covers this {r['type'].replace('_', ' ')} requirement: {r['text']}", at(r)))
        if r["type"] == "nfr":
            target = r.get("measure", {}).get("applies_to")
            if "measure" not in r:
                out.append(diag("E-NFR-UNMEASURABLE", r["id"], "a non-functional requirement needs a measure (metric, op, value, unit)", at(r)))
            elif target and not known.model:
                ix.note(r["id"], f"whether '{target}' exists, because there is no usable model", at(r))
            elif target and target not in actions | set(ix.entity_by_name) and target.partition(".")[0] not in _open_entities(ix):
                out.append(diag("E-REF", r["id"], f"measure applies to unknown '{target}'", at(r)))
    if undecided:
        ix.note("brd", f"whether a story covers {', '.join(undecided)}, because {', '.join(known.unreadable)} cannot be read", "brd.yaml")
    if not known.model:
        return out
    used = {e for s in ir["stories"] for e in s["uses"]["entities"]}
    triggered = {r["trigger"]["event"] for r in ir["rules"] if r.get("trigger")}
    unused = [diag("W-UNUSED-ENTITY", e["id"], f"no story uses {e['name']}", at(e), severity="warning")
              for e in ir["entities"] if e["id"] not in used]
    unused += [diag("W-EVENT-NO-STORY", "flows", f"no story says what happens on {a}", "model.yaml#flows", severity="warning")
               for a in sorted(actions - triggered)]
    if unused and (known.unreadable or known.uncompiled or ix.bad_rules):
        ix.note("model", "which entities and events have no story, because some stories have errors", "model.yaml")
        return out
    return out + unused


def _skipped(ix):
    """One note for each part whose checks did not run."""
    for sid, _, span in ix.known.uncompiled:
        ix.note(sid, "its rules, contracts and acceptance, until the errors of the story are corrected", span)
    for f in ix.ir["flows"]:
        if f["id"] in ix.bad_flows:
            ix.note(f["id"], "its states and transitions, until its errors are corrected", at(f))
    for s in ix.ir["stories"]:
        if s["id"] in ix.no_requires:
            ix.note(s["id"], "its rules, contracts and acceptance, until 'requires' is corrected", at(s))
            continue
        for rid in sorted(rid for rid, sid in ix.bad_rules.items() if sid == s["id"] or rid in s["uses"]["rules"]):
            ix.note(rid, "its conflicts, gaps and contracts, and the acceptance items that use it, until its errors are corrected", f"{at(s)}#rules/{rid}")


def validate(ir, known=None):
    """Run every pass on the parts of the IR that are sound. What was left out is reported as W-NOT-CHECKED."""
    known = known or Known()
    out, clean, sound = check_schema(ir, known)
    kept = {s["id"] for s in clean["stories"]}
    dropped = [(s["id"], s.get("covers", []), at(s)) for s in ir["stories"] if s["id"] not in kept]
    known.uncompiled = known.uncompiled + dropped
    ix = Index(clean, known)
    for r in ir["rules"]:
        if r["id"] not in ix.rule:
            ix.bad_rules[r["id"]] = ix.owner[r["id"]]["id"] if r["id"] in ix.owner else None
    repeated, unique = check_ids(ix)
    out += repeated
    if not (sound and unique):
        known.model = False
        ix.note("model", "the stories, rules and flows, until the shared model is corrected", "model.yaml")
    if known.model:
        out += check_refs_types(ix)
    coverage = check_coverage(ix, ir.get("requirements", []))
    out += coverage
    if known.model:
        out += check_rules(ix) + check_flows(ix)
    out += check_provenance(ix)
    if known.model:
        out += check_ensures(ix) + check_acceptance(ix)
        _skipped(ix)
    return out + ix.notes
