using System.Numerics;
using static SpecCompiler.Tests.TestProject;

namespace SpecCompiler.Tests;

/// <summary>
/// One test for each test of compiler/tests/test_compiler.py, in the same order and with the same name.
/// Golden files are compared byte for byte, which is stricter than the Python tests.
/// </summary>
public sealed class ReferenceTests
{
    private const string RejectedRow = "if requested_days is greater than balance, then the system shall set status to Rejected";

    private static SentenceParser Parser() =>
        new(new Model((Map)YamlLoader.Load(SourceText.Read(Path.Combine(ExampleDir(En), "model.yaml")))!), ["LeaveRequest", "LeaveBalance"]);

    private static void AssertJson(string expected, object? actual) =>
        Assert.Equal(Json.Canonical(Json.Parse(expected)), Json.Canonical(actual));

    private static string MaskedIr(TestProject p)
    {
        var ir = (Map)Json.Parse(p.Read("out/ir.json"))!;
        ir.Obj("project").Remove("sourceRoot");
        foreach (var s in ir.Maps("stories")) s["title"] = s["goal"] = "";
        return Json.Canonical(ir);
    }

    // ---- English and Arabic give the same result -----------------------
    [Fact]
    public void English_builds_and_matches_golden()
    {
        using var p = new TestProject();
        p.Build().AssertClean();
        foreach (string rel in (string[])["prefix.aspec", "stories/STORY-014.aspec"])
            Assert.Equal(Expected(En, rel), p.Output(rel));
    }

    [Fact]
    public void Arabic_story_compiles_to_the_same_ir()
    {
        using var en = new TestProject(En);
        using var ar = new TestProject(Ar);
        en.Build().AssertClean();
        ar.Build().AssertClean();
        Assert.Equal(MaskedIr(en), MaskedIr(ar));
        Assert.Equal(en.Output("prefix.aspec"), ar.Output("prefix.aspec"));
        Assert.Equal(Expected(Ar, "prefix.aspec"), ar.Output("prefix.aspec"));
        Assert.Equal(Expected(Ar, "stories/STORY-014.aspec"), ar.Output("stories/STORY-014.aspec"));
    }

    [Fact]
    public void Mixed_arabic_with_english_identifiers()
    {
        var r = Parser().Rule("عندما يقوم Employee بـ submit لـ LeaveRequest، إذا كان requested_days أقل من أو يساوي balance، "
                              + "يجب على النظام تعيين status إلى Pending وإشعار Manager.");
        AssertJson("""{"actor": "Employee", "event": "submit", "entity": "LeaveRequest"}""", r["trigger"]);
        AssertJson("""{"left": "LeaveRequest.requested_days", "op": "<=", "right": {"ref": "LeaveBalance.balance"}}""", r["when"]);
        AssertJson("""[{"set": "LeaveRequest.status", "value": "Pending"}, {"notify": "ACT-002"}]""", r["then"]);
    }

    [Fact]
    public void Arabic_normalization_ignores_diacritics_and_alef_shapes()
    {
        Assert.Equal(Normalizer.Normalize("الحالة الى 5"), Normalizer.Normalize("الحَالَةُ  إلى ٥"));
        AssertJson("""{"left": "LeaveRequest.status", "op": "==", "right": "Draft"}""", Parser().Condition("الحَالَةُ هي مُسوَّدة."));
    }

    [Fact]
    public void Or_and_precedence()
    {
        var p = Parser().Condition("status is Draft and requested_days is at least 2 or status is Pending.");
        Assert.Equal(["any"], p.Keys);
        Assert.Equal(["all"], p.Maps("any").First().Keys);
    }

    [Fact]
    public void Free_text_is_rejected_not_guessed() => Assert.Throws<ParseException>(() =>
        Parser().Rule("The system should probably handle long leave requests in a sensible way."));

    // ---- seeded defects are all reported -------------------------------
    [Fact]
    public void Free_text_sentence_blocks_the_build()
    {
        using var p = new TestProject();
        p.EditStory("  - status is Draft.", "  - status is Draft.\n  - The request should look reasonable to HR.");
        var res = p.Build();
        Assert.Equal(BuildStatus.Failed, res.Status);
        Assert.Contains("E-FREE-TEXT", res.Codes());
        Assert.False(File.Exists(p.PathOf("out/prefix.aspec")));
    }

