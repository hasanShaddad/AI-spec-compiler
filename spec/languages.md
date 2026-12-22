# Languages, version 0.1

Two languages sit on either side of the IR. People write the **source language**. The compiler writes the **agent language**. Nobody writes the agent language by hand.

Status: first draft. The grammars are small on purpose. Anything they do not cover is free text and goes to the model-assisted front end.

## 1. Source language

A project is a folder:

```
brd.yaml              the BRD: sections, requirements, non-functional requirements, scope (optional)
model.yaml            actors, entities, flows, constants, terms, Arabic aliases
stories/STORY-*.yaml  one human story per file
```

### 1.0 The BRD file

`brd.yaml` holds the business document in structured form. Its prose is kept exactly as the business wrote it, in any language. The compiler hashes it, traces it and checks coverage; it does not parse the prose.

| Key | Content |
| --- | --- |
| `id`, `title`, `version` | `BRD-<number>` and free text |
| `sections` | List of `{id: SEC-<nn>, title, text}` |
| `requirements` | List of requirement records (below) |
| `out_of_scope` | List of free-text items; passed to agents as `out` lines |

A requirement record:

| Key | Required | Content |
| --- | --- | --- |
| `id` | yes | `REQ-<number>`, never reused |
| `type` | yes | `functional`, `business_rule`, `data`, `nfr` or `constraint` |
| `text` | yes | The requirement in the business's own words |
| `section` | no | The `SEC-` it belongs to |
| `priority` | no | `must`, `should` or `could` |
| `status` | no | `active` (default) or `deferred` |
| `measure` | for `nfr` | `{metric, op, value, unit, applies_to}`; `applies_to` is an `Entity.event` or an entity |

A key that is not in these tables is reported as `W-UNKNOWN-KEY`, here and in the other source files. The [compiler logic](compiler-logic.md), section 1.2, lists the keys of all files.

What the compiler enforces:

- Every active `functional` and `business_rule` requirement is covered by at least one story (`E-REQ-UNCOVERED`).
- Every `nfr` has a measure (`E-NFR-UNMEASURABLE`). A requirement that cannot be measured is written as a `constraint`.
- A story's `covers` list names real requirements (`E-REF`).
- When a requirement's text changes and a covering story did not, the story is flagged `W-STALE-STORY` until a person edits it or acknowledges it.

Coverage is declared by people. The compiler checks that the links exist and stay current; it cannot judge whether a story truly satisfies the prose.

### 1.1 Story file

A story is one YAML file. Keys and identifiers are fixed and in English. Sentences may be English, Arabic or a mix of both; all three reduce to the same tokens (section 1.5).

| Key | Required | Content |
| --- | --- | --- |
| `id` | yes | `STORY-<number>`, assigned once, never reused |
| `title` | yes | Free text |
| `actor` | yes | Name of a declared actor |
| `goal` | yes | Free text; not parsed, kept for the human version |
| `covers` | with a BRD | List of `REQ-` IDs this story implements |
| `uses` | yes | List of entity names; the first is the story's primary entity |
| `requires` | no | List of condition sentences (1.3) |
| `rules` | yes | Map from a rule ID (`RULE-<number>`) to its list of rule sentences (1.2) |
| `ensures` | yes | List of condition sentences |
| `acceptance` | yes | List of acceptance sentences (1.4) |
| `non_goals` | no | List of free-text items |

Entities, actors, flows, constants and glossary terms live in `model.yaml` and are shared by all stories. Its keys are listed in the [compiler logic](compiler-logic.md), section 1.2.

### 1.2 Rule sentences (EARS)

```ebnf
rule        = [ trigger "," ] [ guard "," ] [ "then" ] "the system shall" response "." ;
trigger     = "When the" Actor event_verb ( "a" | "an" ) Entity ;
guard       = ( "if" | "while" | "where" ) condition ;
response    = action { "and" action } ;
action      = "set" attr "to" operand
            | "increase" attr "by" operand
            | "decrease" attr "by" operand
            | "deduct" operand "from" attr
            | "add" operand "to" attr
            | "notify" Actor
            | "create" ( "a" | "an" ) Entity ;
event_verb  = word ;            (* third person: submits, approves, rejects *)
```

The event name is the verb with its final "s" removed: `submits` gives `submit`.

The sentences listed under one rule ID form one decision table. Each sentence is one row, and all rows must share the same trigger.

### 1.3 Conditions

```ebnf
condition   = clause { ( "and" | "or" ) clause } ;
clause      = attr comparator operand
            | attr "is one of" value { "," value }
            | "The actor is" Actor
            | Actor "is notified" ;
comparator  = "is" | "is not"
            | "is greater than" | "is at least"
            | "is less than"    | "is at most" ;
operand     = value | attr ;
attr        = [ Entity "." ] name ;
value       = number | CODE | StateName | "true" | "false" ;
```

