# Spec compiler for .NET

A C# port of the Python reference in [`compiler/`](../compiler/README.md). Same `build` and `ack` commands, same output files, same hashes. It also compiles one story or one BRD on its own. It ships as one Windows executable and as a library package.

## Use

```powershell
speccompiler.exe build <project> [-o OUT] [--force]
speccompiler.exe ack <project> <STORY-id> [-o OUT]
speccompiler.exe story <story.yaml> --model <model.yaml> [--brd <brd.yaml>] [-o OUT]
speccompiler.exe brd <brd.yaml> [--model <model.yaml>] [-o OUT]
```

`story` and `brd` write `NAME.aspec`, or `NAME.feedback.md` and `NAME.feedback.json` with the problems. NAME is the name of the source file, and the default folder is `out` beside it.

Exit codes: 0 success, 1 failed build or missing file, 2 wrong usage.

The executable contains .NET and the Z3 solver. Z3 itself needs the Microsoft Visual C++ Redistributable 2015-2022 (x64), which most Windows machines already have. Without it the compiler stops and says so.

## Use as a library

`AISpecCompiler` compiles inside your application, text to text or file to file. It is on [nuget.org](https://www.nuget.org/packages/AISpecCompiler):

```powershell
dotnet add package AISpecCompiler
```

To use a local build instead, pack it and add the folder as a source:

```powershell
dotnet pack src/SpecCompiler -c Release -o dist
dotnet nuget add source <full path of dist> --name ai-spec-compiler
```

The API, samples and troubleshooting are in [`PACKAGE.md`](src/SpecCompiler/PACKAGE.md). The application must target .NET 10 and run on Windows x64, with the same Visual C++ Redistributable.

## Build and test

Needs the .NET 10 SDK (`global.json` pins it).

```powershell
dotnet test
dotnet publish src/SpecCompiler.Cli -c Release -r win-x64 -o dist
python tests/parity/parity.py dist/speccompiler.exe 300
```

`parity.py` sends every example, a list of edited examples and N random edits through both compilers, then compares exit code, console text, diagnostics and every file. It needs the packages of `compiler/requirements.txt`.

## Layout

| File | Role | Python counterpart |
| --- | --- | --- |
| `Normalizer.cs`, `Json.cs`, `PyText.cs`, `Values.cs` | Normalization, hashing, canonical JSON, number and text forms | `normalize.py`, `json` |
| `YamlLoader.cs` | YAML 1.1 typing over the events of YamlDotNet; repeated keys and exhausting input refused | `source.py`, PyYAML |
| `Shape.cs` | Required keys, known keys and kinds of each source file | `source.py` |
| `Lexicon.cs` | Phrase tables and tokens | `lexicon.py` |
| `Model.cs` | Shared model and aliases | `model.py` |
| `SentenceParser.cs`, `StoryCompiler.cs` | Grammar; lowering to IR | `parser.py` |
| `AspecEmitter.cs` | `.aspec` text | `emit_aspec.py` |
| `Feedback.cs` | Diagnostics with the source sentence and the fix; `feedback.md` | `feedback.py` |
| `MerkleTree.cs`, `Compilation.cs` | Tree, manifest, outputs and trace report, in memory | `build.py` |
| `Builder.cs` | Project folder, cache and output files | `build.py` |
| `Compiler.cs` | Public API of the package | none |
| `../SpecCompiler.Cli/Program.cs` | Command line | `__main__.py` |
| `SchemaValidator.cs`, `IrIndex.cs`, `SmtEncoder.cs`, `AcceptanceRun.cs`, `Validator.cs` | Validation passes | `validate.py` |

`tests/SpecCompiler.Tests/ReferenceTests.cs` holds one test for each Python test. `PortTests.cs` covers what is specific to the port, `LibraryTests.cs` the public API for projects, and `SingleTests.cs` one story, one BRD and the functions that take files. `Fixtures/*.manifest.json` were written by the Python compiler; regenerate them only when the specified behaviour changes.

The compiler, IR and grammar versions equal those of Python, so each compiler accepts the manifest and cache of the other. Change them in both places.

## Differences from the Python reference

1. A solver timeout in the cross-rule and bounds checks gives `W-UNKNOWN`. The reference says nothing there.
2. Files are always written with LF. The reference writes CRLF on Windows. Hashes are equal, because they are taken over the text.
3. The message for invalid YAML is worded by the YAML library, so it differs. The code and the file are the same.
4. Tabs inside plain YAML text are accepted as spaces. The reference rejects them.
5. The commands `story` and `brd`, and the library, exist only here.

Values inside counter-examples may differ: the solver may return any case that fits.

## Licences

Checked on 20 December 2026 in the package metadata, YamlDotNet again on 22 December 2026.

| Package | Version | Licence | Shipped |
| --- | --- | --- | --- |
| YamlDotNet | 18.1.2 | MIT | yes |
| Microsoft.Z3 | 4.12.2 | MIT | yes |
| Microsoft.NET.Test.Sdk, Microsoft.TestPlatform.*, Microsoft.CodeCoverage | 18.13.0 | MIT | tests only |
| xunit and its packages | 2.9.3 | Apache 2.0 | tests only |
| xunit.analyzers | 1.18.0 | Apache 2.0 | tests only |
| xunit.abstractions | 2.0.3 | Apache 2.0 (by link to the xunit licence file) | tests only |
| xunit.runner.visualstudio | 4.0.2 | Apache 2.0 | tests only |

Rejected: **JsonSchema.Net** 9.7.3. Its package carries its own licence file (`OSMFEULA.txt`), not MIT or Apache 2.0. `SchemaValidator.cs` implements the keywords that `spec/ir.schema.json` uses and refuses any other keyword.
