"""Validation passes (compiler-logic.md, section 8). Deterministic; no model calls."""
import json
import operator
from pathlib import Path

import z3
from jsonschema import Draft202012Validator

SCHEMA_PATH = Path(__file__).resolve().parents[2] / "spec" / "ir.schema.json"
NUMERIC = ("int", "decimal")
ORDER_OPS = ("<", "<=", ">", ">=")
# Looked up, then applied: booleans and text have equality but no order.
COMPARE = {"==": operator.eq, "!=": operator.ne, "<": operator.lt, "<=": operator.le, ">": operator.gt, ">=": operator.ge}


def diag(code, node, message, span=None, counter_example=None, severity="error"):
    d = {"code": code, "severity": severity, "node_id": node, "message": message}
    if span:
        d["source_span"] = span
    if counter_example is not None:
        d["counter_example"] = counter_example
    return d


class Index:
    def __init__(self, ir):
        self.ir = ir
        self.entity = {e["id"]: e for e in ir["entities"]}
        self.entity_by_name = {e["name"]: e for e in ir["entities"]}
        self.actor = {a["id"]: a for a in ir["actors"]}
        self.rule = {r["id"]: r for r in ir["rules"]}
        self.flow = {f["id"]: f for f in ir["flows"]}
        self.owner = {rid: s for s in ir["stories"] for rid in s["uses"]["rules"]}

    def attr(self, path):
        ent, _, name = path.partition(".")
        e = self.entity_by_name.get(ent)
        return next((a for a in e["attributes"] if a["name"] == name), None) if e else None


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
def check_schema(ir):
    schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    return [diag("E-SCHEMA", "ir", f"{e.json_path}: {e.message[:160]}")
            for e in Draft202012Validator(schema).iter_errors(ir)]


# ---- passes 2 and 3: references and types -------------------------------
def _check_value(ix, path, value, node, out, what):
    a = ix.attr(path)
    if a is None:
        out.append(diag("E-REF", node, f"{what}: unknown attribute {path}")); return
    if isinstance(value, dict):  # {"ref": path}
        b = ix.attr(value["ref"])
        if b is None:
            out.append(diag("E-REF", node, f"{what}: unknown attribute {value['ref']}"))
        elif (a["type"] in NUMERIC) != (b["type"] in NUMERIC):
            out.append(diag("E-TYPE", node, f"{what}: {path} ({a['type']}) compared with {value['ref']} ({b['type']})"))
        return
    t = a["type"]
    if t in NUMERIC:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            out.append(diag("E-TYPE", node, f"{what}: {path} is {t}, got '{value}'")); return
        if "min" in a and value < a["min"] or "max" in a and value > a["max"]:
            out.append(diag("E-TYPE", node, f"{what}: {value} is outside the bounds of {path}"))
    elif t == "bool" and not isinstance(value, bool):
        out.append(diag("E-TYPE", node, f"{what}: {path} is bool, got '{value}'"))
    elif t == "enum" and value not in a["values"]:
        out.append(diag("E-TYPE", node, f"{what}: '{value}' is not a value of {path} ({', '.join(a['values'])})"))


def _check_pred(ix, pred, node, out, what):
    for c in walk(pred):
        a = ix.attr(c["left"])
        if a is None:
            out.append(diag("E-REF", node, f"{what}: unknown attribute {c['left']}")); continue
        if c["op"] in ORDER_OPS and a["type"] not in NUMERIC:
            out.append(diag("E-TYPE", node, f"{what}: '{c['op']}' needs a number, {c['left']} is {a['type']}"))
        if c["op"] == "in":
            for v in c["right"]:
                _check_value(ix, c["left"], v, node, out, what)
        elif "right" in c:
            _check_value(ix, c["left"], c["right"], node, out, what)


