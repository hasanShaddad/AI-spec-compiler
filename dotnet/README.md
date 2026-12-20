# Spec compiler for .NET

A C# port of the Python reference in [`compiler/`](../compiler/README.md). Same commands, same output files, same hashes. It ships as one Windows executable and as a library package.

## Use

```powershell
speccompiler.exe build <project> [-o OUT] [--force]
speccompiler.exe ack <project> <STORY-id> [-o OUT]
```

Exit codes: 0 success, 1 failed build or unreadable source, 2 wrong usage.

The executable contains .NET and the Z3 solver. Z3 itself needs the Microsoft Visual C++ Redistributable 2015-2022 (x64), which most Windows machines already have. Without it the compiler stops and says so.

## Use as a library

`AISpecCompiler` compiles in memory, inside your application. It is on [nuget.org](https://www.nuget.org/packages/AISpecCompiler):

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
| `YamlLoader.cs` | YAML 1.1 typing over the events of YamlDotNet; repeated keys refused | `source.py`, PyYAML |
| `Lexicon.cs` | Phrase tables and tokens | `lexicon.py` |
| `Model.cs` | Shared model and aliases | `model.py` |
| `SentenceParser.cs`, `StoryCompiler.cs` | Grammar; lowering to IR | `parser.py` |
| `AspecEmitter.cs` | `.aspec` text | `emit_aspec.py` |
| `MerkleTree.cs`, `Compilation.cs` | Tree, manifest, outputs and trace report, in memory | `build.py` |
| `Builder.cs` | Project folder, cache and output files | `build.py` |
| `Compiler.cs` | Public API of the package | none |
| `../SpecCompiler.Cli/Program.cs` | Command line | `__main__.py` |
| `SchemaValidator.cs`, `IrIndex.cs`, `SmtEncoder.cs`, `AcceptanceRun.cs`, `Validator.cs` | Validation passes | `validate.py` |

`tests/SpecCompiler.Tests/ReferenceTests.cs` holds one test for each Python test. `PortTests.cs` covers what is specific to the port, and `LibraryTests.cs` the public API. `Fixtures/*.manifest.json` were written by the Python compiler; regenerate them only when the specified behaviour changes.

The compiler, IR and grammar versions equal those of Python, so each compiler accepts the manifest and cache of the other. Change them in both places.

## Differences from the Python reference

1. A solver timeout in the cross-rule and bounds checks gives `W-UNKNOWN`. The reference says nothing there.
2. Files are always written with LF. The reference writes CRLF on Windows. Hashes are equal, because they are taken over the text.
3. A missing key, and YAML that misleads, such as a key named `on` or a bare date, stop with a message that names the place. The reference stops with a traceback. Invalid YAML gives a message in both, worded by the YAML library.
4. Tabs inside plain YAML text are accepted as spaces. The reference rejects them.
5. YAML nested more than 100 levels deep is an error, because a stack overflow would end the host application.

Values inside counter-examples may differ: the solver may return any case that fits.

## Licences

Checked on 20 December 2026 in the package metadata.

| Package | Version | Licence | Shipped |
| --- | --- | --- | --- |
| YamlDotNet | 18.1.1 | MIT | yes |
| Microsoft.Z3 | 4.12.2 | MIT | yes |
| Microsoft.NET.Test.Sdk, Microsoft.TestPlatform.*, Microsoft.CodeCoverage | 18.13.0 | MIT | tests only |
| xunit and its packages | 2.9.3 | Apache 2.0 | tests only |
| xunit.analyzers | 1.18.0 | Apache 2.0 | tests only |
| xunit.abstractions | 2.0.3 | Apache 2.0 (by link to the xunit licence file) | tests only |
| xunit.runner.visualstudio | 4.0.2 | Apache 2.0 | tests only |

Rejected: **JsonSchema.Net** 9.7.3. Its package carries its own licence file (`OSMFEULA.txt`), not MIT or Apache 2.0. `SchemaValidator.cs` implements the keywords that `spec/ir.schema.json` uses and refuses any other keyword.
