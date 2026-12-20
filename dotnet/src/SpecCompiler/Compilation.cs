namespace SpecCompiler;

/// <summary>
/// The loaded sources of one project. Stories are keyed by ID, in file name order. Compile them only if
/// <paramref name="Duplicates"/> is empty: a repeated ID replaces a unit.
/// </summary>
internal sealed record ProjectSources(
    Map Model, OrderedDictionary<string, (string FileName, Map Raw)> Stories, Map? Brd, List<Map> Duplicates)
{
    public IEnumerable<Map> RawStories => Stories.Values.Select(s => s.Raw);

    public static ProjectSources Load(string model, IEnumerable<(string Name, string Text)> stories, string? brd)
    {
        var modelRaw = Yaml("model.yaml", model);
        var loaded = new OrderedDictionary<string, (string FileName, Map)>();
        var duplicates = new List<Map>();
        foreach (var (name, text) in stories.OrderBy(s => s.Name.ToLowerInvariant(), CodePointComparer.Instance))
        {
            var raw = Yaml("stories/" + name, text);
            string id = InFile("stories/" + name, () => raw.Str("id"));
            if (!loaded.TryAdd(id, (name, raw)))
                duplicates.Add(Duplicate(id, $"duplicate ID, already used in stories/{loaded[id].FileName}", "stories/" + name));
        }
        var brdRaw = brd is null ? null : Yaml("brd.yaml", brd);
        if (brdRaw is not null)
            foreach (string kind in (string[])["sections", "requirements"])
            {
                var seen = new HashSet<string>();
                foreach (string id in InFile("brd.yaml", () => brdRaw.MapsOrEmpty(kind).Select(u => u.Str("id")).ToList()))
                    if (!seen.Add(id)) duplicates.Add(Duplicate(id, $"duplicate ID in {kind}", "brd.yaml"));
            }
        return new(modelRaw, loaded, brdRaw, duplicates);
    }

    private static Map Duplicate(string id, string message, string place) => new()
    {
        ["code"] = "E-DUP-ID", ["severity"] = "error", ["node_id"] = id, ["message"] = message, ["source_span"] = place,
    };

    public static T InFile<T>(string file, Func<T> action)
    {
        try { return action(); }
        catch (SourceException e) { throw new SourceException($"{file}: {e.Message}"); }
    }

    private static Map Yaml(string file, string text) =>
        InFile(file, () => YamlLoader.Load(Normalizer.UnifyNewlines(text.TrimStart('\uFEFF'))) as Map ?? throw new SourceException("expected a mapping at the top level"));
}

/// <summary>Outputs are relative path to text. Outputs and manifest are absent when there is an error.</summary>
internal sealed record CompilationOutput(List<Map> Diagnostics, OrderedDictionary<string, string> Files, Map? Manifest);

/// <summary>Sources to outputs, in memory. <see cref="Builder"/> adds the files, <see cref="Compiler"/> is the public form.</summary>
internal static class Compilation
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

    public static bool SameVersions(Map manifest) => Versions().All(v => manifest.Get(v.Key) as string == (string)v.Value!);

    /// <param name="sources">The project.</param>
    /// <param name="tree">The hash tree of the sources.</param>
    /// <param name="prev">The manifest of the last good build, or an empty mapping.</param>
    /// <param name="fragment">Gives the compiled story for a cache key: from a cache, or by calling the function.</param>
    public static CompilationOutput Run(ProjectSources sources, MerkleTree tree, Map prev, Func<string, Func<Map>, Map> fragment)
    {
        var (modelRaw, stories, brd, _) = sources;
        var stale = StaleStories(prev, sources.RawStories, tree);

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
            return new([d], [], null);
        }

        // ---- parse, or take the fragment from the cache ----
        var (flows, diags) = StoryCompiler.CompileFlows(model);
        var fragments = new List<Map>();
        foreach (var (sid, (fileName, raw)) in stories)
        {
            string key = Normalizer.Hash([tree.Units.Str(sid), .. tree.DependenciesOf(model, raw), CompilerVersion, IrVersion, GrammarVersion])[7..];
            var compiled = fragment(key, () => ProjectSources.InFile("stories/" + fileName, () => StoryCompiler.CompileStory(model, fileName, raw)));
            fragments.Add(compiled);
            diags.AddRange(compiled.Maps("diagnostics"));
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
        if (brd is not null) ProjectSources.InFile("brd.yaml", () => AddBrd(ir, brd, tree));
        if (!diags.Any(Validator.IsError)) diags.AddRange(Validator.Validate(ir));
        diags.AddRange(StaleDiagnostics(stale));

        if (diags.Any(Validator.IsError)) return new(diags, [], null);

        // ---- emit ----
        var emitter = new AspecEmitter(ir);
        var (prefix, prefixHash) = emitter.Prefix();
        var files = new OrderedDictionary<string, string>();
        var irHash = new Map();
        var outputs = new List<object?>();

        void Emit(string path, string text, string node, string hash)
        {
            files[path] = text;
            irHash[node] = hash;
            outputs.Add(new Map { ["path"] = path, ["kind"] = "aspec", ["built_from"] = node, ["hash"] = Normalizer.Hash(text) });
        }

        Emit("prefix.aspec", prefix, "prefix", prefixHash);
        foreach (var s in ir.Maps("stories"))
        {
            string text = emitter.Story(s, prefixHash);
            Emit($"stories/{s.Str("id")}.aspec", text, s.Str("id"), Normalizer.ShortHash(text));
        }

        if (brd is not null) files["trace.md"] = TraceReport(ir);
        files["ir.json"] = Json.Indented(ir) + "\n";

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
        files["manifest.json"] = Json.Indented(manifest) + "\n";
        return new(diags, files, manifest);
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

    public static List<Map> StaleDiagnostics(Map stale) =>
    [
        .. stale.Keys.Order(CodePointComparer.Instance).Select(sid => new Map
        {
            ["code"] = "W-STALE-STORY", ["severity"] = "warning", ["node_id"] = sid,
            ["message"] = $"{string.Join(", ", stale.Strings(sid))} changed after this story was written; review it, then edit the story or run 'ack'",
        }),
    ];

    /// <summary>Drop a story from the stale list of a manifest. Returns the requirements it was stale against.</summary>
    public static List<string> Acknowledge(Map manifest, string storyId)
    {
        var stale = manifest.MapOrEmpty("stale");
        List<string> removed = [.. stale.StringsOrEmpty(storyId)];
        stale.Remove(storyId);
        return removed;
    }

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
