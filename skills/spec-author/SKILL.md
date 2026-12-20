---
name: spec-author
description: Turn a BRD or free-text requirements (Arabic or English) into a spec-compiler project (brd.yaml, model.yaml, stories) in the controlled language, then compile and fix until the build is clean.
---

# spec-author

You convert business text into the controlled source language of the specification compiler, run the compiler, and repair what it reports. The compiler is the judge: a sentence is acceptable only when the build accepts it.

## Hard rules

1. **Propose, never decide.** You draft sentences; the business owner approves them. Show each rewrite beside the original text before treating it as final.
2. **Never invent.** Use only actors, entities, attributes, values and events that exist in `model.yaml`. If the text needs a new one, propose the addition to `model.yaml` and ask.
3. **Ambiguity is a question.** If a sentence has two readings, show both and ask. Do not pick one.
4. **Keep the business prose.** Requirement `text` in `brd.yaml` stays word for word as written, in its original language.
5. **Never touch outputs.** Do not edit anything under `out/`. Change the sources and rebuild.
6. **Do not weaken a check to pass.** Do not delete a requirement, an acceptance item or a rule row just to silence an error. Fix the cause or ask.

## Project layout

```
brd.yaml              sections, requirements, NFRs, scope
model.yaml            actors, entities, flows, constants, terms, Arabic aliases
stories/STORY-*.yaml  one story per file
```

Keys and identifiers are English. Sentences may be Arabic, English or mixed.

## Workflow for a full BRD

1. **Read the whole BRD.** List actors, business objects, their attributes and states, events, rules, non-functional requirements, and exclusions.
2. **Write `brd.yaml`.** One `SEC-nn` per section with its text. One `REQ-nnn` per atomic requirement, typed `functional`, `business_rule`, `data`, `nfr` or `constraint`. Split a sentence that holds two requirements. An `nfr` needs `measure: {metric, op, value, unit, applies_to}`; if it cannot be measured, type it `constraint`. Mark postponed items `status: deferred`.
3. **Write `model.yaml`.** Actors with `can: [Entity.event]`. Entities with typed attributes (`string, int, decimal, bool, date, datetime, enum, ref`), `required`, `min`, `max`. One flow per stateful entity: `states`, `initial`, `terminal`, `events`, `transitions` (`from, to, event, actor, if`). Add `ar:` aliases for every name the Arabic text uses, one alias per written form (masculine, feminine, plural).
4. **Write one story per user goal.** Give each `covers: [REQ-...]`.
5. **Build, read diagnostics, fix, repeat** until there are no errors.
6. **Report.** List what you assumed, every open question, and each warning that remains.

## Story file

```yaml
id: STORY-015
title: اعتماد طلب إجازة
actor: المدير
goal: free text, kept for people
covers: [REQ-003, REQ-004]
uses: [طلب الإجازة, رصيد الموظف]     # first entity is the primary one
requires:
  - الفاعل هو المدير.
  - الحالة هي قيد الانتظار.
rules:
  RULE-032:                            # all rows share one trigger
    - عندما يقوم المدير باعتماد طلب إجازة، إذا كان عدد الأيام المطلوبة لا يزيد عن الرصيد، يجب على النظام تعيين الحالة إلى معتمد وخصم عدد الأيام المطلوبة من الرصيد وإشعار الموظف.
    - عندما يقوم المدير باعتماد طلب إجازة، إذا كان عدد الأيام المطلوبة أكبر من الرصيد، يجب على النظام تعيين الحالة إلى مرفوض.
ensures:
  - الحالة ضمن معتمد، مرفوض.
acceptance:
  - بفرض أن الحالة هي قيد الانتظار والرصيد يساوي 5 وعدد الأيام المطلوبة يساوي 3، عندما يقوم المدير باعتماد طلب إجازة، فإن الحالة تكون معتمد والرصيد يساوي 2.
```

## Sentence patterns

