"""Incremental build: Merkle tree, cache, early cutoff, manifest (compiler-logic.md)."""
import json
from pathlib import Path

from . import COMPILER_VERSION, GRAMMAR_VERSION, IR_VERSION
from .emit_aspec import Emitter, short
from .feedback import NOT_CHECKED, complete, render
from .model import Model
from .normalize import H, canonical_json, normalize_tree
from .parser import compile_flows, compile_story
from .source import BRD, MODEL, STORY, SourceError, check_shape, load_yaml
from .validate import Known, diag, validate

VERSIONS = {"compiler_version": COMPILER_VERSION, "ir_schema_version": IR_VERSION, "grammar_version": GRAMMAR_VERSION}
GROUPS = ("requires", "rules", "ensures", "acceptance")


def split_duplicates(stories, brd):
    """Units are keyed by ID: a repeated one would silently replace the other. stories: [(file name, raw)].

    Return ({id: (file name, raw)}, the later stories with a used ID, the BRD without repeated units, diagnostics).
    """
    first, later, diags = {}, [], []
    for fname, raw in stories:
        if "id" not in raw:                                  # its sentences can still be read
            later.append((fname, {**raw, "id": f"stories/{fname}"}))
            diags.append(diag("E-SOURCE", f"stories/{fname}", "missing key 'id'", f"stories/{fname}"))
            continue
        sid = raw["id"]
        if sid in first:
            later.append((fname, raw))
            diags.append(diag("E-DUP-ID", sid, f"duplicate ID, already used in stories/{first[sid][0]}", f"stories/{fname}"))
        else:
            first[sid] = (fname, raw)
    if brd:
        brd = {"id": "BRD-000", **brd}                       # a missing ID is reported by check_shape
        for kind in ("sections", "requirements"):
            seen, kept = set(), []
            for i, u in enumerate(brd.get(kind) or []):
                if "id" not in u:
                    continue
                if u["id"] in seen:
                    diags.append(diag("E-DUP-ID", u["id"], f"duplicate ID in {kind}", f"brd.yaml#{kind}[{i}]"))
                else:
                    kept.append(u)
                seen.add(u["id"])
            if kind in brd:
                brd[kind] = kept
    return first, later, brd, diags


def covers_of(raw):
    return sorted(str(x) for x in raw.get("covers") or [])


def unit_hash(kind, uid, raw):
    return H(kind, uid, canonical_json(normalize_tree(raw)))


def merkle(model_raw, stories, brd=None):
    """Return {'root', 'units': {id: hash}, 'leaves': {leaf id: hash}}."""
    units, leaves, sections = {}, {}, []
    if brd:
        hs = []
        for kind in ("sections", "requirements"):
            for u in sorted(brd.get(kind) or [], key=lambda x: x["id"]):
                units[u["id"]] = unit_hash(kind, u["id"], u)
                hs.append(units[u["id"]])
        meta = {k: v for k, v in brd.items() if k not in ("sections", "requirements")}
        sections.append(H("brd", unit_hash("brd", brd["id"], meta), *hs))
    for kind in ("actors", "entities", "flows", "terms"):
        hs = []
        for u in sorted(model_raw.get(kind) or [], key=lambda x: x["id"]):
            units[u["id"]] = unit_hash(kind, u["id"], u)
            hs.append(units[u["id"]])
        sections.append(H(kind, *hs))
    sections.append(H("constants", canonical_json(normalize_tree(model_raw.get("constants") or {}))))
    hs = []
    for sid in sorted(stories):
        raw, parts = stories[sid][1], []
        meta = {k: v for k, v in raw.items() if k not in GROUPS}
        leaves[f"{sid}#meta"] = unit_hash("meta", sid, meta)
        parts.append(leaves[f"{sid}#meta"])
        for g in GROUPS:
            items = raw.get(g) or []
            if isinstance(items, dict):   # rules: {RULE-id: [sentences]}
                items = [(f"{g}/{rid}[{i}]", s) for rid, ss in items.items() for i, s in enumerate(ss)]
            else:
                items = [(f"{g}[{i}]", s) for i, s in enumerate(items)]
            gh = []
            for lid, sentence in items:
                leaves[f"{sid}#{lid}"] = unit_hash("sentence", lid, sentence)
                gh.append(leaves[f"{sid}#{lid}"])
            parts.append(H(g, *gh))
        units[sid] = H("story", sid, *parts)
        hs.append(units[sid])
    sections.append(H("stories", *hs))
    return {"root": H("project", *sections), "units": units, "leaves": leaves}


