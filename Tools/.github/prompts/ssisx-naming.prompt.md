---
mode: agent
description: Propose readable domain names for components from the naming packet, into fills/<Package>.naming.json. Never edits .cs and never sets confirmedBy.
---

# ssisx: propose component names (naming.json)

- **Package:** `${input:package:Package name, e.g. the folder name under out/naming/}`
- **Output folder:** `${input:out:The --out folder of the generate run}`
- **Fills folder:** `${input:fills:The durable --fills folder, e.g. ..\fills-library}`

## What this does

`ssisx generate` (domain is the default; `--naming ssis` opts out) writes `<out>/naming/<Package>.naming-packet.md`. The packet lists every
component with the name the generator would use today, its insight sentence, its output columns and its
evidence hash. You propose a better PascalCase name for each component that needs one, and write it into
`<fills>/<Package>.naming.json`. A later `generate` applies it.

## Rules (all of them)

1. **Read the packet first.** It is the only input. Do not open the generated `.cs` files to decide names.
2. **Propose only.** Leave `confirmedBy` as an EMPTY string `""` in every entry you write. A human sets it.
   An entry with an empty `confirmedBy` is reported Unconfirmed and changes nothing. That is correct.
3. **Never edit a `.cs` file**, in `<out>/generate/` or anywhere else. Names come only from `naming.json`.
4. **Copy `evidenceSha256` verbatim** from that component's row or section in the packet. Never invent or
   recompute a hash. A mismatch later reports the entry Stale, which is the intended safety.
5. **The identifier** must be PascalCase, a valid C# identifier (letters, digits, underscore; no spaces,
   hyphens or punctuation), and must NOT be a C# keyword (`class`, `string`, `event`, ...). Keep it short and
   domain-meaningful: `CustomerEnrichment`, not `DerivedColumnForCustomerEnrichedOutput`.
6. **One identifier per component, and no two components may share one identifier.** A duplicate is reported
   Collision, and the first entry in the file wins.
7. **Skip components marked "cannot override (name shared)"** in the packet. An override by name cannot tell
   two same-named components apart.
8. **Leave out what you are not sure of.** No entry is better than a guessed one. Components you skip keep their
   derived name.
9. **`summary`** is optional: one plain sentence saying what the component does, from the insight sentence.
10. Only **`names`** keys that appear in the packet's table are valid. Use the component name exactly as printed.

## File shape

```json
{
  "names": {
    "<SSIS component name, exactly as in the packet>": {
      "identifier": "CustomerEnrichment",
      "summary": "Derives the enriched customer row used by the warehouse load.",
      "proposedBy": "copilot",
      "confirmedBy": "",
      "evidenceSha256": "<copied from the packet>"
    }
  }
}
```

Write to `<fills>/<Package>.naming.json`. If the file exists, keep entries you did not change, and do not
modify an entry whose `confirmedBy` is already set by a human (their confirmation is theirs to keep).

## Then

Ask the user to re-run:

```
ssisx generate --input <input> --recursive --out <out> --naming domain --fills "<fills>" --etl-core Tools\Etl.Core
```

and to read the **Component names from naming.json** section of `generate-report.md`. Every entry should read
Applied after a human confirms it, and each Unconfirmed, Invalid, Collision or Stale entry has a one-line reason.
A Stale entry means the component changed since the name was chosen. Re-read the packet and propose the name
again with the new hash and `confirmedBy` empty, so a human confirms it against the current component.
