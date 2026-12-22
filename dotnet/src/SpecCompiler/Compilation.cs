namespace SpecCompiler;

/// <summary>One source as text, or the reason why it has none.</summary>
internal sealed record SourceInput(string Name, string? Text, string? Problem = null)
{
    public static SourceInput FromFile(string path, string name)
    {
        // Four bytes is the longest character, so a file above this size is too long whatever it holds.
        if (new FileInfo(path).Length > 4L * YamlLoader.MaxChars + 3) return new(name, null, YamlLoader.TooLong);
        try { return new(name, SourceText.Read(path)); }
        catch (System.Text.DecoderFallbackException) { return new(name, null, "not valid UTF-8"); }
    }
}

/// <summary>One story that could be read. Place is its name in diagnostics.</summary>
internal sealed record StorySource(string Place, Map Raw)
{
    public string Id => Raw.Str("id");
}

/// <summary>
/// The loaded sources of one project, and what is wrong with them. A file that cannot be read is null or absent.
/// Units are keyed by ID, so a repeated one would silently replace the other: only the first is kept.
/// </summary>
internal sealed class ProjectSources
{
    public Scope Scope { get; }
    public Map? Model { get; }
    public Map? Brd { get; }

    /// <summary>A model was given. <see cref="Model"/> is still null if it cannot be read.</summary>
    public bool HasModel { get; }

    public bool HasBrd { get; }

    /// <summary>By ID, in file name order.</summary>
    public OrderedDictionary<string, StorySource> Stories { get; } = [];

    /// <summary>Stories without an ID, or with one that is already used. They are read for their errors only.</summary>
    public List<StorySource> Extra { get; } = [];

    /// <summary>Stories that cannot be read.</summary>
    public List<string> Unreadable { get; } = [];

    public List<Map> Diagnostics { get; } = [];

    /// <summary>Name to content, for the text of a place.</summary>
    public Dictionary<string, Map> Raw { get; } = [];

    public MerkleTree Tree { get; }

    public ProjectSources(Scope scope, SourceInput? model, IEnumerable<SourceInput> stories, SourceInput? brd)
    {
        (Scope, HasModel, HasBrd) = (scope, model is not null, brd is not null);
        Model = model is null ? null : Read(model, Shape.Model);
        var loaded = new List<StorySource>();
        foreach (var s in stories.OrderBy(s => s.Name.ToLowerInvariant(), CodePointComparer.Instance))
            if (Read(s, Shape.Story) is { } raw) loaded.Add(new(s.Name, raw));
            else Unreadable.Add(s.Name);
        var brdRaw = brd is null ? null : Read(brd, Shape.Brd);
        if (brd is not null && brdRaw is null && scope != Scope.Brd)
            Diagnostics.Add(Feedback.Diagnostic(Feedback.NotChecked, "brd", "which requirements the stories cover, because brd.yaml cannot be read", brd.Name));
        foreach (var s in loaded) AddStory(s);
        Brd = brdRaw is null ? null : Distinct(brdRaw);
        Tree = new MerkleTree(Model ?? [], Stories.Values.Select(s => s.Raw), Brd);
    }

    private Map? Read(SourceInput source, Shape shape)
    {
        void Problem(string message, string place, string code = "E-SOURCE") => Diagnostics.Add(Feedback.Diagnostic(code, source.Name, message, place));

        Map raw;
        try
        {
            if (source.Text is null) throw new SourceException(source.Problem!);
            raw = YamlLoader.Load(Normalizer.UnifyNewlines(source.Text.TrimStart('\uFEFF'))) as Map
                ?? throw new SourceException("expected a mapping at the top level");
        }
        catch (SourceException e)
        {
            Problem(e.Message, source.Name);
            return null;
        }
        Raw[source.Name] = raw;
        var (problems, unknown) = shape.Check(raw, source.Name);
        foreach (var (place, message) in problems) Problem(message, place);
        foreach (var (place, message) in unknown) Problem(message, place, "W-UNKNOWN-KEY");
        bool usable = problems.Count == 0 || (shape == Shape.Brd && problems.All(p => p.Message == "missing key 'id'"));
        return usable ? raw : null;
    }

