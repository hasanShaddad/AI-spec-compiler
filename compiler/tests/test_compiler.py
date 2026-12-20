"""End-to-end tests. Run from the compiler folder:  python -m pytest -q"""
import json
import shutil
from pathlib import Path

import pytest
import yaml

from speccompiler.__main__ import main
from speccompiler.build import build
from speccompiler.model import Model
from speccompiler.normalize import normalize
from speccompiler.parser import ParseError, SentenceParser
from speccompiler.source import SourceError, load_yaml

EXAMPLES = Path(__file__).resolve().parents[2] / "examples"
EN, AR = EXAMPLES / "leave-request", EXAMPLES / "leave-request-ar"


@pytest.fixture
def project(tmp_path):
    def make(src=EN):
        dst = tmp_path / src.name
        shutil.copytree(src, dst, ignore=shutil.ignore_patterns("out", ".speccache", "expected"))
        return dst
    return make


def story_path(p):
    return p / "stories" / "STORY-014.yaml"


def edit(p, old, new):
    f = story_path(p)
    text = f.read_text(encoding="utf-8")
    assert old in text
    f.write_text(text.replace(old, new), encoding="utf-8")


def codes(res):
    return [d["code"] for d in res["diagnostics"]]


def masked_ir(p):
    ir = json.loads((p / "out" / "ir.json").read_text(encoding="utf-8"))
    ir["project"].pop("sourceRoot")
    for s in ir["stories"]:
        s["title"] = s["goal"] = ""
    return ir


def model():
    return Model(yaml.safe_load((EN / "model.yaml").read_text(encoding="utf-8")))


# ---- English and Arabic give the same result ---------------------------
def test_english_builds_and_matches_golden(project):
    p = project()
    res = build(p)
    assert res["status"] == "built" and not res["diagnostics"]
    for rel in ("prefix.aspec", "stories/STORY-014.aspec"):
        assert (p / "out" / rel).read_text(encoding="utf-8") == (EN / "expected" / rel).read_text(encoding="utf-8")


def test_arabic_story_compiles_to_the_same_ir(project):
    en, ar = project(EN), project(AR)
    assert build(en)["status"] == "built"
    res = build(ar)
    assert res["status"] == "built", res["diagnostics"]
    assert masked_ir(en) == masked_ir(ar)
    assert (en / "out" / "prefix.aspec").read_bytes() == (ar / "out" / "prefix.aspec").read_bytes()


def test_mixed_arabic_with_english_identifiers():
    s = SentenceParser(model(), ["LeaveRequest", "LeaveBalance"])
    r = s.rule("عندما يقوم Employee بـ submit لـ LeaveRequest، إذا كان requested_days أقل من أو يساوي balance، "
               "يجب على النظام تعيين status إلى Pending وإشعار Manager.")
    assert r["trigger"] == {"actor": "Employee", "event": "submit", "entity": "LeaveRequest"}
    assert r["when"] == {"left": "LeaveRequest.requested_days", "op": "<=", "right": {"ref": "LeaveBalance.balance"}}
    assert r["then"] == [{"set": "LeaveRequest.status", "value": "Pending"}, {"notify": "ACT-002"}]


def test_arabic_normalization_ignores_diacritics_and_alef_shapes():
    assert normalize("الحَالَةُ  إلى ٥") == normalize("الحالة الى 5")
    s = SentenceParser(model(), ["LeaveRequest", "LeaveBalance"])
    assert s.condition("الحَالَةُ هي مُسوَّدة.") == {"left": "LeaveRequest.status", "op": "==", "right": "Draft"}


def test_or_and_precedence():
    s = SentenceParser(model(), ["LeaveRequest", "LeaveBalance"])
    p = s.condition("status is Draft and requested_days is at least 2 or status is Pending.")
    assert list(p) == ["any"] and list(p["any"][0]) == ["all"]


def test_free_text_is_rejected_not_guessed():
    s = SentenceParser(model(), ["LeaveRequest", "LeaveBalance"])
    with pytest.raises(ParseError):
        s.rule("The system should probably handle long leave requests in a sensible way.")


# ---- seeded defects are all reported -----------------------------------
def test_free_text_sentence_blocks_the_build(project):
    p = project()
    edit(p, "  - status is Draft.", "  - status is Draft.\n  - The request should look reasonable to HR.")
    res = build(p)
    assert res["status"] == "failed" and "E-FREE-TEXT" in codes(res)
    assert not (p / "out" / "prefix.aspec").exists()


