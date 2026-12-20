"""Compare the .NET compiler with the Python reference on the same inputs.

    python tests/parity/parity.py <path to speccompiler.exe>

Runs every example and a list of edited examples through both, in temporary folders, and compares exit code,
console text, diagnostics and every output file. Two differences are expected and removed before comparing:
Python writes CRLF on Windows, and the values inside solver counter-examples may be any satisfying model.
Needs the packages of compiler/requirements.txt.
"""
import contextlib
import io
import json
import random
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.dont_write_bytecode = True
sys.path.insert(0, str(ROOT / "compiler"))
from speccompiler.__main__ import main as python_main  # noqa: E402

EN, AR, BRD = "leave-request", "leave-request-ar", "leave-management-brd"
MODEL, S14, S15, S16, S17 = "model.yaml", *(f"stories/STORY-0{n}.yaml" for n in (14, 15, 16, 17))
GT = "if requested_days is greater than balance"
LE = "if requested_days is at most balance"
REASON = "      - name: reason\n"
URGENT = "      - name: urgent\n        type: bool\n        required: true\n"
DAYS_BOUND = "required: true\n        min: 1"
DRAFT = "  - status is Draft.\n"

# name, example, [(file, old text, new text)]
CASES = [
    ("plain", EN, []), ("plain", AR, []), ("plain", BRD, []),
    # text and YAML forms
    ("crlf and tabs", EN, [(S14, "\n", "\r\n"), (S14, "status is Draft", "status  is\u00a0Draft")]),
    ("folded scalar", EN, [(S14, "goal: Request leave without contacting HR", "goal: >\n  Request leave\n  without contacting HR\n")]),
    ("quoted scalars", EN, [(S14, "title: Submit leave request", "title: \"Submit \\\"leave\\\" \\u0623 \\t request\"")]),
    ("number title", EN, [(S14, "title: Submit leave request", "title: 1_000")]),
    ("boolean title", EN, [(S14, "title: Submit leave request", "title: yes")]),
    ("float title", EN, [(S14, "title: Submit leave request", "title: 1.50e+20")]),
    ("null title", EN, [(S14, "title: Submit leave request", "title: ~")]),
    ("octal, hex, base 60", EN, [(S14, "  - payroll impact", "  - 010\n  - 0x1F\n  - 1:30\n  - 0b11\n  - .5\n  - 1e3\n  - -0.0\n  - 1:30.5\n  - 08")]),
    ("anchors and merge", EN, [(MODEL, "    can: [LeaveRequest.submit]", "    can: &c [LeaveRequest.submit]"),
                               (MODEL, "      approve: {ar: [اعتماد]}", "      approve: &a {ar: [اعتماد]}"),
                               (MODEL, "constants:\n", "constants:\n  EXTRA:\n    <<: {note: x}\n    ar: [سبب اخر]\n")]),
    ("astral and control characters", EN, [(S14, "payroll impact", "payroll 😀 impact\n  - \"a\\x01b\\x7f\"")]),
    ("persian digits", AR, [(S14, "٥", "۵")]),
    # constants and numbers
    ("float bound", EN, [(MODEL, DAYS_BOUND, "required: true\n        min: 1.0\n        max: 365")]),
    ("decimal attribute", EN, [(MODEL, "type: int\n        required: true\n        min: 0", "type: decimal\n        required: true\n        min: 0.5")]),
    ("decimal values", EN, [(MODEL, "type: int\n        required: true\n        min: 0", "type: decimal\n        required: true"),
                            (MODEL, "type: int\n        required: true\n        min: 1", "type: decimal\n        required: true"),
                            (S14, "balance is 5 ", "balance is 5.25 ")]),
    ("nfr numbers", BRD, [("brd.yaml", "value: 99.5", "value: 1.0e-7"), ("brd.yaml", "value: 2,", "value: 2.0,")]),
    ("brd version number", BRD, [("brd.yaml", 'version: "1.0"', "version: 1.10")]),
    ("bool condition", EN, [(MODEL, REASON, URGENT + REASON), (S14, LE, "if urgent is true and requested_days is at most balance")]),
    ("bool contract and result", EN, [(MODEL, REASON, URGENT + REASON), (S14, DRAFT, DRAFT + "  - urgent is not false.\n"),
                                      (S14, "Given balance is 5 ", "Given urgent is true and balance is 5 "),
                                      (S14, "Then status is Pending and", "Then urgent is true and status is Pending and")]),
    ("fraction on an int", EN, [(S14, LE, "if requested_days is less than 2.5"), (S14, GT, "if requested_days is at least 3")]),
    ("fraction in an effect", BRD, [(S15, "وخصم عدد الأيام المطلوبة من الرصيد", "وخصم 2.5 من الرصيد")]),
    ("text expected to be a number", EN, [(S14, "reason is INSUFFICIENT_BALANCE", "reason is 3")]),
    # grammar
    ("or, in, not", EN, [(S14, DRAFT, DRAFT + "  - status is Draft and requested_days is at least 2 or status is not Pending.\n")]),
    ("while and where", EN, [(S14, LE, "while requested_days is at most balance")]),
    ("literal on a string attribute", EN, [(S14, DRAFT, DRAFT + "  - reason is one of A, B, 3.\n")]),
    ("free text", EN, [(S14, DRAFT, DRAFT + "  - The request should look reasonable to HR.\n")]),
    ("sentence that is a mapping", EN, [(S14, DRAFT, DRAFT + "  - note: something\n")]),
    ("sentence that is a number", EN, [(S14, DRAFT, DRAFT + "  - 12.50\n")]),
    ("trailing words", EN, [(S14, "status is Draft.", "status is Draft. please")]),
    ("cut short", EN, [(S14, "status is Draft.", "status is")]),
    ("unknown attribute", EN, [(S14, "status is Draft.", "state is Draft.")]),
    ("unknown actor", EN, [(S14, "actor: Employee", "actor: Boss")]),
    ("unknown entity", EN, [(S14, "uses: [LeaveRequest, LeaveBalance]", "uses: [LeaveRequest, Payroll]")]),
    ("unknown event", EN, [(S14, "Employee submits a LeaveRequest, if", "Employee sends a LeaveRequest, if")]),
    ("several open questions", EN, [(S14, DRAFT, DRAFT + "  - a b c.\n  - d e f.\n"), (S14, "Then status is Pending and", "Then maybe status is Pending and")]),
    ("triggers differ", EN, [(S14, "Employee submits a LeaveRequest, " + GT, "Manager approves a LeaveRequest, " + GT)]),
    ("no trigger", BRD, [(S16, "عندما يقوم المدير برفض طلب إجازة، يجب", "يجب")]),
    ("numbers in effects", BRD, [(S17, "وإضافة عدد الأيام المطلوبة إلى الرصيد", "وزيادة الرصيد بمقدار 2")]),
    ("arabic negation", BRD, [(S16, "  - الحالة هي قيد الانتظار.\n", "  - الحالة ليست مسودة.\n  - الحالة هي قيد الانتظار.\n")]),
    ("create effect", EN, [(S14, "and notify Manager.", "and notify Manager and create a LeaveBalance.")]),
    # model errors
    ("flow on unknown entity", EN, [(MODEL, "    entity: LeaveRequest\n    state", "    entity: Nope\n    state")]),
    ("ambiguous alias", EN, [(MODEL, "ar: [السبب]", "ar: [الحالة]")]),
    ("bad ref target", EN, [(MODEL, REASON, "      - name: owner\n        type: ref\n        target: Nope\n" + REASON)]),
    ("good ref target", EN, [(MODEL, REASON, "      - name: owner\n        type: ref\n        target: LeaveBalance\n" + REASON)]),
    ("guard is free text", EN, [(MODEL, "if: requested_days is at most balance", "if: whenever it fits")]),
    ("guard with unknown actor", EN, [(MODEL, "event: approve, actor: Manager", "event: approve, actor: Boss")]),
    # schema
    ("schema: bad id and type", EN, [(MODEL, "id: ACT-001", "id: ACT-1"), (MODEL, "type: string", "type: text")]),
    ("schema: enum without values", EN, [(MODEL, "type: string", "type: enum")]),
    ("schema: duplicate values", EN, [(MODEL, "values: [Draft, Pending, Approved, Rejected]", "values: [Draft, Pending, Approved, Rejected, Draft]")]),
    ("schema: boolean in values", EN, [(MODEL, "values: [Draft, Pending, Approved, Rejected]", "values: [Draft, Pending, Approved, Rejected, yes]")]),
    ("schema: bad name", EN, [(MODEL, "name: HR portal", "name: ''"), (MODEL, "id: hr-portal", "id: HR")]),
    ("schema: extra measure key", BRD, [("brd.yaml", "metric: availability", "metric: availability, 'x-y': 1, zz: 2")]),
    ("schema: no acceptance", EN, [(S14, "acceptance:", "acceptance: []\nold:")]),
    ("schema: bad priority", BRD, [("brd.yaml", "priority: could", "priority: maybe")]),
    # references, types, coverage
    ("bad enum value", EN, [(S14, "set status to Pending", "set status to Waiting")]),
    ("text in a number", EN, [(S14, "balance is 5 ", "balance is many ")]),
    ("out of bounds", EN, [(S14, "requested_days is 3, When the Employee submits a LeaveRequest, Then status is Pending", "requested_days is 0, When the Employee submits a LeaveRequest, Then status is Pending")]),
    ("number against text", EN, [(S14, LE, "if requested_days is at most reason")]),
    ("order on an enum", EN, [(S14, DRAFT, DRAFT + "  - status is at least 3.\n")]),
    ("permission without event", EN, [(MODEL, "can: [LeaveRequest.submit]", "can: [LeaveRequest.submit, LeaveRequest.fly]")]),
    ("duplicate ids", EN, [(MODEL, "id: ACT-002", "id: ACT-001")]),
    ("duplicate story id", BRD, [(S15, "id: STORY-015", "id: STORY-014"), (S17, "id: STORY-017", "id: STORY-014")]),
    ("repeated rule in one story", EN, [(S14, "ensures:", "  RULE-031:\n    - When the Employee submits a LeaveRequest, then the system shall set status to Approved.\nensures:")]),
    ("repeated key in the model", AR, [(MODEL, "constants:", "actors: []\nconstants:")]),
    ("duplicate requirement and section", BRD, [("brd.yaml", "id: REQ-002", "id: REQ-001"), ("brd.yaml", "id: SEC-02", "id: SEC-01")]),
    ("uncovered requirement", BRD, [(S17, "covers: [REQ-006, REQ-007, REQ-008]", "covers: [REQ-006, REQ-008]")]),
    ("unknown requirement", BRD, [(S16, "covers: [REQ-005, REQ-008]", "covers: [REQ-005, REQ-099]")]),
    ("no covers", BRD, [(S16, "covers: [REQ-005, REQ-008]\n", "")]),
    ("deferred but covered", BRD, [(S16, "covers: [REQ-005, REQ-008]", "covers: [REQ-005, REQ-008, REQ-009]")]),
    ("nfr without measure", BRD, [("brd.yaml", '    measure: {metric: availability, op: ">=", value: 99.5, unit: percent_per_month}\n', "")]),
    ("measure target unknown", BRD, [("brd.yaml", "applies_to: LeaveRequest.submit", "applies_to: LeaveRequest.fly")]),
    ("unknown section", BRD, [("brd.yaml", "section: SEC-05", "section: SEC-55")]),
    ("unused entity", BRD, [(MODEL, "constants:\n", "  - id: ENT-003\n    name: Payslip\n    attributes:\n      - {name: total, type: decimal}\n\nconstants:\n")]),
    ("fewer stories", BRD, [(S17, None, None)]),
    # rules, flows, contracts, acceptance
    ("gap", EN, [(S14, GT, "if requested_days is greater than 30")]),
    ("overlap", EN, [(S14, GT, "if requested_days is at least balance")]),
    ("conflict", BRD, [(S16, "ensures:", "  RULE-035:\n    - عندما يقوم المدير باعتماد طلب إجازة، يجب على النظام تعيين الحالة إلى مرفوض.\nensures:")]),
    ("broken contract", EN, [(S14, "  - status is one of Pending, Rejected.", "  - status is Pending.")]),
    ("contract on notification", EN, [(S14, "  - status is one of Pending, Rejected.", "  - status is Rejected or Manager is notified.")]),
    ("contract on the actor", EN, [(S14, "  - status is one of Pending, Rejected.", "  - actor is Employee.")]),
    ("below zero", BRD, [(S15, "وخصم عدد الأيام المطلوبة من الرصيد", "وخصم 5 من الرصيد")]),
    ("unreachable state", EN, [(MODEL, "{from: Draft, to: Pending, event: submit", "{from: Draft, to: Rejected, event: submit")]),
    ("dead end", EN, [(MODEL, "terminal: [Approved, Rejected]", "terminal: [Approved]")]),
    ("undeclared state", EN, [(MODEL, "    states: [Draft, Pending, Approved, Rejected]", "    states: [Draft, Pending, Approved]")]),
    ("state is not an enum", EN, [(MODEL, "state: status", "state: reason")]),
    ("no permission", EN, [(MODEL, "can: [LeaveRequest.submit]", "can: []")]),
    ("contradiction", EN, [(S14, "Given balance is 2 and", "Given balance is 9 and")]),
    ("input not given", EN, [(S14, "Given balance is 5 and requested_days is 3", "Given requested_days is 3")]),
    ("result not set", EN, [(S14, "Then status is Pending and", "Then reason is X and status is Pending and")]),
    ("result is not", EN, [(S14, "Then status is Pending and", "Then reason is not X and status is Pending and")]),
    ("no row fires", BRD, [(S17, "بفرض أن الحالة هي معتمد و", "بفرض أن الحالة هي مسودة و")]),
]