def check_refs_types(ix):
    out, ir = [], ix.ir
    seen = set()
    for kind in ("terms", "actors", "entities", "rules", "flows", "stories", "openQuestions"):
        for n in ir[kind]:
            if n["id"] in seen:
                out.append(diag("E-DUP-ID", n["id"], "duplicate ID"))
            seen.add(n["id"])
    events = {(ix.entity[f["entity"]]["name"], t["event"]) for f in ir["flows"] if f["entity"] in ix.entity
              for t in f["transitions"]}
    for a in ir["actors"]:
        for p in a["permissions"]:
            ent, _, ev = p.partition(".")
            if (ent, ev) not in events:
                out.append(diag("E-REF", a["id"], f"permission {p} names no declared event"))
    for r in ir["rules"]:
        for i, row in enumerate(r["rows"]):
            what = f"row {i + 1}"
            _check_pred(ix, row["when"], r["id"], out, what)
            for e in row["then"]:
                if "set" in e:
                    _check_value(ix, e["set"], e["value"], r["id"], out, what)
                for k in ("increase", "decrease"):
                    if k in e:
                        a = ix.attr(e[k])
                        if a is None or a["type"] not in NUMERIC:
                            out.append(diag("E-TYPE", r["id"], f"{what}: {k} needs a numeric attribute, got {e[k]}"))
                        by = e["by"]
                        b = ix.attr(by["ref"]) if isinstance(by, dict) else None
                        if (isinstance(by, dict) and (b is None or b["type"] not in NUMERIC)) or \
                           (not isinstance(by, dict) and (isinstance(by, bool) or not isinstance(by, (int, float)))):
                            out.append(diag("E-TYPE", r["id"], f"{what}: {k} needs a numeric amount"))
    for f in ir["flows"]:
        for t in f["transitions"]:
            if "guard" in t:
                _check_pred(ix, t["guard"], f["id"], out, f"transition {t['from']}->{t['to']}")
    for s in ir["stories"]:
        for rid in s["uses"]["rules"]:
            if rid not in ix.rule:
                out.append(diag("E-REF", s["id"], f"unknown rule {rid}"))
        for p in s["requires"]:
            _check_pred(ix, p, s["id"], out, "requires")
        for p in s["ensures"]:
            _check_pred(ix, p, s["id"], out, "ensures")
        for ac in s["acceptance"]:
            for g in ac["given"]:
                _check_value(ix, g["path"], g["value"], ac["id"], out, "given")
            for p in ac["then"]:
                _check_pred(ix, p, ac["id"], out, "then")
    return out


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
    for r in ix.ir["rules"]:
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
                    out.append(diag("E-RULE-OVERLAP", r["id"], f"rows {i + 1} and {j + 1} both apply but give different results",
                                    counter_example=enc.example(m)))
                elif res == z3.unknown:
                    out.append(diag("W-UNKNOWN", r["id"], f"could not decide overlap of rows {i + 1} and {j + 1}", severity="warning"))
        res, m = _solve(dom + [z3.Not(z3.Or(whens))])
        if res == z3.sat:
            out.append(diag("E-RULE-GAP", r["id"], "no row covers this case", counter_example=enc.example(m)))
        elif res == z3.unknown:
            out.append(diag("W-UNKNOWN", r["id"], "could not decide completeness", severity="warning"))
    # two rules that answer the same event must not disagree
    rules = [r for r in ix.ir["rules"] if r.get("trigger")]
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
                                        counter_example=enc.example(m)))
    return out


