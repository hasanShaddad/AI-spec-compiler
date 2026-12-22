using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SpecCompiler;

/// <summary>The YAML sources of one project, as text.</summary>
public sealed class SpecSources
{
    /// <summary>The text of <c>model.yaml</c>: actors, entities, flows, constants and terms.</summary>
    public required string Model { get; init; }

    /// <summary>File name to YAML text, one entry for each story. The name appears in diagnostics.</summary>
    public required IReadOnlyDictionary<string, string> Stories { get; init; }

    /// <summary>The text of <c>brd.yaml</c>. Without it, requirement coverage is not checked and there is no trace report.</summary>
    public string? Brd { get; init; }

    /// <summary>Read <c>model.yaml</c>, <c>stories/*.yaml</c> and, if it exists, <c>brd.yaml</c> from a folder.</summary>
    /// <param name="folder">The project folder.</param>
    public static SpecSources FromFolder(string folder)
    {
        var stories = new Dictionary<string, string>();
        string model = SourceText.Read(Path.Combine(folder, "model.yaml"));
        foreach (var f in StoryFiles(folder)) stories[f.Name] = SourceText.Read(f.FullName);
        string brd = Path.Combine(folder, "brd.yaml");
        return new() { Model = model, Stories = stories, Brd = File.Exists(brd) ? SourceText.Read(brd) : null };
    }

    internal static IEnumerable<FileInfo> StoryFiles(string folder)
    {
        var dir = new DirectoryInfo(Path.Combine(folder, "stories"));
        var options = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 };
        return dir.Exists ? dir.EnumerateFiles("*.yaml", options) : [];
    }
}

/// <summary>Who may correct a problem. In JSON it is the name, not a number.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SpecFixBy>))]
public enum SpecFixBy
{
    /// <summary>An AI agent may correct it without asking: the correction does not decide what the business wants.</summary>
    Agent,

    /// <summary>A person must decide first. An agent that chooses the answer itself invents a requirement.</summary>
    Human,
}

/// <summary>An error or a warning. The codes are listed in docs/diagnostics.md of the project.</summary>
/// <param name="Code">For example <c>E-RULE-GAP</c>. Errors start with E, warnings with W.</param>
/// <param name="IsError">True for an error. One error is enough to produce no output.</param>
/// <param name="Node">The ID of the story, rule, requirement or flow it is about.</param>
/// <param name="Message">What is wrong, in English.</param>
/// <param name="Source">The place in the sources, when known, for example <c>stories/STORY-014.yaml#rules/RULE-031[1]</c>. Positions start at 0.</param>
/// <param name="CounterExample">A concrete case that shows the problem, as JSON, when the solver found one.</param>
public sealed record SpecDiagnostic(string Code, bool IsError, string Node, string Message, string? Source, string? CounterExample)
{
    /// <summary>What the author wrote at <see cref="Source"/>. For a rule, all its sentences, one per line.</summary>
    public string? SourceText { get; init; }

    /// <summary>Who may correct it.</summary>
    public SpecFixBy FixBy { get; init; }

    /// <summary>What to do, in English.</summary>
    public string? FixHint { get; init; }

    internal static SpecDiagnostic From(Map d) => new(
        d.Str("code"), Validator.IsError(d), d.Str("node_id"), d.Str("message"),
        d.ContainsKey("source_span") ? d.Str("source_span") : null,
        d.ContainsKey("counter_example") ? Json.Inline(d["counter_example"]) : null)
    {
        SourceText = d.ContainsKey("source_text") ? d.Str("source_text") : null,
        FixBy = d.Str("fix_by") == "human" ? SpecFixBy.Human : SpecFixBy.Agent,
        FixHint = d.Str("fix_hint"),
    };

    /// <summary>One line: code, node, message and place.</summary>
    public override string ToString() => $"{Code} {Node}: {Message}" + (Source is null ? "" : $"  [{Source}]");
}

/// <summary>
/// What the compiler returns: the specification in <see cref="Text"/>, or what is wrong in <see cref="Feedback"/>. The two
/// are never mixed, so feedback cannot be taken for a specification. With warnings both are there.
/// </summary>
public sealed class SpecResult
{
    internal SpecResult(CompilationOutput output)
    {
        Diagnostics = [.. output.Diagnostics.Select(SpecDiagnostic.From)];
        DiagnosticsJson = Json.Indented(output.Diagnostics.ToList<object?>()) + "\n";
        Feedback = SpecCompiler.Feedback.Render(output.Diagnostics);
        Files = output.Files;
        Text = output.Text;
    }

    /// <summary>True when there is no error. Warnings may still be present.</summary>
    public bool Success => !Diagnostics.Any(d => d.IsError);