| Phrase | Operator |
| --- | --- |
| is | `==` |
| is not | `!=` |
| is greater than | `>` |
| is at least | `>=` |
| is less than | `<` |
| is at most | `<=` |
| is one of | `in` |

A condition written as a list item in `requires` or `ensures` ends with a full stop.

`and` binds tighter than `or`. Mixed use without a clear reading is a compile error, not a guess.

An unqualified attribute resolves against the story's primary entity first, then the other entities in `uses`. If two entities have the attribute, the sentence is ambiguous and is rejected with `E-AMBIG-ATTR`.

### 1.4 Acceptance sentences

```ebnf
acceptance  = "Given" assign { "and" assign } ","
              "When the" Actor event_verb ( "a" | "an" ) Entity ","
              "Then" condition "." ;
assign      = attr "is" value ;
```

### 1.5 Arabic and mixed sentences

Arabic is a first-class source language. The lexer maps English and Arabic phrases to the same tokens, and one grammar parses the result. An Arabic story and its English twin compile to the same IR.

| Token | English | Arabic |
| --- | --- | --- |
| `WHEN` | when the, when | عندما يقوم، عندما تقوم، عند قيام، عندما، عند |
| `IF` | if, while, where | اذا كان، اذا كانت، في حال كان، في حال كانت، في حال، اذا، طالما، حيث |
| `SHALL` | then the system shall, the system shall | فيجب على النظام، يجب على النظام |
| `THEN` | then | فان، اذن، عندئذ |
| `GIVEN` | given | بفرض ان، بافتراض ان، علما بان، بفرض، بافتراض |
| `SET` | set | تعيين، ضبط، جعل |
| `TO` | to | الى |
| `NOTIFY` | notify | اشعار، ابلاغ، تنبيه |
| `CREATE` | create an, create a, create | انشاء |
| `INCREASE` | increase | زيادة |
| `DECREASE` | decrease, reduce | تقليل، انقاص |
| `BY` | by | بمقدار |
| `DEDUCT` | deduct, subtract | خصم، طرح |
| `FROM` | from | من |
| `ADD` | add | اضافة |
| `AND` | and | و |
| `OR` | or | او |
| `IN` | is one of | احد القيم، احدى القيم، واحد من، ضمن |
| `NE` | is not | لا يساوي، لا تساوي، ليس، ليست |
| `GE` | is at least | اكبر من او يساوي، اكبر من او تساوي، لا يقل عن، لا تقل عن |
| `GT` | is greater than | اكبر من، يزيد عن، تزيد عن، يتجاوز، تتجاوز |
| `LE` | is at most | اقل من او يساوي، اقل من او تساوي، لا يزيد عن، لا تزيد عن، لا يتجاوز، لا تتجاوز |
| `LT` | is less than | اقل من، يقل عن، تقل عن |
| `NOTIFIED` | is notified | يتم اشعار، تم اشعار، يتم ابلاغ، تم ابلاغ |
| `ACTOR_IS` | the actor is, actor is | الفاعل هو، المستخدم هو، المنفذ هو |
| `EQ` | is | يساوي، تساوي، هو، هي، يكون، تكون |

How Arabic text is prepared before matching:

1. **Normalization.** Diacritics and tatweel are removed, alef shapes (أ إ آ) become ا, final ى becomes ي, and Arabic-Indic digits become 0-9.
2. **Aliases.** `model.yaml` gives each actor, entity, attribute, enum value, event and constant an optional `ar` list. An alias is replaced by its English identifier, longest alias first. The alias may carry the article ال, a preposition (ب، ل، ك، لل) or the conjunction و; the conjunction is kept as "and".
3. **Attached "and".** و written onto a keyword (وإشعار) is split off.
4. **Particles.** Detached ب and ل are dropped, so `بـ submit لـ LeaveRequest` reads as `submit LeaveRequest`.

English identifiers may appear directly inside Arabic sentences, so aliases are optional.

Word order follows Arabic: the trigger is "عندما يقوم <actor> ب<event> <entity>", and "is notified" is written before the actor ("يتم إشعار المدير").

Limits of this version: an alias must be written as declared (no automatic handling of feminine, dual or plural forms; list each form as an alias), comparators are infix only, and diagnostics are in English.

### 1.6 What happens to non-conforming text

A sentence that does not match is not rejected outright. It is sent to the front-end model, which proposes a conforming rewrite. The author accepts, edits or rejects it. Until then the sentence produces an `OpenQuestion` with `blocking: true`, and the build fails with `E-FREE-TEXT`.

## 2. Agent language (`.aspec`)

Design rules:

- Line-oriented, two-space indentation, one fact per line.
- Familiar tokens only: `=`, `<=`, `->`, `=>`, `&`, `|`, `in`, parentheses.
- Short IDs (`R31`, `S14`, `AC1`). The build manifest maps them to full IR IDs.
- Deterministic: the same IR always yields the same bytes. Declarations are ordered by kind, then by ID.
- Readable by an engineer for debugging, even though only the compiler writes it.