    [Fact]
    public void Rule_gap_reports_a_counter_example()
    {
        using var p = new TestProject();
        p.EditStory(RejectedRow, "if requested_days is greater than 30, then the system shall set status to Rejected");
        var ex = p.Build().Diagnostic("E-RULE-GAP").Obj("counter_example");
        var days = (BigInteger)ex["LeaveRequest.requested_days"]!;
        Assert.True((BigInteger)ex["LeaveBalance.balance"]! < days && days <= 30);
    }

    [Fact]
    public void Rule_overlap()
    {
        using var p = new TestProject();
        p.EditStory(RejectedRow, "if requested_days is at least balance, then the system shall set status to Rejected");
        Assert.Contains("E-RULE-OVERLAP", p.Build().Codes());
    }

    [Fact]
    public void Unknown_name_and_bad_enum_value()
    {
        using var en = new TestProject();
        en.EditStory("set status to Pending", "set status to Waiting");
        Assert.Contains("E-TYPE", en.Build().Codes());
        using var ar = new TestProject(Ar);
        ar.EditStory("الحالة هي مسودة.", "الأولوية هي مسودة.");
        Assert.Contains(ar.Build().Codes(), c => c is "E-REF" or "E-FREE-TEXT");
    }

    [Fact]
    public void Acceptance_contradicting_the_rules()
    {
        using var p = new TestProject();
        p.EditStory("Given balance is 2 and requested_days is 3", "Given balance is 9 and requested_days is 3");
        Assert.Contains("E-AC-CONTRA", p.Build().Codes());
    }

    [Fact]
    public void Ensures_that_does_not_follow()
    {
        using var p = new TestProject();
        p.EditStory("  - status is one of Pending, Rejected.", "  - status is Pending.");
        Assert.Contains("E-ENSURES", p.Build().Codes());
    }

    [Fact]
    public void Flow_unreachable_state_and_rule_without_transition()
    {
        using var p = new TestProject();
        p.Edit("model.yaml", "{from: Draft, to: Pending, event: submit", "{from: Draft, to: Rejected, event: submit");
        var codes = p.Build().Codes();
        Assert.Contains("E-FLOW-UNREACH", codes);
        Assert.Contains("E-FLOW-RULE", codes);
    }

    [Fact]
    public void Missing_permission()
    {
        using var p = new TestProject();
        p.Edit("model.yaml", "can: [LeaveRequest.submit]", "can: []");
        Assert.Contains("E-PERM", p.Build().Codes());
    }

    private const string BoolAttribute = "      - name: urgent\n        type: bool\n        required: true\n        ar: [عاجل]\n";

    [Theory]
    [InlineData(En, "requested_days is at most balance, then the system shall set status to Pending", "urgent is true and requested_days is at most balance, then the system shall set status to Pending")]
    [InlineData(Ar, "إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد", "إذا كان عاجل يساوي true وعدد الأيام المطلوبة لا يزيد عن الرصيد")]
    [InlineData(Ar, "إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد", "إذا كان urgent is true وعدد الأيام المطلوبة لا يزيد عن الرصيد")]
    public void Conditions_on_a_bool_attribute_work(string example, string old, string replacement)
    {
        using var p = new TestProject(example);
        p.Edit("model.yaml", "      - name: reason\n", BoolAttribute + "      - name: reason\n");
        p.EditStory(old, replacement);
        var gap = p.Build().Diagnostic("E-RULE-GAP");
        Assert.Equal(false, gap.Obj("counter_example")["LeaveRequest.urgent"]);
    }

    [Fact]
    public void A_fraction_against_an_int_attribute_is_exact()
    {
        using var p = new TestProject();
        p.EditStory("if requested_days is at most balance", "if requested_days is less than 2.5");
        p.EditStory("if requested_days is greater than balance", "if requested_days is at least 3");
        Assert.DoesNotContain("E-RULE-GAP", p.Build().Codes());
    }

    [Fact]
    public void Text_attribute_expected_to_be_a_number_is_a_contradiction()
    {
        using var p = new TestProject();
        p.EditStory("reason is INSUFFICIENT_BALANCE", "reason is 3");
        Assert.Equal(["E-AC-CONTRA"], p.Build().Codes());
    }

    // ---- incremental behaviour -----------------------------------------
    [Fact]
    public void Second_build_is_up_to_date()
    {
        using var p = new TestProject();
        p.Build();
        Assert.Equal(BuildStatus.UpToDate, p.Build().Status);
    }

    [Fact]
    public void Cosmetic_edit_does_not_change_the_root_hash()
    {
        using var p = new TestProject(Ar);
        p.Build();
        p.EditStory("الحالة هي مسودة.", "الحَالَةُ   هي مُسودة.");
        Assert.Equal(BuildStatus.UpToDate, p.Build().Status);
    }