    /// <summary>
    /// The whole specification in one text, ready for an AI agent: the shared part and then the story, or all stories of the
    /// project. For a BRD alone, its requirements and limits. Null when there is an error.
    /// </summary>
    public string? Text { get; }

    /// <summary>
    /// Every problem that was found, in Markdown, for a person or an AI agent: first what a person must decide, then what an
    /// agent can correct, then what was not checked. Null when there is nothing to say.
    /// </summary>
    public string? Feedback { get; }

    /// <summary>Errors and warnings.</summary>
    public IReadOnlyList<SpecDiagnostic> Diagnostics { get; }

    /// <summary>The same as JSON, as the command line writes it to <c>diagnostics.json</c>. Its fields are listed in spec/compiler-logic.md, section 8.</summary>
    public string DiagnosticsJson { get; }

    /// <summary>
    /// Relative path to text. For a project the files the command line writes: <c>prefix.aspec</c>, <c>stories/STORY-*.aspec</c>,
    /// <c>trace.md</c> (with a BRD), <c>ir.json</c> and <c>manifest.json</c>. For one story there is no trace and no manifest.
    /// For a BRD: <c>brd.aspec</c> and <c>ir.json</c>. Empty when there is an error.
    /// </summary>
    public IReadOnlyDictionary<string, string> Files { get; }

    /// <summary>The checked intermediate representation as JSON. Its schema is spec/ir.schema.json. Null when there is an error.</summary>
    public string? Ir => Files.GetValueOrDefault("ir.json");

    /// <summary>The part all stories share. Give it to the agent first. Null for a BRD alone.</summary>
    public string? Prefix => Files.GetValueOrDefault("prefix.aspec");

    /// <summary>The traceability report in Markdown. Null without a BRD, and for one story or BRD.</summary>
    public string? TraceReport => Files.GetValueOrDefault("trace.md");

    /// <summary>Store it and pass it to the next <see cref="Compiler.Compile"/>, so that stale stories are found. Null for one story or BRD.</summary>
    public string? Manifest => Files.GetValueOrDefault("manifest.json");

    /// <summary>
    /// What was written, for the functions that take files: the <c>.aspec</c> file, or for a project the output folder. When there
    /// is an error, the <c>.feedback.md</c> file. Null for the functions that take text.
    /// </summary>
    public string? OutputPath { get; internal init; }

    /// <summary>The written feedback in Markdown. Null when there is nothing to say, and for the functions that take text.</summary>
    public string? FeedbackPath { get; internal init; }

    internal SpecResult(CompilationOutput output, string outputPath, string? feedbackPath) : this(output) =>
        (OutputPath, FeedbackPath) = (outputPath, feedbackPath);
}

/// <summary>
/// Compiles a BRD, a model and stories to agent specifications. The functions that take text return text and touch no file.
/// The functions that take files also write files. Safe to call from several threads.
/// </summary>
public static partial class Compiler
{
    /// <summary>The version of the compiler, as written in the manifest.</summary>
    public static string Version => Compilation.CompilerVersion;

    /// <summary>Compile a project. Nothing is read from or written to disk.</summary>
    /// <param name="sources">The YAML sources.</param>
    /// <param name="previousManifest">
    /// <see cref="SpecResult.Manifest"/> of the last successful compilation of this project. With it, a story whose
    /// requirement changed gets the warning <c>W-STALE-STORY</c>.
    /// </param>
    /// <returns>The outputs, or every problem that was found. A source that is not valid YAML is the error <c>E-SOURCE</c>, not an exception.</returns>
    /// <exception cref="ArgumentException"><paramref name="previousManifest"/> is not a manifest.</exception>
    /// <exception cref="InvalidOperationException">The native Z3 solver did not load.</exception>
    public static SpecResult Compile(SpecSources sources, string? previousManifest = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return Invariant(() =>
        {
            Map prev = previousManifest is null ? [] : ParseManifest(previousManifest, nameof(previousManifest));
            return new SpecResult(Run(Scope.Project, Input(ModelName, sources.Model),
                sources.Stories.Select(f => new SourceInput("stories/" + f.Key, f.Value)), Input(BrdName, sources.Brd), prev));
        });
    }

