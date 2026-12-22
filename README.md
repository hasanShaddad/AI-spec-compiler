# AI Spec Compiler: from BRD and user stories to checked specs for AI coding agents

[![Licence: Apache 2.0](https://img.shields.io/badge/licence-Apache%202.0-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](dotnet/README.md)
[![Python](https://img.shields.io/badge/Python-reference-3776AB.svg)](compiler/README.md)
[![Languages: English and Arabic](https://img.shields.io/badge/source-English%20%7C%20%D8%A7%D9%84%D8%B9%D8%B1%D8%A8%D9%8A%D8%A9-success.svg)](spec/languages.md)

AI Spec Compiler is an open-source, deterministic compiler for **spec-driven development**. It turns a **business requirements document (BRD)** and **user stories** into a compact specification that **AI coding agents** can build from.

Before it emits anything, it checks the requirements. Conflicting rules, uncovered cases, dead-end workflows, missing permissions and wrong acceptance criteria are build errors. When the solver finds the problem, you get a concrete counter-example. No language model runs inside the compiler: the same input always gives the same output.

You write requirements in plain, controlled **English, Arabic or a mix of both**.

> **Status: early (0.2.2).** The compiler works and is tested. Whether agents make fewer mistakes with its output than with ordinary markdown has not been measured yet. See [Status and limits](#status-and-limits).

## Contents

- [Why compile requirements](#why-compile-requirements)
- [See it work](#see-it-work)
- [Quick start](#quick-start)
- [How it works](#how-it-works)
- [What it checks](#what-it-checks)
- [Requirements in Arabic](#requirements-in-arabic)
- [Use it with AI coding agents](#use-it-with-ai-coding-agents)
- [Documentation](#documentation)
- [Status and limits](#status-and-limits)
- [FAQ](#faq)

## Why compile requirements

A coding agent fills every gap in a requirement with a guess. Two rules that disagree, a case nobody described, a state with no way out: the agent picks something plausible, and the mistake surfaces in review or in production.

| Problem in the requirements | What the compiler does |
| --- | --- |
| Two rules give different results for the same input | Stops the build and shows an input where they disagree |
| A case no rule covers | Stops the build and shows the uncovered case |
| A sentence with no exact meaning | Rejects the sentence; it never guesses |
| An acceptance example that contradicts the rules | Stops the build and shows expected against actual |
| A requirement no story implements | Stops the build and names the requirement |
| A requirement edited after its story was written | Warns on every build until a person reviews the story |
| Long prose repeated in every prompt | Emits one shared prefix, plus one short file per story |

## See it work

**You write** a story in controlled language (shortened from [`examples/leave-request`](examples/leave-request)):

```yaml
id: STORY-014
title: Submit leave request
actor: Employee
goal: Request leave without contacting HR
uses: [LeaveRequest, LeaveBalance]
requires:
  - The actor is Employee.
  - status is Draft.
rules:
  RULE-031:
    - When the Employee submits a LeaveRequest, if requested_days is at most balance, then the system shall set status to Pending and notify Manager.
    - When the Employee submits a LeaveRequest, if requested_days is greater than balance, then the system shall set status to Rejected and set reason to INSUFFICIENT_BALANCE.
ensures:
  - status is one of Pending, Rejected.
acceptance:
  - Given balance is 5 and requested_days is 3, When the Employee submits a LeaveRequest, Then status is Pending and Manager is notified.
```

**The agent reads** the compiled rule and story:

```
rule R31 on LeaveRequest when submit[Employee]
  requested_days <= LeaveBalance.balance -> status=Pending; notify Manager
  requested_days > LeaveBalance.balance -> status=Rejected; reason=INSUFFICIENT_BALANCE

story S14 "Submit leave request" as Employee
  uses LeaveRequest, LeaveBalance, R31
  requires actor=Employee; status=Draft
  ensures status in (Pending,Rejected)
  accept AC1: LeaveBalance.balance=5, requested_days=3; submit => status=Pending; notified Manager
```

**Make a mistake**, for example change the second rule to "if requested_days is greater than 30", and the build fails:

```
E-RULE-OVERLAP RULE-031: rows 1 and 2 both apply but give different results  [stories/STORY-014.yaml#rules/RULE-031]
    example: {"LeaveBalance.balance": 31, "LeaveRequest.requested_days": 31, "LeaveRequest.status": "Draft"}
E-RULE-GAP RULE-031: no row covers this case  [stories/STORY-014.yaml#rules/RULE-031]
    example: {"LeaveBalance.balance": 0, "LeaveRequest.requested_days": 1, "LeaveRequest.status": "Draft"}
W-NOT-CHECKED AC-014-2: the expected result, because RULE-031 gives no single answer for these values  [stories/STORY-014.yaml#acceptance[1]]
failed: 2 error(s); nothing emitted
1 warning(s)
```

One run reports every problem in the project. The same findings go to `out/feedback.md`, for a person or an AI agent: each with its place, the sentence as written, what to do, and whether an agent may correct it or a person must decide.

## Quick start

There are two implementations with the same commands, outputs and hashes. Pick one.

```bash
git clone https://github.com/hasanShaddad/AI-spec-compiler.git
cd AI-spec-compiler
```

**Python** (the reference implementation):

```bash
cd compiler
pip install -r requirements.txt
python -m speccompiler build ../examples/leave-request
```

**.NET 10** (one self-contained Windows executable; building it needs the .NET 10 SDK):

```powershell
cd dotnet
dotnet publish src/SpecCompiler.Cli -c Release -r win-x64 -o dist
dist/speccompiler.exe build ../examples/leave-request
```

The result is in `examples/leave-request/out/`:

| File | Content |
| --- | --- |
| `prefix.aspec` | Entities, actors, flows, limits and scope, shared by all stories |
| `stories/STORY-*.aspec` | One compact specification per story |
| `trace.md` | Requirement to story to rule to acceptance item (projects with a `brd.yaml`) |
| `ir.json` | The typed intermediate representation |
| `manifest.json` | Hashes of every source and output |
| `diagnostics.json`, `feedback.md` | Errors and warnings, for programs and for people and agents |

**As a .NET library**, from [NuGet](https://www.nuget.org/packages/AISpecCompiler), inside your own application, text in and text out:

```
dotnet add package AISpecCompiler
```

```csharp
SpecResult result = Compiler.CompileStory(storyYaml, modelYaml, brdYaml);   // one story; or CompileBrd, or Compile for a project
string answer = result.Success ? result.Text! : result.Feedback!;           // the specification, or every problem
```

[Library guide](dotnet/src/SpecCompiler/PACKAGE.md): files, text, Azure DevOps stories, errors, API and limits. To let a coding agent add the library to your project, give it the [integration prompt](docs/integration-prompt.md).

Next: [write your first project](docs/getting-started.md).

## How it works

```mermaid
flowchart TD
    S["BRD and user stories, English or Arabic"] --> P["Parse into a typed IR"]
    P --> C["Check with the Z3 solver"]
    C -->|clean| A[".aspec files for the AI agent"]
    C -->|errors| D["Diagnostics for the author"]
```

- **Controlled language.** Rules follow the EARS pattern (Easy Approach to Requirements Syntax). Acceptance criteria follow Given/When/Then. Ordinary code parses both.
- **Typed intermediate representation.** Rules become decision tables, workflows become state machines, and stories carry `requires` and `ensures` contracts.
- **Static analysis with an SMT solver.** [Z3](https://github.com/Z3Prover/z3) looks for inputs that break the rules, instead of sampling a few examples.
- **Incremental builds.** A Merkle tree finds what changed, and a content-addressed cache avoids compiling it twice.
- **Stable prompt prefix.** Editing a story never changes `prefix.aspec`, so an agent can reuse the cached part of its prompt.

More in [Architecture](docs/architecture.md).

## What it checks

| Area | Examples |
| --- | --- |
| Business rules | Overlapping rows, uncovered cases, conflicts between stories, values pushed outside their bounds |
| Workflows | Unreachable states, dead ends, a rule that sets a state the workflow does not allow |
| Permissions | An actor who triggers an action without permission, an action nobody may perform |
| Contracts and acceptance | An `ensures` that does not hold, an acceptance example that contradicts the rules |
| BRD coverage | Uncovered requirements, non-functional requirements with no measure, stale stories |
| Language and types | Free text, unknown names, misspelled keys, ambiguous attributes, wrong types and values |

Every code, its meaning and its fix: [Diagnostics reference](docs/diagnostics.md).

## Requirements in Arabic

Arabic is a source language here, not a translation layer. English and Arabic sentences reduce to the same tokens and go through the same grammar, so this sentence compiles to the same decision row as its English twin above:

```yaml
- عندما يقوم الموظف بتقديم طلب إجازة، إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد، يجب على النظام تعيين الحالة إلى قيد الانتظار وإشعار المدير.
```

See [`examples/leave-request-ar`](examples/leave-request-ar) for the story above in Arabic, and [`examples/leave-management-brd`](examples/leave-management-brd) for a complete Arabic BRD with 13 requirements and 4 stories.

## Use it with AI coding agents

The output is plain text, so any agent that reads files can use it. Two agent skills ship in [`skills/`](skills):

- **`spec-author`** helps an agent turn a free-text BRD or work items into `brd.yaml`, `model.yaml` and story files, then compile and correct them. It proposes; a person approves; the compiler judges. Problems that need a business decision go to a person.
- **`spec-consumer`** teaches an agent to read `.aspec` files and to implement, test and review against them.

Claude Code finds both in `.claude/skills/` when you open this repository. For another project, copy the skill folders there.

## Documentation

| Document | For |
| --- | --- |
| [Getting started](docs/getting-started.md) | Writing and compiling a first project, step by step |
| [Library guide](dotnet/src/SpecCompiler/PACKAGE.md) | Using the NuGet package in a .NET application |
| [Integration prompt](docs/integration-prompt.md) | A coding agent that adds the package to your project |
| [Language specification](spec/languages.md) | Every sentence pattern in English and Arabic, and the `.aspec` format |
| [Diagnostics reference](docs/diagnostics.md) | What each error means and how to fix it |
| [Architecture](docs/architecture.md) | Stages, source files, hashing and caching |
| [Compiler logic](spec/compiler-logic.md) | The algorithms, independent of any programming language |
| [Fixes](spec/fixes.json) | For each code, what to do and who may do it, as JSON |
| [IR schema](spec/ir.schema.json) | The intermediate representation as JSON Schema |
| [.NET port](dotnet/README.md) and [Python reference](compiler/README.md) | Building, testing and differences |
| [White paper](docs/whitepaper.md) | The reasoning, related work and evaluation plan |
| [Contributing](CONTRIBUTING.md) | Rules for a change |

## Status and limits

**Works today:** parsing in English, Arabic and mixed sentences; every check in the diagnostics reference; `.aspec` output; traceability; incremental builds; a Python and a .NET implementation that produce the same files; a .NET library for use inside an application, also for one story or one BRD at a time.

**Not there yet:**

- A measured comparison of agents working from `.aspec` and from ordinary markdown. The benefit is a claim until then.
- Generated development plans and test cases. Both are specified, not built.
- Rules about time, totals over many records, and arithmetic beyond add and subtract.
- Arabic word forms beyond the aliases you declare. Diagnostics are in English only.
- The .NET executable and library are built and tested on Windows x64 only.

**What a clean build does not mean:** the compiler shows that a specification is consistent with itself. It cannot tell whether the requirements are what the business wants. A person still reviews them.

## FAQ

**Does it call an LLM?** No. Parsing, checking and output are ordinary code. A language model is useful before the compiler, to propose rewrites of free text, through the `spec-author` skill.

**How is it different from GitHub Spec Kit or Kiro?** Those tools keep the specification as markdown. Here the stored form is a typed representation, conforming text is parsed by code, and the agent gets a separate compact output. Kiro also checks requirements with an SMT solver, so that idea is not new here. The [white paper](docs/whitepaper.md#position-against-existing-tools) compares them.

**Does it generate code?** No. It produces the specification an agent or a developer works from.

**Can I write free text?** The `goal`, `title` and requirement `text` fields are free. Rules, contracts and acceptance criteria must follow the sentence patterns; anything else is rejected with `E-FREE-TEXT`.

**Is it formal verification?** Only of the specification. It proves properties of the rules you wrote, not of the code an agent writes from them.

## Licence

The software is licensed under [Apache 2.0](LICENSE). The [white paper](docs/whitepaper.md) is licensed under [CC BY 4.0](docs/whitepaper-LICENSE). To cite the project, see [CITATION.cff](CITATION.cff).