def diff(old, new):
    a, b = {**old.get("units", {}), **old.get("leaves", {})}, {**new["units"], **new["leaves"]}
    return sorted(k for k in set(a) | set(b) if a.get(k) != b.get(k))


def story_dependencies(model: Model, raw_story, tree):
    """Hashes of every shared unit a story can depend on."""
    uses = {model.name_of(u) for u in raw_story.get("uses") or []}
    ids = [e["id"] for n, e in model.entities.items() if n in uses]
    ids += [f["id"] for f in model.flows if f["entity"] in uses]
    ids += [a["id"] for a in model.actors.values()] + [t["id"] for t in model.terms]
    return sorted(tree["units"][i] for i in ids) + [H(canonical_json(normalize_tree(model.constants)))]


def stale_diags(stale, stories):
    return [diag("W-STALE-STORY", sid, f"{', '.join(reqs)} changed after this story was written; review it, then edit the story or run 'ack'",
                 f"stories/{stories[sid][0]}", severity="warning")
            for sid, reqs in sorted(stale.items())]


def trace_report(ir):
    """Requirement -> stories -> rules -> acceptance, as a Markdown table."""
    by_req = {}
    for s in ir["stories"]:
        for rid in s.get("covers", []):
            by_req.setdefault(rid, []).append(s)
    lines = [f"# Traceability: {ir['brd']['title']}", "",
             f"Source root: `{ir['project']['sourceRoot']}`", "",
             "| Requirement | Type | Status | Stories | Rules | Acceptance |", "| --- | --- | --- | --- | --- | --- |"]
    for r in ir["requirements"]:
        ss = by_req.get(r["id"], [])
        lines.append("| {} | {} | {} | {} | {} | {} |".format(
            r["id"], r["type"], r["status"], ", ".join(s["id"] for s in ss) or "-",
            ", ".join(sorted({x for s in ss for x in s["uses"]["rules"]})) or "-",
            ", ".join(a["id"] for s in ss for a in s["acceptance"]) or "-"))
    return "\n".join(lines) + "\n"


