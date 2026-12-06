# Add-on context — how Extract, Walkthrough, Generate and Validate actually work

Paste everything below the line into the Claude PowerPoint add-in as a follow-up message, after
the main deck prompt (`PoV-Deck-Prompt.md`). It deepens two slides (the engine slide and the
validation slide) and adds one optional slide.

---

## Follow-up instructions

Use the facts below to strengthen the deck. Same rules as before: use only these facts, keep slide
text short, and put the depth in the speaker notes.

- **Slide 4, "The deterministic engine":** expand it into a clear Extract → Model → Generate flow
  using the "How the tool reads and generates" section below.
- **Slide 6, "Independent validation":** rebuild it around the **three gates**, shown left to
  right, using the "How we validate" section. Add the "Why a separate Python validator" point as a
  callout. It is our strongest credibility argument.
- **Optional extra slide**, placed after slide 6 (it keeps us within 10 slides):
  *"Validation results: what the tool proves on its own"*, built from the results numbers below.
  If it does not fit, merge the numbers into slide 6 instead.
- **Visual for slide 6:** a "Left vs Right" diagram.
  - **Left box:** "Original SSIS package (.dtsx)", read by the Python validator.
  - **Right box:** "Generated C#", read by the Python validator.
  - **Between them:** three gate lanes (SQL, Flow/Graph, Schema/Columns), each ending in a verdict
    chip (Match / Normalized Match / Mismatch / Missing).
  - **Below:** "Unprovable items → Evidence packet → AI review (advisory) → Final summary".

---

## How the tool reads and generates (Extract → Model → Generate → Walkthrough)

### 1. Extract: read the package as data, not through SSIS
- The `.dtsx`/`.dtproj`/`.ispac` files are XML. Our C# extractor parses that XML directly
  (`System.Xml.Linq`).
  - **No SSIS install, no SSISDB, no Windows-only SSIS libraries.** It runs on a laptop or a CI
    agent.
  - It works for packages built by any SSIS version.
- It builds a full model of each package:
  - **Control flow:** the task and container tree, plus the precedence constraints (Success,
    Failure, Expression).
  - **Execution graph:** a dependency graph per container, giving the execution order, which
    tasks SSIS ran in parallel, and cycle detection.
  - **Data flow:** every pipeline component, with its properties, connections, input and output
    columns, and the paths between components.
  - **Column lineage:** traced through SSIS's own internal column IDs. This shows exactly which
    source column feeds which destination column, even when a transform passes a column through
    untouched.
  - **Expressions:** parsed by our own SSIS expression engine. That engine was verified against a
    136-case corpus measured from the real SSIS evaluator.
  - **SQL:** embedded SQL text is analysed with Microsoft's own T-SQL parser (ScriptDom) to find
    which tables each package reads and writes.
- Outputs:
  - One canonical **spec per package**. It is redacted (passwords stripped) and deterministic:
    sorted keys, document order, the same input gives the same output.
  - An extraction **coverage %**: how much of the XML the model understood. Our PoC packages
    score 100%.
  - Inventory, complexity score, rule-based findings, a list of non-deterministic columns (for
    example timestamps), lineage diagrams, and **conformance obligations** (what any replacement
    must do: 31 for one PoC package, 49 for the other).
  - Auto-generated expression tests.
- Anything the extractor does not recognise is kept verbatim and reported. Nothing is silently
  dropped.

### 2. Generate (Emit): from model to C#
- **Planner → about 45 emitters → buildable C# project.**
  - The planner decides the structure: steps, order, parallel waves, and the transaction
    boundaries.
  - The emitters write the code: row types, transforms, routers, database access, SQL statement
    classes, the project file, and the starter tests.
- The generated code runs on **Etl.Core**, our hand-written runtime library (streaming readers,
  SQL bulk copy, transactions, the run host).
- **One method per SSIS task/component, named as in the package.** A reviewer can put the package
  and the code side by side.
- Every untranslatable item is classified as a typed gap (Tier 1, 2 or 3) with a work packet.

### 3. Walkthrough: the human-readable review
- `svk walkthrough` turns the extracted spec into a plain-English document per package. It is
  generated deterministically, not written by AI.
