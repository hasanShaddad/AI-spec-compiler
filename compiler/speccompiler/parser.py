"""Deterministic sentence parser and lowering to IR (compiler-logic.md, section 7).

One grammar over canonical tokens serves English, Arabic and mixed sentences.
A sentence the grammar does not cover raises ParseError: it is free text and
becomes a blocking open question. An unknown or ambiguous name raises
ResolveError: the sentence is well-formed but refers to something undeclared.
"""
import re

from .lexicon import lex
from .model import Model, prov
from .normalize import normalize

CMP = {"EQ": "==", "NE": "!=", "GT": ">", "GE": ">=", "LT": "<", "LE": "<="}


class ParseError(Exception):
    pass


class ResolveError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


class SentenceParser:
    def __init__(self, model: Model, scope):
        self.m = model
        self.scope = list(scope)  # entity names; the first is the primary entity
        self.toks = []
        self.i = 0

    # ---- token helpers -------------------------------------------------
    def load(self, text):
        self.toks = lex(self.m.apply_aliases(normalize(text)))
        self.i = 0

    def peek(self, k=0):
        j = self.i + k
        return self.toks[j] if j < len(self.toks) else ("END", None)

    def at(self, kind, value=None, k=0):
        t = self.peek(k)
        return t[0] == kind and (value is None or t[1] == value)

    def take(self, kind, value=None, what=None):
        if not self.at(kind, value):
            got = self.peek()
            raise ParseError(f"expected {what or value or kind}, found {got[1] if got[1] is not None else 'end of sentence'}")
        t = self.peek()
        self.i += 1
        return t[1]

    def opt(self, kind, value=None):
        if self.at(kind, value):
            self.i += 1
            return True
        return False

    def end(self):
        self.opt("P", "DOT")
        if not self.at("END"):
            raise ParseError(f"unexpected '{self.peek()[1]}' after the end of the sentence")

    # ---- names ---------------------------------------------------------
    def actor(self):
        n = self.take("NAME", what="an actor name")
        if n not in self.m.actors:
            raise ResolveError("E-REF", f"unknown actor '{n}'")
        return n

    def entity(self):
        n = self.take("NAME", what="an entity name")
        if n not in self.m.entities:
            raise ResolveError("E-REF", f"unknown entity '{n}'")
        return n

    def event(self):
        n = self.take("NAME", what="an event verb")
        for cand in (n, n[:-1] if n.endswith("s") else None, n[:-2] if n.endswith("es") else None):
            if cand and cand in self.m.events:
                return cand
        raise ResolveError("E-REF", f"unknown event '{n}'")

    def try_path(self, name):
        if "." in name:
            return name if self.m.attribute(name) else None
        if not self.scope:
            return None
        if self.m.attribute(f"{self.scope[0]}.{name}"):
            return f"{self.scope[0]}.{name}"
        hits = [e for e in self.scope[1:] if self.m.attribute(f"{e}.{name}")]
        if len(hits) > 1:
            raise ResolveError("E-AMBIG-ATTR", f"'{name}' exists on {', '.join(hits)}; qualify it")
        return f"{hits[0]}.{name}" if hits else None

    def path(self):
        n = self.take("NAME", what="an attribute")
        p = self.try_path(n)
        if not p:
            raise ResolveError("E-REF", f"unknown attribute '{n}'")
        return p

    def literal(self):
        if self.at("NUM"):
            return self.take("NUM")
        n = self.take("NAME", what="a value")
        return {"true": True, "false": False}.get(n.lower(), n)

    def operand(self):
        if self.at("NAME"):
            p = self.try_path(self.peek()[1])
            if p:
                self.i += 1
                return {"ref": p}
        return self.literal()

    # ---- predicates ----------------------------------------------------
    def clause(self):
        if self.opt("KW", "ACTOR_IS"):
            return {"actorIs": self.m.actor_id[self.actor()]}
        if self.opt("KW", "NOTIFIED"):                      # Arabic order: verb first
            return {"notified": self.m.actor_id[self.actor()]}
        if self.at("NAME") and self.at("KW", "NOTIFIED", 1):  # English order
            a = self.actor()
            self.i += 1
            return {"notified": self.m.actor_id[a]}
        nxt = self.peek(1)
        if not (self.at("NAME") and nxt[0] == "KW" and (nxt[1] in CMP or nxt[1] == "IN")):
            raise ParseError("expected '<attribute> <comparison> <value>'")   # not a condition at all
        left = self.path()
        if self.opt("KW", "IN"):
            values = [self.literal()]
            while self.at("P", "COMMA") and self.peek(1)[0] in ("NAME", "NUM"):
                self.i += 1
                values.append(self.literal())
            return {"left": left, "op": "in", "right": values}
        kw = self.peek()
        if kw[0] != "KW" or kw[1] not in CMP:
            raise ParseError(f"expected a comparison after '{left}'")
        self.i += 1
        return {"left": left, "op": CMP[kw[1]], "right": self.operand()}

    def pred(self):
        ors = []
        while True:
            ands = [self.clause()]
            while self.opt("KW", "AND"):
                ands.append(self.clause())
            ors.append(ands[0] if len(ands) == 1 else {"all": ands})
            if not self.opt("KW", "OR"):
                break
        return ors[0] if len(ors) == 1 else {"any": ors}

    # ---- sentences -----------------------------------------------------
    def trigger(self):
        actor, event, entity = self.actor(), self.event(), self.entity()
        if entity not in self.m.events[event]:
            raise ResolveError("E-REF", f"event '{event}' is not declared for {entity}")
        return {"actor": actor, "event": event, "entity": entity}

    def action(self):
        if self.opt("KW", "SET"):
            p = self.path()
            self.take("KW", "TO", "'to'")
            return {"set": p, "value": self.operand()}
        if self.opt("KW", "NOTIFY"):
            return {"notify": self.m.actor_id[self.actor()]}
        if self.opt("KW", "CREATE"):
            return {"create": self.m.entity_id[self.entity()]}
        if self.at("KW", "INCREASE") or self.at("KW", "DECREASE"):
            kind = "increase" if self.take("KW") == "INCREASE" else "decrease"
            p = self.path()
            self.take("KW", "BY", "'by'")
            return {kind: p, "by": self.operand()}
        if self.opt("KW", "DEDUCT"):                     # deduct X from Y
            v = self.operand()
            self.take("KW", "FROM", "'from'")
            return {"decrease": self.path(), "by": v}
        if self.opt("KW", "ADD"):                        # add X to Y
            v = self.operand()
            self.take("KW", "TO", "'to'")
            return {"increase": self.path(), "by": v}
        raise ParseError("expected an action: set, notify, create, increase, decrease, deduct or add")

    def rule(self, text):
        self.load(text)
        trig, when = None, {"always": True}
        if self.opt("KW", "WHEN"):
            trig = self.trigger()
            if trig["entity"] in self.scope:   # the trigger's entity becomes primary
                self.scope = [trig["entity"]] + [e for e in self.scope if e != trig["entity"]]
            self.opt("P", "COMMA")
        if self.opt("KW", "IF"):
            when = self.pred()
            self.opt("P", "COMMA")
        self.opt("KW", "THEN")
        self.take("KW", "SHALL", "'the system shall'")
        effects = [self.action()]
        while self.opt("KW", "AND"):
            effects.append(self.action())
        self.end()
        return {"trigger": trig, "when": when, "then": effects}

    def condition(self, text):
        self.load(text)
        p = self.pred()
        self.end()
        return p

    def acceptance(self, text):
        self.load(text)
        self.take("KW", "GIVEN", "'Given'")
        given = []
        while True:
            p = self.path()
            self.take("KW", "EQ", "'is'")
            given.append({"path": p, "value": self.literal()})
            if not self.opt("KW", "AND"):
                break
        self.opt("P", "COMMA")
        self.take("KW", "WHEN", "'When'")
        trig = self.trigger()
        self.opt("P", "COMMA")
        self.take("KW", "THEN", "'Then'")
        then = self.pred()
        self.end()
        then = then["all"] if isinstance(then, dict) and "all" in then else [then]
        return {"given": given, "when": f"{trig['entity']}.{trig['event']}", "then": then}