    private void AddStory(StorySource s)
    {
        if (!s.Raw.ContainsKey("id"))                              // its sentences can still be read
        {
            Extra.Add(s with { Raw = new Map(s.Raw) { ["id"] = s.Place } });
            Diagnostics.Add(Feedback.Diagnostic("E-SOURCE", s.Place, "missing key 'id'", s.Place));
        }
        else if (!Stories.TryAdd(s.Id, s))
        {
            Extra.Add(s);
            Diagnostics.Add(Feedback.Diagnostic("E-DUP-ID", s.Id, $"duplicate ID, already used in {Stories[s.Id].Place}", s.Place));
        }
    }

    private Map Distinct(Map raw)
    {
        var brd = new Map(raw);
        brd.TryAdd("id", "BRD-000");                               // a missing ID is already reported
        foreach (string kind in (string[])["sections", "requirements"])
        {
            if (!raw.ContainsKey(kind)) continue;
            var seen = new HashSet<string>();
            var kept = new List<object?>();
            foreach (var (i, u) in raw.MapsOrEmpty(kind).Index().Where(u => u.Item.ContainsKey("id")))
                if (seen.Add(u.Str("id"))) kept.Add(u);
                else Diagnostics.Add(Feedback.Diagnostic("E-DUP-ID", u.Str("id"), $"duplicate ID in {kind}", $"brd.yaml#{kind}[{i}]"));
            brd[kind] = kept;
        }
        return brd;
    }
}

/// <summary>
/// Outputs are relative path to text. Text is the whole specification in one text. With an error there are no files,
/// no text and no manifest.
/// </summary>
internal sealed record CompilationOutput(List<Map> Diagnostics, OrderedDictionary<string, string> Files, string? Text, Map? Manifest);

/// <summary>Sources to outputs, in memory. <see cref="Builder"/> adds the files, <see cref="Compiler"/> is the public form.</summary>
internal static partial class Compilation
{
    // These values enter cache keys and the manifest. They equal those of the Python reference, so the two
    // implementations accept each other's manifest and cache. Change them in both places.
    public const string CompilerVersion = "0.2.0";
    public const string IrVersion = "1.0";
    public const string GrammarVersion = "0.1";

    private static Map Versions() => new()
    {
        ["compiler_version"] = CompilerVersion, ["ir_schema_version"] = IrVersion, ["grammar_version"] = GrammarVersion,
    };

    public static bool SameVersions(Map manifest) => Versions().All(v => manifest.Get(v.Key) as string == (string)v.Value!);

    /// <param name="sources">The project, or the sources of one story or BRD.</param>
    /// <param name="prev">The manifest of the last good build, or an empty mapping.</param>
    /// <param name="fragment">Gives the compiled story for a cache key: from a cache, or by calling the function.</param>
    public static CompilationOutput Run(ProjectSources sources, Map prev, Func<string, Func<Map>, Map> fragment)
    {
        var scope = sources.Scope;
        var tree = sources.Tree;
        var known = new Known { Scope = scope };
        known.Unreadable.AddRange(sources.Unreadable);
        List<Map> diags = [.. sources.Diagnostics];
        var ir = new Map
        {
            ["irVersion"] = IrVersion,
            ["project"] = new Map { ["id"] = "unknown", ["name"] = "unknown", ["sourceRoot"] = tree.Root },
        };
        foreach (string kind in (string[])["terms", "actors", "entities", "rules", "flows", "stories", "openQuestions"]) ir[kind] = new List<object?>();

        var model = sources.Model is null ? null : new Model(sources.Model);
        var entities = model?.IrEntities();
        diags.AddRange(model?.Errors.Select(e => Feedback.Diagnostic("E-MODEL", "model", e.Message, e.Place)) ?? []);
        if (model is null || model.Errors.Count > 0)
        {
            known.Model = false;
            known.Uncompiled.AddRange(sources.Stories.Values.Concat(sources.Extra).Select(Uncompiled));
            if (sources.HasModel) diags.Add(Feedback.Diagnostic(Feedback.NotChecked, "model", "the stories, rules and flows, until model.yaml is corrected", "model.yaml"));
            else if (scope == Scope.Story) diags.AddRange(known.Uncompiled.Select(s => Feedback.Diagnostic("E-NO-MODEL", s.Id,
                "a story cannot be checked without the model: the names, types and bounds it uses are there", s.Place)));
        }
        else CompileModelAndStories(model, entities!, sources, known, ir, diags, fragment);
        foreach (var d in diags.Where(d => d.Str("code") == "E-FREE-TEXT")) known.Reported.Add(d.Str("source_span"));

        if (sources.Brd is { } brd)
        {
            AddBrd(ir, brd, tree);
            if (model is null && scope == Scope.Brd)
            {
                string id = brd.Str("id"), title = ir.Obj("brd").Str("title");
                ir["project"] = new Map { ["id"] = ProjectId().IsMatch(id.ToLowerInvariant()) ? id.ToLowerInvariant() : "unknown", ["name"] = title.Length > 0 ? title : id, ["sourceRoot"] = tree.Root };
            }
        }
        diags.AddRange(Validator.Validate(ir, known));
        if (scope == Scope.Story && !sources.HasBrd)
            foreach (var s in sources.Stories.Values.Where(s => s.Raw.StringsOrEmpty("covers").Any()))
                diags.Add(Feedback.Diagnostic(Feedback.NotChecked, s.Id,
                    $"whether {string.Join(", ", s.Raw.Strings("covers"))} exist, because there is no BRD; its limits and exclusions are not in the text either", $"{s.Place}#covers"));
        var stale = StaleStories(prev, sources);
        diags.AddRange(StaleDiagnostics(stale, sources));
        diags = Feedback.Complete(diags, sources.Raw);

        if (diags.Any(Validator.IsError)) return new(diags, [], null, null);
        return scope == Scope.Brd ? EmitBrd(ir, diags) : Emit(ir, diags, sources, stale);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z][a-z0-9-]*\z")]
    private static partial System.Text.RegularExpressions.Regex ProjectId();

