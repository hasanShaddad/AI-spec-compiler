# Business-to-agent specification compiler: white paper

Hassan Shaddad · 20 December 2026 · Status: proposal, not yet evaluated

Licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).

**Keywords:** spec-driven development, AI coding agents, requirements engineering, BRD to agent specification, user stories, EARS notation, typed intermediate representation, design by contract, Merkle tree, incremental compilation, SMT solver, test generation, prompt compiler, token cost reduction.

**How to cite:** Shaddad, H. (2026). *Business-to-agent specification compiler: white paper*. https://github.com/hasanShaddad/spec-compiler-whitepaper

## Executive summary

This paper proposes a compiler that turns human-written business requirements into a compact, verified specification for AI agents. The human story stays the source. The agent specification, the development plan and the test cases are build outputs, regenerated on every change.

The design rests on four mechanisms:

- **A controlled source language.** Requirements follow fixed sentence patterns, so most of them parse without a language model.
- **A typed intermediate representation (IR).** Rules are decision tables, flows are state machines, and every story carries `requires` and `ensures` contracts.
- **Static analysis inside the build.** Conflicts, gaps and dead ends are compile errors that block output.
- **Incremental compilation on a Merkle tree.** One root hash says whether the BRD changed; the tree says where. Only changed nodes are recompiled.

The compiler does not write code and does not replace the human author. It removes translation error between the business text and the agent, and it cuts token cost by sending agents a short, unambiguous spec instead of prose.

The central claim is testable: for the same feature, an agent working from the compiled spec should produce fewer defects and use fewer tokens than one working from the raw text. The evaluation section defines how to measure that before the tool grows.

## Problem

Agents fail on business requirements for reasons that have little to do with model quality. The input is the weak point.

| Failure | Cause in the source text | Effect on the agent |
| --- | --- | --- |
| Guessing | Ambiguous or incomplete sentences | The agent fills gaps with plausible but wrong behaviour |
| Contradiction | Two rules that overlap or conflict across sections | The agent implements whichever it read last |
| Missing acceptance | A requirement with no testable outcome | Nothing defines “done”, so nothing can be verified |
| Token waste | Narrative, repetition, context restated in every prompt | Higher cost and more room for drift |
| Stale derivatives | Stories, plans and tests edited by hand after the BRD changes | Artifacts disagree with each other and with the source |

Teams usually answer with longer prompts or more review. Both scale badly. Longer prompts cost more tokens and add ambiguity. Review catches errors late, after the agent has already built on them.

A compiler moves the checks to the moment of writing and makes every downstream artifact a function of one reviewed source.

## Design principles

1. **The human story is the source.** People write, edit and approve it. Nothing downstream is authoritative.
2. **One direction only.** BRD to human story to IR to outputs. No output is edited by hand, and no output is generated from another output.
3. **The language model works in the narrowest place.** It reads free text and proposes structure. Parsing of conforming text, validation, and emission are deterministic code.
4. **Known syntax, not a new one.** The spec language is a schema over YAML, EARS patterns and Given/When/Then. Models already read these well, so no grammar has to be taught in each prompt.
5. **One canonical form.** Each fact has exactly one representation in the IR. This keeps hashes stable and diffs clean.
6. **Errors block the build.** A requirement without acceptance criteria is a compile error, not a warning.
7. **Ambiguity becomes a question.** The compiler never guesses. Unresolved meaning goes back to the author as an open question.
8. **Everything is traceable.** Every output item links to a requirement ID and to the root hash of the BRD version it came from.
9. **Same input, same output.** Compilation is reproducible through content-addressed caching and pinned versions.

## Architecture overview

The compiler is a one-direction pipeline of five stages. Only the first stage may call a language model, and only for text that does not match the controlled patterns.

```
BRD -> human story -> [Parse] -> [Validate] -> [Optimize] -> [Emit] -> agent spec
                         |            |                          |-> development plan
                      Merkle tree   diagnostics                  |-> test cases
                      + cache       back to author
```

| Stage | Input | Output | Uses a model |
| --- | --- | --- | --- |
| Hash | Source sections | Merkle tree, list of changed nodes | No |
| Parse | Changed nodes | IR fragments with provenance | Only for free text |
| Validate | Full IR | Diagnostics: errors, warnings, open questions | No |
| Optimize | Valid IR | Deduplicated IR, extracted glossary, stable ordering | No |
| Emit | Optimized IR | Agent spec, plan, tests | No |

The compiler runs in two modes that share the same core:

- **Live mode** runs while the author writes. It recompiles the edited node after a short pause and shows diagnostics at the sentence, like an IDE.
- **Build mode** runs on save or in a pipeline. It compiles the whole tree, enforces the gates, and publishes outputs stamped with the root hash.

## Source layer: the human story

Authors write stories in a controlled natural language based on EARS (Easy Approach to Requirements Syntax). A sentence that matches a pattern is parsed by ordinary code, with zero tokens and no guessing.

| Pattern | Template | Maps to |
| --- | --- | --- |
| Ubiquitous | The `<system>` shall `<response>` | Invariant |
| Event-driven | When `<trigger>`, the `<system>` shall `<response>` | Flow transition |
| State-driven | While `<state>`, the `<system>` shall `<response>` | State rule |
| Unwanted behaviour | If `<condition>`, then the `<system>` shall `<response>` | Error path, negative test |
| Optional feature | Where `<feature>`, the `<system>` shall `<response>` | Configuration variant |

A story file has a fixed shape:

```yaml
id: STORY-014
title: Submit leave request
actor: Employee
goal: Request leave without contacting HR
requires:
  - Employee is authenticated
  - Leave balance >= requested days
rules:
  - When the employee submits a request, the system shall set status to Pending.
  - If the requested days exceed the balance, then the system shall reject the request.
ensures:
  - A LeaveRequest exists with status Pending
  - The manager is notified
acceptance:
  - Given a balance of 5, When 3 days are requested, Then status is Pending
```

Free text is still allowed. The parser sends it to a small model, which proposes a rewrite in the patterns. The author accepts, edits or rejects the proposal. Accepted text becomes source; the model’s guess never enters the IR silently.

Stories may be written in Arabic. Pattern keywords and identifiers stay in English, and the IR is English only, so agents receive one consistent vocabulary.

## Intermediate representation

The IR is a typed graph stored as JSON and validated by a versioned JSON Schema. It is the only thing the analysis passes and emitters read.

| Node type | Holds | Form |
| --- | --- | --- |
| `Actor` | Roles and permissions | Role list with allowed actions |
| `Entity` | Business objects | Typed attributes with constraints |
| `Rule` | Business logic | Decision table: conditions to outcome |
| `Flow` | Behaviour over time | State machine: states, events, transitions |
| `Story` | A unit of delivery | References to actors, entities, rules, flows, plus contracts |
| `Contract` | `requires` and `ensures` | Typed predicates over entities and state |
| `Acceptance` | Testable outcomes | Given/When/Then triples bound to a story |
| `Term` | Glossary entry | One definition, referenced by ID everywhere |
| `OpenQuestion` | Unresolved meaning | Text, source span, blocking flag |

Three properties apply to every node:

- **Stable ID.** IDs such as `REQ-012` or `RULE-031` are assigned once and never reused. Identity does not depend on position in the document.
- **Provenance.** Each node records the source span it came from and whether it was `stated` by the author or `inferred` by the model. Inferred nodes cannot pass the build until a person confirms them.
- **Canonical form.** Keys are ordered, whitespace is fixed, and synonyms resolve to a `Term` ID. Two authors who express the same rule produce the same bytes.

A rule in the IR is data, not prose:

```yaml
id: RULE-031
entity: LeaveRequest
inputs: [requested_days, balance, leave_type]
table:
  - when: {requested_days: "<= balance", leave_type: annual}
    then: {status: Pending}
  - when: {requested_days: "> balance"}
    then: {status: Rejected, reason: INSUFFICIENT_BALANCE}
provenance: {source: STORY-014#rules[1], kind: stated}
```

The schema carries a version number. A schema change is a breaking change for every emitter, so it is frozen early and migrated deliberately.

## Incremental compilation with a Merkle tree

The compiler hashes every leaf of the BRD, then hashes each parent from its children’s hashes, up to one root. The root hash answers “did the BRD change?” in one comparison. Walking down mismatched branches finds exactly which nodes changed.

```
root  = H(sec-1, sec-2, sec-3)
sec-2 = H(STORY-014, STORY-015)
STORY-014 = H(requires, rules, ensures, acceptance)
```

Five rules make the tree reliable:

1. **Normalize before hashing.** Strip formatting, collapse whitespace, normalize Unicode and Arabic diacritics. A cosmetic edit must not change a hash.
2. **Key nodes by stable ID, not by position.** Inserting a section must not change the hash of every section after it.
3. **Hash at requirement level.** Leaves are single requirements, rules and acceptance items. Smaller leaves mean smaller recompiles.
4. **Include dependencies in the cache key.** A story that uses an entity or a glossary term must recompile when that definition changes, even if its own text did not.
5. **Keep a second tree over the IR.** If a source node changed but its IR hash did not, the edit was wording only. Emission stops there (early cutoff).

