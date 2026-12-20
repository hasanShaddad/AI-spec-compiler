# AISpecCompiler

Compile a BRD and user stories into a compact, checked specification for AI coding agents, inside your .NET application. Text in, text out: nothing is read from or written to disk. No language model is called.

```csharp
using SpecCompiler;

var sources = new SpecSources
{
    Model = modelYaml,                                  // text of model.yaml
    Brd = brdYaml,                                      // text of brd.yaml, optional
    Stories = new Dictionary<string, string>            // file name -> text
    {
        ["STORY-014.yaml"] = storyYaml,
    },
};

SpecResult result = Compiler.Compile(sources, previousManifest);

if (!result.Success)
{
    foreach (var d in result.Diagnostics)
        Console.WriteLine($"{d} {d.CounterExample}");   // E-RULE-GAP RULE-031: no row covers this case {...}
    return;
}

foreach (var (path, text) in result.Files)              // prefix.aspec, stories/STORY-014.aspec, trace.md, ...
    Save(path, text);
```

| Member | Use |
| --- | --- |
| `SpecSources.FromFolder(path)` | Read the sources from a project folder instead |
| `result.Files` | Relative path to text: `prefix.aspec`, `stories/*.aspec`, `trace.md` (with a BRD), `ir.json`, `manifest.json` |
| `result.Diagnostics` | Errors and warnings with code, node, message, place and counter-example |
| `result.Manifest` | Store it and pass it as `previousManifest` next time. A story whose requirement changed then gets the warning `W-STALE-STORY` |
| `Compiler.Acknowledge(manifest, "STORY-014")` | A person reviewed a stale story and it still holds. Returns the new manifest |

Bad input is a diagnostic, not an exception: invalid YAML gives `E-SOURCE`. `Compile` is safe to call from several threads.

## Requirements

- .NET 10.
- Windows x64, with the Microsoft Visual C++ Redistributable 2015-2022 (x64). The Z3 package also carries a library for macOS x64, which is not tested here, and none for Linux.

## More

Source language, diagnostics and examples: https://github.com/hasanShaddad/AI-spec-compiler
