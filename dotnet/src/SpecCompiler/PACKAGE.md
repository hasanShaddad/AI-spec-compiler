# AISpecCompiler

**Turn a BRD and user stories into a compact, checked specification for AI coding agents, inside your .NET application.**

An AI coding agent fills every gap in a requirement with a guess. AISpecCompiler finds the gaps first. It reads requirements written in controlled English, Arabic or a mix of both, checks them with the Z3 SMT solver, and returns short `.aspec` files that an agent can build from.

- **Text in, text out.** You pass strings and get strings. Nothing is read from or written to disk.
- **Deterministic.** The same input always gives the same output. No language model is called, so there is no API key and no cost per call.
- **Real checks.** Conflicting rules, uncovered cases, dead-end workflows, missing permissions, broken contracts and uncovered requirements are errors, with a concrete counter-example when the solver finds one.
- **English and Arabic.** Both go through the same grammar and give the same rules.
- **Traceable.** A report links every requirement to its stories, rules and acceptance criteria.

> Early version (0.1). The compiler is tested. Whether agents make fewer mistakes with its output than with ordinary markdown has not been measured yet.

## Install

```
dotnet add package AISpecCompiler
```

| Requirement | Detail |
| --- | --- |
| .NET | 10 or later |
| Platform | Windows x64 |
| Runtime library | [Microsoft Visual C++ Redistributable 2015-2022 (x64)](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist), needed by Z3 |

The package does not run on Linux or in Linux containers, because the Z3 package it uses has no Linux library. That package has one for macOS x64, which is not tested here.

## Quick start

A complete console program. The requirement says what happens below 100 and above 100. Nobody said what happens at exactly 100.

```csharp
using SpecCompiler;

const string model = """
    project: {id: expenses, name: Expense claims}
    actors:
      - {id: ACT-001, name: Employee, can: [Claim.submit]}
      - {id: ACT-002, name: Manager, can: [Claim.approve, Claim.reject]}
    entities:
      - id: ENT-001
        name: Claim
        attributes:
          - {name: amount, type: decimal, required: true, min: 0}
          - {name: status, type: enum, required: true, values: [Draft, Pending, Approved, Rejected]}
    flows:
      - id: FLOW-001
        entity: Claim
        state: status
        states: [Draft, Pending, Approved, Rejected]
        initial: Draft
        terminal: [Approved, Rejected]
        events: {submit: {}, approve: {}, reject: {}}
        transitions:
          - {from: Draft, to: Approved, event: submit, actor: Employee}
          - {from: Draft, to: Pending, event: submit, actor: Employee}
          - {from: Pending, to: Approved, event: approve, actor: Manager}
          - {from: Pending, to: Rejected, event: reject, actor: Manager}
    """;

const string story = """
    id: STORY-001
    title: Submit an expense claim
    actor: Employee
    goal: Get small expenses paid without waiting for a manager
    uses: [Claim]
    requires:
      - The actor is Employee.
      - status is Draft.
    rules:
      RULE-001:
        - When the Employee submits a Claim, if amount is less than 100, then the system shall set status to Approved.
        - When the Employee submits a Claim, if amount is greater than 100, then the system shall set status to Pending and notify Manager.
    ensures:
      - status is one of Approved, Pending.
    acceptance:
      - Given amount is 40, When the Employee submits a Claim, Then status is Approved.
      - Given amount is 250, When the Employee submits a Claim, Then status is Pending and Manager is notified.
    """;

Print(Compile(story));
Print(Compile(story.Replace("is less than 100", "is at most 100")));   // the business owner decided

static SpecResult Compile(string story) => Compiler.Compile(new SpecSources
{
    Model = model,
    Stories = new Dictionary<string, string> { ["STORY-001.yaml"] = story },
});

static void Print(SpecResult result)
{
    foreach (var d in result.Diagnostics) Console.WriteLine($"{d}\n  example: {d.CounterExample}");
    if (result.Success) Console.WriteLine(result.Files["stories/STORY-001.aspec"]);
}
```