def paths_in(pred, acc=None):
    acc = set() if acc is None else acc
    if not isinstance(pred, dict):
        return acc
    if "left" in pred:
        acc.add(pred["left"])
        if isinstance(pred.get("right"), dict):
            acc.add(pred["right"]["ref"])
    for k in ("all", "any"):
        for p in pred.get(k, []):
            paths_in(p, acc)
    if "not" in pred:
        paths_in(pred["not"], acc)
    return acc


def _diag(code, node, span, message):
    return {"code": code, "severity": "error", "node_id": node, "source_span": span, "message": message}


def compile_story(model: Model, filename: str, raw: dict):
    """One story file -> {'story', 'rules', 'questions', 'broken', 'kept', 'diagnostics'}.

    broken: IDs of rules, and keys of the story, that hold a sentence with an error. kept: for 'requires' and
    'ensures', the position in the source of each condition in the IR.
    """
    sid = raw["id"]
    num = int(re.sub(r"\D", "", str(sid)) or 0)
    src = f"stories/{filename}"
    diags, questions, broken, kept = [], [], [], {}

    def problem(exc, span, sentence):
        if isinstance(exc, ResolveError):
            diags.append(_diag(exc.code, sid, span, f"{exc} in: {sentence}"))
        else:
            qid = f"Q-{num:03d}{len(questions) + 1:02d}"
            questions.append({"id": qid, "about": sid, "blocking": True,
                              "text": f"Not in the controlled language ({exc}): {sentence}",
                              "provenance": prov(span)})
            diags.append(_diag("E-FREE-TEXT", sid, span, f"{exc} in: {sentence}"))

    actor = model.name_of(raw.get("actor", ""))
    if actor not in model.actors:
        diags.append(_diag("E-REF", sid, f"{src}#actor", f"unknown actor '{raw['actor']}'") if "actor" in raw
                     else _diag("E-SOURCE", sid, src, "missing key 'actor'"))
    uses = [model.name_of(u) for u in raw.get("uses") or []]
    for u in uses:
        if u not in model.entities:
            diags.append(_diag("E-REF", sid, f"{src}#uses", f"unknown entity '{u}'"))
    known_actor = actor in model.actors
    if any(u not in model.entities for u in uses):   # no attribute could be resolved: every sentence would fail
        return {"story": None, "rules": [], "questions": [], "broken": [], "kept": {}, "diagnostics": diags}

    def failed(part, exc, span, sentence):
        problem(exc, span, sentence)
        if part not in broken:
            broken.append(part)

    def parse_list(key, method):
        """[(position in the source, node)] of the sentences without an error."""
        out = []
        for i, sentence in enumerate(raw.get(key) or []):
            try:
                out.append((i, getattr(SentenceParser(model, uses), method)(sentence)))
            except (ParseError, ResolveError) as exc:
                failed(key, exc, f"{src}#{key}[{i}]", sentence)
        return out

    def conditions(key):
        found = parse_list(key, "condition")
        kept[key] = [i for i, _ in found]
        return [node for _, node in found]

    rules = []
    for rid, sentences in (raw.get("rules") or {}).items():
        rows, trig = [], None
        for i, sentence in enumerate(sentences):
            span = f"{src}#rules/{rid}[{i}]"
            try:
                r = SentenceParser(model, uses).rule(sentence)
            except (ParseError, ResolveError) as exc:
                failed(rid, exc, span, sentence)
                continue
            if rows and r["trigger"] != trig:
                if rid not in broken:
                    broken.append(rid)
                diags.append(_diag("E-RULE-TRIGGER", rid, span, "all sentences of one rule must share the same trigger"))
                continue
            trig = r["trigger"]
            rows.append({"when": r["when"], "then": r["then"], "provenance": prov(span)})
        if not rows:
            continue
        if not trig and not uses:
            broken.append(rid)
            diags.append(_diag("E-REF", rid, f"{src}#rules/{rid}", "the rule has no trigger, so the story must name an entity under 'uses'"))
            continue
        entity = trig["entity"] if trig else uses[0]
        node = {"id": rid, "entity": model.entity_id[entity],
                "inputs": sorted(set().union(*(paths_in(r["when"]) for r in rows))),
                "rows": rows, "provenance": prov(f"{src}#rules/{rid}")}
        if trig:
            node["trigger"] = {"event": f"{trig['entity']}.{trig['event']}", "actor": model.actor_id[trig["actor"]]}
        rules.append(node)

    # An item is numbered by its place in the source, so an error in one item does not rename the others.
    acceptance = [dict(id=f"AC-{num:03d}-{i + 1}", **a) for i, a in parse_list("acceptance", "acceptance")]
    requires, ensures = conditions("requires"), conditions("ensures")
    if not known_actor:
        return {"story": None, "rules": [], "questions": questions, "broken": broken, "kept": kept, "diagnostics": diags}
    story = {
        "id": sid, "title": str(raw.get("title", "")), "actor": model.actor_id[actor], "goal": str(raw.get("goal", "")),
        "uses": {"entities": [model.entity_id[u] for u in uses],
                 "rules": sorted(r["id"] for r in rules),
                 "flows": sorted(f["id"] for f in model.flows if f["entity"] in uses)},
        "requires": requires,
        "ensures": ensures,
        "acceptance": acceptance,
        "provenance": prov(src),
    }
    if raw.get("covers"):
        story["covers"] = sorted(str(x) for x in raw["covers"])
    if raw.get("non_goals"):
        story["nonGoals"] = [str(x) for x in raw["non_goals"]]
    return {"story": story, "rules": rules, "questions": questions, "broken": broken, "kept": kept, "diagnostics": diags}


