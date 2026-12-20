# Compiler logic, version 0.1

The algorithms behind each stage, in language-neutral pseudocode. This is the contract an implementation must meet. Types refer to `ir.schema.json`.

## 1. Build overview

```
build(project_dir, previous_manifest):
    sources   = load_sources(project_dir)            # stories + shared files
    if any ID is used twice: return failure(E-DUP-ID)   # section 3
    tree      = merkle(sources)                      # section 3
    if tree.root == previous_manifest.source_root:
        return previous_manifest                     # nothing changed
    changed   = diff(previous_manifest.tree, tree)   # section 4
    dirty     = closure(changed, dependency_graph)   # section 5
    for node in dirty:
        fragment[node] = cached(cache_key(node)) or parse(node)   # sections 6, 7
    ir        = assemble(fragments)                  # canonical order
    diags     = validate(ir)                         # section 8
    if any error in diags: return failure(diags)
    for node in ir.nodes where ir_hash(node) != previous_manifest.ir_hash[node]:
        emit(node)                                   # sections 9, 10
    return manifest(tree, ir, outputs)               # section 11
```

## 2. Normalization

Applied to every leaf before hashing. A cosmetic edit must leave the hash unchanged.

1. Unicode NFC.
2. Remove Arabic diacritics (U+064B to U+0652, U+0670) and tatweel (U+0640).
3. Unify alef shapes (أ إ آ ٱ) to ا, and final ى to ي.
4. Convert Arabic-Indic digits to 0-9.
5. Convert line endings to LF; trim each line; collapse runs of spaces to one.
6. Drop empty lines. YAML comments are dropped by the loader.

The same function feeds the parser, so a cosmetic edit changes neither the hash nor the parse. The stored source is never rewritten.

## 3. Merkle tree

Units are identified by ID, so two units with one ID would silently become one. Before the tree is built, the IDs of the stories, the BRD sections and the requirements are checked. Each repeated ID is an `E-DUP-ID` that names where it is used, and the build stops there: no other diagnostic is reported and no file is written, also when a previous manifest exists. A key written twice in one YAML mapping, such as a rule ID in one story, has the same effect; the loader refuses it and names the file, the key and both lines. Overriding a key that comes from a merge (`<<`) is allowed. Repeated IDs inside the model, and rules that share an ID across stories, are found by validation pass 2.

Leaves are the smallest units a person edits independently.

| Level | Node | Hash |
| --- | --- | --- |
| Leaf | One sentence, one attribute, one transition, one term | `H(kind, id, normalized_text)` |
| Group | `requires`, `rules`, `ensures`, `acceptance` of a story | `H(kind, child hashes in list order)` |
| Unit | Story, entity, actor, flow | `H(kind, id, child hashes)` |
| Section | All units of one kind | `H(kind, unit hashes sorted by id)` |
| Root | Project | `H(section hashes in fixed kind order)` |

- `H` is SHA-256 over a length-prefixed encoding, so `("ab","c")` and `("a","bc")` differ.
- Units are sorted by **ID**, never by position. Moving or inserting a story does not change other hashes.
- Inside a rule group, list order is kept, because row order is part of what the author wrote.

## 4. Diff

```
diff(old, new):
    if old.hash == new.hash: return {}
    if new is leaf or old is missing: return {new.id}
    result = {}
    for id in keys(old.children) ∪ keys(new.children):
        if id not in new: result += removed(id)
        else: result += diff(old.children[id], new.children[id])
    return result
```

Cost is proportional to the changed branches, not to the size of the BRD.

## 5. Dependencies and the dirty set

Edges of the dependency graph, from user to used:

- Story to each entity, rule, flow, actor and term it names.
- Rule to its entity and to every attribute in its conditions.
- Flow to its entity, its state attribute and its actors.
- Any node to every glossary term that occurs in its text.

```
closure(changed, graph):
    dirty = changed
    repeat until stable:
        dirty += { n : n depends on some d in dirty }
    return dirty
```

A full rebuild that ignores the cache runs in the pipeline as a safety check. Its root IR hash must equal the incremental result.

## 6. Cache key

```
cache_key(node) = H(
    node.normalized_hash,
    sorted(hash of each direct dependency),
    COMPILER_VERSION, IR_SCHEMA_VERSION, GRAMMAR_VERSION,
    MODEL_VERSION if the node needed the front-end model else ""
)
```

The cache is a content-addressed store from key to IR fragment. Entries are immutable.

## 7. Parse

```
parse(node):
    for each sentence in node:
        ast = deterministic_parse(sentence)          # grammars in languages.md
        if ast: yield lower(ast, kind="stated")
        else:
            proposal = accepted_rewrite(sentence)    # stored beside the source
            if proposal: yield lower(deterministic_parse(proposal), kind="stated")
            else: yield OpenQuestion(sentence, blocking=true)
```

- `lower` resolves names to IDs, groups rule sentences with the same trigger into one decision table, and attaches provenance (`STORY-014#rules[1]`).
- The front-end model never writes IR. It only proposes source text, which a person accepts. This keeps every IR node `stated`.
- `inferred` is reserved for nodes the compiler derives itself, for example a flow transition implied by a rule. Such nodes need `confirmedBy`.

## 8. Validation passes

Passes run in this order. A pass runs only if the passes it depends on produced no errors.