def test_rule_gap_reports_a_counter_example(project):
    p = project()
    edit(p, "if requested_days is greater than balance, then the system shall set status to Rejected",
         "if requested_days is greater than 30, then the system shall set status to Rejected")
    res = build(p)
    gap = next(d for d in res["diagnostics"] if d["code"] == "E-RULE-GAP")
    ex = gap["counter_example"]
    assert ex["LeaveBalance.balance"] < ex["LeaveRequest.requested_days"] <= 30


def test_rule_overlap(project):
    p = project()
    edit(p, "if requested_days is greater than balance, then the system shall set status to Rejected",
         "if requested_days is at least balance, then the system shall set status to Rejected")
    assert "E-RULE-OVERLAP" in codes(build(p))


def test_unknown_name_and_bad_enum_value(project):
    p = project()
    edit(p, "set status to Pending", "set status to Waiting")
    assert "E-TYPE" in codes(build(p))
    p2 = project(AR)
    edit(p2, "الحالة هي مسودة.", "الأولوية هي مسودة.")
    assert {"E-REF", "E-FREE-TEXT"} & set(codes(build(p2)))


def test_acceptance_contradicting_the_rules(project):
    p = project()
    edit(p, "Given balance is 2 and requested_days is 3", "Given balance is 9 and requested_days is 3")
    res = build(p)
    assert "E-AC-CONTRA" in codes(res)


def test_ensures_that_does_not_follow(project):
    p = project()
    edit(p, "  - status is one of Pending, Rejected.", "  - status is Pending.")
    assert "E-ENSURES" in codes(build(p))


def test_flow_unreachable_state_and_rule_without_transition(project):
    p = project()
    f = p / "model.yaml"
    text = f.read_text(encoding="utf-8")
    old = "{from: Draft, to: Pending, event: submit"
    assert old in text
    f.write_text(text.replace(old, "{from: Draft, to: Rejected, event: submit"), encoding="utf-8")
    got = codes(build(p))
    assert "E-FLOW-UNREACH" in got and "E-FLOW-RULE" in got


def test_missing_permission(project):
    p = project()
    f = p / "model.yaml"
    f.write_text(f.read_text(encoding="utf-8").replace("can: [LeaveRequest.submit]", "can: []"), encoding="utf-8")
    assert "E-PERM" in codes(build(p))


@pytest.mark.parametrize("src, old, new", [
    (EN, "if requested_days is at most balance", "if urgent is true and requested_days is at most balance"),
    (AR, "إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد", "إذا كان عاجل يساوي true وعدد الأيام المطلوبة لا يزيد عن الرصيد"),
    (AR, "إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد", "إذا كان urgent is true وعدد الأيام المطلوبة لا يزيد عن الرصيد"),
], ids=["english", "arabic", "mixed"])
def test_conditions_on_a_bool_attribute_work(project, src, old, new):
    p = project(src)
    edit_file(p / "model.yaml", "      - name: reason\n",
              "      - name: urgent\n        type: bool\n        required: true\n        ar: [عاجل]\n      - name: reason\n")
    edit(p, old, new)
    gap = next(d for d in build(p)["diagnostics"] if d["code"] == "E-RULE-GAP")
    assert gap["counter_example"]["LeaveRequest.urgent"] is False


def test_a_fraction_against_an_int_attribute_is_exact(project):
    p = project()
    edit(p, "if requested_days is at most balance", "if requested_days is less than 2.5")
    edit(p, "if requested_days is greater than balance", "if requested_days is at least 3")
    assert "E-RULE-GAP" not in codes(build(p))     # 2 days is below 2.5; rounding to 2 would leave it uncovered


def test_text_attribute_expected_to_be_a_number_is_a_contradiction(project):
    p = project()
    edit(p, "reason is INSUFFICIENT_BALANCE", "reason is 3")
    assert codes(build(p)) == ["E-AC-CONTRA"]


# ---- incremental behaviour ---------------------------------------------
def test_second_build_is_up_to_date(project):
    p = project()
    build(p)
    assert build(p)["status"] == "up-to-date"


