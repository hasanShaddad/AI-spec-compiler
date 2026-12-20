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

internal sealed record BuildResult(BuildStatus Status, List<Map> Diagnostics, BuildStats Stats, Map? Manifest);

/// <summary>Incremental build of a project folder: cache, manifest and output files around <see cref="Compilation"/>.</summary>
internal static class Builder
{
    public static BuildResult Build(string projectDir, string? outDir = null, bool force = false)
    {
        outDir ??= Path.Combine(projectDir, "out");
        string manifestPath = Path.Combine(outDir, "manifest.json");
        var sources = LoadFolder(projectDir);
        var stats = new BuildStats { Stories = sources.Stories.Count };
        if (sources.Duplicates.Count > 0) return new(BuildStatus.Failed, sources.Duplicates, stats, null);
        var tree = new MerkleTree(sources.Model, sources.RawStories, sources.Brd);

        Map prev = !force && File.Exists(manifestPath) ? ReadJson(manifestPath) : [];
        bool sameVersions = Compilation.SameVersions(prev);
        if (sameVersions && prev.Get("source_root") as string == tree.Root)
            return new(BuildStatus.UpToDate, Compilation.StaleDiagnostics(prev.MapOrEmpty("stale")), stats, prev);
        if (sameVersions) stats.ChangedNodes = tree.ChangedSince(prev.MapOrEmpty("tree"));

        string cacheDir = Path.Combine(projectDir, ".speccache");
        var result = Compilation.Run(sources, tree, prev, (key, compile) =>
        {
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

        if (result.Diagnostics is [var only] && only.Str("code") == "E-MODEL") return new(BuildStatus.Failed, result.Diagnostics, stats, null);
        Directory.CreateDirectory(outDir);
        SourceText.Write(Path.Combine(outDir, "diagnostics.json"), Json.Indented(result.Diagnostics.ToList<object?>()) + "\n");
        if (result.Manifest is not { } manifest) return new(BuildStatus.Failed, result.Diagnostics, stats, null);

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
        return new(BuildStatus.Built, result.Diagnostics, stats, manifest);
    }

    /// <summary>Record that a person reviewed a stale story and it still holds. Returns the requirements it was stale against.</summary>
    public static List<string> Ack(string projectDir, string storyId, string? outDir = null)
    {
        string path = Path.Combine(outDir ?? Path.Combine(projectDir, "out"), "manifest.json");
        var manifest = ReadJson(path);
        var removed = Compilation.Acknowledge(manifest, storyId);
        SourceText.Write(path, Json.Indented(manifest) + "\n");
        return removed;
    }

    private static ProjectSources LoadFolder(string projectDir)
    {
        var s = SpecSources.FromFolder(projectDir);
        return ProjectSources.Load(s.Model, s.Stories.Select(f => (f.Key, f.Value)), s.Brd);
    }

    private static Map ReadJson(string path)
    {
        try { return (Map)Json.Parse(SourceText.Read(path))!; }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidCastException)
        {
            throw new SourceException($"{path} is damaged; delete it and build again ({e.Message})");
        }
    }
}
