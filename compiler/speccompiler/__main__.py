"""Command line:  python -m speccompiler build <project_dir> [-o OUT] [--force]
                 python -m speccompiler ack <project_dir> <STORY-id>"""
import argparse
import json
import sys

from .build import ack, build
from .source import SourceError


def main(argv=None):
    ap = argparse.ArgumentParser(prog="speccompiler")
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("build", help="compile a project to agent specifications")
    b.add_argument("project")
    b.add_argument("-o", "--out")
    b.add_argument("--force", action="store_true", help="ignore the cache and the previous manifest")
    a = sub.add_parser("ack", help="mark a stale story as reviewed")
    a.add_argument("project")
    a.add_argument("story")
    a.add_argument("-o", "--out")
    args = ap.parse_args(argv)
    if args.cmd == "ack":
        removed = ack(args.project, args.story, args.out)
        print(f"{args.story}: reviewed against {', '.join(removed)}" if removed else f"{args.story} was not stale")
        return 0

    try:
        res = build(args.project, args.out, args.force)
    except SourceError as exc:
        print(f"speccompiler: error: {exc}", file=sys.stderr)
        return 1
    for d in res["diagnostics"]:
        line = f"{d['code']} {d['node_id']}: {d['message']}"
        if d.get("source_span"):
            line += f"  [{d['source_span']}]"
        if "counter_example" in d:
            line += f"\n    example: {json.dumps(d['counter_example'], ensure_ascii=False)}"
        print(line)
    s = res["stats"]
    if res["status"] == "up-to-date":
        print("up to date: source root hash unchanged")
    elif res["status"] == "built":
        print(f"built: {s['stories']} stories, parsed {s['parsed']}, cache hits {s['cache_hits']}, "
              f"files written {s['emitted']}, unchanged {s['unchanged']}")
        if s["changed_nodes"]:
            print("changed: " + ", ".join(s["changed_nodes"]))
    else:
        errors = sum(d["severity"] == "error" for d in res["diagnostics"])
        print(f"failed: {errors} error(s); nothing emitted")
    warnings = sum(d["severity"] == "warning" for d in res["diagnostics"])
    if warnings:
        print(f"{warnings} warning(s)")
    return 0 if res["status"] != "failed" else 1


if __name__ == "__main__":
    sys.exit(main())