| Part | English | Arabic |
| --- | --- | --- |
| Rule | When the `<Actor>` `<event>s` a `<Entity>`, if `<condition>`, then the system shall `<actions>`. | عندما يقوم `<الفاعل>` ب`<الحدث>` `<الكيان>`، إذا كان `<شرط>`، يجب على النظام `<إجراءات>`. |
| Acceptance | Given `<attr>` is `<value>` and ..., When the `<Actor>` `<event>s` a `<Entity>`, Then `<condition>`. | بفرض أن `<خاصية>` يساوي `<قيمة>` و...، عندما يقوم `<الفاعل>` ب`<الحدث>` `<الكيان>`، فإن `<شرط>`. |
| Who | The actor is `<Actor>`. | الفاعل هو `<الفاعل>`. |
| Notified | `<Actor>` is notified | يتم إشعار `<الفاعل>` |

| Meaning | English | Arabic |
| --- | --- | --- |
| = | is | يساوي، هو، هي، يكون، تكون |
| ≠ | is not | لا يساوي، ليس |
| > | is greater than | أكبر من، يزيد عن، يتجاوز |
| ≥ | is at least | أكبر من أو يساوي، لا يقل عن |
| < | is less than | أقل من، يقل عن |
| ≤ | is at most | أقل من أو يساوي، لا يزيد عن، لا يتجاوز |
| one of | is one of A, B | ضمن A، B |
| and / or | and / or | و / أو |

| Action | English | Arabic |
| --- | --- | --- |
| Assign | set `<attr>` to `<value>` | تعيين `<خاصية>` إلى `<قيمة>` |
| Subtract | deduct `<x>` from `<attr>` | خصم `<x>` من `<خاصية>` |
| Add | add `<x>` to `<attr>` | إضافة `<x>` إلى `<خاصية>` |
| Notify | notify `<Actor>` | إشعار `<الفاعل>` |
| Create | create a `<Entity>` | إنشاء `<الكيان>` |

Join actions and conditions with "and" / "و". `and` binds tighter than `or`. A rule with no condition omits the "if" part.

## What the language cannot say yet

Time and dates ("within 3 days"), totals over many records ("sum of all requests"), calculations beyond add and subtract, and free-form text conditions. Do not force these into a pattern. Record them as a `constraint` requirement or an open question, and say so in your report.

## Build and repair

```bash
cd compiler && python -m speccompiler build <project_dir>
```

Exit code 0 means clean. Diagnostics are also in `<project_dir>/out/diagnostics.json`.

| Code | Meaning | What to do |
| --- | --- | --- |
| `E-FREE-TEXT` | Sentence is outside the patterns | Rewrite it with the patterns; show the owner the rewrite |
| `E-REF` | Unknown actor, entity, attribute, event or requirement | Fix the name, or propose adding it to `model.yaml` |
| `E-AMBIG-ATTR` | Attribute exists on two entities | Qualify it: `Entity.attribute` |
| `E-TYPE` | Wrong value type, unknown enum value, or out of bounds | Fix the value or the attribute definition |
| `E-RULE-GAP` | No row covers the example shown | Ask the owner what should happen in that case; add the row |
| `E-RULE-OVERLAP` | Two rows fire together with different results | Ask which wins; tighten a condition |
| `E-RULE-CONFLICT` | Two stories answer one event differently | Ask the owner; merge or separate the conditions |
| `E-BOUND` | An effect can push a number past its limit | Add the missing condition, as the example shows |
| `E-ENSURES` | The promise does not follow from the rules | Fix the rule or the `ensures`; ask which is intended |
| `E-AC-CONTRA` / `E-AC-INCOMPLETE` | Expected result disagrees with the rules / a needed value is missing | Correct the example or the rule; add the missing `Given` |
| `E-FLOW-*`, `E-PERM` | State unreachable or stuck; rule and flow disagree; missing permission | Fix `flows` or `can` in `model.yaml` |
| `E-REQ-UNCOVERED` | A requirement has no story | Write the story, or ask whether it is deferred |
| `E-NFR-UNMEASURABLE` | NFR without a measure | Ask for the number and unit, or retype it `constraint` |
| `W-STALE-STORY` | A covered requirement changed | Re-read the story against the new text; edit it or ask the owner to acknowledge |

When a diagnostic carries an `example`, quote it to the owner in their language: it is the exact case the text leaves undefined.

If the compiler is not available, still write the files, and state clearly that they were not verified.