The first call finds the missing case:

```
E-RULE-GAP RULE-001: no row covers this case
  example: {"Claim.amount": 100.0, "Claim.status": "Draft"}
```

The second call returns the specification:

```
aspec 1.0 story 7595a06bb4f5e418 needs 111ef53a02820c52

rule R1 on Claim when submit[Employee]
  amount <= 100 -> status=Approved
  amount > 100 -> status=Pending; notify Manager

story S1 "Submit an expense claim" as Employee
  uses Claim, R1
  requires actor=Employee; status=Draft
  ensures status in (Approved,Pending)
  accept AC1: amount=40; submit => status=Approved
  accept AC2: amount=250; submit => status=Pending; notified Manager
```

## Use it in ASP.NET Core

Receive the sources, compile, and return the files or the errors:

```csharp
using SpecCompiler;

var app = WebApplication.CreateBuilder(args).Build();

app.MapPost("/compile", (CompileRequest request) =>
{
    var sources = new SpecSources { Model = request.Model, Brd = request.Brd, Stories = request.Stories };
    SpecResult result = Compiler.Compile(sources, request.PreviousManifest);

    return result.Success
        ? Results.Ok(new { result.Files, result.Diagnostics })
        : Results.UnprocessableEntity(new { result.Diagnostics });
});

app.Run();

record CompileRequest(string Model, string? Brd, Dictionary<string, string> Stories, string? PreviousManifest);
```

`Compile` is synchronous and uses the CPU. It is safe to call from several threads at once, so no lock or singleton is needed.

`PreviousManifest` is for trusted callers. A text that is not a manifest throws `ArgumentException`; in most applications it is better to load the manifest from your own storage than to accept it from the client.

## Read from and write to folders

```csharp
SpecSources sources = SpecSources.FromFolder(projectFolder);   // model.yaml, stories/*.yaml and brd.yaml if it exists
SpecResult result = Compiler.Compile(sources);

foreach (var (path, text) in result.Files)
{
    string target = Path.Combine(outputFolder, path);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllText(target, text);
}
```

The files are the same, byte for byte, as those of the `speccompiler` command line.

## What you get

| Key in `result.Files` | Content | For |
| --- | --- | --- |
| `prefix.aspec` | Entities, actors, flows, limits and scope that all stories share | The agent, first |
| `stories/STORY-*.aspec` | Rules, contracts and acceptance criteria of one story | The agent, one at a time |
| `trace.md` | Requirement to story to rule to acceptance criterion, as a Markdown table. Only with a BRD | People |
| `ir.json` | The typed intermediate representation | Your own tools |
| `manifest.json` | Hashes of every source and output | The next compilation |

`result.Files` is empty when there is an error. A specification with errors is never returned.

