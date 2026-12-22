# Diagnostics reference

A code starting with `E-` is an error: the build fails with exit code 1 and writes no specification. Specifications from an earlier build stay in `out/`, so check the exit code before you use them. A code starting with `W-` is a warning: the build continues.

```
E-RULE-GAP RULE-031: no row covers this case  [stories/STORY-014.yaml#rules/RULE-031]
    example: {"LeaveBalance.balance": 0, "LeaveRequest.requested_days": 1, "LeaveRequest.status": "Draft"}
```

A line holds the code, the node, the message and the place in the source. In a place such as `stories/STORY-014.yaml#rules/RULE-031[1]`, positions count from 0. `example` is a real case found by the solver. The solver may pick a different case on another run; any case it shows is valid.

**All problems come back in one run.** An error stops the output, not the checks: everything that is still sound is checked. What could not be checked because of another error is named with `W-NOT-CHECKED`, so silence never means "checked".

Each build writes the same findings twice:

| File | For | Content |
| --- | --- | --- |
| `out/feedback.md` | People and AI agents | Each problem with its place, the sentence as written, the example and what to do. Written only when there is something to say |
| `out/diagnostics.json` | Programs | The same records. The fields are in [compiler-logic.md, section 8](../spec/compiler-logic.md) |

**Who may correct it.** The column "By" is also in both files (`fix_by`). `agent`: an AI agent may correct it, because the correction does not decide what the business wants. `human`: a person must decide first. An agent that picks the answer itself invents a requirement.

## Language and names

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `E-SOURCE` | A source file cannot be read: free text instead of YAML, invalid YAML, a missing or repeated key, a value of the wrong kind, or a file over the [limits](../spec/compiler-logic.md) | agent | Correct the file and line the message names |
| `W-UNKNOWN-KEY` | A source file has a key the compiler does not know, for example `requirments:` in `brd.yaml`. Its content is not read. The message lists the [known keys](../spec/compiler-logic.md#12-unknown-keys) of that place | agent | Correct the spelling and keep the content. A key of your own may stay: the warning returns on every build |
| `E-NO-MODEL` | One story was compiled on its own, without the model | agent | Send the model with the story |
| `E-FREE-TEXT` | The sentence matches no pattern | agent | Rewrite it with the patterns in the [language specification](../spec/languages.md) |
| `E-MODEL` | `model.yaml` cannot be used as written | human | Correct the part the message names |
| `E-REF` | An actor, entity, attribute, event, rule, requirement or section does not exist | agent | Fix the spelling, or declare the name |
| `E-AMBIG-ATTR` | Two entities in `uses` have this attribute | agent | Write `Entity.attribute` |
| `E-DUP-ID` | Two nodes have the same ID | agent | Give one of them a new ID; never reuse an old one |
| `E-TYPE` | A value or comparison does not fit the attribute's type, values or bounds | agent | Correct the value, or the attribute in `model.yaml` |
| `E-SCHEMA` | The intermediate representation breaks its schema, for example a story with no acceptance item | agent | Add or correct the part at the path shown |

## Business rules

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `E-RULE-OVERLAP` | Two sentences of one rule apply to the same input and give different results | human | Narrow one condition so the two cannot both hold |
| `E-RULE-GAP` | No sentence of the rule covers some input | human | Add a sentence for the case shown, or exclude it in `requires` |
| `E-RULE-CONFLICT` | Two rules answer the same event differently for some input | human | Merge the rules, or separate their conditions |
| `E-RULE-TRIGGER` | The sentences of one rule have different triggers | agent | Use one rule ID per trigger |
| `E-BOUND` | An effect can push a number outside its `min` or `max` | human | Add a condition that prevents it, or correct the bound |

## Workflows and permissions

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `E-FLOW-STATE` | The flow uses a state that is not declared, or its state attribute is not an enum | human | Align `states` with the values of the attribute |
| `E-FLOW-UNREACH` | No path leads to the state from the initial state | human | Add a transition, or remove the state |
| `E-FLOW-DEAD` | A state that is not terminal has no way out | human | Add a transition, or list the state in `terminal` |
| `E-FLOW-RULE` | A rule sets a state that the flow does not allow for that event | human | Add the transition, or correct the rule |
| `E-PERM` | An actor performs an action without permission, or nobody has the permission | human | Add the action to the actor's `can` list, or change the actor |

## Contracts and acceptance

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `E-ENSURES` | The promise in `ensures` does not hold after some rule sentence | human | Correct the rule, or the promise |
| `E-AC-CONTRA` | The expected result is not what the rules give, or no rule sentence fires | human | Compare `expected` with `actual` in the example, then decide which is right |
| `E-AC-INCOMPLETE` | `Given` leaves out a value the rules need | agent | Add the attribute the message names |
| `E-NO-AC` | The story has no acceptance criteria | human | Add at least one |
| `E-INFERRED` | A derived node was not confirmed by a person | human | Confirm it |

Do not delete an acceptance item or a rule sentence to silence an error. The error usually means the requirement itself is undecided.

## BRD coverage

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `E-REQ-UNCOVERED` | No story covers an active functional or business-rule requirement | human | Add the requirement to a story's `covers`, or mark it `deferred` |
| `E-NFR-UNMEASURABLE` | A non-functional requirement has no measure | human | Add `measure`, or change its type to `constraint` |
| `W-STALE-STORY` | A requirement changed after the story that covers it | human | Review the story, then edit it or run `ack <project> <STORY-id>` |
| `W-STORY-NO-REQ` | A story covers no requirement | human | Add `covers`, or ask whether the story belongs |
| `W-DEFERRED-COVERED` | A deferred requirement is covered by a story | human | Make the requirement active, or drop the link |
| `W-UNUSED-ENTITY` | No story uses the entity | human | Use it, or remove it |
| `W-EVENT-NO-STORY` | The flow has an event that no story describes | human | Write the story, or remove the event |

## What has no answer

| Code | Meaning | By | Fix |
| --- | --- | --- | --- |
| `W-UNKNOWN` | The solver ran out of time, so the check has no answer | human | Split the rule into simpler ones. Do not read it as a pass |
| `W-NOT-CHECKED` | A part was not checked, because of another error or because a source was not given | agent | Correct or supply what the message names, then compile again. Do not read it as a pass |