| # | Pass | Check | Code |
| --- | --- | --- | --- |
| 1 | Schema | IR validates against `ir.schema.json` | `E-SCHEMA` |
| 2 | References | Every ID and path resolves; IDs are unique | `E-REF`, `E-DUP-ID` |
| 3 | Types | Both sides of a comparison have compatible types; enum values exist; bounds hold | `E-TYPE` |
| 3b | BRD coverage | Uncovered requirement; unmeasurable NFR; story with no requirement; entity or event no story uses | `E-REQ-UNCOVERED`, `E-NFR-UNMEASURABLE`, `W-STORY-NO-REQ`, `W-UNUSED-ENTITY`, `W-EVENT-NO-STORY` |
| 4 | Rule overlap | Two rows of a table can fire together with different effects | `E-RULE-OVERLAP` |
| 5 | Rule gaps | Some input in the declared domain matches no row | `E-RULE-GAP` |
| 5b | Cross-story conflicts | Two rules answer the same event with different effects for some input | `E-RULE-CONFLICT` |
| 6 | Flow | Unreachable state; non-terminal state with no exit; transition to an undeclared state | `E-FLOW-UNREACH`, `E-FLOW-DEAD`, `E-FLOW-STATE` |
| 7 | Flow and rules agree | A rule sets a state the flow has no transition to | `E-FLOW-RULE` |
| 8 | Permissions | A transition's actor lacks the action; an action has no actor | `E-PERM` |
| 9 | Contracts | An `ensures` cannot follow from the story's rules and flows; an effect can push a number outside its bounds | `E-ENSURES`, `E-BOUND` |
| 10 | Acceptance | Story without acceptance; acceptance whose `then` contradicts the rules | `E-NO-AC`, `E-AC-CONTRA` |
| 11 | Provenance | `inferred` node without `confirmedBy`; blocking open question | `E-INFERRED`, `E-FREE-TEXT` |
| 12 | Duplicates | Two rules with equal canonical form | `W-DUP-RULE` |

Passes 4, 5, 9 and 10 translate predicates to SMT and ask a solver:

```
overlap(row_i, row_j):  sat( domain ∧ when_i ∧ when_j ∧ effects_i ≠ effects_j )
gap(table):             sat( domain ∧ ¬(when_1 ∨ ... ∨ when_n) )
ensures(story):         unsat( requires ∧ rules_fire ∧ ¬ensures )
ac(case):               unsat( given ∧ rules_fire ∧ ¬then )
```

`domain` comes from attribute types, enum values and bounds, plus the `requires` of the story that owns the rule. A satisfying model is reported as a concrete counter-example. When the solver times out, the result is `W-UNKNOWN`, never a silent pass.

Diagnostic record:

```
{ code, severity, node_id, source_span, message, counter_example?, fix_hint? }
```

## 8.1 Stale stories

A requirement's prose is not compiled, so editing it cannot change any IR. The risk is a story that no longer matches the requirement it covers.

```
for story in stories where hash(story) is unchanged:
    for req in story.covers where hash(req) changed since the last build:
        stale[story] += req
```

A stale story raises `W-STALE-STORY` on every build until a person edits the story or runs `ack <project> <story>`. The list is stored in the manifest.

## 9. Early cutoff

After parsing, each IR node gets `ir_hash = H(canonical_json(node))`. Canonical JSON has sorted keys, no insignificant whitespace, and arrays in the order the schema defines. If a source node changed but its `ir_hash` did not, the edit was wording only. Nothing downstream of that node is re-emitted.

## 10. Emit

Each emitter is a pure function of the IR.

- **Agent spec**: templates over the IR, as in `languages.md` section 2. One prefix file per project, one file per story.
- **Plan**: one task per entity, flow and story; edges from the dependency graph; topological order; ties broken by ID.
- **Tests**:
  - one test per acceptance item;
  - boundary values for each numeric comparison in a rule (`v-1`, `v`, `v+1`);
  - one test per flow transition, and one per disallowed `(state, event)` pair;
  - one negative test per `requires` clause;
  - one allowed and one denied test per action.

Every output item carries `REQ -> STORY -> TASK -> TC` IDs and the source root hash.

## 11. Build manifest

```
{
  compiler_version, ir_schema_version, grammar_version, model_version,
  source_root, ir_root,
  tree: { node_id: hash },
  ir_hash: { node_id: hash },
  short_ids: { "S14": "STORY-014", "R31": "RULE-031" },
  outputs: [ { path, kind, built_from: [node_id], hash } ],
  stale: { story_id: [requirement_id] },
  approvals: [ { node_id, hash, approved_by, at } ]
}
```

An approval is valid only while the node's hash equals the approved hash.

## 12. Library interface

An implementation may also offer the compiler as a library. It differs from the command line only in where text comes from and goes to.

```
compile(model_text, brd_text?, { file_name: story_text }, previous_manifest?) -> { diagnostics, files }
```

- `files` maps the relative path of each output to its text, byte for byte what the command line writes. It is empty when there is an error.
- All files are returned on every call, also when nothing changed. The previous manifest is used only to find stale stories (section 8.1).
- A source that cannot be read (invalid YAML, a missing or repeated key, nesting deeper than 100 levels) is the diagnostic `E-SOURCE`. The command line prints the same message without a code.
- The result does not depend on the culture, the folder or the thread of the caller.

## 13. Not covered yet

- Arabic morphology beyond declared aliases, and Arabic diagnostics.
- The model-assisted rewrite of free text, the plan emitter and the test emitter (reference implementation).
- Rules over time, quantities across many records, and non-functional requirements.
- Cross-project caching and access control on the store.