def mutations(count, seed=7):
    """Random small edits: drop, repeat or swap words inside story sentences."""
    rnd = random.Random(seed)
    sources = [(ex, f) for ex in (EN, AR, BRD) for f in (S14, S15, S16, S17) if (ROOT / "examples" / ex / f).exists()]
    for n in range(count):
        ex, f = rnd.choice(sources)
        lines = (ROOT / "examples" / ex / f).read_text(encoding="utf-8").split("\n")
        i = rnd.choice([k for k, ln in enumerate(lines) if ln.lstrip().startswith("- ")])
        head, words = lines[i][:lines[i].index("- ") + 2], lines[i].lstrip()[2:].split(" ")
        j, k = rnd.randrange(len(words)), rnd.randrange(len(words))
        kind = rnd.choice(["drop", "repeat", "swap", "number"])
        if kind == "drop" and len(words) > 1:
            del words[j]
        elif kind == "repeat":
            words.insert(j, words[k])
        elif kind == "swap":
            words[j], words[k] = words[k], words[j]
        else:
            words[j] = rnd.choice(["0", "3", "-1", "007", "true", "Pending", "balance", "مسودة", "الرصيد"])
        yield f"mutation {n} ({kind}) {f}:{i + 1}", ex, [(f, lines[i], head + " ".join(words))]


