using System.Globalization;
using System.Text;

namespace SpecCompiler.Tests;

/// <summary>The public API of the package: text in, text out.</summary>
public class LibraryTests
{
    private static SpecSources Example(string name) => SpecSources.FromFolder(TestProject.ExampleDir(name));

    private static SpecSources With(SpecSources s, string? model = null, string? brd = null, Func<string, string>? story = null) => new()
    {
        Model = model ?? s.Model,
        Brd = brd ?? s.Brd,
        Stories = s.Stories.ToDictionary(f => f.Key, f => story?.Invoke(f.Value) ?? f.Value),
    };

    [Theory]
    [InlineData(TestProject.En)]
    [InlineData(TestProject.Ar)]
    [InlineData(TestProject.Brd)]
    public void Files_equal_the_golden_files_and_those_of_the_command_line(string example)
    {
        var result = Compiler.Compile(Example(example));
        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);

        using var p = new TestProject(example);
        p.Build();
        var onDisk = Directory.EnumerateFiles(p.PathOf("out"), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(p.PathOf("out"), f).Replace('\\', '/')).Where(f => f != "diagnostics.json");
        Assert.Equal(onDisk.Order(), result.Files.Keys.Order());
        foreach (var (path, text) in result.Files) Assert.Equal(p.Output(path), Encoding.UTF8.GetBytes(text));
        foreach (string path in result.Files.Keys.Where(f => f.EndsWith(".aspec") || f == "trace.md"))
            Assert.Equal(TestProject.Expected(example, path), Encoding.UTF8.GetBytes(result.Files[path]));
        Assert.Equal(example == TestProject.Brd, result.TraceReport is not null);
    }

    [Fact]
    public void Errors_come_with_a_counter_example_and_no_files()
    {
        var result = Compiler.Compile(With(Example(TestProject.En),
            story: t => t.Replace("if requested_days is greater than balance", "if requested_days is greater than 30")));
        Assert.False(result.Success);
        Assert.Empty(result.Files);
        Assert.Null(result.Prefix);
        Assert.Null(result.Manifest);
        var gap = Assert.Single(result.Diagnostics, d => d.Code == "E-RULE-GAP");
        Assert.True(gap.IsError);
        Assert.Equal("RULE-031", gap.Node);
        Assert.Contains("LeaveRequest.requested_days", gap.CounterExample);
        Assert.Equal("E-RULE-GAP RULE-031: no row covers this case  [stories/STORY-014.yaml#rules/RULE-031]", gap.ToString());
    }

    [Fact]
    public void Free_text_names_its_place()
    {
        var result = Compiler.Compile(With(Example(TestProject.Ar), story: t => t.Replace("الفاعل هو الموظف.", "الموظف لازم يكون محترم.")));
        var d = Assert.Single(result.Diagnostics, d => d.Code == "E-FREE-TEXT");
        Assert.Equal("stories/STORY-014.yaml#requires[0]", d.Source);
    }

    [Theory]
    [InlineData("a: [1")]
    [InlineData("just text")]
    [InlineData("")]
    public void Unreadable_yaml_is_a_diagnostic_not_an_exception(string yaml)
    {
        var s = Example(TestProject.Brd);
        foreach (var broken in (SpecSources[])[With(s, model: yaml), With(s, brd: yaml), With(s, story: _ => yaml)])
        {
            var result = Compiler.Compile(broken);
            Assert.False(result.Success);
            Assert.All(result.Diagnostics, d => Assert.Contains(d.Code, (string[])["E-SOURCE", "W-NOT-CHECKED", "E-REQ-UNCOVERED"]));
            Assert.Null(result.Text);
        }
        Assert.Equal("model.yaml", Compiler.Compile(With(s, model: yaml)).Diagnostics[0].Node);
    }

    [Fact]
    public void Two_stories_with_one_id_return_an_error_and_no_files()
    {
        var s = Example(TestProject.Brd);
        var result = Compiler.Compile(new SpecSources
        {
            Model = s.Model, Brd = s.Brd,
            Stories = new Dictionary<string, string>(s.Stories) { ["copy.yaml"] = s.Stories["STORY-014.yaml"] },
        });
        Assert.Empty(result.Files);
        Assert.Equal("E-DUP-ID STORY-014: duplicate ID, already used in stories/copy.yaml  [stories/STORY-014.yaml]",
            Assert.Single(result.Diagnostics, d => d.IsError).ToString());
    }

    [Fact]
    public void A_repeated_key_is_a_diagnostic_with_its_place()
    {
        var d = Assert.Single(Compiler.Compile(With(Example(TestProject.En), story: t => t + "\nid: STORY-015\n")).Diagnostics, d => d.IsError);
        Assert.Equal("E-SOURCE", d.Code);
        Assert.Equal("stories/STORY-014.yaml", d.Node);
        Assert.Matches("^line [0-9]+: key 'id' is repeated, first used on line [0-9]+$", d.Message);
    }

    [Fact]
    public void Deep_nesting_does_not_end_the_process()
    {
        var result = Compiler.Compile(With(Example(TestProject.En), model: new string('[', 100_000)));
        Assert.Equal("E-SOURCE", Assert.Single(result.Diagnostics, d => d.IsError).Code);
    }

    [Fact]
    public void An_id_cannot_name_a_file_outside_the_output()
    {
        var result = Compiler.Compile(With(Example(TestProject.En), story: t => t.Replace("id: STORY-014", "id: ../../STORY-014")));
        Assert.False(result.Success);
        Assert.Empty(result.Files);
    }

    [Fact]
    public void Bom_and_crlf_change_nothing()
    {
        static string Windows(string t) => "\uFEFF" + t.Replace("\n", "\r\n");
        var s = Example(TestProject.Brd);
        Assert.Equal(Compiler.Compile(s).Files, Compiler.Compile(With(s, Windows(s.Model), Windows(s.Brd!), Windows)).Files);
    }

    [Fact]
    public void Previous_manifest_finds_stale_stories_until_they_are_acknowledged()
    {
        var s = Example(TestProject.Brd);
        var first = Compiler.Compile(s);
        Assert.Equal(first.Files, Compiler.Compile(s, first.Manifest).Files);   // nothing changed: the same full output

        string line = s.Brd!.Split('\n').First(l => l.TrimStart().StartsWith("text:") && s.Brd.IndexOf(l, StringComparison.Ordinal) > s.Brd.IndexOf("id: REQ-004", StringComparison.Ordinal));
        var edited = With(s, brd: s.Brd.Replace(line, line.TrimEnd() + " فورا"));
        Assert.Empty(Compiler.Compile(edited).Diagnostics);                     // without history there is nothing to compare

        var second = Compiler.Compile(edited, first.Manifest);
        Assert.True(second.Success);
        var stale = Assert.Single(second.Diagnostics);
        Assert.Equal(("W-STALE-STORY", false, "STORY-015"), (stale.Code, stale.IsError, stale.Node));
        Assert.Equal("W-STALE-STORY", Assert.Single(Compiler.Compile(edited, second.Manifest).Diagnostics).Code);

        Assert.Empty(Compiler.Compile(edited, Compiler.Acknowledge(second.Manifest!, "STORY-015")).Diagnostics);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void A_wrong_manifest_is_a_mistake_of_the_caller(string manifest)
    {
        Assert.Throws<ArgumentException>(() => Compiler.Compile(Example(TestProject.En), manifest));
        Assert.Throws<ArgumentException>(() => Compiler.Acknowledge(manifest, "STORY-014"));
    }

    [Theory]
    [InlineData("ar-EG")]
    [InlineData("ar-SA")]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void Culture_of_the_caller_changes_nothing_and_is_kept(string culture)
    {
        var s = With(Example(TestProject.En), story: t => t.Replace("Given balance is 5 and", "Given balance is -5 and"));
        var fractions = With(Example(TestProject.Brd), model: Example(TestProject.Brd).Model.Replace("type: int", "type: decimal"));
        var expected = Compiler.Compile(s).Diagnostics.Select(d => (d.Code, d.Message));
        var files = Compiler.Compile(fractions).Files;
        Assert.NotEmpty(files);
        var before = CultureInfo.CurrentCulture;
        try
        {
            var chosen = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, Compiler.Compile(s).Diagnostics.Select(d => (d.Code, d.Message)));
            Assert.Equal(files, Compiler.Compile(fractions).Files);
            Assert.Equal(chosen, CultureInfo.CurrentCulture);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Parallel_calls_do_not_disturb_each_other()
    {
        string[] names = [TestProject.En, TestProject.Ar, TestProject.Brd];
        var expected = names.ToDictionary(n => n, n => Compiler.Compile(Example(n)).Files);
        Parallel.For(0, 60, i => Assert.Equal(expected[names[i % 3]], Compiler.Compile(Example(names[i % 3])).Files));
    }

    [Fact]
    public void Only_the_api_is_public() =>
        Assert.Equal(["Compiler", "SpecDiagnostic", "SpecFixBy", "SpecResult", "SpecSources"],
            typeof(Compiler).Assembly.GetExportedTypes().Select(t => t.Name).Order(StringComparer.Ordinal));
}