    [Fact]
    public void Rewording_reparses_but_emits_nothing()
    {
        using var p = new TestProject();
        p.Build();
        p.EditStory("if requested_days is at most balance", "while requested_days is at most balance");
        var res = p.Build();
        Assert.Equal(BuildStatus.Built, res.Status);
        Assert.Equal((1, 0, 2), (res.Stats.Parsed, res.Stats.Emitted, res.Stats.Unchanged));
        Assert.Equal(["STORY-014", "STORY-014#rules/RULE-031[0]"], res.Stats.ChangedNodes);
    }

    [Fact]
    public void Real_change_rewrites_only_the_story()
    {
        using var p = new TestProject();
        p.Build();
        p.EditStory("set reason to INSUFFICIENT_BALANCE", "set reason to NOT_ENOUGH_DAYS");
        p.EditStory("reason is INSUFFICIENT_BALANCE", "reason is NOT_ENOUGH_DAYS");
        var res = p.Build();
        Assert.Equal((BuildStatus.Built, 1, 1), (res.Status, res.Stats.Emitted, res.Stats.Unchanged));
        Assert.Contains("NOT_ENOUGH_DAYS", p.Read("out/stories/STORY-014.aspec"));
    }

    [Fact]
    public void Reverting_uses_the_cache()
    {
        using var p = new TestProject();
        p.Build();
        string original = p.Read(Story014);
        p.EditStory("set reason to INSUFFICIENT_BALANCE", "set reason to OTHER");
        p.EditStory("reason is INSUFFICIENT_BALANCE", "reason is OTHER");
        Assert.Equal(BuildStatus.Built, p.Build().Status);
        SourceText.Write(p.PathOf(Story014), original);
        var res = p.Build();
        Assert.Equal((1, 0), (res.Stats.CacheHits, res.Stats.Parsed));
    }

    [Fact]
    public void Output_is_deterministic()
    {
        using var p = new TestProject();
        string a = p.PathOf("a"), b = p.PathOf("b");
        p.Build(a, force: true);
        p.Build(b, force: true);
        foreach (string rel in (string[])["prefix.aspec", "stories/STORY-014.aspec", "ir.json", "manifest.json"])
            Assert.Equal(File.ReadAllBytes(Path.Combine(a, rel)), File.ReadAllBytes(Path.Combine(b, rel)));
    }

    // ---- a complete BRD (Arabic) ---------------------------------------
    [Fact]
    public void Full_arabic_brd_builds_clean_and_matches_golden()
    {
        using var p = new TestProject(Brd);
        p.Build().AssertClean();
        foreach (string rel in (string[])["prefix.aspec", "trace.md", .. from n in (int[])[14, 15, 16, 17] select $"stories/STORY-0{n}.aspec"])
            Assert.Equal(Expected(Brd, rel), p.Output(rel));
        Assert.Contains("| REQ-004 | business_rule | active | STORY-015 | RULE-032 |", p.Read("out/trace.md"));
    }

    [Fact]
    public void Two_stories_with_one_id_are_an_error_not_a_lost_story()
    {
        using var p = new TestProject(Brd);
        p.Build().AssertClean();
        File.Copy(p.PathOf(TestProject.Story014), p.PathOf("stories/STORY-099.yaml"));
        var res = p.Build();                                       // the tree alone would say "up to date"
        Assert.Equal(BuildStatus.Failed, res.Status);
        var d = Assert.Single(res.Diagnostics);
        Assert.Equal(("E-DUP-ID", "STORY-014", "stories/STORY-099.yaml"), (d.Str("code"), d.Str("node_id"), d.Str("source_span")));
        Assert.Contains("stories/STORY-014.yaml", d.Str("message"));
    }

    [Theory]
    [InlineData(TestProject.En)]
    [InlineData(Ar)]
    public void A_rule_written_twice_is_an_error_not_a_lost_rule(string example)
    {
        using var p = new TestProject(example);
        string text = p.Read(TestProject.Story014);
        int from = text.IndexOf("  RULE-031:", StringComparison.Ordinal), to = text.IndexOf("ensures:", StringComparison.Ordinal);
        p.EditStory("ensures:", text[from..to] + "ensures:");
        int[] lines = [.. p.Read(TestProject.Story014).Split('\n').Index().Where(l => l.Item == "  RULE-031:").Select(l => l.Index + 1)];
        var e = Assert.Throws<SourceException>(() => p.Build());
        Assert.Equal($"stories/STORY-014.yaml: line {lines[1]}: key 'RULE-031' is repeated, first used on line {lines[0]}", e.Message);
        Assert.False(Directory.Exists(p.PathOf("out")));
    }