def prepare(folder, example, edits):
    dst = folder / "p"
    shutil.copytree(ROOT / "examples" / example, dst, ignore=shutil.ignore_patterns("out", ".speccache", "expected"))
    for rel, old, new in edits:
        path = dst / rel
        if old is None:
            path.unlink()
            continue
        text = path.read_text(encoding="utf-8")
        assert old in text, f"{rel}: {old!r} not found"
        path.write_bytes(text.replace(old, new).encode("utf-8"))
    return dst


def run_python(project, *args):
    out = io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(io.StringIO()):   # YAML libraries word errors differently
        try:
            code = python_main([args[0], str(project), *args[1:]])
        except Exception as exc:                                  # the reference crashed: exit code 1
            return 1, f"CRASH {type(exc).__name__}: {exc}"
    return code, out.getvalue()


def run_dotnet(exe, project, *args):
    r = subprocess.run([exe, args[0], str(project), *args[1:]], capture_output=True)
    return r.returncode, r.stdout.decode("utf-8").replace("\r\n", "\n"), r.stderr.decode("utf-8")


SOLVER_CODES = ("E-RULE-GAP", "E-RULE-OVERLAP", "E-RULE-CONFLICT", "E-ENSURES", "E-BOUND")


def mask_console(text):
    keep, solver = [], False
    for line in text.split("\n"):
        if line.startswith("    example: ") and solver:
            line = "    example: " + " ".join(sorted(json.loads(line[13:])))
        solver = line.startswith(SOLVER_CODES)
        keep.append(line)
    return "\n".join(keep)