    private static Uncompiled Uncompiled(StorySource s) =>
        new(s.Id, [.. s.Raw.StringsOrEmpty("covers").Order(CodePointComparer.Instance)], s.Place);

    /// <summary>Lower the model and the stories into the IR. A story comes from the cache if nothing it depends on changed.</summary>
    private static void CompileModelAndStories(Model model, List<object?> entities, ProjectSources sources, Known known, Map ir, List<Map> diags,
        Func<string, Func<Map>, Map> fragment)
    {
        var (flows, flowDiags) = StoryCompiler.CompileFlows(model);
        diags.AddRange(flowDiags);
        known.BrokenFlows.UnionWith(flowDiags.Select(d => d.Str("node_id")));
        var fragments = new List<Map>();
        foreach (var (sid, s) in sources.Stories)
        {
            string key = Normalizer.Hash([s.Place, sources.Tree.Units.Str(sid), .. sources.Tree.DependenciesOf(model, s.Raw), CompilerVersion, IrVersion, GrammarVersion])[7..];
            var compiled = fragment(key, () => StoryCompiler.CompileStory(model, s.Place, s.Raw));
            fragments.Add(compiled);
            diags.AddRange(compiled.Maps("diagnostics"));
            known.Broken[sid] = [.. compiled.Strings("broken")];
            known.Kept[sid] = compiled.Obj("kept");
            if (compiled["story"] is null) known.Uncompiled.Add(Uncompiled(s));
        }
        foreach (var s in sources.Extra)
        {
            diags.AddRange(StoryCompiler.CompileStory(model, s.Place, s.Raw).Maps("diagnostics"));
            known.Uncompiled.Add(Uncompiled(s));
        }
        ir["project"] = new Map { ["id"] = model.Project.Need("id"), ["name"] = model.Project.Need("name"), ["sourceRoot"] = sources.Tree.Root };
        ir["terms"] = model.IrTerms();
        ir["actors"] = model.IrActors();
        ir["entities"] = entities;
        ir["rules"] = Model.SortById(fragments.SelectMany(f => f.Maps("rules")));
        ir["flows"] = flows;
        ir["stories"] = Model.SortById(fragments.Select(f => f["story"]).OfType<Map>());
        ir["openQuestions"] = Model.SortById(fragments.SelectMany(f => f.Maps("questions")));
    }

    /// <summary>A BRD without stories: the text of languages.md, section 2.3.</summary>
    private static CompilationOutput EmitBrd(Map ir, List<Map> diags)
    {
        string text = new AspecEmitter(ir).Brd();
        return new(diags, new() { ["brd.aspec"] = text, ["ir.json"] = Json.Indented(ir) + "\n" }, text, null);
    }