def compile_flows(model: Model):
    flows, diags = [], []
    for f in model.flows:
        transitions = []
        for i, t in enumerate(f["transitions"]):
            span = f"model.yaml#flows/{f['id']}/transitions[{i}]"
            node = {"from": t["from"], "to": t["to"], "event": t["event"]}
            if t.get("actor"):
                a = model.name_of(t["actor"])
                if a not in model.actors:
                    diags.append(_diag("E-REF", f["id"], span, f"unknown actor '{t['actor']}'"))
                    continue
                node["actor"] = model.actor_id[a]
            if t.get("if"):
                try:
                    node["guard"] = SentenceParser(model, [f["entity"]] + [e for e in model.entities if e != f["entity"]]).condition(t["if"])
                except (ParseError, ResolveError) as exc:
                    code = exc.code if isinstance(exc, ResolveError) else "E-FREE-TEXT"
                    diags.append(_diag(code, f["id"], span, f"{exc} in: {t['if']}"))
                    continue
            transitions.append(node)
        flows.append({"id": f["id"], "entity": model.entity_id[f["entity"]], "stateAttribute": f["state"],
                      "states": list(f["states"]), "initial": f["initial"], "terminal": list(f["terminal"]),
                      "transitions": transitions, "provenance": prov(f"model.yaml#flows/{f['id']}")})
    return sorted(flows, key=lambda n: n["id"]), diags