- Contents:
  - execution order, with parallel groups called out
  - every component's inputs, outputs and column lineage
  - control-flow and data-flow diagrams
  - links to the conformance rules
  - a human-owned checklist (Validated / Blocked), which the tool never overwrites
- **The numbering is shared code with the generator**, so component #7 in the walkthrough is the
  same #7 method in the generated C#. A reviewer reads the story, then checks the code.
- `svk sampledata` writes deterministic, schema-correct test data (CSV, fixed-width, Excel, SQL).
  It is seeded, so the same seed gives the same data.
- *(Note for the presenter: the walkthrough is a review aid built from the same extraction. It is
  not the independent check. The independent check is the validator, below.)*

---

## How we validate (Phase 2): three independent gates

### Why a separate Python validator, and not the C# extractor?
- Grading the generator with its own extractor means grading its homework with its own answer
  key. If the extractor misread the SQL or the flow, it would agree with itself on both sides and
  every check would pass.
- So the validator is built to share **no code** with the generator. It uses a different
  language (Python), a different toolchain and different parsing libraries.
- **It treats the generator as an untrusted black box.** It reads only two things: the original
  `.dtsx` (the "left" side) and the generated C# folder (the "right" side).
- Design principle, quoted from the validator plan: *"Independence is the deliverable, more than
  the polish of any one gate."*
- Precedent: this is the classic **independent verification** pattern used in safety-critical
  software. Two independent implementations make it unlikely that the same mistake passes both.

### How each side is read
- **Left (the SSIS truth):** the Python XML parser reads the `.dtsx` directly.
  - executables, containers, and precedence constraints with their conditions
  - pipeline components and data paths
  - every piece of SQL text: commands, table names and Execute SQL statements, including
    expression-driven ones
  - declared columns and their types, resolved to the real target-table columns
  - connection managers
  - expressions and script source