def files(project):
    result = {}
    for p in sorted(list((project / "out").rglob("*")) + list((project / ".speccache").rglob("*"))):
        if p.is_file():
            text = p.read_bytes().replace(b"\r\n", b"\n").decode("utf-8")
            if p.name == "diagnostics.json":
                diags = json.loads(text)
                for d in diags:
                    if d["code"] in SOLVER_CODES:
                        d["counter_example"] = sorted(d["counter_example"])
                text = json.dumps(diags, ensure_ascii=False, indent=1)
            result[p.relative_to(project).as_posix()] = text
    return result


def compare(exe, name, example, edits):
    """Return (problem or None, python exit code, python text)."""
    with tempfile.TemporaryDirectory() as t1, tempfile.TemporaryDirectory() as t2:
        a, b = prepare(Path(t1), example, edits), prepare(Path(t2), example, edits)
        for step in (("build",), ("build",), ("build", "--force")):
            code_a, text_a = run_python(a, *step)
            code_b, text_b, err = run_dotnet(exe, b, *step)
            if text_a.startswith("CRASH"):
                return f"REFERENCE CRASH {text_a[6:110]} | .NET exit {code_b}: {(err or text_b).strip()[:200]}", code_a, text_a
            if code_a != code_b:
                return f"exit code {code_a} against {code_b}\n{text_a}\n{text_b}\n{err}", code_a, text_a
            if mask_console(text_a) != mask_console(text_b):
                return f"console text differs\n--- python\n{text_a}\n--- dotnet\n{text_b}", code_a, text_a
            fa, fb = files(a), files(b)
            if fa != fb:
                bad = [k for k in sorted(set(fa) | set(fb)) if fa.get(k) != fb.get(k)]
                return f"files differ: {bad}\n--- python\n{str(fa.get(bad[0]))[:1500]}\n--- dotnet\n{str(fb.get(bad[0]))[:1500]}", code_a, text_a
    return None, code_a, text_a


