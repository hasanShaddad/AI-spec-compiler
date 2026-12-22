# Architecture

The compiler is a one-way pipeline. People edit the sources; everything after them is a build output that nobody edits by hand.

```mermaid
flowchart TD
    subgraph Sources
        B[brd.yaml]
        M[model.yaml]
        S[stories/STORY-*.yaml]
    end
    Sources --> N[Normalize and hash]
    N -->|root unchanged| U[Up to date]
    N -->|root changed| C{In cache?}
    C -->|yes| IR[Typed IR]
    C -->|no| P[Tokenize and parse] --> IR
    IR --> V[Validate]
    V -->|errors| D[diagnostics.json, feedback.md, exit code 1]
    V -->|clean| E[Emit changed files]
    E --> O[prefix.aspec, stories, trace.md, manifest.json]
```

## Stages

| Stage | What happens | Python | .NET |
| --- | --- | --- | --- |
| Normalize | Unicode NFC; Arabic diacritics, letter shapes and digits unified; spaces collapsed | `normalize.py` | `Normalizer.cs` |
| Tokenize | English and Arabic phrases become one set of tokens; Arabic aliases become identifiers | `lexicon.py`, `model.py` | `Lexicon.cs`, `Model.cs` |
| Parse | One grammar for all languages; sentences become decision tables, predicates and acceptance cases | `parser.py` | `SentenceParser.cs`, `StoryCompiler.cs` |
| Validate | Schema, references, types, coverage, rules, flows, permissions, contracts, acceptance | `validate.py` | `Validator.cs` and the files beside it |
| Emit | Templates over the IR | `emit_aspec.py` | `AspecEmitter.cs` |
| Build | Merkle tree, cache, manifest, trace report | `build.py` | `MerkleTree.cs`, `Compilation.cs`, `Builder.cs` |

The algorithms are in [`spec/compiler-logic.md`](../spec/compiler-logic.md). That file, [`spec/languages.md`](../spec/languages.md), [`spec/ir.schema.json`](../spec/ir.schema.json) and [`spec/fixes.json`](../spec/fixes.json) are the contract; the two implementations follow it.

## Intermediate representation

`ir.json` is the only thing the checks and the emitter read.

| Business idea | In the IR |
| --- | --- |
| Business rule | Decision table: one row per sentence, conditions to effects |
| Workflow | State machine: states, events, actors, guards |
| User story | References plus `requires` and `ensures` contracts |
| Acceptance criterion | Given values, an event, an expected result |
| Requirement | Type, status, measure, and the stories that cover it |

Each node has a permanent ID and records the source sentence it came from.

## All problems in one run

An error in one part does not hide a problem in another. Each stage hands on what is still sound: a story that cannot be parsed is left out, a rule with a wrong name is not sent to the solver, and the rest is checked. Each part that was left out is named with `W-NOT-CHECKED`. `feedback.py` and `Feedback.cs` then add the sentence as written, what to do, and who may do it (from [`spec/fixes.json`](../spec/fixes.json)), and write one record for programs and one text for people and agents.

## How the solver is used

Each question becomes a formula, and Z3 looks for a case that satisfies it:

| Question | The solver looks for |
| --- | --- |
| Do two rows conflict? | An input where both apply and their effects differ |
| Is the table complete? | An input in the declared domain where no row applies |
| Does `ensures` hold? | An input where a row runs and the promise is false |

A case that exists is printed as the counter-example. When Z3 runs out of time, the result is the warning `W-UNKNOWN`. (The Python version does not report this yet for conflicts between rules and for bounds.)

## Incremental builds

1. Every source unit is normalized and hashed with SHA-256 into a Merkle tree. An edit to spacing or diacritics changes no hash.
2. If the root hash equals the one in the last manifest, the build stops: `up to date: source root hash unchanged`.
3. Otherwise the changed stories are compiled, or read from the cache in `.speccache/`.
4. A `.aspec` file is written only when its text changed. The reports are written on every build that gets this far.

A failed build writes no manifest, so the next build still compares with the last good one. `--force` ignores the cache and the manifest. Use it after you upgrade the compiler if you want unchanged projects checked again.

## Why the output has two parts

`prefix.aspec` holds what every story shares. Its hash covers its own text only, and each story names the prefix it needs by that hash. Editing a story leaves the prefix as it was, so a model provider that caches prompt prefixes can reuse it.

## Two implementations

Python is the reference. The .NET port gives the same files and hashes, and `dotnet/tests/parity/parity.py` checks this by sending the examples, edited examples and random edits through both. The .NET port also compiles one story or one BRD on its own, as text or as files. Known differences are in [`dotnet/README.md`](../dotnet/README.md#differences-from-the-python-reference).