def test_cosmetic_edit_does_not_change_the_root_hash(project):
    p = project(AR)
    build(p)
    edit(p, "الحالة هي مسودة.", "الحَالَةُ   هي مُسودة.")
    assert build(p)["status"] == "up-to-date"


def test_rewording_reparses_but_emits_nothing(project):
    p = project()
    build(p)
    edit(p, "if requested_days is at most balance", "while requested_days is at most balance")
    res = build(p)
    assert res["status"] == "built"
    assert res["stats"]["parsed"] == 1 and res["stats"]["emitted"] == 0 and res["stats"]["unchanged"] == 2
    assert res["stats"]["changed_nodes"] == ["STORY-014", "STORY-014#rules/RULE-031[0]"]


def test_real_change_rewrites_only_the_story(project):
    p = project()
    build(p)
    edit(p, "set reason to INSUFFICIENT_BALANCE", "set reason to NOT_ENOUGH_DAYS")
    edit(p, "reason is INSUFFICIENT_BALANCE", "reason is NOT_ENOUGH_DAYS")
    res = build(p)
    assert res["status"] == "built" and res["stats"]["emitted"] == 1 and res["stats"]["unchanged"] == 1
    assert "NOT_ENOUGH_DAYS" in (p / "out" / "stories" / "STORY-014.aspec").read_text(encoding="utf-8")


def test_reverting_uses_the_cache(project):
    p = project()
    build(p)
    original = story_path(p).read_text(encoding="utf-8")
    edit(p, "set reason to INSUFFICIENT_BALANCE", "set reason to OTHER")
    edit(p, "reason is INSUFFICIENT_BALANCE", "reason is OTHER")
    assert build(p)["status"] == "built"
    story_path(p).write_text(original, encoding="utf-8")
    res = build(p)
    assert res["stats"]["cache_hits"] == 1 and res["stats"]["parsed"] == 0


def test_output_is_deterministic(project, tmp_path):
    p = project()
    a, b = tmp_path / "a", tmp_path / "b"
    build(p, a, force=True)
    build(p, b, force=True)
    for rel in ("prefix.aspec", "stories/STORY-014.aspec", "ir.json", "manifest.json"):
        assert (a / rel).read_bytes() == (b / rel).read_bytes()


# ---- a complete BRD (Arabic) --------------------------------------------
BRD = EXAMPLES / "leave-management-brd"


def edit_file(path, old, new):
    text = path.read_text(encoding="utf-8")
    assert old in text
    path.write_text(text.replace(old, new), encoding="utf-8")


def test_full_arabic_brd_builds_clean_and_matches_golden(project):
    p = project(BRD)
    res = build(p)
    assert res["status"] == "built" and not res["diagnostics"], res["diagnostics"]
    for rel in ["prefix.aspec"] + [f"stories/STORY-0{n}.aspec" for n in (14, 15, 16, 17)]:
        assert (p / "out" / rel).read_text(encoding="utf-8") == (BRD / "expected" / rel).read_text(encoding="utf-8")
    trace = (p / "out" / "trace.md").read_text(encoding="utf-8")
    assert "| REQ-004 | business_rule | active | STORY-015 | RULE-032 |" in trace


def test_two_stories_with_one_id_are_an_error_not_a_lost_story(project):
    p = project(BRD)
    assert build(p)["status"] == "built"
    shutil.copy(story_path(p), p / "stories" / "STORY-099.yaml")
    res = build(p)                                         # the tree alone would say "up to date"
    assert res["status"] == "failed"
    assert [(d["code"], d["node_id"], d["source_span"]) for d in res["diagnostics"]] == [
        ("E-DUP-ID", "STORY-014", "stories/STORY-099.yaml")]
    assert "stories/STORY-014.yaml" in res["diagnostics"][0]["message"]


@pytest.mark.parametrize("src", [EN, AR])
def test_a_rule_written_twice_is_an_error_not_a_lost_rule(project, src, capsys):
    p = project(src)
    text = story_path(p).read_text(encoding="utf-8")
    rules = text[text.index("  RULE-031:"):text.index("ensures:")]
    edit(p, "ensures:", rules + "ensures:")
    lines = [i for i, ln in enumerate(story_path(p).read_text(encoding="utf-8").split("\n"), 1) if ln == "  RULE-031:"]
    assert main(["build", str(p)]) == 1
    assert capsys.readouterr().err.strip() == (
        f"speccompiler: error: stories/STORY-014.yaml: line {lines[1]}: "
        f"key 'RULE-031' is repeated, first used on line {lines[0]}")
    assert not (p / "out").exists()


