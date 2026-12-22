using System.Globalization;
using static SpecCompiler.Tests.TestProject;

namespace SpecCompiler.Tests;

/// <summary>What the port must get right beyond the reference tests: hashes, YAML typing, number text, console.</summary>
public sealed class PortTests
{
    // ---- parity with the Python reference ------------------------------
    /// <summary>The fixtures were written by the Python reference. They hold every hash of the manifest.</summary>
    [Theory]
    [InlineData(En)]
    [InlineData(Ar)]
    [InlineData(Brd)]
    public void Manifest_equals_the_reference(string example)
    {
        using var p = new TestProject(example);
        p.Build().AssertClean();
        Assert.Equal(SourceText.Read(FixturePath(example + ".manifest.json")), p.Read("out/manifest.json"));
    }

    [Fact]
    public void Outputs_use_lf_and_no_bom()
    {
        using var p = new TestProject(Brd);
        p.Build();
        foreach (string f in Directory.EnumerateFiles(p.PathOf("out"), "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(f);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.NotEqual(0xEF, bytes[0]);
        }
    }

    [Fact]
    public void Windows_line_endings_and_bom_in_sources_change_nothing()
    {
        using var p = new TestProject(Ar);
        p.Build();
        string text = p.Read(Story014);
        File.WriteAllText(p.PathOf(Story014), text.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(true));
        Assert.Equal(BuildStatus.UpToDate, p.Build().Status);
    }

    [Theory]
    [InlineData("ar-EG")]
    [InlineData("fa-IR")]
    [InlineData("tr-TR")]
    public void Regional_settings_change_nothing(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            using var p = new TestProject(Brd);
            p.Build().AssertClean();
            Assert.Equal(Expected(Brd, "prefix.aspec"), p.Output("prefix.aspec"));
            Assert.Equal(Expected(Brd, "stories/STORY-015.aspec"), p.Output("stories/STORY-015.aspec"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Hash_is_length_prefixed()
    {
        Assert.NotEqual(Normalizer.Hash("ab", "c"), Normalizer.Hash("a", "bc"));
        // sha256 of eight zero bytes: one empty part
        Assert.Equal("sha256:af5570f5a1810b7af78caf4bc70a660f0df51e42baf91d4de5b2328de0e83dfc", Normalizer.Hash(""));
    }

    [Theory]
    [InlineData(99.5, "99.5")]
    [InlineData(2.0, "2.0")]
    [InlineData(-0.0, "-0.0")]
    [InlineData(1e15, "1000000000000000.0")]
    [InlineData(1e16, "1e+16")]
    [InlineData(1.5e-7, "1.5e-07")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(0.00001, "1e-05")]
    public void Floats_print_as_in_the_reference(double value, string expected) => Assert.Equal(expected, PyText.Float(value));

    [Fact]
    public void Canonical_json_sorts_by_code_point_and_keeps_arabic_raw() => Assert.Equal(
        "{\"a\":[1,2.0,true,null],\"\uFFFD\":\"\\u0001\\n\",\"\U0001F600\":\"قيمة\"}",
        Json.Canonical(new Map
        {
            ["\U0001F600"] = "قيمة", ["\uFFFD"] = "\u0001\n",
            ["a"] = new List<object?> { System.Numerics.BigInteger.One, 2.0, true, null },
        }));

    // ---- YAML 1.1 typing -----------------------------------------------
    [Theory]
    [InlineData("yes", "true")]
    [InlineData("Off", "false")]
    [InlineData("'yes'", "\"yes\"")]
    [InlineData("~", "null")]
    [InlineData("010", "8")]
    [InlineData("08", "\"08\"")]
    [InlineData("0x1F", "31")]
    [InlineData("1_000", "1000")]
    [InlineData("1:30", "90")]
    [InlineData("1e3", "\"1e3\"")]
    [InlineData("1.0e+3", "1000.0")]
    [InlineData("! 12", "12")]
    [InlineData("!!str 12", "\"12\"")]
    public void Scalars_are_typed_as_yaml_1_1(string yaml, string json) =>
        Assert.Equal($"{{\"k\":{json}}}", Json.Canonical(YamlLoader.Load($"k: {yaml}\n")));

    [Fact]
    public void Merge_keys_come_first_and_are_overridden() => Assert.Equal(
        """{"p": 1, "q": 3, "r": 4}""",
        Json.Inline(((Map)YamlLoader.Load("a: &x {p: 1, q: 2}\nb:\n  r: 4\n  <<: *x\n  q: 3\n")!).Obj("b")));

    [Theory]
    [InlineData("on: 1\n", "line 1: YAML reads this key as the boolean true")]
    [InlineData("a: 1\n2: x\n", "line 2: YAML reads this key as the number 2")]
    [InlineData("a: [b:]\n", "has a special meaning in YAML")]
    [InlineData("a: 1\n---\nb: 2\n", "single YAML document")]
    public void Misleading_yaml_is_an_error_with_a_reason(string yaml, string message) =>
        Assert.Contains(message, Assert.Throws<SourceException>(() => YamlLoader.Load(yaml)).Message);

    [Fact]
    public void A_bare_date_is_an_error_with_a_reason()
    {
        using var p = new TestProject(Brd);
        p.Edit("brd.yaml", "version: \"1.0\"", "version: 2026-01-01");
        var d = Assert.Single(p.Build().Errors());
        Assert.Equal(("E-SOURCE", "brd.yaml"), (d.Str("code"), d.Str("node_id")));
        Assert.Matches("^line [0-9]+: YAML reads 2026-01-01 as a date; put it in quotes$", d.Str("message"));
    }

    // ---- schema --------------------------------------------------------
    [Fact]
    public void Every_keyword_of_the_ir_schema_is_implemented() => Assert.NotNull(SchemaValidator.ForIr());

    [Fact]
    public void An_unknown_schema_keyword_is_refused() => Assert.Throws<NotSupportedException>(() =>
        new SchemaValidator(new Map { ["$defs"] = new Map { ["x"] = new Map { ["maxLength"] = System.Numerics.BigInteger.One } } }));

    [Fact]
    public void Schema_errors_name_the_place()
    {
        using var p = new TestProject();
        p.Edit("model.yaml", "id: ACT-001", "id: ACT-1");
        var d = p.Build().Diagnostic("E-SCHEMA");
        Assert.Equal("$.actors[1].id: 'ACT-1' does not match '^ACT-[0-9]{3,}$'", d.Str("message"));
    }

    // ---- command line --------------------------------------------------
    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        StringWriter stdout = new(), stderr = new();
        int code = CommandLine.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Exit_codes()
    {
        using var p = new TestProject();
        Assert.Equal(0, Run("build", p.Dir).Code);
        Assert.Equal(0, Run("build", p.Dir, "--force", "-o", p.PathOf("other")).Code);
        Assert.True(File.Exists(p.PathOf("other/prefix.aspec")));
        Assert.Equal((0, "STORY-014 was not stale"), (Run("ack", p.Dir, "STORY-014").Code, Run("ack", p.Dir, "STORY-014").Out.Trim()));
        Assert.Equal(0, Run("--help").Code);
        Assert.Equal(2, Run().Code);
        Assert.Equal(2, Run("build").Code);
        Assert.Equal(2, Run("build", p.Dir, "--nope").Code);
        Assert.Equal(1, Run("build", p.PathOf("missing")).Code);
        p.EditStory("status is Draft.", "status is fine by me.");
        var failed = Run("build", p.Dir);
        Assert.Equal(1, failed.Code);
        Assert.Contains("failed: 1 error(s); nothing emitted", failed.Out);
    }

    [Fact]
    public void A_source_error_names_the_file()
    {
        using var p = new TestProject();
        p.EditStory("id: STORY-014\n", "");
        var (code, text, err) = Run("build", p.Dir);
        Assert.Equal((1, ""), (code, err));
        Assert.StartsWith("E-SOURCE stories/STORY-014.yaml: missing key 'id'  [stories/STORY-014.yaml]", text);
    }

    [Fact]
    public void One_story_and_one_brd()
    {
        using var p = new TestProject(Brd);
        string story = p.PathOf("stories/STORY-015.yaml"), model = p.PathOf("model.yaml"), brd = p.PathOf("brd.yaml"), o = p.PathOf("o");
        var built = Run("story", story, "--model", model, "--brd=" + brd, "-o", o);
        Assert.Equal((0, $"built: {Path.Combine(o, "STORY-015.aspec")}"), (built.Code, built.Out.Trim()));
        Assert.Equal(0, Run("brd", brd, "--model", model, "--out=" + o).Code);
        Assert.StartsWith("aspec 1.0 brd ", p.Read("o/brd.aspec"));

        var alone = Run("story", story, "-o", o);                 // no model
        Assert.Equal(1, alone.Code);
        Assert.Contains("E-NO-MODEL STORY-015: ", alone.Out);
        Assert.Contains($"feedback: {Path.Combine(o, "STORY-015.feedback.md")}", alone.Out);

        Assert.Equal(2, Run("story").Code);
        Assert.Equal(2, Run("story", story, "--model").Code);
        Assert.Equal(2, Run("story", story, "--force").Code);
        Assert.Equal(2, Run("brd", brd, "--brd", brd).Code);
        Assert.Equal(2, Run("build", p.Dir, "--model", model).Code);
        Assert.Equal(1, Run("story", p.PathOf("missing.yaml"), "--model", model).Code);
    }
}
