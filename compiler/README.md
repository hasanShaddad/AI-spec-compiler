# Reference compiler

A working reference implementation of the design in the [white paper](../docs/whitepaper.md). It is written in Python so the logic can be run and tested; the algorithms are specified language-neutrally in [`spec/compiler-logic.md`](../spec/compiler-logic.md) and can be ported.

## What it does

- Parses human stories written in the controlled language, in English, Arabic or a mix, with no language model.
- Builds the typed IR and validates it against [`spec/ir.schema.json`](../spec/ir.schema.json).
- Checks rules for overlaps and gaps and stories for broken contracts with the Z3 solver, and reports concrete counter-examples.
- Checks flows, permissions and acceptance criteria.
- Reads a full BRD (`brd.yaml`): checks that every requirement is covered, that NFRs are measurable, and flags stories whose requirement changed. Writes a traceability report.
- Emits the compact agent specification (`.aspec`): one shared prefix and one file per story.
- Rebuilds incrementally: Merkle tree over the sources, content-addressed cache, and early cutoff when the IR did not change.

## Run it

```bash
cd compiler
pip install -r requirements.txt
python -m speccompiler build ../examples/leave-request
python -m speccompiler build ../examples/leave-request-ar
python -m speccompiler build ../examples/leave-management-brd   # a complete BRD in Arabic
python -m pytest -q
```

Outputs go to `<project>/out/`: `prefix.aspec`, `stories/*.aspec`, `trace.md`, `ir.json`, `manifest.json`, `diagnostics.json`, and `feedback.md` when there is something to correct. One run reports every problem it can find.

## Project layout

```
<project>/
  brd.yaml              sections, requirements, NFRs, scope (optional)
  model.yaml            actors, entities, flows, constants, terms, Arabic aliases
  stories/STORY-*.yaml  one human story per file
```

`leave-request` and `leave-request-ar` hold the same story in English and in Arabic and compile to the same IR. `leave-management-brd` is a complete Arabic BRD with thirteen requirements and four stories.

## Not implemented yet

- Model-assisted rewrite proposals for free text. Free text is detected and blocks the build.
- Plan and test-case emitters.
- Arabic morphology beyond declared aliases; diagnostics are in English.
- Attribute-level Merkle leaves for the shared model (it is hashed per unit).
