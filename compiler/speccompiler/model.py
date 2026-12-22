"""The shared model (model.yaml): actors, entities, flows, terms, and Arabic aliases."""
import re

from .normalize import normalize


def prov(source):
    return {"source": source, "kind": "stated"}


class Model:
    """Read 'errors' after ir_entities(): with one entry the model must not be used."""

    def __init__(self, raw: dict):
        self.raw = raw
        self.errors = []   # (place, message)
        self.project = raw["project"]
        self.actors = {a["name"]: a for a in raw.get("actors") or []}
        self.entities = {e["name"]: e for e in raw.get("entities") or []}
        self.flows = raw.get("flows") or []
        self.terms = raw.get("terms") or []
        self.constants = raw.get("constants") or {}
        self.entity_id = {n: e["id"] for n, e in self.entities.items()}
        self.actor_id = {n: a["id"] for n, a in self.actors.items()}
        self.events = {}  # event name -> set of entity names
        for f in self.flows:
            if f["entity"] not in self.entities:
                self.errors.append((f"model.yaml#flows/{f['id']}", f"flow {f['id']}: unknown entity {f['entity']}"))
                continue
            for ev in f.get("events") or {}:
                self.events.setdefault(ev, set()).add(f["entity"])
        self._alias = {}
        self._collect_aliases()
        self._patterns = [(self._compile(a), c) for a, c in
                          sorted(self._alias.items(), key=lambda kv: -len(kv[0]))]

    # ---- aliases -------------------------------------------------------
    def _add(self, alias, canonical):
        a = normalize(alias)
        if not a:
            self.errors.append(("model.yaml", f"empty alias for {canonical}"))
            return
        first, *rest = a.split()
        if first.startswith("ال") and len(first) > 3:
            first = first[2:]
        key = " ".join([first] + rest)
        if key in self._alias and self._alias[key] != canonical:
            self.errors.append(("model.yaml", f"alias '{alias}' maps to both {self._alias[key]} and {canonical}"))
            return
        self._alias[key] = canonical

    def _collect_aliases(self):
        for a in self.actors.values():
            for x in a.get("ar") or []:
                self._add(x, a["name"])
        for e in self.entities.values():
            for x in e.get("ar") or []:
                self._add(x, e["name"])
            for at in e["attributes"]:
                for x in at.get("ar") or []:
                    self._add(x, f"{e['name']}.{at['name']}")
                for value, names in (at.get("values_ar") or {}).items():
                    for x in names:
                        self._add(x, value)
        for f in self.flows:
            for ev, spec in (f.get("events") or {}).items():
                for x in (spec or {}).get("ar") or []:
                    self._add(x, ev)
        for code, spec in self.constants.items():
            for x in (spec or {}).get("ar") or []:
                self._add(x, code)

    @staticmethod
    def _compile(alias):
        body = r"\s+".join(re.escape(w) for w in alias.split())
        # optional conjunction, then an optional preposition and/or definite article
        return re.compile(r"(?<!\S)(?P<w>[وف]?)(?:لل|[بلك]?(?:ال)?)?" + body + r"(?!\S)")

    def apply_aliases(self, text: str) -> str:
        t = re.sub(r"([،,;؛])", r" \1 ", text)
        t = re.sub(r"\.(?=\s|$)", " . ", t)
        for pat, canon in self._patterns:
            t = pat.sub(lambda m: (" و " if m.group("w") == "و" else " ") + canon + " ", t)
        return re.sub(r"\s+", " ", t).strip()

    def name_of(self, text: str) -> str:
        """Resolve a bare field value (actor, entity) that may be an alias."""
        return self.apply_aliases(normalize(text))

    # ---- lookups -------------------------------------------------------
    def attribute(self, path: str):
        ent, _, attr = path.partition(".")
        e = self.entities.get(ent)
        if not e:
            return None
        return next((a for a in e["attributes"] if a["name"] == attr), None)

    # ---- IR for the shared model ---------------------------------------
    def ir_terms(self):
        out = []
        for t in self.terms:
            node = {"id": t["id"], "name": t["name"], "definition": t["definition"],
                    "provenance": prov(f"model.yaml#terms/{t['id']}")}
            if t.get("ar"):
                node["aliases"] = list(t["ar"])
            out.append(node)
        return sorted(out, key=lambda n: n["id"])

    def ir_actors(self):
        return sorted(({"id": a["id"], "name": a["name"], "permissions": sorted(a.get("can") or []),
                        "provenance": prov(f"model.yaml#actors/{a['name']}")}
                       for a in self.actors.values()), key=lambda n: n["id"])

    def ir_entities(self):
        out = []
        for e in self.entities.values():
            attrs = []
            for at in e["attributes"]:
                a = {"name": at["name"], "type": at["type"], "required": bool(at.get("required", False))}
                for k in ("values", "min", "max", "pattern"):
                    if k in at:
                        a[k] = at[k]
                if at["type"] == "ref":
                    if at.get("target") not in self.entity_id:
                        self.errors.append((f"model.yaml#entities/{e['name']}", f"{e['name']}.{at['name']}: unknown target {at.get('target')}"))
                        continue
                    a["target"] = self.entity_id[at["target"]]
                attrs.append(a)
            out.append({"id": e["id"], "name": e["name"], "attributes": attrs,
                        "provenance": prov(f"model.yaml#entities/{e['name']}")})
        return sorted(out, key=lambda n: n["id"])