```ebnf
file      = header NL { NL | entity | actor | flow | nfr | constraint | scope | rule | story } ;
nfr       = "nfr" REQID name cmp number unit [ "on" ( action | Name ) ] NL ;
constraint= "constraint" REQID STRING NL ;
scope     = "out" [ REQID ] STRING NL ;
header    = "aspec" VERSION ( "prefix" HASH | "story" HASH "needs" HASH ) ;

entity    = "entity" Name NL { INDENT attrdef NL } ;
attrdef   = name ":" type [ "!" ] [ bound ] ;
type      = "string" | "int" | "decimal" | "bool" | "date" | "datetime"
          | "enum(" value { "," value } ")" | "ref(" Name ")" ;
bound     = ( ">=" | "<=" ) number [ ( ">=" | "<=" ) number ] ;

actor     = "actor" Name "can" action { "," action } NL ;
action    = Name "." name ;

rule      = "rule" RID "on" Name [ "when" name [ "[" Name "]" ] ] NL { INDENT ( pred | "always" ) "->" effects NL } ;
effects   = effect { ";" effect } ;
effect    = path ( "=" | "+=" | "-=" ) operand | "notify" Name | "create" Name ;

flow      = "flow" Name "." name "from" State "end" State { "," State } NL
            { INDENT State "-" name "[" Name "]->" State [ "if" pred ] NL } ;

story     = "story" SID STRING "as" Name NL
            INDENT "uses" ref { "," ref } NL
            [ INDENT "covers" REQID { "," REQID } NL ]
            [ INDENT "requires" preds NL ]
            INDENT "ensures" preds NL
            { INDENT "accept" ACID ":" assigns ";" name "=>" preds NL }
            [ INDENT "out" text { "," text } NL ] ;

preds     = pred { ";" pred } ;
pred      = term { ( "&" | "|" ) term } ;
term      = [ "!" ] ( path cmp operand
                    | path "in" "(" value { "," value } ")"
                    | "actor=" Name
                    | "notified" Name
                    | "(" pred ")" ) ;
cmp       = "=" | "!=" | "<" | "<=" | ">" | ">=" ;
assigns   = path "=" value { "," path "=" value } ;
path      = [ Name "." ] name ;
operand   = value | path ;
```

`!` after a type means required. Inside a `rule ... on X` or a `story`, an unqualified path refers to `X` or to the story's primary entity. In `preds`, `;` separates independent conditions that must all hold.

### 2.1 Shared prefix

Entities, actors, flows, non-functional requirements, constraints and scope exclusions form the shared prefix of a project (`prefix.aspec`). It is emitted once, sent first, and cached by the model provider. Each story file holds its own rules and the story block, and names the prefix it needs by hash. The prefix hash covers the prefix text only, so editing a story never changes the prefix bytes.

### 2.2 Mapping from the IR

| IR node | Agent language |
| --- | --- |
| `Entity` | `entity` block; `required: true` becomes `!` |
| `Actor` | `actor ... can ...` |
| `Rule` | `rule`; one line per row |
| `Flow` | `flow`; one line per transition |
| `Story.requires` / `ensures` | `requires` / `ensures` lines |
| `Acceptance` | `accept` line: given; event => then |
| `Story.nonGoals` | `out` line |
| `Story.covers` | `covers` line |
| `Requirement` of type `nfr` | `nfr` line in the prefix |
| `Requirement` of type `constraint` | `constraint` line in the prefix, text unchanged |
| `brd.outOfScope`, deferred requirements | `out` lines in the prefix |
| Other requirement text | Not emitted in a project; see `trace.md`. `req` line when a BRD is compiled on its own (2.3) |
| `Term` | Not emitted; terms are resolved to names before emission |
| `provenance`, hashes | Not emitted; kept in the build manifest |

### 2.3 A BRD on its own

A BRD compiled without stories (compiler-logic.md, section 12.1) gives one text. In a project, a functional requirement reaches the agent as a story; here there is none, so the requirement itself is written out:

```ebnf
header    = "aspec" VERSION "brd" HASH ;
brd       = "brd" BRDID STRING [ "version" STRING ] NL { section } { req } { nfr | constraint } { scope } ;
section   = "section" SECID STRING NL ;
req       = "req" REQID type [ priority ] [ "in" SECID ] STRING NL ;
type      = "functional" | "business_rule" | "data" ;
priority  = "must" | "should" | "could" ;
```

- `req` holds each active requirement that is not an `nfr` or a `constraint`. The text is the author's, with line breaks turned into spaces.
- `nfr`, `constraint` and `out` lines are those of the shared prefix.
- The free text of a section is not written; only its ID and title are.
- The text says what the business asked for, not how the system behaves. An agent uses it to write stories, not code.

### 2.4 Open points

- The syntax above is one candidate. The evaluation compares it with YAML and a TypeScript-like form on token count and agent accuracy, per model.
- No construct yet for time-based rules, rules over many records, or data volumes.
- Constraint text reaches the agent in its original language.
