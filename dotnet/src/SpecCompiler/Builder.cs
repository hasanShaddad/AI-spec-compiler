namespace SpecCompiler;

public sealed class BuildStats
{
    public int Stories { get; set; }
    public int Parsed { get; set; }
    public int CacheHits { get; set; }
    public int Emitted { get; set; }
    public int Unchanged { get; set; }
    public List<string> ChangedNodes { get; set; } = [];
}

public enum BuildStatus { Built, UpToDate, Failed }

public sealed record BuildResult(BuildStatus Status, List<Map> Diagnostics, BuildStats Stats, Map? Manifest);

/// <summary>Incremental build: Merkle tree, cache, early cutoff, manifest (compiler-logic.md).</summary>
public static class Builder
{
    // These values enter cache keys and the manifest. They equal those of the Python reference, so the two
    // implementations accept each other's manifest and cache. Change them in both places.
    public const string CompilerVersion = "0.1.0";
    public const string IrVersion = "1.0";
    public const string GrammarVersion = "0.1";

    private static Map Versions() => new()
    {
        ["compiler_version"] = CompilerVersion, ["ir_schema_version"] = IrVersion, ["grammar_version"] = GrammarVersion,
    };

    public static BuildResult Build(string projectDir, string? outDir = null, bool force = false)
    {
        outDir ??= Path.Combine(projectDir, "out");
        string manifestPath = Path.Combine(outDir, "manifest.json");
        var stats = new BuildStats();

        var modelRaw = LoadYaml(projectDir, "model.yaml");
        var stories = LoadStories(projectDir);
        stats.Stories = stories.Count;
        Map? brd = File.Exists(Path.Combine(projectDir, "brd.yaml")) ? LoadYaml(projectDir, "brd.yaml") : null;
        var tree = new MerkleTree(modelRaw, stories.Values.Select(s => s.Raw), brd);

        Map prev = !force && File.Exists(manifestPath) ? ReadJson(manifestPath) : [];
        bool sameVersions = Versions().All(v => prev.Get(v.Key) as string == (string)v.Value!);
        if (sameVersions && prev.Get("source_root") as string == tree.Root)
            return new(BuildStatus.UpToDate, StaleDiagnostics(prev.MapOrEmpty("stale")), stats, prev);
        if (sameVersions) stats.ChangedNodes = tree.ChangedSince(prev.MapOrEmpty("tree"));
        var stale = StaleStories(prev, stories.Values.Select(s => s.Raw), tree);

        Model model;
        List<object?> entities;
        try
        {
            model = new Model(modelRaw);
            entities = model.IrEntities();
        }
        catch (ModelException e)
        {
            var d = new Map { ["code"] = "E-MODEL", ["severity"] = "error", ["node_id"] = "model", ["message"] = e.Message };
            return new(BuildStatus.Failed, [d], stats, null);
        }

        // ---- parse, or take the fragment from the cache ----
        var (flows, diags) = StoryCompiler.CompileFlows(model);
        var fragments = new List<Map>();
        string cacheDir = Directory.CreateDirectory(Path.Combine(projectDir, ".speccache")).FullName;
        foreach (var (sid, (fileName, raw)) in stories)
        {
            string key = Normalizer.Hash([tree.Units.Str(sid), .. tree.DependenciesOf(model, raw), CompilerVersion, IrVersion, GrammarVersion])[7..];
            string cached = Path.Combine(cacheDir, key + ".json");
            Map fragment;
            if (!force && File.Exists(cached))
            {
                fragment = ReadJson(cached);
                stats.CacheHits++;
            }
            else
            {
                fragment = InFile("stories/" + fileName, () => StoryCompiler.CompileStory(model, fileName, raw));
                SourceText.Write(cached, Json.Canonical(fragment));
                stats.Parsed++;
            }
            fragments.Add(fragment);
            diags.AddRange(fragment.Maps("diagnostics"));
        }

        var ir = new Map
        {
            ["irVersion"] = IrVersion,
            ["project"] = new Map { ["id"] = model.Project.Need("id"), ["name"] = model.Project.Need("name"), ["sourceRoot"] = tree.Root },
            ["terms"] = model.IrTerms(), ["actors"] = model.IrActors(), ["entities"] = entities,
            ["rules"] = Model.SortById(fragments.SelectMany(f => f.Maps("rules"))),
            ["flows"] = flows,
            ["stories"] = Model.SortById(fragments.Select(f => f["story"]).OfType<Map>()),
            ["openQuestions"] = Model.SortById(fragments.SelectMany(f => f.Maps("questions"))),
        };
        if (brd is not null) InFile("brd.yaml", () => AddBrd(ir, brd, tree));
        if (!diags.Any(Validator.IsError)) diags.AddRange(Validator.Validate(ir));
        diags.AddRange(StaleDiagnostics(stale));

        Directory.CreateDirectory(outDir);
        SourceText.Write(Path.Combine(outDir, "diagnostics.json"), Json.Indented(diags.ToList<object?>()) + "\n");
        if (diags.Any(Validator.IsError)) return new(BuildStatus.Failed, diags, stats, null);

        // ---- emit, skipping every node whose text did not change (early cutoff) ----
        var emitter = new AspecEmitter(ir);
        var (prefix, prefixHash) = emitter.Prefix();
        Map irHash = [], oldHash = sameVersions ? prev.MapOrEmpty("ir_hash") : [];
        var outputs = new List<object?>();
        Directory.CreateDirectory(Path.Combine(outDir, "stories"));

        void Emit(string relative, string text, string node, string hash)
        {
            irHash[node] = hash;
            string path = Path.Combine(outDir, relative);
            if (oldHash.Get(node) as string == hash && File.Exists(path)) stats.Unchanged++;
            else
            {
                SourceText.Write(path, text);
                stats.Emitted++;
            }
            outputs.Add(new Map { ["path"] = relative, ["kind"] = "aspec", ["built_from"] = node, ["hash"] = Normalizer.Hash(text) });
        }

        Emit("prefix.aspec", prefix, "prefix", prefixHash);
        foreach (var s in ir.Maps("stories"))
        {
            string text = emitter.Story(s, prefixHash);
            Emit($"stories/{s.Str("id")}.aspec", text, s.Str("id"), Normalizer.ShortHash(text));
        }

        if (brd is not null) SourceText.Write(Path.Combine(outDir, "trace.md"), TraceReport(ir));
        SourceText.Write(Path.Combine(outDir, "ir.json"), Json.Indented(ir) + "\n");

        var shortIds = new Map();
        foreach (var n in ir.Maps("stories").Concat(ir.Maps("rules")).Concat(ir.Maps("flows"))) shortIds[AspecEmitter.Short(n.Str("id"))] = n["id"];
        var manifest = Versions();
        manifest["source_root"] = tree.Root;
        manifest["ir_root"] = Normalizer.Hash(Json.Canonical(new Map(ir) { ["project"] = null }));
        manifest["tree"] = tree.ToManifest();
        manifest["ir_hash"] = irHash;
        manifest["short_ids"] = shortIds;
        manifest["outputs"] = outputs;
        manifest["stale"] = stale;
        SourceText.Write(manifestPath, Json.Indented(manifest) + "\n");
        return new(BuildStatus.Built, diags, stats, manifest);
    }

