using System.Globalization;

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
        var dir = new DirectoryInfo(Path.Combine(folder, "stories"));
        var options = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 };
        if (dir.Exists)
            foreach (var f in dir.EnumerateFiles("*.yaml", options)) stories[f.Name] = SourceText.Read(f.FullName);
        string brd = Path.Combine(folder, "brd.yaml");
        return new() { Model = model, Stories = stories, Brd = File.Exists(brd) ? SourceText.Read(brd) : null };
    }
}

/// <summary>An error or a warning. The codes are listed in docs/diagnostics.md of the project.</summary>
/// <param name="Code">For example <c>E-RULE-GAP</c>. Errors start with E, warnings with W.</param>
/// <param name="IsError">True for an error. One error is enough to produce no output.</param>
/// <param name="Node">The ID of the story, rule, requirement or flow it is about.</param>
/// <param name="Message">What is wrong, in English.</param>
/// <param name="Source">The place in the sources, when known, for example <c>stories/STORY-014.yaml#rules/RULE-031[1]</c>.</param>
/// <param name="CounterExample">A concrete case that shows the problem, as JSON, when the solver found one.</param>
public sealed record SpecDiagnostic(string Code, bool IsError, string Node, string Message, string? Source, string? CounterExample)
{
    internal static SpecDiagnostic From(Map d) => new(
        d.Str("code"), Validator.IsError(d), d.Str("node_id"), d.Str("message"),
        d.ContainsKey("source_span") ? d.Str("source_span") : null,
        d.ContainsKey("counter_example") ? Json.Inline(d["counter_example"]) : null);

    /// <summary>One line: code, node, message and place.</summary>
    public override string ToString() => $"{Code} {Node}: {Message}" + (Source is null ? "" : $"  [{Source}]");
}

/// <summary>What the compiler returns. With an error there are diagnostics and no files.</summary>
public sealed class SpecResult
{
    internal SpecResult(IReadOnlyList<SpecDiagnostic> diagnostics, IReadOnlyDictionary<string, string> files) =>
        (Diagnostics, Files) = (diagnostics, files);

    /// <summary>True when there is no error. Warnings may still be present.</summary>
    public bool Success => !Diagnostics.Any(d => d.IsError);

    /// <summary>Errors and warnings.</summary>
    public IReadOnlyList<SpecDiagnostic> Diagnostics { get; }

    /// <summary>
    /// Relative path to text, the same files the command line writes: <c>prefix.aspec</c>, <c>stories/STORY-*.aspec</c>,
    /// <c>trace.md</c> (with a BRD), <c>ir.json</c> and <c>manifest.json</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Files { get; }

    /// <summary>The part all stories share. Give it to the agent first.</summary>
    public string? Prefix => Files.GetValueOrDefault("prefix.aspec");

    /// <summary>The traceability report in Markdown. Null without a BRD.</summary>
    public string? TraceReport => Files.GetValueOrDefault("trace.md");

    /// <summary>Store it and pass it to the next <see cref="Compiler.Compile"/>, so that stale stories are found.</summary>
    public string? Manifest => Files.GetValueOrDefault("manifest.json");
}

/// <summary>Compiles a BRD, a model and stories to agent specifications, in memory. Safe to call from several threads.</summary>
public static class Compiler
{
    /// <summary>The version of the compiler, as written in the manifest.</summary>
    public static string Version => Compilation.CompilerVersion;

    /// <summary>Compile a project. Nothing is read from or written to disk.</summary>
    /// <param name="sources">The YAML sources.</param>
    /// <param name="previousManifest">
    /// <see cref="SpecResult.Manifest"/> of the last successful compilation of this project. With it, a story whose
    /// requirement changed gets the warning <c>W-STALE-STORY</c>.
    /// </param>
    /// <returns>The outputs, or the errors. A source that is not valid YAML is the error <c>E-SOURCE</c>, not an exception.</returns>
    /// <exception cref="ArgumentException"><paramref name="previousManifest"/> is not a manifest.</exception>
    /// <exception cref="InvalidOperationException">The native Z3 solver did not load.</exception>
    public static SpecResult Compile(SpecSources sources, string? previousManifest = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return Invariant(() =>
        {
            Map prev = previousManifest is null ? [] : ParseManifest(previousManifest, nameof(previousManifest));
            try
            {
                var loaded = ProjectSources.Load(sources.Model, sources.Stories.Select(f => (f.Key, f.Value)), sources.Brd);
                var output = loaded.Duplicates.Count > 0
                    ? new CompilationOutput(loaded.Duplicates, [], null)
                    : Compilation.Run(loaded, new MerkleTree(loaded.Model, loaded.RawStories, loaded.Brd), prev, (_, compile) => compile());
                return new SpecResult([.. output.Diagnostics.Select(SpecDiagnostic.From)], output.Files);
            }
            catch (SourceException e)
            {
                return new SpecResult([new("E-SOURCE", true, "sources", e.Message, null, null)], new Dictionary<string, string>());
            }
        });
    }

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