def write_diagnostics(out_dir, diags):
    """diagnostics.json for code, feedback.md for a person or an agent. With nothing to say there is no feedback.md."""
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "diagnostics.json").write_text(json.dumps(diags, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    feedback = render(diags)
    if feedback:
        (out_dir / "feedback.md").write_text(feedback, encoding="utf-8")
    else:
        (out_dir / "feedback.md").unlink(missing_ok=True)


def last_build_failed(out_dir):
    path = out_dir / "diagnostics.json"
    return path.exists() and '"severity": "error"' in path.read_text(encoding="utf-8")


def ack(project_dir, story_id, out_dir=None):
    """Record that a person reviewed a stale story and it still holds."""
    out_dir = Path(out_dir) if out_dir else Path(project_dir) / "out"
    path = out_dir / "manifest.json"
    manifest = json.loads(path.read_text(encoding="utf-8"))
    removed = manifest.get("stale", {}).pop(story_id, None)
    path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    diags = out_dir / "diagnostics.json"
    if removed and diags.exists():
        write_diagnostics(out_dir, [d for d in json.loads(diags.read_text(encoding="utf-8"))
                                    if (d["code"], d["node_id"]) != ("W-STALE-STORY", story_id)])
    return removed


def build(project_dir, out_dir=None, force=False):
    project_dir = Path(project_dir)
    out_dir = Path(out_dir) if out_dir else project_dir / "out"
    cache_dir = project_dir / ".speccache"
    stats = {"stories": 0, "parsed": 0, "cache_hits": 0, "emitted": 0, "unchanged": 0, "changed_nodes": []}

    known, diags, sources = Known(), [], {}

    def load(path, name, shape):
        """The file as a mapping, or None with the reasons among the diagnostics."""
        try:
            sources[name] = load_yaml(path)
        except SourceError as exc:
            diags.append(diag("E-SOURCE", name, str(exc), name))
            return None
        problems, unknown = check_shape(sources[name], shape, name)
        diags.extend(diag("E-SOURCE", name, message, span) for span, message in problems)
        diags.extend(diag("W-UNKNOWN-KEY", name, message, span, severity="warning") for span, message in unknown)
        only_ids = shape is BRD and all(message == "missing key 'id'" for _, message in problems)
        return sources[name] if not problems or only_ids else None

    model_raw = load(project_dir / "model.yaml", "model.yaml", MODEL)
    loaded = []
    for f in sorted((project_dir / "stories").glob("*.yaml")):
        raw = load(f, f"stories/{f.name}", STORY)
        if raw is None:
            known.unreadable.append(f"stories/{f.name}")
        else:
            loaded.append((f.name, raw))
    brd_path = project_dir / "brd.yaml"
    brd = load(brd_path, "brd.yaml", BRD) if brd_path.exists() else None
    if brd is None and brd_path.exists():
        diags.append(diag(NOT_CHECKED, "brd", "which requirements the stories cover, because brd.yaml cannot be read", "brd.yaml", severity="warning"))
    stories, repeated, brd, duplicates = split_duplicates(loaded, brd)
    diags += duplicates
    stats["stories"] = len(stories)
    tree = merkle(model_raw or {}, stories, brd)

    manifest_path = out_dir / "manifest.json"
    prev = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() and not force else {}
    same_versions = all(prev.get(k) == v for k, v in VERSIONS.items())
    if prev and same_versions and prev.get("source_root") == tree["root"] and not diags and not last_build_failed(out_dir):
        return {"status": "up-to-date", "diagnostics": complete(stale_diags(prev.get("stale", {}), stories), sources),
                "stats": stats, "manifest": prev}
    if prev and same_versions:
        stats["changed_nodes"] = diff(prev.get("tree", {}), tree)

    # A requirement changed but a story that covers it did not: the story needs a human look.
    stale = {}
    if prev:
        old_units = prev.get("tree", {}).get("units", {})
        for sid, (_, raw) in stories.items():
            if old_units.get(sid) != tree["units"][sid]:
                continue                                   # the story itself was edited: it is fresh
            reqs = set(prev.get("stale", {}).get(sid, []))
            reqs |= {r for r in raw.get("covers") or [] if r in old_units and r in tree["units"] and old_units[r] != tree["units"][r]}
            if reqs:
                stale[sid] = sorted(reqs)

    ir = {"irVersion": IR_VERSION, "project": {"id": "unknown", "name": "unknown", "sourceRoot": tree["root"]},
          **{k: [] for k in ("terms", "actors", "entities", "rules", "flows", "stories", "openQuestions")}}
    model = Model(model_raw) if model_raw is not None else None
    if model:
        entities = model.ir_entities()
        diags += [diag("E-MODEL", "model", message, span) for span, message in model.errors]
    fragments = {}
    if not model or model.errors:
        known.model = False
        known.uncompiled = [(raw["id"], covers_of(raw), f"stories/{fname}") for fname, raw in [*stories.values(), *repeated]]
        diags.append(diag(NOT_CHECKED, "model", "the stories, rules and flows, until model.yaml is corrected", "model.yaml", severity="warning"))
    else:
        flows, flow_diags = compile_flows(model)
        diags += flow_diags
        known.broken_flows = {d["node_id"] for d in flow_diags}
        cache_dir.mkdir(exist_ok=True)
        for sid, (fname, raw) in stories.items():
            key = H(f"stories/{fname}", tree["units"][sid], *story_dependencies(model, raw, tree), *VERSIONS.values())[7:]
            cached = cache_dir / f"{key}.json"
            if cached.exists() and not force:
                fragments[sid] = json.loads(cached.read_text(encoding="utf-8"))
                stats["cache_hits"] += 1
            else:
                fragments[sid] = compile_story(model, fname, raw)
                cached.write_text(canonical_json(fragments[sid]), encoding="utf-8")
                stats["parsed"] += 1
            diags += fragments[sid]["diagnostics"]
            known.broken[sid], known.kept[sid] = fragments[sid]["broken"], fragments[sid]["kept"]
        for fname, raw in repeated:
            diags += compile_story(model, fname, raw)["diagnostics"]
        for fname, raw in [stories[sid] for sid, f in fragments.items() if not f["story"]] + repeated:
            known.uncompiled.append((raw["id"], covers_of(raw), f"stories/{fname}"))
        ir.update({
            "project": {"id": model.project["id"], "name": model.project["name"], "sourceRoot": tree["root"]},
            "terms": model.ir_terms(), "actors": model.ir_actors(), "entities": entities,
            "rules": sorted((r for f in fragments.values() for r in f["rules"]), key=lambda n: n["id"]),
            "flows": flows,
            "stories": sorted((f["story"] for f in fragments.values() if f["story"]), key=lambda n: n["id"]),
            "openQuestions": sorted((q for f in fragments.values() for q in f["questions"]), key=lambda n: n["id"]),
        })
    known.reported = {d["source_span"] for d in diags if d["code"] == "E-FREE-TEXT"}
    if brd:
        ir["brd"] = {"id": brd["id"], "title": str(brd.get("title", "")), "version": str(brd.get("version", "")),
                     "sections": [{"id": x["id"], **({"title": str(x["title"])} if "title" in x else {}), "hash": tree["units"][x["id"]]}
                                  for x in sorted(brd.get("sections") or [], key=lambda x: x["id"])],
                     "outOfScope": [str(x) for x in brd.get("out_of_scope") or []]}
        ir["requirements"] = []
        for r in sorted(brd.get("requirements") or [], key=lambda x: x["id"]):
            node = {"id": r["id"], **({"type": r["type"]} if "type" in r else {}), "text": str(r.get("text", "")).strip(),
                    "status": r.get("status", "active"),
                    "provenance": {"source": f"brd.yaml#requirements/{r['id']}", "kind": "stated"}}
            for k in ("section", "priority", "measure"):
                if k in r:
                    node[k] = r[k]
            ir["requirements"].append(node)
    diags = complete(diags + validate(ir, known) + stale_diags(stale, stories), sources)
    write_diagnostics(out_dir, diags)
    if any(d["severity"] == "error" for d in diags):
        return {"status": "failed", "diagnostics": diags, "stats": stats, "manifest": None}

    # ---- emit, skipping every node whose IR did not change (early cutoff) ----
    em = Emitter(ir)
    prefix_text, prefix_hash = em.prefix()
    ir_hash = {"prefix": prefix_hash}
    old_hash = prev.get("ir_hash", {}) if same_versions else {}
    outputs = []
    (out_dir / "stories").mkdir(exist_ok=True)

    def write(rel, text, node, h):
        p = out_dir / rel
        if old_hash.get(node) == h and p.exists():
            stats["unchanged"] += 1
        else:
            p.write_text(text, encoding="utf-8")
            stats["emitted"] += 1
        outputs.append({"path": rel, "kind": "aspec", "built_from": node, "hash": H(text)})

    write("prefix.aspec", prefix_text, "prefix", prefix_hash)
    for s in ir["stories"]:
        text = em.story(s, prefix_hash)
        ir_hash[s["id"]] = H(text)[7:23]
        write(f"stories/{s['id']}.aspec", text, s["id"], ir_hash[s["id"]])

    if brd:
        (out_dir / "trace.md").write_text(trace_report(ir), encoding="utf-8")
    (out_dir / "ir.json").write_text(json.dumps(ir, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    manifest = {**VERSIONS, "source_root": tree["root"], "ir_root": H(canonical_json({**ir, "project": None})),
                "tree": {"units": tree["units"], "leaves": tree["leaves"]}, "ir_hash": ir_hash,
                "short_ids": {short(n["id"]): n["id"] for n in ir["stories"] + ir["rules"] + ir["flows"]},
                "outputs": outputs, "stale": stale}
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return {"status": "built", "diagnostics": diags, "stats": stats, "manifest": manifest}