    [Theory]
    [InlineData("a: 1\nb: 2\na: 3\n")]
    [InlineData("x: {a: 1, 'a': 2}\n")]
    [InlineData("x: &x {p: 1}\ny: {<<: *x, <<: *x}\n")]
    public void Repeated_yaml_keys_are_refused(string yaml) =>
        Assert.Contains("is repeated", Assert.Throws<SourceException>(() => YamlLoader.Load(yaml)).Message);

    [Fact]
    public void Overriding_a_merged_key_is_allowed() => Assert.Equal(
        """{"a": {"p": 1, "q": 2}, "b": {"p": 1, "q": 3}, "c": {"p": 4, "q": 3}}""",
        Json.Inline(YamlLoader.Load("a: &a {p: 1, q: 2}\nb: &b {<<: *a, q: 3}\nc: {<<: *b, p: 4}\n")));

    [Theory]
    [InlineData("id: REQ-002", "id: REQ-001", "REQ-001")]
    [InlineData("id: SEC-02", "id: SEC-01", "SEC-01")]
    public void Repeated_id_in_the_brd(string old, string replacement, string node)
    {
        using var p = new TestProject(Brd);
        p.Edit("brd.yaml", old, replacement);
        var d = Assert.Single(p.Build().Diagnostics);
        Assert.Equal(("E-DUP-ID", node), (d.Str("code"), d.Str("node_id")));
    }

    [Fact]
    public void Requirement_without_a_story_is_an_error()
    {
        using var p = new TestProject(Brd);
        p.Edit("stories/STORY-017.yaml", "covers: [REQ-006, REQ-007, REQ-008]", "covers: [REQ-006, REQ-008]");
        Assert.Equal(["REQ-007"], p.Build().Diagnostics.Where(d => d.Str("code") == "E-REQ-UNCOVERED").Select(d => d.Str("node_id")));
    }

    [Fact]
    public void Story_covering_an_unknown_requirement()
    {
        using var p = new TestProject(Brd);
        p.Edit("stories/STORY-016.yaml", "covers: [REQ-005, REQ-008]", "covers: [REQ-005, REQ-099]");
        Assert.Contains("E-REF", p.Build().Codes());
    }

    [Fact]
    public void Nfr_must_be_measurable()
    {
        using var p = new TestProject(Brd);
        p.Edit("brd.yaml", "    measure: {metric: availability, op: \">=\", value: 99.5, unit: percent_per_month}\n", "");
        Assert.Contains("E-NFR-UNMEASURABLE", p.Build().Codes());
    }

    [Fact]
    public void Deduction_that_can_go_below_zero_is_caught()
    {
        using var p = new TestProject(Brd);
        p.Edit("stories/STORY-015.yaml", "وخصم عدد الأيام المطلوبة من الرصيد", "وخصم 5 من الرصيد");
        var bound = p.Build().Diagnostic("E-BOUND");
        Assert.True((BigInteger)bound.Obj("counter_example")["LeaveBalance.balance"]! < 5);
    }

    [Fact]
    public void Two_stories_that_disagree_on_one_event()
    {
        using var p = new TestProject(Brd);
        p.Edit("stories/STORY-016.yaml", "ensures:",
            "  RULE-035:\n    - عندما يقوم المدير باعتماد طلب إجازة، يجب على النظام تعيين الحالة إلى مرفوض.\nensures:");
        Assert.Contains("E-RULE-CONFLICT", p.Build().Codes());
    }

    [Fact]
    public void Changed_requirement_marks_its_stories_stale_until_acknowledged()
    {
        using var p = new TestProject(Brd);
        p.Build();
        p.Edit("brd.yaml", "عند اعتماد الطلب تُخصم الأيام المطلوبة من رصيد الموظف.", "عند اعتماد الطلب تُخصم أيام العمل فقط من رصيد الموظف.");
        var res = p.Build();
        Assert.Equal(BuildStatus.Built, res.Status);
        Assert.Equal([("W-STALE-STORY", "STORY-015")], res.Diagnostics.Select(d => (d.Str("code"), d.Str("node_id"))));
        Assert.Equal((0, 0), (res.Stats.Parsed, res.Stats.Emitted));   // no story text changed
        Assert.Equal(["W-STALE-STORY"], p.Build().Codes());            // still reported while unreviewed
        Assert.Equal(["REQ-004"], Builder.Ack(p.Dir, "STORY-015"));
        Assert.Empty(p.Build().Diagnostics);
    }
}
