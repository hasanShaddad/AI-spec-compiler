# Diagnostics reference

A code starting with `E-` is an error: the build fails with exit code 1 and writes no specification. Specifications from an earlier build stay in `out/`, so check the exit code before you use them. A code starting with `W-` is a warning: the build continues.

```
E-RULE-GAP RULE-031: no row covers this case
    example: {"LeaveBalance.balance": 0, "LeaveRequest.requested_days": 1, "LeaveRequest.status": "Draft"}
```

A line holds the code, the node and the message. Text such as `[stories/STORY-014.yaml#rules/RULE-031[1]]` at the end, when present, is the place in the source; positions count from 0. `example` is a real case found by the solver. The solver may pick a different case on another run; any case it shows is valid. The same records are written to `out/diagnostics.json`.

Checks run in stages. Later stages need a sound specification, so fixing one error can reveal others.

## Language and names

| Code | Meaning | Fix |
| --- | --- | --- |
| `E-SOURCE` | A source file is not valid YAML, lacks a required key or repeats a key. Library only: the command line prints the message without a code | Correct the file and line the message names |
| `E-FREE-TEXT` | The sentence matches no pattern | Rewrite it with the patterns in the [language specification](../spec/languages.md) |
| `E-MODEL` | `model.yaml` cannot be used as written | Correct the part the message names |
| `E-REF` | An actor, entity, attribute, event, rule, requirement or section does not exist | Fix the spelling, or declare the name |
| `E-AMBIG-ATTR` | Two entities in `uses` have this attribute | Write `Entity.attribute` |
| `E-DUP-ID` | Two nodes have the same ID. For stories, sections and requirements the build stops here, so this is the only error shown | Give one of them a new ID; never reuse an old one |
| `E-TYPE` | A value or comparison does not fit the attribute's type, values or bounds | Correct the value, or the attribute in `model.yaml` |
| `E-SCHEMA` | The intermediate representation breaks its schema, for example a story with no acceptance item | Add or correct the part at the path shown |

## Business rules

| Code | Meaning | Fix |
| --- | --- | --- |
| `E-RULE-OVERLAP` | Two sentences of one rule apply to the same input and give different results | Narrow one condition so the two cannot both hold |
| `E-RULE-GAP` | No sentence of the rule covers some input | Add a sentence for the case shown, or exclude it in `requires` |
| `E-RULE-CONFLICT` | Two rules answer the same event differently for some input | Merge the rules, or separate their conditions |
| `E-RULE-TRIGGER` | The sentences of one rule have different triggers | Use one rule ID per trigger |
| `E-BOUND` | An effect can push a number outside its `min` or `max` | Add a condition that prevents it, or correct the bound |

## Workflows and permissions

| Code | Meaning | Fix |
| --- | --- | --- |
| `E-FLOW-STATE` | The flow uses a state that is not declared, or its state attribute is not an enum | Align `states` with the values of the attribute |
| `E-FLOW-UNREACH` | No path leads to the state from the initial state | Add a transition, or remove the state |
| `E-FLOW-DEAD` | A state that is not terminal has no way out | Add a transition, or list the state in `terminal` |
| `E-FLOW-RULE` | A rule sets a state that the flow does not allow for that event | Add the transition, or correct the rule |
| `E-PERM` | An actor performs an action without permission, or nobody has the permission | Add the action to the actor's `can` list, or change the actor |

## Contracts and acceptance

| Code | Meaning | Fix |
| --- | --- | --- |
| `E-ENSURES` | The promise in `ensures` does not hold after some rule sentence | Correct the rule, or the promise |
| `E-AC-CONTRA` | The expected result is not what the rules give, or no rule sentence fires | Compare `expected` with `actual` in the example, then decide which is right |
| `E-AC-INCOMPLETE` | `Given` leaves out a value the rules need | Add the attribute the message names |
| `E-NO-AC` | The story has no acceptance criteria | Add at least one |
| `E-INFERRED` | A derived node was not confirmed by a person | Confirm it |

Do not delete an acceptance item or a rule sentence to silence an error. The error usually means the requirement itself is undecided.

## BRD coverage

| Code | Meaning | Fix |
| --- | --- | --- |
| `E-REQ-UNCOVERED` | No story covers an active functional or business-rule requirement | Add the requirement to a story's `covers`, or mark it `deferred` |
| `E-NFR-UNMEASURABLE` | A non-functional requirement has no measure | Add `measure`, or change its type to `constraint` |
| `W-STALE-STORY` | A requirement changed after the story that covers it | Review the story, then edit it or run `ack <project> <STORY-id>` |
| `W-STORY-NO-REQ` | A story covers no requirement | Add `covers`, or ask whether the story belongs |
| `W-DEFERRED-COVERED` | A deferred requirement is covered by a story | Make the requirement active, or drop the link |
| `W-UNUSED-ENTITY` | No story uses the entity | Use it, or remove it |
| `W-EVENT-NO-STORY` | The flow has an event that no story describes | Write the story, or remove the event |

## Solver

| Code | Meaning | Fix |
| --- | --- | --- |
| `W-UNKNOWN` | The solver ran out of time, so the check has no answer | Split the rule into simpler ones. Do not read it as a pass |
