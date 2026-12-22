namespace SpecCompiler;

internal sealed class BuildStats
{
    public int Stories { get; set; }
    public int Parsed { get; set; }
    public int CacheHits { get; set; }
    public int Emitted { get; set; }
    public int Unchanged { get; set; }
    public List<string> ChangedNodes { get; set; } = [];
}

internal enum BuildStatus { Built, UpToDate, Failed }

internal sealed record BuildResult(BuildStatus Status, List<Map> Diagnostics, BuildStats Stats, CompilationOutput? Output);

/// <summary>Incremental build of a project folder: cache, manifest and output files around <see cref="Compilation"/>.</summary>
internal static class Builder
{
    /// <param name="projectDir">The project folder.</param>
    /// <param name="outDir">The output folder; "out" in the project folder if null.</param>
    /// <param name="force">Ignore the cache and the previous manifest.</param>
    /// <param name="incremental">
    /// Keep parsed stories in ".speccache", and do nothing if no source changed. Without it, every call has a full output.
    /// </param>
    public static BuildResult Build(string projectDir, string? outDir = null, bool force = false, bool incremental = true)
    {
        outDir ??= Path.Combine(projectDir, "out");
        string manifestPath = Path.Combine(outDir, "manifest.json");
        var sources = LoadFolder(projectDir);
        var stats = new BuildStats { Stories = sources.Stories.Count };

        Map prev = !force && File.Exists(manifestPath) ? ReadJson(manifestPath) : [];
        bool sameVersions = Compilation.SameVersions(prev);
        if (incremental && sameVersions && prev.Get("source_root") as string == sources.Tree.Root && sources.Diagnostics.Count == 0 && !LastBuildFailed(outDir))
            return new(BuildStatus.UpToDate, Feedback.Complete(Compilation.StaleDiagnostics(prev.MapOrEmpty("stale"), sources), sources.Raw), stats, null);
        if (sameVersions) stats.ChangedNodes = sources.Tree.ChangedSince(prev.MapOrEmpty("tree"));

        string cacheDir = Path.Combine(projectDir, ".speccache");
        var result = Compilation.Run(sources, prev, (key, compile) =>
        {
            if (!incremental) return compile();
            string cached = Path.Combine(Directory.CreateDirectory(cacheDir).FullName, key + ".json");
            if (!force && File.Exists(cached))
            {
                stats.CacheHits++;
                return ReadJson(cached);
            }
            var fragment = compile();
            SourceText.Write(cached, Json.Canonical(fragment));
            stats.Parsed++;
            return fragment;
        });

        WriteDiagnostics(outDir, result.Diagnostics);
        if (result.Manifest is not { } manifest) return new(BuildStatus.Failed, result.Diagnostics, stats, result);

        // ---- write, skipping every node whose text did not change (early cutoff) ----
        Directory.CreateDirectory(Path.Combine(outDir, "stories"));
        Map newHash = manifest.Obj("ir_hash"), oldHash = sameVersions ? prev.MapOrEmpty("ir_hash") : [];
        var nodes = manifest.Maps("outputs").ToDictionary(o => o.Str("path"), o => o.Str("built_from"));
        foreach (var (relative, text) in result.Files)
        {
            string path = Path.Combine(outDir, relative);
            if (nodes.TryGetValue(relative, out string? node))
            {
                if (oldHash.Get(node) as string == newHash.Str(node) && File.Exists(path))
                {
                    stats.Unchanged++;
                    continue;
                }
                stats.Emitted++;
            }
            SourceText.Write(path, text);
        }
        return new(BuildStatus.Built, result.Diagnostics, stats, result);
    }

    public const string FeedbackFile = "feedback.md";

    /// <summary>diagnostics.json for code, feedback.md for a person or an agent. With nothing to say there is no feedback.md.</summary>
    private static void WriteDiagnostics(string outDir, List<Map> diagnostics)
    {
        Directory.CreateDirectory(outDir);
        SourceText.Write(Path.Combine(outDir, "diagnostics.json"), Json.Indented(diagnostics.ToList<object?>()) + "\n");
        string feedback = Path.Combine(outDir, FeedbackFile);
        if (Feedback.Render(diagnostics) is { } text) SourceText.Write(feedback, text);
        else File.Delete(feedback);
    }

    private static bool LastBuildFailed(string outDir)
    {
        string path = Path.Combine(outDir, "diagnostics.json");
        return File.Exists(path) && SourceText.Read(path).Contains("\"severity\": \"error\"", StringComparison.Ordinal);
    }

    /// <summary>Record that a person reviewed a stale story and it still holds. Returns the requirements it was stale against.</summary>
    public static List<string> Ack(string projectDir, string storyId, string? outDir = null)
    {
        outDir ??= Path.Combine(projectDir, "out");
        string path = Path.Combine(outDir, "manifest.json");
        var manifest = ReadJson(path);
        var removed = Compilation.Acknowledge(manifest, storyId);
        SourceText.Write(path, Json.Indented(manifest) + "\n");
        string diagnostics = Path.Combine(outDir, "diagnostics.json");
        if (removed.Count > 0 && File.Exists(diagnostics))
            WriteDiagnostics(outDir, [.. ReadJsonList(diagnostics).Where(d => (d.Str("code"), d.Str("node_id")) != ("W-STALE-STORY", storyId))]);
        return removed;
    }

    private static ProjectSources LoadFolder(string projectDir)
    {
        string brd = Path.Combine(projectDir, "brd.yaml");
        return new(Scope.Project, SourceInput.FromFile(Path.Combine(projectDir, "model.yaml"), "model.yaml"),
            SpecSources.StoryFiles(projectDir).Select(f => SourceInput.FromFile(f.FullName, "stories/" + f.Name)),
            File.Exists(brd) ? SourceInput.FromFile(brd, "brd.yaml") : null);
    }

    private static Map ReadJson(string path) => (Map)Parse(path, v => v is Map);

    private static IEnumerable<Map> ReadJsonList(string path) => ((List<object?>)Parse(path, v => v is List<object?> l && l.All(x => x is Map))).Cast<Map>();

    private static object Parse(string path, Predicate<object?> expected)
    {
        string reason = "unexpected content";
        try
        {
            if (Json.Parse(SourceText.Read(path)) is { } value && expected(value)) return value;
        }
        catch (System.Text.Json.JsonException e) { reason = e.Message; }
        throw new SourceException($"{path} is damaged; delete it and build again ({reason})");
    }
}
