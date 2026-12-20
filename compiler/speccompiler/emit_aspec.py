"""Agent-language emitter (languages.md, section 2). Pure function of the IR."""
import re

from .normalize import H

OPS = {"==": "="}


def short(node_id):
    kind, num = node_id.split("-")[0], int(re.sub(r"\D", "", node_id.split("-")[1]))
    return {"STORY": "S", "RULE": "R", "FLOW": "F"}.get(kind, kind) + str(num)


class Emitter:
    def __init__(self, ir):
        self.ir = ir
        self.entity = {e["id"]: e["name"] for e in ir["entities"]}
        self.actor = {a["id"]: a["name"] for a in ir["actors"]}

    def path(self, p, home):
        return p[len(home) + 1:] if home and p.startswith(home + ".") else p

    def value(self, v, home):
        if isinstance(v, dict):
            return self.path(v["ref"], home)
        if isinstance(v, bool):
            return "true" if v else "false"
        return str(v)

    def pred(self, p, home, nested=False):
        if "always" in p:
            return "always"
        if "all" in p:
            return " & ".join(self.pred(x, home, True) for x in p["all"])
        if "any" in p:
            s = " | ".join(self.pred(x, home, True) for x in p["any"])
            return f"({s})" if nested else s
        if "not" in p:
            return f"!({self.pred(p['not'], home)})"
        if "actorIs" in p:
            return f"actor={self.actor[p['actorIs']]}"
        if "notified" in p:
            return f"notified {self.actor[p['notified']]}"
        left = self.path(p["left"], home)
        if p["op"] == "in":
            return f"{left} in ({','.join(self.value(v, home) for v in p['right'])})"
        if p["op"] == "exists":
            return f"{left} exists"
        op = OPS.get(p["op"], p["op"])
        sep = "" if op in ("=", "!=") else " "
        return f"{left}{sep}{op}{sep}{self.value(p['right'], home)}"

    def effect(self, e, home):
        if "set" in e:
            return f"{self.path(e['set'], home)}={self.value(e['value'], home)}"
        if "notify" in e:
            return f"notify {self.actor[e['notify']]}"
        if "increase" in e:
            return f"{self.path(e['increase'], home)}+={self.value(e['by'], home)}"
        if "decrease" in e:
            return f"{self.path(e['decrease'], home)}-={self.value(e['by'], home)}"
        return f"create {self.entity[e['create']]}"

    # ---- shared prefix -------------------------------------------------
    def prefix_body(self):
        out = []
        for e in self.ir["entities"]:
            out.append(f"entity {e['name']}")
            for a in e["attributes"]:
                t = a["type"]
                if t == "enum":
                    t = f"enum({','.join(a['values'])})"
                elif t == "ref":
                    t = f"ref({self.entity[a['target']]})"
                line = f"  {a['name']}: {t}{'!' if a['required'] else ''}"
                if "min" in a: line += f" >={a['min']}"
                if "max" in a: line += f" <={a['max']}"
                out.append(line)
        out.append("")
        for a in self.ir["actors"]:
            out.append(f"actor {a['name']} can {', '.join(a['permissions'])}" if a["permissions"] else f"actor {a['name']}")
        for f in self.ir["flows"]:
            home = self.entity[f["entity"]]
            out += ["", f"flow {home}.{f['stateAttribute']} from {f['initial']} end {','.join(f['terminal'])}"]
            for t in f["transitions"]:
                who = f"[{self.actor[t['actor']]}]" if "actor" in t else ""
                line = f"  {t['from']} -{t['event']}{who}-> {t['to']}"
                if "guard" in t:
                    line += f" if {self.pred(t['guard'], home)}"
                out.append(line)
        reqs = self.ir.get("requirements", [])
        extra = []
        for r in reqs:
            if r["status"] != "active":
                continue
            if r["type"] == "nfr" and "measure" in r:
                m = r["measure"]
                extra.append(f"nfr {r['id']} {m['metric']} {m['op']} {m['value']} {m['unit']}" + (f" on {m['applies_to']}" if m.get("applies_to") else ""))
            elif r["type"] == "constraint":
                extra.append(f'constraint {r["id"]} "{r["text"]}"')
        for x in self.ir.get("brd", {}).get("outOfScope", []):
            extra.append(f'out "{x}"')
        for r in reqs:
            if r["status"] == "deferred":
                extra.append(f'out {r["id"]} "{r["text"]}"')
        if extra:
            out += [""] + extra
        return "\n".join(out) + "\n"

    def prefix(self):
        body = self.prefix_body()
        h = H(body)[7:23]
        return f"aspec 1.0 prefix {h}\n\n{body}", h

    def rule(self, r):
        home = self.entity[r["entity"]]
        head = f"rule {short(r['id'])} on {home}"
        if r.get("trigger"):
            head += f" when {r['trigger']['event'].split('.')[1]}"
            if r["trigger"].get("actor"):
                head += f"[{self.actor[r['trigger']['actor']]}]"
        return [head] + [f"  {self.pred(row['when'], home)} -> {'; '.join(self.effect(e, home) for e in row['then'])}"
                         for row in r["rows"]]

    # ---- one story -----------------------------------------------------
    def story(self, s, prefix_hash):
        home = self.entity[s["uses"]["entities"][0]] if s["uses"]["entities"] else ""
        uses = [self.entity[e] for e in s["uses"]["entities"]] + [short(r) for r in s["uses"]["rules"]]
        rules = {r["id"]: r for r in self.ir["rules"]}
        out = []
        for rid in s["uses"]["rules"]:
            out += self.rule(rules[rid]) + [""]
        out += [f'story {short(s["id"])} "{s["title"]}" as {self.actor[s["actor"]]}',
               f"  uses {', '.join(uses)}"]
        if s.get("covers"):
            out.append(f"  covers {', '.join(s['covers'])}")
        if s["requires"]:
            out.append(f"  requires {'; '.join(self.pred(p, home) for p in s['requires'])}")
        out.append(f"  ensures {'; '.join(self.pred(p, home) for p in s['ensures'])}")
        for ac in s["acceptance"]:
            given = ", ".join(f"{self.path(g['path'], home)}={self.value(g['value'], home)}" for g in ac["given"])
            then = "; ".join(self.pred(p, home) for p in ac["then"])
            out.append(f"  accept AC{ac['id'].split('-')[-1]}: {given}; {ac['when'].split('.')[1]} => {then}")
        if s.get("nonGoals"):
            out.append(f"  out {', '.join(s['nonGoals'])}")
        body = "\n".join(out) + "\n"
        return f"aspec 1.0 story {H(body)[7:23]} needs {prefix_hash}\n\n{body}"