    private static CompilationOutput Emit(Map ir, List<Map> diags, ProjectSources sources, Map stale)
    {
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

        string whole = string.Join('\n', files.Values);           // each text ends with a line break, so an empty line separates them
        if (sources.Brd is not null && sources.Scope == Scope.Project) files["trace.md"] = TraceReport(ir);
        files["ir.json"] = Json.Indented(ir) + "\n";
        if (sources.Scope != Scope.Project) return new(diags, files, whole, null);

        var shortIds = new Map();
        foreach (var n in ir.Maps("stories").Concat(ir.Maps("rules")).Concat(ir.Maps("flows"))) shortIds[AspecEmitter.Short(n.Str("id"))] = n["id"];
        var manifest = Versions();
        manifest["source_root"] = sources.Tree.Root;
        manifest["ir_root"] = Normalizer.Hash(Json.Canonical(new Map(ir) { ["project"] = null }));
        manifest["tree"] = sources.Tree.ToManifest();
        manifest["ir_hash"] = irHash;
        manifest["short_ids"] = shortIds;
        manifest["outputs"] = outputs;
        manifest["stale"] = stale;
        files["manifest.json"] = Json.Indented(manifest) + "\n";
        return new(diags, files, whole, manifest);
    }

    // ---- stale stories (compiler-logic.md, section 8.1) ----------------
    /// <summary>A requirement changed but a story that covers it did not: the story needs a human look.</summary>
    private static Map StaleStories(Map prev, ProjectSources sources)
    {
        var stale = new Map();
        var units = sources.Tree.Units;
        var before = prev.MapOrEmpty("tree").MapOrEmpty("units");
        foreach (var (sid, s) in sources.Stories)
        {
            if (!Value.Same(before.Get(sid), units[sid])) continue;   // the story itself was edited: it is fresh
            var changed = s.Raw.StringsOrEmpty("covers").Where(r => before.ContainsKey(r) && units.ContainsKey(r) && !Value.Same(before[r], units[r]));
            var reqs = prev.MapOrEmpty("stale").StringsOrEmpty(sid).Union(changed).Order(CodePointComparer.Instance).ToList<object?>();
            if (reqs.Count > 0) stale[sid] = reqs;
        }
        return stale;
    }

    public static List<Map> StaleDiagnostics(Map stale, ProjectSources sources) =>
    [
        .. stale.Keys.Order(CodePointComparer.Instance).Select(sid => Feedback.Diagnostic("W-STALE-STORY", sid,
            $"{string.Join(", ", stale.Strings(sid))} changed after this story was written; review it, then edit the story or run 'ack'",
            sources.Stories[sid].Place)),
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
    private static void AddBrd(Map ir, Map brd, MerkleTree tree)
    {
        static IEnumerable<Map> ById(Map source, string kind) =>
            source.MapsOrEmpty(kind).OrderBy(x => x.Str("id"), CodePointComparer.Instance);

        ir["brd"] = new Map
        {
            ["id"] = brd.Need("id"),
            ["title"] = brd.ContainsKey("title") ? brd.Str("title") : "",
            ["version"] = brd.ContainsKey("version") ? brd.Str("version") : "",
            ["sections"] = ById(brd, "sections").Select(x =>
            {
                var node = new Map { ["id"] = x["id"] };
                if (x.ContainsKey("title")) node["title"] = x.Str("title");   // the schema reports what is missing
                node["hash"] = tree.Units[x.Str("id")];
                return node;
            }).ToList<object?>(),
            ["outOfScope"] = brd.StringsOrEmpty("out_of_scope").ToList<object?>(),
        };
        ir["requirements"] = ById(brd, "requirements").Select(r =>
        {
            var node = new Map { ["id"] = r["id"] };
            if (r.ContainsKey("type")) node["type"] = r["type"];
            node["text"] = r.ContainsKey("text") ? PyText.Strip(r.Str("text")) : "";
            node["status"] = r.ContainsKey("status") ? r["status"] : "active";
            node["provenance"] = Model.Provenance($"brd.yaml#requirements/{r.Str("id")}");
            foreach (string k in (string[])["section", "priority", "measure"])
                if (r.ContainsKey(k)) node[k] = r[k];
            return node;
        }).ToList<object?>();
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