    /// <summary>
    /// Compile one story on its own. All checks that need no other story run. Uncovered requirements and conflicts with the
    /// rules of other stories are found by <see cref="Compile"/> only.
    /// </summary>
    /// <param name="story">The YAML text of the story, in the controlled language.</param>
    /// <param name="model">The YAML text of the shared model. Null gives the error <c>E-NO-MODEL</c>.</param>
    /// <param name="brd">The YAML text of the BRD, or null. With it, <c>covers</c> is checked and its limits are part of the text.</param>
    /// <returns>The specification in <see cref="SpecResult.Text"/>, or the problems in <see cref="SpecResult.Feedback"/>.</returns>
    /// <exception cref="InvalidOperationException">The native Z3 solver did not load.</exception>
    public static SpecResult CompileStory(string story, string? model, string? brd = null)
    {
        ArgumentNullException.ThrowIfNull(story);
        return Invariant(() => new SpecResult(Run(Scope.Story, Input(ModelName, model), [new(StoryName, story)], Input(BrdName, brd), [])));
    }

    /// <summary>
    /// Compile a BRD on its own: its structure, its IDs, and a measure for each non-functional requirement are checked. That a
    /// requirement has no story is not an error here.
    /// </summary>
    /// <param name="brd">The YAML text of the BRD.</param>
    /// <param name="model">The YAML text of the shared model, or null. Without it, names that the BRD uses are reported as not checked.</param>
    /// <returns>The requirements in <see cref="SpecResult.Text"/>, or the problems in <see cref="SpecResult.Feedback"/>.</returns>
    public static SpecResult CompileBrd(string brd, string? model = null)
    {
        ArgumentNullException.ThrowIfNull(brd);
        return Invariant(() => new SpecResult(Run(Scope.Brd, Input(ModelName, model), [], Input(BrdName, brd), [])));
    }

    /// <summary>
    /// <see cref="CompileStory"/> for files. Writes <c>NAME.aspec</c>, where NAME is the name of the story file. With something
    /// to report, also <c>NAME.feedback.md</c> and <c>NAME.feedback.json</c>. With an error there is only feedback. A source is never written.
    /// </summary>
    /// <param name="storyPath">The story file.</param>
    /// <param name="modelPath">The model file. Null gives the error <c>E-NO-MODEL</c>.</param>
    /// <param name="brdPath">The BRD file, or null.</param>
    /// <param name="outDir">The output folder; "out" beside the story file if null.</param>
    /// <returns>The result, with the paths of what was written.</returns>
    /// <exception cref="IOException">A file does not exist or cannot be read or written.</exception>
    public static SpecResult CompileStoryFile(string storyPath, string? modelPath, string? brdPath = null, string? outDir = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(storyPath);
        return Invariant(() =>
        {
            var output = Run(Scope.Story, FromFile(modelPath, ModelName), [SourceInput.FromFile(storyPath, StoryName)], FromFile(brdPath, BrdName), []);
            return Save(output, storyPath, modelPath, brdPath, outDir);
        });
    }

    /// <summary><see cref="CompileBrd"/> for files. Writes the same files as <see cref="CompileStoryFile"/>, with the name of the BRD file.</summary>
    /// <param name="brdPath">The BRD file.</param>
    /// <param name="modelPath">The model file, or null.</param>
    /// <param name="outDir">The output folder; "out" beside the BRD file if null.</param>
    /// <returns>The result, with the paths of what was written.</returns>
    /// <exception cref="IOException">A file does not exist or cannot be read or written.</exception>
    public static SpecResult CompileBrdFile(string brdPath, string? modelPath = null, string? outDir = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(brdPath);
        return Invariant(() => Save(Run(Scope.Brd, FromFile(modelPath, ModelName), [], FromFile(brdPath, BrdName), []), brdPath, modelPath, brdPath, outDir));
    }

    /// <summary>
    /// Compile a project folder and write what the command line writes, including <c>diagnostics.json</c> and <c>feedback.md</c>.
    /// The manifest in the output folder is the previous one, so stale stories are found.
    /// </summary>
    /// <param name="projectPath">The folder with <c>model.yaml</c>, <c>stories</c> and, if there is one, <c>brd.yaml</c>.</param>
    /// <param name="outDir">The output folder; "out" in the project folder if null.</param>
    /// <returns>The result, with the paths of what was written.</returns>
    /// <exception cref="IOException">A file does not exist or cannot be read or written, or the previous manifest is damaged.</exception>
    public static SpecResult CompileFolder(string projectPath, string? outDir = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        outDir ??= Path.Combine(projectPath, "out");
        return Invariant(() =>
        {
            CompilationOutput output;
            try { output = Builder.Build(projectPath, outDir, incremental: false).Output!; }
            catch (SourceException e) { throw new IOException(e.Message, e); }
            string? feedback = output.Diagnostics.Count > 0 ? Path.Combine(outDir, Builder.FeedbackFile) : null;
            return new SpecResult(output, output.Text is null ? feedback! : outDir, feedback);
        });
    }

    private const string StoryName = "story.yaml", ModelName = "model.yaml", BrdName = "brd.yaml";

    private static SourceInput? Input(string name, string? text) => text is null ? null : new(name, text);