# ---- passes 6, 7, 8: flows and permissions -------------------------------
def check_flows(ix):
    out = []
    for f in ix.ir["flows"]:
        ent = ix.entity.get(f["entity"])
        attr = next((a for a in ent["attributes"] if a["name"] == f["stateAttribute"]), None) if ent else None
        if not attr or attr["type"] != "enum":
            out.append(diag("E-FLOW-STATE", f["id"], f"state attribute {f['stateAttribute']} must be an enum attribute")); continue
        states = set(f["states"])
        for s in states - set(attr["values"]):
            out.append(diag("E-FLOW-STATE", f["id"], f"state {s} is not a value of {ent['name']}.{attr['name']}"))
        for s in [f["initial"], *f["terminal"]] + [x for t in f["transitions"] for x in (t["from"], t["to"])]:
            if s not in states:
                out.append(diag("E-FLOW-STATE", f["id"], f"undeclared state {s}"))
        reach, todo = {f["initial"]}, [f["initial"]]
        while todo:
            cur = todo.pop()
            for t in f["transitions"]:
                if t["from"] == cur and t["to"] not in reach:
                    reach.add(t["to"]); todo.append(t["to"])
        for s in sorted(states - reach):
            out.append(diag("E-FLOW-UNREACH", f["id"], f"state {s} can never be reached from {f['initial']}"))
        for s in sorted(states - set(f["terminal"])):
            if not any(t["from"] == s for t in f["transitions"]):
                out.append(diag("E-FLOW-DEAD", f["id"], f"state {s} is not terminal but has no way out"))
        for t in f["transitions"]:
            action = f"{ent['name']}.{t['event']}"
            if "actor" in t and action not in ix.actor[t["actor"]]["permissions"]:
                out.append(diag("E-PERM", f["id"], f"{ix.actor[t['actor']]['name']} performs {action} without that permission"))
            if not any(action in a["permissions"] for a in ix.ir["actors"]):
                out.append(diag("E-PERM", f["id"], f"no actor may perform {action}"))
    for r in ix.ir["rules"]:
        trig = r.get("trigger")
        if not trig:
            continue
        ent_name, _, event = trig["event"].partition(".")
        if "actor" in trig and trig["event"] not in ix.actor[trig["actor"]]["permissions"]:
            out.append(diag("E-PERM", r["id"], f"{ix.actor[trig['actor']]['name']} triggers {trig['event']} without that permission"))
        for f in ix.ir["flows"]:
            if ix.entity[f["entity"]]["name"] != ent_name:
                continue
            state_path = f"{ent_name}.{f['stateAttribute']}"
            for i, row in enumerate(r["rows"]):
                for e in row["then"]:
                    if e.get("set") == state_path and not isinstance(e["value"], dict):
                        if not any(t["event"] == event and t["to"] == e["value"] for t in f["transitions"]):
                            out.append(diag("E-FLOW-RULE", r["id"],
                                            f"row {i + 1} sets {state_path} to {e['value']}, but {f['id']} has no '{event}' transition to it"))
    return out


# ---- pass 9: contracts ---------------------------------------------------
def check_ensures(ix):
    out = []
    for s in ix.ir["stories"]:
        for rid in s["uses"]["rules"]:
            r = ix.rule[rid]
            for i, row in enumerate(r["rows"]):
                enc = Enc(ix)
                pre, requires, actor = _context(enc, ix, r)
                pre.append(enc.pred(row["when"]))
                env, notified = _apply(enc, ix, row["then"])
                dom = enc.domain(_paths(requires + s["ensures"] + [row["when"]]) | _effect_paths(row["then"]))
                post = [enc.pred(p, env, notified, actor) for p in s["ensures"]]
                res, m = _solve(dom + pre + [z3.Not(z3.And(post))])
                if res == z3.sat:
                    out.append(diag("E-ENSURES", s["id"], f"'ensures' does not hold after {rid} row {i + 1}",
                                    counter_example=enc.example(m)))
                elif res == z3.unknown:
                    out.append(diag("W-UNKNOWN", s["id"], f"could not decide 'ensures' for {rid} row {i + 1}", severity="warning"))
                for path, expr in env.items():   # a result must stay inside the attribute's bounds
                    a = ix.attr(path) or {}
                    if a.get("type") not in NUMERIC:
                        continue
                    viol = ([expr < a["min"]] if "min" in a else []) + ([expr > a["max"]] if "max" in a else [])
                    if viol:
                        res, m = _solve(dom + pre + [z3.Or(viol)])
                        if res == z3.sat:
                            out.append(diag("E-BOUND", rid, f"row {i + 1} can push {path} outside its bounds",
                                            counter_example=enc.example(m)))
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
        if not s["acceptance"]:
            out.append(diag("E-NO-AC", s["id"], "story has no acceptance criteria"))
        for ac in s["acceptance"]:
            state = {g["path"]: g["value"] for g in ac["given"]}
            notified, fired, actor = set(), 0, None
            try:
                for rid in s["uses"]["rules"]:
                    r = ix.rule[rid]
                    if r.get("trigger", {}).get("event") != ac["when"]:
                        continue
                    actor = r["trigger"].get("actor")
                    hits = [row for row in r["rows"] if _eval(row["when"], state, notified, actor)]
                    for row in hits[:1]:
                        fired += 1
                        for e in row["then"]:
                            if "set" in e:
                                v = e["value"]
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
                if not fired:
                    out.append(diag("E-AC-CONTRA", ac["id"], f"no rule row fires for {ac['when']} with the given values")); continue
                bad = [p for p in ac["then"] if not _eval(p, state, notified, actor, strict=False)]
            except Missing as m:
                out.append(diag("E-AC-INCOMPLETE", ac["id"], f"'Given' must also set {m}")); continue
            if bad:
                out.append(diag("E-AC-CONTRA", ac["id"], "expected result contradicts the rules",
                                counter_example={"expected": bad, "actual": state, "notified": sorted(notified)}))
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
        if q["blocking"]:
            out.append(diag("E-FREE-TEXT", q["about"], q["text"], span=q["provenance"]["source"]))
    return out