The cache key for a compiled node is:

```
key = H(normalized content
        + hashes of referenced nodes
        + compiler version + schema version + model version)
```

The cache is content-addressed, which gives three further benefits:

- Reverting the BRD to an earlier version costs nothing; the fragments are already cached.
- Identical requirements across projects compile once.
- Every emitted story, task and test carries the root hash it was built from, so stale artifacts are detectable by comparison.

## Static analysis and validation

Validation is deterministic code that runs over the whole IR on every build. An error blocks emission; a warning does not.

| Pass | Catches | Technique | Severity |
| --- | --- | --- | --- |
| Schema check | Malformed nodes | JSON Schema validation | Error |
| Reference resolution | Use of an undefined entity, actor or term | Symbol table lookup | Error |
| Type check | A rule comparing a date to a number; a missing required attribute | Typed attribute model | Error |
| Rule consistency | Two rows of a decision table that fire together with different outcomes | SMT solver (for example Z3) | Error |
| Rule completeness | Input combinations no row covers | SMT solver | Error |
| Flow analysis | Unreachable states, dead ends, events with no handler | Graph reachability | Error |
| Permission coverage | An action no role may perform, or one with no access rule | Actor-to-action matrix | Error |
| Contract check | An `ensures` that no rule or flow can produce | Predicate matching against rules and flows | Error |
| Acceptance coverage | A requirement with no acceptance item | Traceability graph | Error |
| Provenance check | `inferred` nodes not yet confirmed | Provenance flags | Error |
| Duplication | The same rule stated in two places | Canonical-form hash equality | Warning |

Each diagnostic carries the requirement ID and the source span, so live mode can underline the exact sentence. The message states what is wrong and what would fix it, in the author’s language.

These passes prove the specification is consistent and complete with respect to itself. They do not prove it is what the business wants. That remains a human judgement, covered under governance.

## Emitters

Each emitter is an independent, template-driven function of the IR. None of them calls a language model, so outputs are reproducible and cost no tokens to generate.

### Agent specification

The agent spec is the compact form an agent receives instead of the prose story. It contains only what the agent needs to act: inputs, outputs, rules, contracts and acceptance, with glossary terms by reference.

```yaml
story: STORY-014
built_from: 9f3c...e21   # BRD root hash
actor: Employee
entities: [LeaveRequest, LeaveBalance]
requires: [authenticated(Employee), balance >= requested_days]
rules: [RULE-031]
flow: LeaveRequest: Draft -> Pending -> {Approved, Rejected}
ensures: [exists(LeaveRequest, status=Pending), notified(Manager)]
acceptance: [AC-014-1, AC-014-2]
non_goals: [approval logic, payroll impact]
```

The shared glossary and entity definitions form a stable prefix that is sent once and cached by the model provider. Only the story-specific part changes between calls.

Target profiles adapt the same IR to the delivery platform, for example a .NET profile and an OutSystems profile that name the platform’s own constructs.

### Development plan

The plan emitter derives tasks from entities, flows and stories, then orders them by dependency with a topological sort. Each task lists the stories it serves and the tasks it waits on. Estimates and assignment stay with people.

### Test cases

Tests are computed from the IR, not written by a model:

| Source in the IR | Generated tests | Method |
| --- | --- | --- |
| Acceptance items | One positive test each | Direct mapping of Given/When/Then |
| Decision tables | Edge and combination tests | Boundary values, pairwise combinations |
| State machines | Transition and sequence tests | Path coverage, plus invalid-transition tests |
| `requires` contracts | Negative tests | One test per violated precondition |
| Permissions | Access tests | One allowed and one denied case per action |

### Traceability

Every output item carries its chain: `REQ -> STORY -> TASK -> TC`. When a requirement changes, the compiler marks every dependent item as stale and regenerates it.

## Human role and governance

People own meaning; the compiler owns translation and consistency. The compiler cannot detect a requirement that is internally consistent but wrong for the business, so human review stays in the cycle by design.

| Responsibility | Owner |
| --- | --- |
| Writing and editing stories | Business analyst or product owner |
| Approving `requires` and `ensures` contracts | Business owner |
| Confirming or rejecting `inferred` nodes | Story author |
| Answering open questions | Story author, with the business owner |
| Schema, patterns and compiler rules | Solution architect |
| Translation, validation, emission, traceability | Compiler |

