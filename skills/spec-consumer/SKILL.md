---
name: spec-consumer
description: Read compiled agent specifications (.aspec files from the spec compiler) and implement, test or review code against them without changing the contract.
---

# spec-consumer

An `.aspec` file is a compiled, verified specification. People wrote the source; a compiler produced this text and already checked it for conflicts and gaps. Treat it as the contract for your work.

## Hard rules

1. **Read-only.** Never edit `.aspec`, `ir.json`, `manifest.json` or `trace.md`. If the spec is wrong, say so and stop; the fix is made in the source and recompiled.
2. **Do not weaken the contract.** If you cannot satisfy a `requires`, `ensures`, rule row or `accept` line, report which one and why. Do not skip it, soften it or change a test to pass.
3. **Do not fill gaps with guesses.** If behaviour is not in the spec, it is not specified. Ask, or leave it out and say so.
4. **Respect `out`.** Anything on an `out` line is excluded. Do not build it.
5. **Keep the IDs.** Put the story, rule and acceptance IDs in test names, commit messages and comments, so work traces back.

## Files

| File | Holds | Read it |
| --- | --- | --- |
| `prefix.aspec` | Entities, actors, flows, NFRs, constraints, exclusions | Once per project, before any story |
| `stories/STORY-nnn.aspec` | The story's rules and its contract | For the story you are working on |
| `trace.md` | Requirement to story to rule to acceptance | When you need the business reason |
| `manifest.json` | Short-ID map, hashes, stale list | To resolve `S15` to `STORY-015` |

Two more files can be handed to you:

- **A story compiled on its own** (`STORY-nnn.aspec` outside a project build) holds the prefix and the story in one file.
- **`brd.aspec`** (first line `aspec 1.0 brd <hash>`) holds the requirements of a BRD without stories: `brd` and `section` lines, one `req REQ-nnn type priority in SEC-nn "text"` line for each requirement, then `nfr`, `constraint` and `out` lines. It says what the business wants, not how the system behaves. Use it to plan or to write stories. Do not write code from a `req` line: its rules and edge cases have not been stated or checked.

`feedback.md` and `*.feedback.md` are **not** specifications. They list problems in the sources. Do not implement from them.

The first line of a story file names the prefix it needs: `aspec 1.0 story <hash> needs <prefix-hash>`. If that hash differs from the first line of the `prefix.aspec` you hold, your prefix is out of date; reload it.

## Reading the prefix

```
entity LeaveRequest
  requested_days: int! >=1          # ! = required; >=1 is a bound
  status: enum(Draft,Pending,Approved,Rejected,Cancelled)!
actor Manager can LeaveRequest.approve, LeaveRequest.reject
flow LeaveRequest.status from Draft end Approved,Rejected,Cancelled
  Pending -approve[Manager]-> Approved if requested_days <= LeaveBalance.balance
nfr REQ-020 response_time <= 2 s on LeaveRequest.submit
constraint REQ-030 "..."
out "..."
```

- `entity`: a data type. Enforce types, required fields and bounds.
- `actor ... can`: the complete permission list. An action not listed for an actor is forbidden.
- `flow`: the only legal state changes. `from` is the initial state; `end` lists the states a record may finish in. A transition reads `From -event[Actor]-> To if guard`. Any other `(state, event)` pair must be rejected.
- `nfr`: a measurable limit you must meet and test.
- `constraint`: a requirement in the business's own words, possibly Arabic. Follow it; if you cannot verify it, say so.
- `out`: excluded from this delivery.

## Reading a story file

```
rule R32 on LeaveRequest when approve[Manager]
  requested_days <= LeaveBalance.balance -> status=Approved; LeaveBalance.balance-=requested_days; notify Employee
  requested_days > LeaveBalance.balance -> status=Rejected; reason=INSUFFICIENT_BALANCE; notify Employee

story S15 "..." as Manager
  uses LeaveRequest, LeaveBalance, R32
  covers REQ-002, REQ-003, REQ-004
  requires actor=Manager; status=Pending
  ensures status in (Approved,Rejected)
  accept AC1: status=Pending, LeaveBalance.balance=5, requested_days=3; approve => status=Approved; LeaveBalance.balance=2; notified Employee
  out ...
```

- `rule ... on E when event[Actor]`: a decision table that runs when that actor fires that event on `E`. Each line is `condition -> effects`. Rows never conflict and never leave a gap: for any input, apply the first row that matches. `always` means no condition.
- Effects, applied in order: `x=v` assign, `x+=v` add, `x-=v` subtract, `notify A`, `create E`.
- A name without an entity prefix belongs to the entity after `on`, or to the first entity in `uses`.
- `requires`: preconditions. Reject the call if they do not hold; do not run the rule.
- `ensures`: what must be true afterwards, on every path.
- `accept ACn: given; event => expected`: a concrete case. Write one test per line, named with the ID.
- `;` separates items that must all hold. `&` is and, `|` is or, `!` is not, `=` is equality.

## How to work from a story

1. Load `prefix.aspec`, then the story file. Check the prefix hash.
2. Implement the event handler: check actor permission, check `requires`, evaluate the rule rows, apply the effects of the one matching row, apply the flow transition.
3. Write the tests first or alongside:
   - one per `accept` line;
   - the edges of each numeric comparison in the rule (just below, at, just above);
   - one per broken `requires` clause, expecting rejection;
   - one for an actor without the permission, expecting rejection;
   - one for a `(state, event)` pair the flow does not allow.
4. Check each `nfr` that applies to the action.
5. Report: story ID, rules implemented, tests written with their IDs, and anything you could not satisfy or verify.

## When something looks wrong

- Spec contradicts existing code: the spec wins. Report the difference.
- Spec seems to contradict itself: quote both lines and stop. Do not choose.
- `manifest.json` lists the story under `stale`: its requirement changed after the story was written. Tell the user before building on it.