    private static SourceInput? FromFile(string? path, string name) => path is null ? null : SourceInput.FromFile(path, name);

    private static CompilationOutput Run(Scope scope, SourceInput? model, IEnumerable<SourceInput> stories, SourceInput? brd, Map prev)
    {
        try { return Compilation.Run(new ProjectSources(scope, model, stories, brd), prev, (_, compile) => compile()); }
        catch (SourceException e)   // every known case is reported at its place; this is for the ones nobody thought of
        {
            return new(Feedback.Complete([Feedback.Diagnostic("E-SOURCE", "sources", e.Message)], new Dictionary<string, Map>()), [], null, null);
        }
    }

    /// <summary>Write one specification, or its feedback, under the name of its source.</summary>
    private static SpecResult Save(CompilationOutput output, string source, string? modelPath, string? brdPath, string? outDir)
    {
        output = output with { Diagnostics = Rename(output.Diagnostics, source, modelPath, brdPath) };
        outDir ??= Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, "out");
        string stem = Path.Combine(outDir, Path.GetFileNameWithoutExtension(source));
        string spec = stem + ".aspec", feedback = stem + ".feedback.md", json = stem + ".feedback.json";
        foreach (string? input in (string?[])[source, modelPath, brdPath])
            if (input is not null && ((string[])[spec, feedback, json]).Any(o => string.Equals(Path.GetFullPath(o), Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"the output would replace the source {input}", nameof(outDir));

        Directory.CreateDirectory(outDir);
        if (output.Text is not null) SourceText.Write(spec, output.Text);
        if (Feedback.Render(output.Diagnostics) is { } text)
        {
            SourceText.Write(feedback, text);
            SourceText.Write(json, Json.Indented(output.Diagnostics.ToList<object?>()) + "\n");
            return new SpecResult(output, output.Text is null ? feedback : spec, feedback);
        }
        File.Delete(feedback);
        File.Delete(json);
        return new SpecResult(output, spec, null);
    }

    /// <summary>Inside the compiler each source has a fixed name. In the diagnostics it gets the name of its file.</summary>
    private static List<Map> Rename(List<Map> diagnostics, string source, string? modelPath, string? brdPath)
    {
        string Real(Match m) => m.Value switch
        {
            StoryName => Path.GetFileName(source),
            ModelName => Path.GetFileName(modelPath) ?? m.Value,
            _ => Path.GetFileName(brdPath) ?? m.Value,
        };
        foreach (var d in diagnostics)
        {
            foreach (string key in (string[])["source_span", "node_id"])
                if (d.Get(key) is string place) d[key] = SourceNameAtStart().Replace(place, Real);
            if (d.Str("code") == Feedback.NotChecked) d["message"] = SourceName().Replace(d.Str("message"), Real);
        }
        return diagnostics;
    }

    [GeneratedRegex(@"^(?:story|model|brd)\.yaml(?=#|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex SourceNameAtStart();

    [GeneratedRegex(@"\b(?:story|model|brd)\.yaml\b", RegexOptions.CultureInvariant)]
    private static partial Regex SourceName();

    /// <summary>Record that a person reviewed a stale story and it still holds.</summary>
    /// <param name="manifest">The manifest that lists the story as stale.</param>
    /// <param name="storyId">For example <c>STORY-014</c>.</param>
    /// <returns>The new manifest. Store it in place of the old one.</returns>
    /// <exception cref="ArgumentException"><paramref name="manifest"/> is not a manifest.</exception>
    public static string Acknowledge(string manifest, string storyId) => Invariant(() =>
    {
        var map = ParseManifest(manifest, nameof(manifest));
        Compilation.Acknowledge(map, storyId);
        return Json.Indented(map) + "\n";
    });

    private static Map ParseManifest(string text, string parameter)
    {
        try
        {
            if (Json.Parse(text) is Map map && map.ContainsKey("source_root")) return map;
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new ArgumentException($"not a manifest of the spec compiler: {e.Message}", parameter, e);
        }
        throw new ArgumentException("not a manifest of the spec compiler", parameter);
    }

    /// <summary>The culture of the caller must not change a number in the output.</summary>
    private static T Invariant<T>(Func<T> action)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try { return action(); }
        catch (Exception e) when (SolverError(e)) { throw new InvalidOperationException(SolverMissing, e); }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    internal const string SolverMissing = "the Z3 solver (libz3) did not load. On Windows, run as x64 and "
        + "install the Microsoft Visual C++ Redistributable 2015-2022 (x64).";

    internal static bool SolverError(Exception e) =>
        e is DllNotFoundException or BadImageFormatException || e.InnerException is DllNotFoundException or BadImageFormatException;
}