def edit(project, rel, old, new):
    path = project / rel
    text = path.read_text(encoding="utf-8")
    assert old in text, f"{rel}: {old!r} not found"
    path.write_bytes(text.replace(old, new).encode("utf-8"))


def compare_history(exe):
    """One project edited step by step: stale stories, ack, rewording, revert. Yields (step, problem or None)."""
    req = ("brd.yaml", "تُخصم الأيام المطلوبة من رصيد الموظف.", "تُخصم أيام العمل فقط من رصيد الموظف.")
    word = (S17, "إذا كانت الحالة هي معتمد", "إذا كان الحالة تساوي معتمد")
    steps = [
        ("first build", None, ("build",)), ("requirement edited", req, ("build",)), ("still stale", None, ("build",)),
        ("ack", None, ("ack", "STORY-015")), ("ack again", None, ("ack", "STORY-015")), ("after ack", None, ("build",)),
        ("reworded", word, ("build",)), ("reverted", (word[0], word[2], word[1]), ("build",)),
        ("cosmetic edit", (S17, "  - الحالة هي ملغي.", "  - الحَالة  هي ملغي."), ("build",)),
        ("story edited", (S15, "title: اعتماد طلب إجازة", "title: اعتماد"), ("build",)),
    ]
    with tempfile.TemporaryDirectory() as t1, tempfile.TemporaryDirectory() as t2:
        a, b = prepare(Path(t1), BRD, []), prepare(Path(t2), BRD, [])
        for name, change, step in steps:
            for p in (a, b):
                if change:
                    edit(p, *change)
            code_a, text_a = run_python(a, *step)
            code_b, text_b, err = run_dotnet(exe, b, *step)
            same = (code_a, text_a) == (code_b, text_b) and files(a) == files(b)
            yield name, None if same else f"{code_a} {text_a!r}\n{code_b} {text_b!r} {err}"
        # Each implementation accepts the manifest and the cache of the other.
        _, text, _ = run_dotnet(exe, a, "build")
        yield "dotnet after python", None if text.startswith("up to date") else text
        _, text = run_python(b, "build")
        yield "python after dotnet", None if text.startswith("up to date") else text


def main():
    exe = str(Path(sys.argv[1]).resolve())
    count = int(sys.argv[2]) if len(sys.argv) > 2 else 60
    bad, crashes, codes = 0, 0, set()
    total = 0
    for name, example, edits in CASES + list(mutations(count)):
        total += 1
        problem, _, text = compare(exe, name, example, edits)
        codes |= set(re.findall(r"^([EW]-[A-Z-]+)", text, re.M))
        if problem and problem.startswith("REFERENCE CRASH"):
            crashes += 1
            print(f"[crash] {example}: {name}: {problem}")
        elif problem:
            bad += 1
            print(f"[DIFF] {example}: {name}: {problem}\n")
    for name, problem in compare_history(exe):
        total += 1
        if problem:
            bad += 1
            print(f"[DIFF] history: {name}: {problem}\n")
    print(f"{total} cases: {total - bad - crashes} equal, {bad} different, {crashes} where the reference crashed")
    print("diagnostic codes seen: " + ", ".join(sorted(codes)))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