**Give it to an agent** in this order: `prefix.aspec`, then the one story it works on. Editing a story does not change the prefix, so a provider that caches prompt prefixes can reuse it. The [`spec-consumer` skill](https://github.com/hasanShaddad/AI-spec-compiler/tree/main/skills/spec-consumer) teaches an agent to read the format.

## Detect stories that fell behind

When somebody edits a requirement, the stories that cover it may be wrong. Store the manifest of each successful compilation and pass it to the next one:

```csharp
SpecResult first = Compiler.Compile(sources);
string manifest = first.Manifest!;                              // store it with the project

SpecResult second = Compiler.Compile(editedSources, manifest);
foreach (var d in second.Diagnostics.Where(d => d.Code == "W-STALE-STORY"))
    Console.WriteLine(d);                                       // the requirement changed, the story did not

// After a person has read the story and it still holds:
manifest = Compiler.Acknowledge(second.Manifest!, "STORY-001");
```

The warning returns on every compilation until somebody edits the story or acknowledges it.

## Handle errors

Bad input is a diagnostic, not an exception. Each one has:

| Property | Example |
| --- | --- |
| `Code` | `E-RULE-GAP`. Errors start with `E`, warnings with `W` |
| `IsError` | `true`. One error is enough to return no files |
| `Node` | `RULE-001` |
| `Message` | `no row covers this case` |
| `Source` | `stories/STORY-001.yaml#rules/RULE-001[0]` when the place is known. Positions count from 0 |
| `CounterExample` | `{"Claim.amount": 100.0, "Claim.status": "Draft"}`, JSON text, when the solver found a case |

`ToString()` gives one line with code, node, message and place.

The codes you will meet most:

| Code | Meaning | Usual fix |
| --- | --- | --- |
| `E-SOURCE` | A file is not valid YAML, lacks a key or repeats one | Correct the file and line in the message |
| `E-FREE-TEXT` | A sentence matches no pattern | Rewrite it with the patterns below |
| `E-REF` | A name does not exist | Fix the spelling, or declare it in the model |
| `E-DUP-ID` | Two nodes have the same ID | Give one of them a new ID |
| `E-TYPE` | A value does not fit its attribute | Correct the value or the attribute |
| `E-RULE-GAP` | No sentence covers some input | Add a sentence for the case shown |
| `E-RULE-OVERLAP` | Two sentences disagree for some input | Narrow one condition |
| `E-RULE-CONFLICT` | Two rules answer the same event differently | Merge them or separate their conditions |
| `E-BOUND` | An effect can push a number outside its limits | Add a condition that prevents it |
| `E-FLOW-DEAD` | A state has no way out | Add a transition, or make the state terminal |
| `E-PERM` | An actor lacks a permission | Correct `can` or the actor |
| `E-ENSURES` | The promise of the story does not hold | Correct the rule or the promise |
| `E-AC-CONTRA` | An acceptance example contradicts the rules | Decide which of the two is right |
| `E-REQ-UNCOVERED` | No story covers a requirement | Add it to `covers`, or write the story |
| `W-STALE-STORY` | A requirement changed after its story | Review the story |

The full list is in the [diagnostics reference](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/docs/diagnostics.md).

Two exceptions are possible, and both mean a mistake outside the sources: `ArgumentException` when the manifest is not a manifest, and `InvalidOperationException` when the Z3 library did not load.

## Write the sources

### The model

`Model` declares every name a story may use: `project`, `actors` with what they `can` do, `entities` with typed attributes, and one flow for each entity that has states. The quick start shows a complete one.

Attribute types are `string`, `int`, `decimal`, `bool`, `date`, `datetime`, `enum` and `ref`. Add `required`, `min` and `max` where they apply: the solver uses them.

### The stories

Each entry of `Stories` is one file name and its YAML. Sentences follow fixed patterns:

| Part | Pattern |
| --- | --- |
| Rule | When the `Actor` `event`s a `Entity`, if `condition`, then the system shall `action` and `action`. |
| Condition | `attribute` is / is not / is greater than / is at least / is less than / is at most `value` |
| One of | `attribute` is one of `A`, `B` |
| Actions | set `attribute` to `value`; increase or decrease `attribute` by `value`; deduct `value` from `attribute`; add `value` to `attribute`; notify `Actor`; create a `Entity` |
| Acceptance | Given `attribute` is `value` and ..., When the `Actor` `event`s a `Entity`, Then `condition`. |

Sentences under one rule ID form one decision table and share one trigger. Text outside the patterns is rejected, never guessed. The fields `title`, `goal` and `non_goals` are free text.

Give every story its own ID. Two stories with the same ID are the error `E-DUP-ID`, which names both files.

### The BRD, optional

`Brd` holds the requirements in the words of the business, in any language. The text is kept, hashed and traced, not parsed.

```yaml
id: BRD-001
title: Expense claims
version: "1.0"
sections:
  - {id: SEC-01, title: Claims, text: Employees claim back what they spend for work.}
requirements:
  - id: REQ-001
    type: business_rule
    section: SEC-01
    text: Claims up to 100 are approved at once. Larger claims wait for a manager.
  - id: REQ-002
    type: nfr
    text: Submitting a claim takes two seconds at most.
    measure: {metric: response_time, op: "<=", value: 2, unit: s, applies_to: Claim.submit}
```

Types are `functional`, `business_rule`, `data`, `nfr` and `constraint`. A story names what it implements with `covers: [REQ-001]`. Every active functional requirement and business rule needs a story, and every `nfr` needs a measure.

A BRD in Word must become this YAML first. The [`spec-author` skill](https://github.com/hasanShaddad/AI-spec-compiler/tree/main/skills/spec-author) helps an AI agent do that, with a person approving the wording.

### In Arabic

Give each name its Arabic forms in the model with `ar`, then write the sentences in Arabic. Keys and IDs stay in English.

```yaml
- عندما يقوم الموظف بتقديم طلب إجازة، إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد، يجب على النظام تعيين الحالة إلى قيد الانتظار وإشعار المدير.
```

See the [complete Arabic story](https://github.com/hasanShaddad/AI-spec-compiler/tree/main/examples/leave-request-ar) and the [Arabic BRD with 13 requirements and 4 stories](https://github.com/hasanShaddad/AI-spec-compiler/tree/main/examples/leave-management-brd). All phrases in both languages are in the [language specification](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/spec/languages.md).

## API

| Member | Description |
| --- | --- |
| `Compiler.Compile(SpecSources sources, string? previousManifest = null)` | Compile a project. Returns `SpecResult` |
| `Compiler.Acknowledge(string manifest, string storyId)` | Mark a stale story as reviewed. Returns the new manifest |
| `Compiler.Version` | Version of the compiler as written in the manifest. It can differ from the package version |
| `SpecSources.Model` | Text of `model.yaml`. Required |
| `SpecSources.Stories` | File name to text. Required |
| `SpecSources.Brd` | Text of `brd.yaml`. Optional |
| `SpecSources.FromFolder(string folder)` | Read the three from a project folder |
| `SpecResult.Success` | `true` when there is no error. Warnings may be present |
| `SpecResult.Files` | Relative path to text |
| `SpecResult.Diagnostics` | List of `SpecDiagnostic` |
| `SpecResult.Prefix`, `TraceReport`, `Manifest` | Shortcuts to the three files; `null` when absent |

Every public member has XML documentation, so your editor shows it.

## Troubleshooting

**`InvalidOperationException`: the Z3 solver (libz3) did not load.** Install the Visual C++ Redistributable 2015-2022 (x64). Run the process as x64: in IIS, set *Enable 32-Bit Applications* to *False* on the application pool. On Linux the package does not work.

**The counter-example differs between two machines.** The solver may return any case that fits. The code and the node stay the same. Do not compare counter-examples in tests.

**A YAML key or value is read as something else.** The sources follow YAML 1.1: `on`, `yes` and `no` are booleans. Put them in quotes.

**`W-UNKNOWN`.** The solver ran out of time, so the check has no answer. Split the rule into simpler ones. Do not read it as a pass.

## Limits

- A clean result means the specification is consistent with itself. It does not mean the requirements are what the business wants. A person still reviews them.
- There are no rules about time, no totals over many records, and no arithmetic beyond add and subtract.
- Development plans and test cases are not generated yet.
- Diagnostics are in English.

## Links

- [Source code, examples and issues](https://github.com/hasanShaddad/AI-spec-compiler)
- [Getting started guide](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/docs/getting-started.md)
- [Architecture](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/docs/architecture.md)
- [White paper](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/docs/whitepaper.md)

Licensed under [Apache 2.0](https://github.com/hasanShaddad/AI-spec-compiler/blob/main/LICENSE). Uses [Z3](https://github.com/Z3Prover/z3) and [YamlDotNet](https://github.com/aaubry/YamlDotNet), both MIT.
