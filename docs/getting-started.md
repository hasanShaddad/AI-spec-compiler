# Getting started

This guide builds a small project from nothing: expense claims, where a claim over a limit needs a manager. It takes one model file and one story.

## 1. Install

Use either implementation. The commands after this section show Python; with .NET, replace `python -m speccompiler` with the path to `speccompiler.exe`.

**Python.** Tested with Python 3.12.

```bash
git clone https://github.com/hasanShaddad/AI-spec-compiler.git
cd AI-spec-compiler/compiler
pip install -r requirements.txt
```

**.NET on Windows x64.** Building needs the .NET 10 SDK. The executable itself needs no .NET, only the Microsoft Visual C++ Redistributable 2015-2022 (x64).

```powershell
cd AI-spec-compiler/dotnet
dotnet publish src/SpecCompiler.Cli -c Release -r win-x64 -o dist
```

## 2. Describe the business: `model.yaml`

Create this folder inside `compiler/`:

```
expenses/
  model.yaml
  stories/STORY-001.yaml
```

`model.yaml` declares every name a story may use:

```yaml
# expenses/model.yaml
project:
  id: expenses
  name: Expense claims

actors:
  - id: ACT-001
    name: Employee
    can: [Claim.submit]
  - id: ACT-002
    name: Manager
    can: [Claim.approve, Claim.reject]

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
```

## 3. Write a story

This story has a mistake on purpose. Try to find it before you compile.

```yaml
# expenses/stories/STORY-001.yaml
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
```

## 4. Compile

```bash
python -m speccompiler build expenses
```

```
E-RULE-GAP RULE-001: no row covers this case  [stories/STORY-001.yaml#rules/RULE-001]
    example: {"Claim.amount": 100.0, "Claim.status": "Draft"}
failed: 1 error(s); nothing emitted
```

Nobody said what happens at exactly 100. Both acceptance examples are right, and a reader can easily miss it. Ask the business owner; suppose the answer is that 100 is still a small expense. Change the first rule sentence from `is less than 100` to `is at most 100` and compile again:

```
built: 1 stories, parsed 1, cache hits 0, files written 2, unchanged 0
```

The exit code is 0 for a clean build, 1 for a failed build, and 2 for wrong usage, so a CI pipeline can stop on a broken specification.

One run reports every problem, not only the first. When there is something to correct, `expenses/out/feedback.md` holds it in a form for people and AI agents: the place, the sentence, the example, what to do, and whether a person must decide. See the [diagnostics reference](diagnostics.md).

## 5. Read the output

`expenses/out/prefix.aspec` holds what all stories share:

```
aspec 1.0 prefix 111ef53a02820c52

entity Claim
  amount: decimal! >=0
  status: enum(Draft,Pending,Approved,Rejected)!

actor Employee can Claim.submit
actor Manager can Claim.approve, Claim.reject

flow Claim.status from Draft end Approved,Rejected
  Draft -submit[Employee]-> Approved
  Draft -submit[Employee]-> Pending
  Pending -approve[Manager]-> Approved
  Pending -reject[Manager]-> Rejected
```

`expenses/out/stories/STORY-001.aspec` holds the story:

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

Give an agent the prefix first, then the story it works on. The [`spec-consumer`](../skills/spec-consumer/SKILL.md) skill teaches it the format.

Never edit these files. Change the story and build again.

## 6. Add the BRD

With a `brd.yaml`, the compiler also checks that every requirement has a story:

```yaml
# expenses/brd.yaml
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
    type: functional
    section: SEC-01
    text: A manager approves or rejects a waiting claim.
  - id: REQ-003
    type: nfr
    text: Submitting a claim takes two seconds at most.
    measure: {metric: response_time, op: "<=", value: 2, unit: s, applies_to: Claim.submit}
```

Add `covers: [REQ-001]` to the story and build:

```
E-REQ-UNCOVERED REQ-002: no story covers this functional requirement: A manager approves or rejects a waiting claim.  [brd.yaml#requirements/REQ-002]
W-EVENT-NO-STORY flows: no story says what happens on Claim.approve  [model.yaml#flows]
W-EVENT-NO-STORY flows: no story says what happens on Claim.reject  [model.yaml#flows]
failed: 1 error(s); nothing emitted
2 warning(s)
```

The error is right: no story covers approval by a manager yet. That is the next story to write. The [leave management example](../examples/leave-management-brd) shows a complete set.

## 7. When a requirement changes

If you edit the text of a requirement and not the story that covers it, the next build warns with `W-STALE-STORY`. Read the story. If it needs a change, edit it. If it still holds, say so:

```bash
python -m speccompiler ack expenses STORY-001
```

## One story, or one BRD

The .NET executable also compiles a single file, for example while a story is being written:

```powershell
speccompiler.exe story expenses/stories/STORY-001.yaml --model expenses/model.yaml --brd expenses/brd.yaml -o out
speccompiler.exe brd expenses/brd.yaml --model expenses/model.yaml -o out
```

The first writes `STORY-001.aspec`: the shared prefix and the story in one file. The second writes `brd.aspec`: the requirements, limits and exclusions. With an error, `NAME.feedback.md` and `NAME.feedback.json` come instead. A story needs its model. The other two files are optional, and what cannot be checked without them is named.

Only a build of the whole project finds uncovered requirements and conflicts between stories.

## From your own application

The NuGet package [`AISpecCompiler`](https://www.nuget.org/packages/AISpecCompiler) does the same inside a .NET 10 application, for files and for text, such as stories from Azure DevOps. See the [library guide](../dotnet/src/SpecCompiler/PACKAGE.md). To let a coding agent add it, give it the [integration prompt](integration-prompt.md).

## Let an agent write the sources

The [`spec-author`](../skills/spec-author/SKILL.md) skill teaches an AI agent to write `brd.yaml`, `model.yaml` and the stories from a BRD or from work items, to compile them and to correct them. A person approves the wording and answers the business questions.

## Write in Arabic

Give each name its Arabic forms in `model.yaml`, for example `ar: [الموظف]`, then write the sentences in Arabic. The [language specification](../spec/languages.md#15-arabic-and-mixed-sentences) lists every phrase, and [`examples/leave-request-ar`](../examples/leave-request-ar) is a complete example.

## Next

- [Language specification](../spec/languages.md): all sentence patterns
- [Diagnostics reference](diagnostics.md): every error and its fix