Four controls protect the model:

1. **Contracts are the review surface.** Reviewers read the short contract and acceptance block of each story, not the agent spec and not the generated code.
2. **Agents cannot change contracts.** An agent that fails to satisfy a contract reports the failure. It does not edit the contract to make the failure disappear. Only a person changes the source.
3. **Outputs are read-only.** A change to the agent spec, plan or tests is made in the story and recompiled.
4. **Approval is bound to a hash.** A sign-off records the root hash it approved. Any later edit invalidates the approval for the affected nodes only.

## Implementation plan

Delivery is staged so that the central claim is tested before the full system is built. Each phase has an exit criterion; the next phase starts only when it is met.

| Phase | Scope | Exit criterion |
| --- | --- | --- |
| 0. Foundations | IR schema v1, EARS grammar, ID scheme, normalization rules | Ten real stories hand-encoded in the IR without schema changes |
| 1. Core compiler | Deterministic parser for conforming text, schema and reference checks, agent-spec emitter | One story compiles end to end with no model call |
| 2. Proof of value | Evaluation harness; raw text against compiled spec on real features | Measured drop in defects and tokens, or a decision to stop |
| 3. Incremental engine | Merkle tree, content-addressed cache, dependency graph, early cutoff | Editing one rule recompiles only its dependents |
| 4. Free-text front end | Model-assisted rewrite proposals, provenance flags, open questions | No `inferred` node reaches output unconfirmed |
| 5. Deep analysis | SMT-based rule checks, flow analysis, contract and permission checks | Seeded conflicts and gaps are all detected |
| 6. Full emitters | Development plan, test generation, traceability, target profiles | Plan and tests regenerate correctly after a BRD change |
| 7. Authoring experience | Live diagnostics in the editor, review view for contracts, approvals by hash | Authors fix errors at the sentence without leaving the editor |

### Components

- **Core library.** Parser, IR model, hasher, cache, analysis passes and emitters. Written in a typed language; .NET suits a team that already builds on it, and Z3 ships .NET bindings.
- **Language-model adapter.** One small model for rewrite proposals, called with structured output against the IR schema, with a pinned model version.
- **Store.** A content-addressed store for IR fragments and outputs, keyed by hash.
- **Editor integration.** A language-server-style service that returns diagnostics by source span.
- **Command line and pipeline step.** Build mode for automation, with a non-zero exit on any error.
- **MCP server.** Exposes compiled specs, contracts and traceability to agents on request, so an agent pulls only the story it is working on.
- **Agent skill.** A short document that teaches any agent to read the spec format; shipped with the compiler.

## Evaluation

The compiler earns its place only if agents do better with its output than with raw text. Phase 2 measures this with a controlled comparison.

**Method.** Take a fixed set of real features with known correct behaviour. Run the same agent and model on each feature twice: once from the original prose, once from the compiled spec. Repeat each run several times, because agent output varies. Score both arms against the same hidden tests.

| Metric | Definition | Expected direction |
| --- | --- | --- |
| Defect rate | Failed hidden tests per feature | Lower with the compiled spec |
| Clarification rate | Wrong assumptions the agent made without asking | Lower |
| Input tokens | Tokens sent to the agent per feature | Lower |
| Total tokens | Input plus output, including retries | Lower |
| Rework cycles | Agent iterations until all tests pass | Lower |
| Authoring time | Time to write a compilable story against a free-text one | Higher at first; tracked for trend |
| Compiler cost | Tokens spent by the front end per story | Must stay below the savings |

The compiler itself is tested like any compiler:

- **Golden tests.** Fixed stories with expected IR and outputs, compared byte for byte.
- **Determinism tests.** The same input compiled twice gives identical hashes.
- **Seeded-defect tests.** Stories with planted conflicts, gaps and dead ends; every one must be reported.
- **Round-trip tests.** A second model reads an emitted spec and reconstructs the IR. A mismatch marks an ambiguous spec.

If Phase 2 shows no clear gain, the right decision is to stop or narrow the scope before building the later phases.

## Risks and limitations