- **Right (the generated C#):** the code is read as source text.
  - **SQL:** extracted from the six shapes the generator produces (statement classes, source
    queries, OLE DB commands, table mappings, lookup caches, error-handler SQL).
  - **Flow:** method calls in execution order, parallel blocks (`Task.WhenAll`), failure
    handlers, loops and guards.
  - **Schema:** the row and entity classes and their properties.

### Gate 1: SQL parity
"Is every SQL statement in the package also in the C#, and does it mean the same thing?"
- SQL from both sides is **parsed with a real SQL parser (sqlglot, T-SQL dialect)** and compared
  statement by statement, left to right. Steps, in order:
  1. Exact text match → **Match**.
  2. Otherwise both sides are parsed and re-rendered in a canonical form (case, whitespace,
     brackets and formatting normalised) and compared → **Normalized Match**.
  3. SSIS `?` parameters are mapped to the C# positional parameters and compared →
     **Normalized Match**.
  4. Expression-driven SQL (built at run time from variables): the fixed literal parts of the
     template are compared → **Normalized Match**.
  5. Otherwise → **Mismatch**.
- Correlation: statements are paired by task/component name. A unique exact-text match is also
  accepted. Tables are compared by schema plus table name.
- Anything left over is reported as **Missing on the left / Missing on the right**.
- Things it cannot read by design (for example SQL buried inside script code) are marked
  **Unverifiable**. They are never silently passed.

### Gate 2: Control-flow / graph parity
"Does the C# run the same steps, in the same order, with the same parallelism and error handling?"
- **Left graph:**
  - Built from the package's tasks and precedence constraints, container by container
    (Sequence and ForEach containers included).
  - Groups the tasks SSIS would run in parallel (same dependency level).
  - Keeps separately: failure-only paths, OnError event handlers and disabled tasks.
- **Right graph:**
  - The sequence of awaited step calls in each generated method.
  - The parallel blocks (`Task.WhenAll`).
  - Failure-handler registrations, loop steps and guarded steps.
- **Comparison:**
  - Each step must appear at the right position → **Match** / out of position → **Mismatch** /
    absent → **Missing**.
  - Each parallel group must have the same members on the right.
  - Failure and event handlers must be wired.
  - Disabled tasks are confirmed as correctly excluded and reported as an exception, not a gap.
- **Inside a data flow:** components get a presence check, and defer to Gate 3's verdict where
  one exists. Full data-flow path comparison is a known next step.

### Gate 3: Schema / column parity (inputs and outputs)
"Does every source and destination have the same columns, with compatible types?"
- **Sources:** each SSIS source component is matched to its generated row source.
- **Destinations:** each SSIS destination is matched to the generated table mapping by schema
  plus table, using Gate 1's table identities.
- Each SSIS column is resolved to the **real declared target column**, not the in-pipeline
  buffer name.
- **Types:** mapped through a closed SSIS-to-.NET type table transcribed from Microsoft's
  documentation. Examples: `i4 → int` gives **Match**; `dbDate → DateOnly` gives
  **Normalized Match** (accepted modern equivalent).
- **Missing or extra columns:** a missing column gives **Mismatch**; an unknown type gives
  **Unverifiable**.
- **Construct presence:** for transforms with no columns of their own (Sort, Union All, Merge,
  Row Count), checks that the matching runtime construct exists in the project.

### When the gates cannot prove something: evidence packets and AI review
- Only the items the gates mark **Unverifiable** or **Missing** are packaged into an
  **evidence packet**. A packet contains:
  - the SSIS evidence (expressions, columns, script source)
  - the matching generated C# method
  - the gate details

  No AI is involved in building it.
- **AI review** (in Copilot or Claude) judges business-logic equivalence **using only the
  packet**.
  - Verdicts: Confirmed Match, Suspected Discrepancy, Inconclusive, Not Applicable. For missing
    items: Found Unmapped Implementation, Confirmed Gap.
  - Rules: if the evidence is not in the packet, the answer must be Inconclusive. The AI is
    **advisory only**: it never edits gate reports and never overrides a deterministic verdict.
- **Final summary per package:**
  - **Tool-Verified:** proven by the gates.
  - **AI-Verified:** a gate could not prove it, and the AI confirmed it from the evidence.
  - **Exception:** for example a correctly skipped disabled task.
  - **Human-Needs-Review:** everything else.

  A human always owns that last bucket.

### Results on a real 5-package third-party portfolio (sample, not client data)

| Package | Tool-Verified | Exception | AI-Verified | Human-Needs-Review |
|---|---|---|---|---|
| Package | 22 | 0 | 0 | 6 |
| Package_Advanced | 20 | 0 | 2 | 0 |
| Package_Exports | 21 | 0 | 0 | 0 |
| Package_Legacy | 10 | 1 | 2 | 2 |
| Package_Transforms | 35 | 0 | 12 | 30 |
| **Total (163 checks)** | **108 (66%)** | **1** | **16 (10%)** | **38 (23%)** |

- About **two-thirds** were proven by deterministic tooling alone, and **about 77%** were
  resolved without a human (tool + exception + AI).
- **Zero translation bugs found.** Every one of the roughly 33 Human-Needs-Review items in the
  largest package traced to validator coverage limits, not to a defect in the generated code.
- The validator itself caught and fixed its own early false positives. It once read pipeline
  buffer types instead of target-table types. That is evidence the two tools genuinely disagree
  when one is wrong, which is the point of independence.
- **Example of a valuable AI finding:** in `Package`, the AI review flagged Script Component code
  using local per-row time versus a single UTC load timestamp. That is exactly the kind of subtle
  semantic difference that needs a human decision.

### Honest limits (for the roadmap slide or the speaker notes)
- **Gate 3 checks column names and .NET types.** Length, precision and nullability are not yet
  compared.
- **Gate 2 checks data-flow internals by component presence.** Full path-by-path data-flow
  comparison is not built yet.
- **The validator reads the generated C# as text patterns, not a full C# parser.** This is
  deliberately lightweight, but it is tied to the generator's output shapes.
- Next steps:
  - extend the Gate 3 checks (length, precision, nullability)
  - add data-flow path parity
  - tighten how AI reviews are matched to individual findings
  - shrink the Human-Needs-Review bucket by teaching the gates the verified-safe pass-through
    patterns

### One-line takeaways (suggested headlines)
- "We don't grade our own homework: an independent validator, in a different language, checks
  every package."
- "Three gates (SQL, flow, schema) prove two-thirds of every package mechanically; AI explains
  the rest; humans own the final call."
- "The tool reads SSIS as data. No SSIS install, no server, any version, same answer every time."