    /// <summary>Record that a person reviewed a stale story and it still holds. Returns the requirements it was stale against.</summary>
    public static List<string> Ack(string projectDir, string storyId, string? outDir = null)
    {
        string path = Path.Combine(outDir ?? Path.Combine(projectDir, "out"), "manifest.json");
        var manifest = ReadJson(path);
        var stale = manifest.MapOrEmpty("stale");
        List<string> removed = [.. stale.StringsOrEmpty(storyId)];
        stale.Remove(storyId);
        SourceText.Write(path, Json.Indented(manifest) + "\n");
        return removed;
    }

    // ---- sources -------------------------------------------------------
    private static T InFile<T>(string file, Func<T> action)
    {
        try { return action(); }
        catch (SourceException e) { throw new SourceException($"{file}: {e.Message}"); }
    }

    private static Map LoadYaml(string projectDir, string file)
    {
        string text = SourceText.Read(Path.Combine(projectDir, file));
        return InFile(file, () => YamlLoader.Load(text) as Map ?? throw new SourceException("expected a mapping at the top level"));
    }

    private static Map ReadJson(string path)
    {
        try { return (Map)Json.Parse(SourceText.Read(path))!; }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidCastException)
        {
            throw new SourceException($"{path} is damaged; delete it and build again ({e.Message})");
        }
    }

    /// <summary>Story ID to its file name and content, in file name order.</summary>
    private static OrderedDictionary<string, (string FileName, Map Raw)> LoadStories(string projectDir)
    {
        var stories = new OrderedDictionary<string, (string, Map)>();
        var dir = new DirectoryInfo(Path.Combine(projectDir, "stories"));
        if (!dir.Exists) return stories;
        var options = new EnumerationOptions { MatchType = MatchType.Simple, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 };
        foreach (string name in dir.EnumerateFiles("*.yaml", options).Select(f => f.Name)
                     .OrderBy(n => n.ToLowerInvariant(), CodePointComparer.Instance))
        {
            var raw = LoadYaml(projectDir, "stories/" + name);
            stories[InFile("stories/" + name, () => raw.Str("id"))] = (name, raw);
        }
        return stories;
    }

    // ---- stale stories (compiler-logic.md, section 8.1) ----------------
    /// <summary>A requirement changed but a story that covers it did not: the story needs a human look.</summary>
    private static Map StaleStories(Map prev, IEnumerable<Map> stories, MerkleTree tree)
    {
        var stale = new Map();
        var before = prev.MapOrEmpty("tree").MapOrEmpty("units");
        foreach (var raw in stories)
        {
            string sid = raw.Str("id");
            if (!Value.Same(before.Get(sid), tree.Units[sid])) continue;   // the story itself was edited: it is fresh
            var changed = raw.StringsOrEmpty("covers").Where(r => before.ContainsKey(r) && !Value.Same(before[r], tree.Units.Get(r)));
            var reqs = prev.MapOrEmpty("stale").StringsOrEmpty(sid).Union(changed).Order(CodePointComparer.Instance).ToList<object?>();
            if (reqs.Count > 0) stale[sid] = reqs;
        }
        return stale;
    }

    private static List<Map> StaleDiagnostics(Map stale) =>
    [
        .. stale.Keys.Order(CodePointComparer.Instance).Select(sid => new Map
        {
            ["code"] = "W-STALE-STORY", ["severity"] = "warning", ["node_id"] = sid,
            ["message"] = $"{string.Join(", ", stale.Strings(sid))} changed after this story was written; review it, then edit the story or run 'ack'",
        }),
    ];

    // ---- BRD -----------------------------------------------------------
    private static Map AddBrd(Map ir, Map brd, MerkleTree tree)
    {
        static IEnumerable<Map> ById(Map source, string kind) =>
            source.MapsOrEmpty(kind).OrderBy(x => x.Str("id"), CodePointComparer.Instance);

        ir["brd"] = new Map
        {
            ["id"] = brd.Need("id"),
            ["title"] = brd.ContainsKey("title") ? brd.Str("title") : "",
            ["version"] = brd.ContainsKey("version") ? brd.Str("version") : "",
            ["sections"] = ById(brd, "sections").Select(x => new Map
            {
                ["id"] = x["id"], ["title"] = x.Str("title"), ["hash"] = tree.Units[x.Str("id")],
            }).ToList<object?>(),
            ["outOfScope"] = brd.StringsOrEmpty("out_of_scope").ToList<object?>(),
        };
        ir["requirements"] = ById(brd, "requirements").Select(r =>
        {
            var node = new Map
            {
                ["id"] = r["id"], ["type"] = r.Need("type"), ["text"] = PyText.Strip(r.Str("text")),
                ["status"] = r.ContainsKey("status") ? r["status"] : "active",
                ["provenance"] = Model.Provenance($"brd.yaml#requirements/{r.Str("id")}"),
            };
            foreach (string k in (string[])["section", "priority", "measure"])
                if (r.ContainsKey(k)) node[k] = r[k];
            return node;
        }).ToList<object?>();
        return ir;
    }

    /// <summary>Requirement to stories to rules to acceptance, as a Markdown table.</summary>
    private static string TraceReport(Map ir)
    {
        static string Cell(IEnumerable<string> ids) => string.Join(", ", ids) is { Length: > 0 } s ? s : "-";

        List<Map> stories = [.. ir.Maps("stories")];
        List<string> lines =
        [
            $"# Traceability: {ir.Obj("brd").Str("title")}", "",
            $"Source root: `{ir.Obj("project").Str("sourceRoot")}`", "",
            "| Requirement | Type | Status | Stories | Rules | Acceptance |", "| --- | --- | --- | --- | --- | --- |",
        ];
        foreach (var r in ir.Maps("requirements"))
        {
            string id = r.Str("id");
            var by = stories.Where(s => s.StringsOrEmpty("covers").Contains(id)).ToList();
            string rules = Cell(by.SelectMany(s => s.Obj("uses").Strings("rules")).Distinct().Order(CodePointComparer.Instance));
            string acceptance = Cell(by.SelectMany(s => s.Maps("acceptance")).Select(a => a.Str("id")));
            lines.Add($"| {id} | {r.Str("type")} | {r.Str("status")} | {Cell(by.Select(s => s.Str("id")))} | {rules} | {acceptance} |");
        }
        return string.Join('\n', lines) + "\n";
    }
}