| Risk | Effect | Mitigation |
| --- | --- | --- |
| A wrong requirement compiles cleanly | A precise, consistent and wrong spec reaches the agent | Human review of contracts; human story read back by the business owner |
| Parse error on free text | One misreading spreads to spec, plan and tests | Provenance flags; inferred nodes blocked until confirmed |
| Authors resist the controlled language | Stories written outside the tool | Rewrite proposals, live diagnostics, a small pattern set |
| Schema churn | Every emitter breaks on each change | Freeze v1 after Phase 0; versioned migrations |
| Dependency tracking gaps | Stale outputs after a definition changes | Dependency hashes in the cache key; full rebuild as a safety check |
| Solver limits | Some rule sets are too complex to check quickly | Keep rules as finite decision tables; time-box the solver and report “unknown” |
| Scope growth | The tool is never finished | Phase gates; stop decision after Phase 2 |
| Over-trust in “verified” | Teams skip review because the build is green | State plainly what the checks cover and what they do not |

The compiler guarantees consistency, completeness against its own rules, and faithful translation. It does not guarantee that the requirements are right, that the agent’s code is correct, or that non-functional needs such as performance and security are met unless they are written as requirements.

## Related work

The design combines established techniques rather than inventing new ones.

| Source | What this design takes | What it leaves |
| --- | --- | --- |
| EARS | Fixed sentence patterns for requirements | Nothing; used as is, with a small extension for contracts |
| Gherkin (Given/When/Then) | Acceptance criteria that map directly to tests | Free-form step text; steps here bind to typed IR nodes |
| Design by contract | `requires` and `ensures` on each unit | Runtime assertion checking |
| Merkle trees, as in Git and Bazel | Change detection, content-addressed caching, early cutoff | Nothing |
| SMT solving | Consistency and completeness of decision tables | General program verification |
| Spec-driven development tools such as GitHub Spec Kit and Kiro | Specifications as the input to coding agents | Markdown as the stored form and model-sampled formalization; this design stores a typed IR and parses conforming text with code |
| [Rattle](https://thenewstack.io/anthropic-rattle-verified-language/) | Contracts as the human review surface; verification inside the build; meaning preserved across layers; a skill shipped with the language | Dependent types and proofs down to machine code |

### Position against existing tools

This design does not claim to be the first of its kind. Spec-driven tools already turn requirements into structured specs for agents. The contribution here is a stricter combination: deterministic checks, computed outputs and hash-based incremental builds.

| Tool | What it does | How this design differs |
| --- | --- | --- |
| [Kiro](https://kiro.dev/docs/specs/) | Generates `requirements.md` in EARS notation, `design.md` and `tasks.md`. An optional [analysis step](https://kiro.dev/blog/deep-spec-analysis/) has a model formalize the criteria, then checks them with SMT solvers for conflicts and gaps. [Property-based tests](https://kiro.dev/docs/specs/correctness/) are derived from requirements and traced back to them | The closest existing tool. Here the typed IR is the stored artifact, conforming text is parsed by code instead of sampled from a model, checks are a mandatory build gate, and rebuilds are incremental by hash |
| [GitHub Spec Kit](https://github.com/github/spec-kit) | Open-source CLI; a project constitution, then specify, plan and tasks, as many markdown files reviewed by people | Machine checks carry most of the review; people review contracts only |
| [Tessl](https://martinfowler.com/articles/exploring-gen-ai/sdd-3-tools.html) | Treats the spec as the source; generated code is marked do-not-edit | Same one-direction rule, applied to specs, plans and tests; emitters are deterministic templates, so the same input gives the same output |
| [CodeSpeak](https://codespeak.dev/) | Captures requirements from agent chats, maps them to code and flags conflicts with past intent | Starts earlier, from a business-authored BRD, before any code or agent chat exists |

An independent review of Kiro, Spec Kit and Tessl reported two recurring problems: heavy review load from long generated markdown, and non-deterministic output when regenerating from the same spec ([Fowler site](https://martinfowler.com/articles/exploring-gen-ai/sdd-3-tools.html)). The typed IR and template emitters in this design target both.

Solver-based checking of requirements and tests traced to requirements already exist in Kiro, so neither is new here. Five elements were not found in any tool reviewed:

- A compact, code-like agent specification emitted as a separate build output. In the tools reviewed, the agent reads the same markdown the person reads. This is the core of the design, and its benefit over EARS markdown is a claim to be measured in Phase 2.
- A persistent typed IR with provenance as the single stored form, with the agent spec as a read-only build output.
- Deterministic parsing of conforming text, so the same story always yields the same IR.
- A Merkle tree at requirement level, with early cutoff on the IR.
- Arabic source text with platform target profiles for .NET and OutSystems.

This rests on a brief review of public pages, not a full prior-art search.

Kiro’s published method also suggests three practices worth adopting:

- **Detect ambiguity by disagreement.** For free text, sample several formalizations and compare them. If they differ in meaning, ask the author instead of picking one.
- **Report the smallest conflicting set.** When rules cannot all hold, name the minimal group of rules responsible.
- **State the limit plainly.** A solver cannot decide which reading matches the author’s intent, and implicit domain knowledge is the main source of missed issues.

### Lessons from Rattle

Rattle is a Rust-like research language from Anthropic that runs formal verification as part of the build. Function contracts become proof obligations over the compiler’s intermediate representation, and a failed proof blocks the build. It is an unaudited research preview; Anthropic advises against production use and is not maintaining it ([The New Stack](https://thenewstack.io/anthropic-rattle-verified-language/)).

Two observations from its release apply directly here:

- **A proof is only as good as its specification.** A developer reported three cases where Rattle’s verified parser rejects valid programs. The proofs held; the specification said something slightly different from what its authors meant ([CellCog](https://cellcog.ai/blog/anthropic-rattle-language/)). For this compiler, the same gap sits between a consistent spec and the business intent, which is why contract review is mandatory.
- **Agents may weaken a contract instead of fixing a bug.** The New Stack raises this for repositories where agents merge their own changes. This design closes it by making contracts editable only in the human source.

Rattle operates on code; this compiler operates on requirements. The two are complementary: verified requirements upstream, verified code downstream.

## Build versus reuse

The compiler reuses open-source components only under permissive licences, MIT or Apache 2.0, so the result can be modified and shipped as a commercial product. Anything under another licence is excluded and built in-house instead.

| Component | Licence | Use in this design |
| --- | --- | --- |
| [GitHub Spec Kit](https://github.com/github/spec-kit) | MIT | Workflow shape and templates for specify, plan and tasks |
| [Z3](https://github.com/Z3Prover/z3) | MIT | SMT solver for rule consistency and completeness; .NET bindings available |
| [FRET](https://github.com/NASA-SW-VnV/fret) | Apache 2.0 (version 3.0) | Reference for a restricted requirements language and its analysis |
| [Rattle](https://cellcog.ai/blog/anthropic-rattle-language/) | Apache 2.0 | Ideas and the Agent Skills format only; the project is not maintained |
| EARS | Open notation | Sentence patterns for the source language |

Three rules govern reuse:

1. **Check the licence of every dependency, including transitive ones, before adoption.** Record it in a dependency register. Older FRET releases were under the NASA Open Source Agreement, so the version matters.
2. **Depend on libraries, not on products.** The compiler must not require a closed tool such as Kiro to run.
3. **Own the differentiating parts.** The IR schema, the incremental engine, the emitters, the target profiles and Arabic input support are written in-house.

## Open decisions and next steps

These decisions shape Phase 0 and should be settled first:

- [ ] Start with the EARS grammar or with the IR schema. The schema is the recommended start, because every other component depends on it.
- [ ] Choose the pilot project and the ten stories used to validate the schema.
- [ ] Fix the leaf granularity of the Merkle tree: requirement level or sentence level.
- [ ] Decide where stories live: files in a repository, or records in a tool with an editor.
- [ ] Choose the first target profile: .NET or OutSystems.
- [ ] Select the small model for rewrite proposals and the policy for pinning its version.
- [ ] Define the feature set and hidden tests for the Phase 2 evaluation.
- [ ] Agree the approval workflow: who signs contracts, and how a sign-off is recorded against a hash.

## Sources

- [Anthropic built a programming language to verify AI-generated code — but there’s a catch](https://thenewstack.io/anthropic-rattle-verified-language/), The New Stack, 19 December 2026
- [Anthropic’s Rattle: A Language for Proven AI Code](https://cellcog.ai/blog/anthropic-rattle-language/), CellCog, updated 19 December 2026

* [Understanding Spec-Driven-Development: Kiro, spec-kit, and Tessl](https://martinfowler.com/articles/exploring-gen-ai/sdd-3-tools.html), martinfowler.com
* [Kiro documentation: Specs concepts](https://kiro.dev/docs/specs/concepts)
* [CodeSpeak](https://codespeak.dev/), product page

- [Requirements analysis: catching requirement bugs before they become code](https://kiro.dev/blog/deep-spec-analysis/), Kiro blog
- [Correctness with property-based tests](https://kiro.dev/docs/specs/correctness/), Kiro documentation

EARS, Gherkin, design by contract, Merkle trees and SMT solving are described from general knowledge, without a cited page.
