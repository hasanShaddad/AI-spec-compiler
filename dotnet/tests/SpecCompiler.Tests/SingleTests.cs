using System.Text;
using static SpecCompiler.Tests.TestProject;

namespace SpecCompiler.Tests;

/// <summary>One story or one BRD on its own, as text and as files, and a project folder (compiler-logic.md, section 12).</summary>
public sealed class SingleTests
{
    private const string Story015 = "stories/STORY-015.yaml";

    private static string Text(string example, string relative) => SourceText.Read(Path.Combine(ExampleDir(example), relative));

    private static string Golden(string example, string relative) => Encoding.UTF8.GetString(Expected(example, relative));

    private static IEnumerable<string> Errors(SpecResult r) => r.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code} {d.Node}");

    // ---- text ----------------------------------------------------------
    [Theory]
    [InlineData(En, "STORY-014")]
    [InlineData(Ar, "STORY-014")]
    [InlineData(Brd, "STORY-014")]
    [InlineData(Brd, "STORY-015")]
    [InlineData(Brd, "STORY-016")]
    [InlineData(Brd, "STORY-017")]
    public void A_story_alone_gives_the_text_of_the_project_build(string example, string id)
    {
        var r = Compiler.CompileStory(Text(example, $"stories/{id}.yaml"), Text(example, "model.yaml"), example == Brd ? Text(example, "brd.yaml") : null);
        Assert.True(r.Success);
        Assert.Empty(r.Diagnostics);
        Assert.Null(r.Feedback);
        Assert.Equal(Golden(example, "prefix.aspec") + "\n" + Golden(example, $"stories/{id}.aspec"), r.Text);
        Assert.StartsWith("{", r.Ir);
        Assert.Null(r.OutputPath);
    }

    [Fact]
    public void The_text_of_a_project_is_the_prefix_and_then_its_stories()
    {
        var r = Compiler.Compile(SpecSources.FromFolder(ExampleDir(Brd)));
        Assert.Equal(string.Join('\n', [Golden(Brd, "prefix.aspec"), .. from n in (int[])[14, 15, 16, 17] select Golden(Brd, $"stories/STORY-0{n}.aspec")]), r.Text);
    }

    [Fact]
    public void A_story_is_not_blamed_for_the_other_stories()
    {
        var r = Compiler.CompileStory(Text(Brd, Story015), Text(Brd, "model.yaml"), Text(Brd, "brd.yaml"));
        Assert.Empty(r.Diagnostics);   // 6 of 8 requirements and 3 of 4 events have no story here
    }

    [Fact]
    public void A_story_without_a_brd_compiles_and_says_what_was_not_checked()
    {
        var r = Compiler.CompileStory(Text(Brd, Story015), Text(Brd, "model.yaml"));
        Assert.True(r.Success);
        // The first line names the prefix, and that has no limits and no exclusions here. The rest is the same.
        string golden = Golden(Brd, Story015.Replace(".yaml", ".aspec"));
        Assert.EndsWith(golden[golden.IndexOf('\n')..], r.Text);
        Assert.DoesNotContain("\nnfr ", r.Text);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal(("W-NOT-CHECKED", "STORY-015", "story.yaml#covers"), (d.Code, d.Node, d.Source));
        Assert.Contains("REQ-002, REQ-003, REQ-004, REQ-008", d.Message);
        Assert.Contains("## Not checked (1)", r.Feedback);
    }

    [Fact]
    public void A_story_without_a_model_is_refused_with_the_reason()
    {
        var r = Compiler.CompileStory(Text(En, Story014), null);
        Assert.Equal(["E-NO-MODEL STORY-014"], Errors(r));
        Assert.Null(r.Text);
        Assert.Null(r.Ir);
        Assert.Contains("E-NO-MODEL", r.Feedback);
    }

    [Fact]
    public void A_story_is_checked_against_the_brd()
    {
        var r = Compiler.CompileStory(Text(Brd, Story015).Replace("covers: [", "covers: [REQ-099, "), Text(Brd, "model.yaml"), Text(Brd, "brd.yaml"));
        Assert.Equal(["E-REF STORY-015"], Errors(r));
    }

    /// <summary>Four problems of different stages, in English, Arabic and mixed sentences.</summary>
    [Theory]
    [InlineData(En, "requested_days is greater than balance", "requested_days is greater than 30",
        "  - status is Draft.\n", "  - status is Draft.\n  - The request should look nice.\n",
        "Given balance is 5 and", "Given salary is 5 and", "  - status is one of Pending, Rejected.", "  - status is one of Pending, Waiting.")]
    [InlineData(Ar, "عدد الأيام المطلوبة أكبر من الرصيد", "عدد الأيام المطلوبة أكبر من 30",
        "  - الحالة هي مسودة.\n", "  - الحالة هي مسودة.\n  - يفضل أن يكون الطلب مهذبا.\n",
        "بفرض أن الرصيد يساوي ٥", "بفرض أن المبلغ يساوي ٥", "الحالة ضمن قيد الانتظار، مرفوض", "الحالة ضمن قيد الانتظار، مؤجل")]
    [InlineData(Ar, "عدد الأيام المطلوبة أكبر من الرصيد", "requested_days أكبر من 30",
        "  - الحالة هي مسودة.\n", "  - status هي Draft.\n  - الـ request لازم يكون nice.\n",
        "بفرض أن الرصيد يساوي ٥", "بفرض أن salary يساوي ٥", "الحالة ضمن قيد الانتظار، مرفوض", "status ضمن Pending، Waiting")]
    public void All_problems_of_a_story_come_back_at_once(string example, params string[] edits)
    {
        string text = Text(example, Story014);
        foreach (string[] e in edits.Chunk(2))
        {
            Assert.Contains(e[0], text, StringComparison.Ordinal);
            text = text.Replace(e[0], e[1]);
        }
        var r = Compiler.CompileStory(text, Text(example, "model.yaml"));
        Assert.Null(r.Text);
        Assert.Empty(r.Files);
        Assert.Equal(["E-FREE-TEXT STORY-014", "E-REF STORY-014", "E-TYPE STORY-014"], Errors(r).Distinct().Order());
        Assert.Contains(r.Diagnostics, d => d.Code == "W-NOT-CHECKED" && d.Node == "STORY-014");   // 'requires' has an error, so the rules wait

        string sound = text.Replace(edits[3], edits[2]);           // without the bad condition the rule is checked too
        r = Compiler.CompileStory(sound, Text(example, "model.yaml"));
        Assert.Equal(["E-REF STORY-014", "E-RULE-GAP RULE-031", "E-RULE-OVERLAP RULE-031", "E-TYPE STORY-014"], Errors(r).Distinct().Order());
        var gap = r.Diagnostics.First(d => d.Code == "E-RULE-GAP");
        Assert.Equal((SpecFixBy.Human, "story.yaml#rules/RULE-031"), (gap.FixBy, gap.Source));
        Assert.Contains("30", gap.SourceText);
        Assert.NotNull(gap.CounterExample);
        Assert.NotEmpty(gap.FixHint!);
        Assert.Equal(SpecFixBy.Agent, r.Diagnostics.First(d => d.Code == "E-REF").FixBy);
        Assert.Equal(r.Diagnostics.Count, ((List<object?>)Json.Parse(r.DiagnosticsJson)!).Count);
    }

    [Theory]
    [InlineData("نريد نظاما سهلا لإدارة الإجازات.")]
    [InlineData("We want a simple leave system.")]
    [InlineData("عايزين leave system سهل: يكون سريع.")]
    [InlineData("")]
    public void Free_prose_is_refused_with_a_reason_not_guessed(string prose)
    {
        foreach (var r in (SpecResult[])[Compiler.CompileStory(prose, Text(En, "model.yaml")), Compiler.CompileBrd(prose)])
        {
            Assert.False(r.Success);
            Assert.Null(r.Text);
            Assert.All(r.Diagnostics.Where(d => d.IsError), d => Assert.Equal("E-SOURCE", d.Code));
            Assert.Contains("Free text is not accepted", r.Feedback);
        }
    }

    [Fact]
    public void A_brd_alone_gives_its_requirements()
    {
        var r = Compiler.CompileBrd(Text(Brd, "brd.yaml"), Text(Brd, "model.yaml"));
        Assert.True(r.Success);
        Assert.Empty(r.Diagnostics);
        string[] lines = r.Text!.Split('\n');
        Assert.Matches("^aspec 1.0 brd [0-9a-f]{16}$", lines[0]);
        Assert.Contains("req REQ-001 functional must in SEC-03 \"يستطيع الموظف تقديم طلب إجازة يحدد فيه عدد الأيام المطلوبة.\"", lines);
        Assert.Equal(Enumerable.Range(1, 8).Select(n => $"REQ-00{n}"), lines.Where(l => l.StartsWith("req ")).Select(l => l.Split(' ')[1]));
        Assert.All(Golden(Brd, "prefix.aspec").Split('\n').Where(l => l.StartsWith("nfr ") || l.StartsWith("constraint ") || l.StartsWith("out ")), l => Assert.Contains(l, lines));
        Assert.Equal(["brd.aspec", "ir.json"], r.Files.Keys);
        Assert.Null(r.Manifest);
    }

    [Fact]
    public void A_brd_without_a_model_says_what_was_not_checked()
    {
        var r = Compiler.CompileBrd(Text(Brd, "brd.yaml"));
        Assert.True(r.Success);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal(("W-NOT-CHECKED", "REQ-020"), (d.Code, d.Node));
        Assert.Contains("LeaveRequest.submit", d.Message);
        Assert.Equal(Compiler.CompileBrd(Text(Brd, "brd.yaml"), Text(Brd, "model.yaml")).Text, r.Text);
    }

    [Fact]
    public void All_problems_of_a_brd_come_back_at_once()
    {
        string text = Text(Brd, "brd.yaml").Replace("id: REQ-002", "id: REQ-001").Replace("section: SEC-05", "section: SEC-55")
            .Replace("    measure: {metric: availability, op: \">=\", value: 99.5, unit: percent_per_month}\n", "")
            .Replace("applies_to: LeaveRequest.submit", "applies_to: LeaveRequest.fly");
        var r = Compiler.CompileBrd(text, Text(Brd, "model.yaml"));
        Assert.Equal(["E-DUP-ID REQ-001", "E-NFR-UNMEASURABLE REQ-021", "E-REF REQ-020", "E-REF REQ-030", "E-REF REQ-031"], Errors(r).Order());
        Assert.Equal(4, Errors(Compiler.CompileBrd(text)).Count());   // without a model the name is "not checked"
    }

    [Fact]
    public void English_and_mixed_brds_compile()
    {
        const string brd = "id: BRD-002\ntitle: Leave\nrequirements:\n  - {id: REQ-001, type: functional, text: An employee asks for leave.}\n"
            + "  - {id: REQ-002, type: business_rule, text: لا يُقبل الـ request بدون balance.}\n";
        var r = Compiler.CompileBrd(brd);
        Assert.Empty(r.Diagnostics);
        Assert.Contains("req REQ-001 functional \"An employee asks for leave.\"\nreq REQ-002 business_rule \"لا يُقبل الـ request بدون balance.\"\n", r.Text);
    }

    [Theory]
    [InlineData(En, "status is Draft.")]
    [InlineData(Ar, "الحالة هي مسودة.")]
    [InlineData(Ar, "الحالة is Draft.")]
    public void An_unknown_key_of_one_story_is_reported_and_the_rest_is_compiled(string example, string sentence)
    {
        string story = Text(example, Story014), model = Text(example, "model.yaml");
        var r = Compiler.CompileStory(story.Replace("ensures:", $"require:\n  - {sentence}\nensures:"), model);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal(("W-UNKNOWN-KEY", false, "story.yaml", "story.yaml#require", sentence, SpecFixBy.Agent), (d.Code, d.IsError, d.Node, d.Source, d.SourceText, d.FixBy));
        Assert.Contains("'require'", d.Message);
        Assert.Equal(Compiler.CompileStory(story, model).Text, r.Text);
        Assert.Contains("W-UNKNOWN-KEY", r.Feedback);
    }

    [Theory]
    [InlineData("An employee asks for leave.")]
    [InlineData("يستطيع الموظف تقديم طلب إجازة.")]
    [InlineData("لا يُقبل الـ request بدون balance.")]
    public void An_unknown_key_of_one_brd_is_reported(string text)
    {
        var r = Compiler.CompileBrd($"id: BRD-002\ntitle: Leave\nrequirments:\n  - {{id: REQ-001, type: functional, text: {text}}}\n");
        Assert.True(r.Success);
        var d = Assert.Single(r.Diagnostics);
        Assert.Equal(("W-UNKNOWN-KEY", "brd.yaml", "brd.yaml#requirments"), (d.Code, d.Node, d.Source));

        r = Compiler.CompileBrd($"id: BRD-002\ntitle: Leave\nrequirements:\n  - {{id: REQ-001, type: functional, text: {text}, note: {text}}}\n");
        d = Assert.Single(r.Diagnostics);
        Assert.Equal(("brd.yaml#requirements[0]/note", text), (d.Source, d.SourceText));
        Assert.Contains($"\"{text}\"", r.Text);
    }

    [Fact]
    public void Unknown_keys_of_all_three_sources_name_the_real_files()
    {
        using var p = new TestProject(Brd);
        p.Edit(Story015, "goal:", "gaol: x\ngoal:");
        p.Edit("model.yaml", "terms:", "trems: x\nterms:");
        p.Edit("brd.yaml", "id: BRD-001\n", "id: BRD-001\ntitel: x\n");
        File.Move(p.PathOf("model.yaml"), p.PathOf("shared.yaml"));
        var r = Compiler.CompileStoryFile(p.PathOf(Story015), p.PathOf("shared.yaml"), p.PathOf("brd.yaml"), p.PathOf("o"));
        Assert.Equal(["shared.yaml shared.yaml#trems", "STORY-015.yaml STORY-015.yaml#gaol", "brd.yaml brd.yaml#titel"], r.Diagnostics.Select(d => $"{d.Node} {d.Source}"));
        Assert.Equal(("STORY-015.aspec", "STORY-015.feedback.md"), (Path.GetFileName(r.OutputPath), Path.GetFileName(r.FeedbackPath)));
    }

    // ---- files ---------------------------------------------------------
    [Fact]
    public void Files_get_the_name_of_their_source_and_sources_stay_as_they_are()
    {
        using var p = new TestProject(Brd);
        string story = p.PathOf(Story015), model = p.PathOf("model.yaml"), brd = p.PathOf("brd.yaml"), o = p.PathOf("o");
        byte[][] before = [File.ReadAllBytes(story), File.ReadAllBytes(model), File.ReadAllBytes(brd)];

        var r = Compiler.CompileStoryFile(story, model, brd, o);
        Assert.Equal((Path.Combine(o, "STORY-015.aspec"), null), (r.OutputPath, r.FeedbackPath));
        Assert.Equal(r.Text, p.Read("o/STORY-015.aspec"));
        Assert.Equal(Compiler.CompileStory(Text(Brd, Story015), Text(Brd, "model.yaml"), Text(Brd, "brd.yaml")).Text, r.Text);

        r = Compiler.CompileBrdFile(brd, model, o);
        Assert.Equal((Path.Combine(o, "brd.aspec"), r.Text), (r.OutputPath, p.Read("o/brd.aspec")));
        Assert.Equal(["STORY-015.aspec", "brd.aspec"], Directory.EnumerateFiles(o).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));

        Assert.Equal(Path.Combine(Path.GetDirectoryName(story)!, "out", "STORY-015.aspec"), Compiler.CompileStoryFile(story, model, brd).OutputPath);
        Assert.Equal(before, [File.ReadAllBytes(story), File.ReadAllBytes(model), File.ReadAllBytes(brd)]);
    }

    [Fact]
    public void An_error_gives_a_feedback_file_and_it_goes_away_with_the_error()
    {
        using var p = new TestProject(Ar);
        string story = p.PathOf(Story014), model = p.PathOf("model.yaml"), o = p.PathOf("o");
        p.EditStory("الحالة هي مسودة.", "الحالة هي منتظر.");
        var r = Compiler.CompileStoryFile(story, model, null, o);
        Assert.False(r.Success);
        Assert.Equal((Path.Combine(o, "STORY-014.feedback.md"), r.OutputPath), (r.OutputPath, r.FeedbackPath));
        Assert.Equal((r.Feedback, r.DiagnosticsJson), (p.Read("o/STORY-014.feedback.md"), p.Read("o/STORY-014.feedback.json")));
        Assert.False(File.Exists(p.PathOf("o/STORY-014.aspec")));
        Assert.Equal("STORY-014.yaml#requires[1]", r.Diagnostics.First(d => d.IsError).Source);
        Assert.Contains("  > الحالة هي منتظر.", r.Feedback);

        p.EditStory("الحالة هي منتظر.", "الحالة هي مسودة.");
        Assert.True(Compiler.CompileStoryFile(story, model, null, o).Success);
        Assert.Equal(["STORY-014.aspec"], Directory.EnumerateFiles(o).Select(Path.GetFileName));
    }

    /// <summary>The names of the files, also when a file has the name that another source has inside the compiler.</summary>
    [Fact]
    public void Diagnostics_name_the_real_files()
    {
        using var p = new TestProject(Brd);
        string story = p.PathOf("brd.yaml.d/model.yaml"), model = p.PathOf("shared.yaml"), brd = p.PathOf("story.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(story)!);
        File.Move(p.PathOf(Story015), story);
        File.Move(p.PathOf("model.yaml"), model);
        File.Move(p.PathOf("brd.yaml"), brd);
        p.Edit("story.yaml", "section: SEC-05", "section: SEC-55");
        p.Edit("brd.yaml.d/model.yaml", "covers: [", "covers: [REQ-099, ");
        var r = Compiler.CompileStoryFile(story, model, brd, p.PathOf("o"));
        Assert.Equal(["model.yaml#covers", "story.yaml#requirements/REQ-030", "story.yaml#requirements/REQ-031"], r.Diagnostics.Select(d => d.Source!).Order());

        p.Edit("shared.yaml", "entities:", "entities: [");
        r = Compiler.CompileStoryFile(story, model, brd, p.PathOf("o"));
        Assert.Equal(("E-SOURCE", "shared.yaml", "shared.yaml"), (r.Diagnostics[0].Code, r.Diagnostics[0].Node, r.Diagnostics[0].Source));
        Assert.Contains(r.Diagnostics, d => d.Code == "W-NOT-CHECKED" && d.Message.Contains("until shared.yaml is corrected"));
    }

    [Fact]
    public void Bytes_that_are_not_utf8_and_very_large_files_are_diagnostics()
    {
        using var p = new TestProject();
        string story = p.PathOf(Story014), model = p.PathOf("model.yaml");
        File.WriteAllBytes(story, [0x69, 0x64, 0x3A, 0x20, 0xFF, 0xFE]);
        Assert.Equal("not valid UTF-8", Assert.Single(Compiler.CompileStoryFile(story, model).Diagnostics).Message);
        File.WriteAllText(story, "id: " + new string('x', 5_000_000));
        Assert.Equal("longer than 1000000 characters", Assert.Single(Compiler.CompileStoryFile(story, model).Diagnostics).Message);
        Assert.Equal(["E-SOURCE stories/STORY-014.yaml"], Errors(Compiler.CompileFolder(p.Dir)));
    }

    [Fact]
    public void A_wrong_path_is_a_mistake_of_the_caller()
    {
        using var p = new TestProject();
        string story = p.PathOf(Story014), model = p.PathOf("model.yaml");
        Assert.Throws<FileNotFoundException>(() => Compiler.CompileStoryFile(p.PathOf("no.yaml"), model));
        Assert.Throws<FileNotFoundException>(() => Compiler.CompileStoryFile(story, p.PathOf("no.yaml")));
        Assert.Throws<FileNotFoundException>(() => Compiler.CompileBrdFile(p.PathOf("no.yaml")));
        Assert.ThrowsAny<IOException>(() => Compiler.CompileFolder(p.PathOf("no")));
        Assert.Throws<ArgumentException>(() => Compiler.CompileStoryFile("", model));

        string source = p.PathOf("s.aspec");                        // the output would have the name of the source
        File.Copy(story, source);
        Assert.Throws<ArgumentException>(() => Compiler.CompileStoryFile(source, model, null, p.Dir));
        Assert.Equal(File.ReadAllBytes(story), File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(En)]
    [InlineData(Ar)]
    [InlineData(Brd)]
    public void A_folder_gives_what_the_command_line_writes(string example)
    {
        using var p = new TestProject(example);
        var r = Compiler.CompileFolder(p.Dir, p.PathOf("lib"));
        Assert.Equal((true, p.PathOf("lib"), null), (r.Success, r.OutputPath, r.FeedbackPath));
        Assert.False(Directory.Exists(p.PathOf(".speccache")));
        p.Build();
        Dictionary<string, string> Tree(string dir) => Directory.EnumerateFiles(p.PathOf(dir), "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(p.PathOf(dir), f), SourceText.Read);
        Assert.Equal(Tree("out"), Tree("lib"));
        Assert.Equal(r.Files, Compiler.CompileFolder(p.Dir, p.PathOf("lib")).Files);   // again, with nothing changed: still the full result
    }

    [Fact]
    public void A_folder_with_errors_gives_all_of_them_and_finds_stale_stories()
    {
        using var p = new TestProject(Brd);
        Assert.True(Compiler.CompileFolder(p.Dir).Success);
        p.Edit("brd.yaml", "عند اعتماد الطلب تُخصم الأيام", "عند اعتماد الطلب تُخصم فقط الأيام");
        var r = Compiler.CompileFolder(p.Dir);
        Assert.Equal((true, "W-STALE-STORY", Path.Combine(p.Dir, "out", "feedback.md")), (r.Success, Assert.Single(r.Diagnostics).Code, r.FeedbackPath));

        p.EditStory("عدد الأيام المطلوبة أكبر من الرصيد", "عدد الأيام المطلوبة أكبر من 30");
        p.Edit("stories/STORY-016.yaml", "uses: [", "uses: [[");
        r = Compiler.CompileFolder(p.Dir);
        Assert.Equal(["E-RULE-GAP RULE-031", "E-RULE-OVERLAP RULE-031", "E-SOURCE stories/STORY-016.yaml"], Errors(r).Distinct().Order());
        Assert.Equal((r.FeedbackPath, r.Feedback), (r.OutputPath, p.Read("out/feedback.md")));

        File.WriteAllText(p.PathOf("out/manifest.json"), "{");
        Assert.Throws<IOException>(() => Compiler.CompileFolder(p.Dir));
    }

    [Fact]
    public void Parallel_calls_give_the_same_result()
    {
        string story = Text(Brd, Story015), model = Text(Brd, "model.yaml"), brd = Text(Brd, "brd.yaml");
        string bad = story.Replace("تعيين الحالة إلى معتمد", "تعيين الحالة إلى منتظر");
        string good = Compiler.CompileStory(story, model, brd).Text!, feedback = Compiler.CompileStory(bad, model, brd).Feedback!;
        Parallel.For(0, 40, i => Assert.Equal((good, feedback), (Compiler.CompileStory(story, model, brd).Text, Compiler.CompileStory(bad, model, brd).Feedback)));
    }

    [Fact]
    public void Who_may_correct_it_is_a_word_in_json() =>
        Assert.Contains("\"FixBy\":\"Human\"", System.Text.Json.JsonSerializer.Serialize(
            new SpecDiagnostic("E-RULE-GAP", true, "RULE-001", "m", null, null) { FixBy = SpecFixBy.Human }));

    /// <summary>Damaged input gives a specification or a reason, never an exception and never both.</summary>
    [Theory]
    [InlineData(En)]
    [InlineData(Ar)]
    [InlineData(Brd)]
    public void Random_edits_never_throw(string example)
    {
        string model = Text(example, "model.yaml"), story = Text(example, Story014), brd = Text(Brd, "brd.yaml");
        Parallel.For(0, 120, seed =>
        {
            var random = new Random(seed);
            string Damage(string text)
            {
                List<string> lines = [.. text.Split('\n')];
                for (int n = random.Next(1, 4); n > 0; n--)
                {
                    int i = random.Next(lines.Count), j = random.Next(lines.Count);
                    string line = lines[i];
                    switch (random.Next(6))
                    {
                        case 0: lines.RemoveAt(i); break;
                        case 1: lines.Insert(j, line); break;
                        case 2: (lines[i], lines[j]) = (lines[j], line); break;
                        case 3: if (line.Length > 0) lines[i] = line.Remove(random.Next(line.Length), 1); break;
                        case 4: lines[i] = line.Insert(random.Next(line.Length + 1), "[]{}:&*!|>-#'\"%@`,?\u200f\0"[random.Next(20)].ToString()); break;
                        default: lines[i] = line[..random.Next(line.Length + 1)]; break;
                    }
                }
                return string.Join('\n', lines);
            }

            foreach (var r in (SpecResult[])
            [
                Compiler.CompileStory(Damage(story), model, example == Brd ? brd : null), Compiler.CompileStory(story, Damage(model), example == Brd ? Damage(brd) : null),
                Compiler.CompileBrd(Damage(brd), example == Brd ? model : null),
            ])
            {
                Assert.Equal((r.Success, r.Success), (r.Text is not null, r.Files.Count > 0));
                Assert.Equal(r.Diagnostics.Count > 0, r.Feedback is not null);
                Assert.All(r.Diagnostics, d => Assert.True(d.FixHint is { Length: > 0 } && d.Node != "sources"));   // "sources": a case nobody thought of
            }
        });
    }
}