# ---- BRD coverage and traceability ---------------------------------------
def check_coverage(ix):
    ir, out = ix.ir, []
    if "requirements" not in ir:
        return out
    reqs = {r["id"]: r for r in ir["requirements"]}
    covered = {}
    for s in ir["stories"]:
        if not s.get("covers"):
            out.append(diag("W-STORY-NO-REQ", s["id"], "story covers no requirement of the BRD", severity="warning"))
        for rid in s.get("covers", []):
            if rid not in reqs:
                out.append(diag("E-REF", s["id"], f"covers unknown requirement {rid}"))
            covered.setdefault(rid, []).append(s["id"])
    sections = {x["id"] for x in ir.get("brd", {}).get("sections", [])}
    actions = {f"{ix.entity[f['entity']]['name']}.{t['event']}" for f in ir["flows"] for t in f["transitions"]}
    for r in ir["requirements"]:
        if r.get("section") and r["section"] not in sections:
            out.append(diag("E-REF", r["id"], f"unknown section {r['section']}"))
        if r["status"] == "deferred":
            if r["id"] in covered:
                out.append(diag("W-DEFERRED-COVERED", r["id"], f"deferred, yet covered by {', '.join(covered[r['id']])}", severity="warning"))
            continue
        if r["type"] in ("functional", "business_rule") and r["id"] not in covered:
            out.append(diag("E-REQ-UNCOVERED", r["id"], f"no story covers this {r['type'].replace('_', ' ')} requirement: {r['text']}"))
        if r["type"] == "nfr":
            if "measure" not in r:
                out.append(diag("E-NFR-UNMEASURABLE", r["id"], "a non-functional requirement needs a measure (metric, op, value, unit)"))
            elif r["measure"].get("applies_to") and r["measure"]["applies_to"] not in actions | set(ix.entity_by_name):
                out.append(diag("E-REF", r["id"], f"measure applies to unknown '{r['measure']['applies_to']}'"))
    used = {e for s in ir["stories"] for e in s["uses"]["entities"]}
    for e in ir["entities"]:
        if e["id"] not in used:
            out.append(diag("W-UNUSED-ENTITY", e["id"], f"no story uses {e['name']}", severity="warning"))
    triggered = {r["trigger"]["event"] for r in ir["rules"] if r.get("trigger")}
    for a in sorted(actions - triggered):
        out.append(diag("W-EVENT-NO-STORY", "flows", f"no story says what happens on {a}", severity="warning"))
    return out


def validate(ir):
    """Run the passes in order. A group runs only if the groups before it are clean."""
    out = []
    for group in ([check_schema], [lambda _: check_refs_types(Index(ir)), lambda _: check_coverage(Index(ir))],
                  [lambda _: check_rules(Index(ir)), lambda _: check_flows(Index(ir)), lambda _: check_provenance(Index(ir))],
                  [lambda _: check_ensures(Index(ir)), lambda _: check_acceptance(Index(ir))]):
        for fn in group:
            out += fn(ir)
        if any(d["severity"] == "error" for d in out):
            break
    return out