@pytest.mark.parametrize("text", ["a: 1\nb: 2\na: 3\n", "x: {a: 1, 'a': 2}\n", "x: &x {p: 1}\ny: {<<: *x, <<: *x}\n"])
def test_repeated_yaml_keys_are_refused(tmp_path, text):
    (tmp_path / "f.yaml").write_text(text, encoding="utf-8")
    with pytest.raises(SourceError, match="is repeated"):
        load_yaml(tmp_path / "f.yaml", "f.yaml")


def test_overriding_a_merged_key_is_allowed(tmp_path):
    text = "a: &a {p: 1, q: 2}\nb: &b {<<: *a, q: 3}\nc: {<<: *b, p: 4}\n"
    (tmp_path / "f.yaml").write_text(text, encoding="utf-8")
    assert load_yaml(tmp_path / "f.yaml", "f.yaml") == {"a": {"p": 1, "q": 2}, "b": {"p": 1, "q": 3}, "c": {"p": 4, "q": 3}}


@pytest.mark.parametrize("old, new, node", [
    ("id: REQ-002", "id: REQ-001", "REQ-001"), ("id: SEC-02", "id: SEC-01", "SEC-01")])
def test_repeated_id_in_the_brd(project, old, new, node):
    p = project(BRD)
    edit_file(p / "brd.yaml", old, new)
    assert [(d["code"], d["node_id"]) for d in build(p)["diagnostics"]] == [("E-DUP-ID", node)]


def test_requirement_without_a_story_is_an_error(project):
    p = project(BRD)
    edit_file(p / "stories" / "STORY-017.yaml", "covers: [REQ-006, REQ-007, REQ-008]", "covers: [REQ-006, REQ-008]")
    res = build(p)
    assert [d["node_id"] for d in res["diagnostics"] if d["code"] == "E-REQ-UNCOVERED"] == ["REQ-007"]


def test_story_covering_an_unknown_requirement(project):
    p = project(BRD)
    edit_file(p / "stories" / "STORY-016.yaml", "covers: [REQ-005, REQ-008]", "covers: [REQ-005, REQ-099]")
    assert "E-REF" in codes(build(p))


def test_nfr_must_be_measurable(project):
    p = project(BRD)
    edit_file(p / "brd.yaml", '    measure: {metric: availability, op: ">=", value: 99.5, unit: percent_per_month}\n', "")
    assert "E-NFR-UNMEASURABLE" in codes(build(p))


def test_deduction_that_can_go_below_zero_is_caught(project):
    p = project(BRD)
    edit_file(p / "stories" / "STORY-015.yaml", "وخصم عدد الأيام المطلوبة من الرصيد", "وخصم 5 من الرصيد")
    res = build(p)
    bound = next(d for d in res["diagnostics"] if d["code"] == "E-BOUND")
    assert bound["counter_example"]["LeaveBalance.balance"] < 5


def test_two_stories_that_disagree_on_one_event(project):
    p = project(BRD)
    edit_file(p / "stories" / "STORY-016.yaml", "ensures:",
              "  RULE-035:\n    - عندما يقوم المدير باعتماد طلب إجازة، يجب على النظام تعيين الحالة إلى مرفوض.\nensures:")
    assert "E-RULE-CONFLICT" in codes(build(p))


def test_changed_requirement_marks_its_stories_stale_until_acknowledged(project):
    from speccompiler.build import ack
    p = project(BRD)
    build(p)
    edit_file(p / "brd.yaml", "عند اعتماد الطلب تُخصم الأيام المطلوبة من رصيد الموظف.",
              "عند اعتماد الطلب تُخصم أيام العمل فقط من رصيد الموظف.")
    res = build(p)
    assert res["status"] == "built"
    assert [(d["code"], d["node_id"]) for d in res["diagnostics"]] == [("W-STALE-STORY", "STORY-015")]
    assert res["stats"]["parsed"] == 0 and res["stats"]["emitted"] == 0     # no story text changed
    assert codes(build(p)) == ["W-STALE-STORY"]                              # still reported while unreviewed
    assert ack(p, "STORY-015") == ["REQ-004"]
    assert build(p)["diagnostics"] == []
