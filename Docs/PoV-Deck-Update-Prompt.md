# Prompt — update the existing SSIS PoV deck (Claude for PowerPoint)

Open `SSIS_PoV.pptx` and paste everything below the line into the Claude add-in. The review
fixes from the `phase0-extractor` branch are now merged and re-verified (see below).

Before presenting:
- Replace each `[TBD: ...]` with the real figures.
- Headline numbers re-verified on the merged code (December 2026): 14 of 18 planted bugs caught
  (78%), 973 toolkit tests passing, a 0-warning build, and S3 and local generation both green.
  The 63/63 generated tests and 32–83% coverage figures are from the October runs; re-run the
  pipeline on the RBC-pattern suite if you want them fresh.

---

## Your task

Revise this deck to make it a stronger, more convincing pitch to **internal leadership**. Keep the
existing visual style, the blue/amber colour coding (blue = deterministic tool, amber = AI with
human sign-off), the slide numbers and the speaker-note depth.

Target **10 main slides plus 1 appendix slide**. Keep one takeaway headline per slide and short
slide text, and put the detail in the speaker notes.

**Rules**
- Use only the facts in this message, or facts already in the deck.
- Never invent numbers. Show any missing value as a visible amber placeholder, `[TBD: ...]`.
- Where this message contradicts the deck, this message wins. It reflects newer results.

---

## New facts to use

### Scale and evidence ladder
- **RBC's SSIS estate is about 60–70 packages.** Use this as the denominator for the scale-up ask.
- **Evidence comes from three levels:**
  1. **2 real RBC production packages** run end to end on the RBC side, with promising results.
     Placeholders:
     - `[TBD: what the 2 packages do, size and notable components]`
     - `[TBD: generated with zero blocking gaps? gaps by tier]`
     - `[TBD: build and test result]`
     - `[TBD: validation or side-by-side result, if run]`
     - `[TBD: time taken]`
     - `[TBD: RBC team quote or headline finding]`
  2. **A 5-package RBC-pattern suite.** We built these packages to replicate RBC production
     patterns (for example disabled converters, cross-database writes, fixed-width imports,
     Lookups, Script Tasks, Merge Join, SCD-style flows), then ran everything on them. This is the
     same suite the deck currently calls a "third-party portfolio". **Rename it everywhere** to
     "5-package RBC-pattern suite".
  3. **Breadth: 9 public GitHub SSIS portfolios.** All generated code built with 0 warnings and
     0 errors. Every unsupported shape was reported by name, with no crashes and no silent guesses.

### The independent review: found, then fixed
This replaces slide 9's "to-do" framing.

An independent review on 25 September 2026 found five issues. **The fix plan (18 phases) was
completed by 12 October 2026.**

| Finding (Sept) | What we did | Result now |
|---|---|---|
| Generated tests caught only **4 of 18** planted bugs (22%) | Deterministic test strengthening: distinct values per column, tests of the measured coercion rules, exact file-layout checks, per-branch router tests, fakeable data sources so the full package run is tested | **14 of 18 caught (78%)**, beating the >60% target |
| Three edge cases could give silent wrong output | Each is now reported as a named gap | Closed in the fix plan |
| Some pipeline scripts under-reported or stopped early | Exit codes and reporting fixed | Closed |
| Work-packet text heavily duplicated | Shared testing reference written once per run; packets trimmed | Packet text **17% smaller** |
| Some packets sent the AI elsewhere for context | Packets made self-contained | Closed |
| *(Maintainability)* | Largest generator file split into a dispatch table, proven byte-identical across 85 test packages | Done |

- **After the fixes, the RBC-pattern suite** regenerated with a 0-warning / 0-error build, and
  **all 63 generated tests pass**.
- **One package's own-code coverage rose from 44% to 85%.** Across the five packages, own-code
  coverage ranges from **32% to 83%**. The lower ones are explained by design: ported Script Task
  logic and real file I/O must be tested against a real environment, not faked.
- **The toolkit's own regression suite is about 1,000 automated tests** (973 re-verified after the
  merge), all green.

**Still open, to be stated honestly:**
- re-run the independent review on the merged toolkit to confirm the fixes
- add CI to the toolkit repo (none today)
- remove a coverage blocker for Lookup-heavy packages (63% on one package)
- rotate two passwords that leaked into git history
- the work-packet size target was not fully reached (−17% against a deeper goal)

### Why not a manual rewrite, or just asking an LLM to convert it?
Use this for a new comparison slide. Qualitative only, no invented numbers.

| | Manual rewrite | LLM-only conversion | Our toolkit |
|---|---|---|---|
| Same input gives same output | No | No: output varies run to run | **Yes, deterministic** |
| Undocumented SSIS rules | Engineers guess | The model guesses, and a wrong guess still compiles | **Measured on the real SSIS engine and reproduced** |
| When it cannot translate something | Varies by engineer | Can fill gaps with plausible but wrong code | **Reports a named gap; never guesses** |
| Tests | Written by hand, if at all | Not systematic | **Starter test project generated for every package** |
| Proof of equivalence | Manual review | Self-reported | **Independent validator in another language, 3 gates** |
| AI cost | n/a | Every line of every package | **Only the gaps; a clean package costs 0 AI tokens** |
| Audit trail | Weak | Weak | **Every AI/human decision hash-stamped and tracked in git** |

### Business value (placeholders until confirmed)
- **Estate:** about 60–70 RBC SSIS packages.
- **Speed:** the deterministic engine extracts about 50 large packages in about 5.5 s and
  generates them in about 4.8 s. Engineering effort shifts from rewriting to reviewing a short
  list of gaps.
- `[TBD: estimated manual effort per package]` vs `[TBD: effort per package with the toolkit]`.
- `[TBD: cost of keeping SSIS: Windows/SSDT build, SSISDB hosting, licences]`.
- `[TBD: target timeline for the full estate]`.

---

## Slide-by-slide changes

1. **Title.**
   - Subtitle: "Proven on 2 RBC production packages and a 5-package RBC-pattern suite."
   - Change "Tested C# on .NET 10" to "Tested C# on .NET 8 or .NET 10". Both targets produced
     byte-identical data in a real run.
   - Notes: update the ask (see slide 10).

2. **Problem.**
   - Add the RBC context: "about 60–70 SSIS packages to modernise."
   - Keep the four hidden-rule "?" boxes, and add a footer pointing to slide 4: "We measured
     every one of these."

3. **New comparison slide: "Why not a manual rewrite, or an LLM alone?"** Use the table above,
   shown as three columns with ticks and crosses. Headline idea: "Only a deterministic engine
   with targeted AI gives repeatable, provable output."
   - Then renumber: the existing pipeline slide becomes slide 4, and so on.

4. **Pipeline (was slide 3).** Keep it. If space is tight, shrink the "what one screen shows"
   panel.

5. **Engine (was slide 4).**
   - Replace the "0 items silently dropped" tile with "Unknown XML kept and reported".
   - Close the loop on the slide-2 questions in a small "measured answers" strip:
     - floats round half-to-even
     - Lookup keeps the first duplicate
     - Merge Join codes are 0 = Full, 1 = Left, 2 = Inner
     - tasks after a disabled task still run

6. **AI gap model (was slide 5).** No change.

7. **Validation (was slides 6 and 7, merged).**
   - Keep the left/right three-gate diagram and the "we don't grade our own homework" callout.
   - Fold in the three key numbers: 66% proven by the gates alone, 0 translation bugs, 23% need
     human investigation.
   - Change "77% resolved without a human" to "**77% resolved before human review**". It must not
     contradict "a person confirms every AI answer".
   - Label the data "5-package RBC-pattern suite".
   - Move the per-package breakdown into the speaker notes.

8. **Evidence ladder (was slide 8).** Three tiers, top to bottom:
   - **RBC production:** 2 packages, with the TBD tiles above.
   - **RBC-pattern suite:**
     - side by side with real SSIS on the same database: 5 of 5 matched, 3 byte-for-byte on the
       first run
     - the 3 bugs that run exposed were fixed
     - afterwards, the independent validator found 0 translation bugs
     - build 0/0, 63/63 tests pass
   - **Breadth:** 9 GitHub portfolios, ~1,000 toolkit tests, about 5.5 s to extract 50 packages.

   Make the order explicit: bugs were found by the side-by-side run and fixed *before* validation.
   That resolves the "3 bugs" vs "0 bugs" tension.

9. **Independent review (was slide 9).**
   - New headline idea: "An independent review found five issues; we fixed them in about two
     weeks."
   - Use the found → did → result table above, with a big-number callout: **22% → 78%** of
     planted bugs caught.
   - Add a small "Still open" box with the five honest items above.

10. **The ask (was slide 10).** Three steps:
    1. **Confirm:** re-run the independent review on the merged toolkit and add CI.
       `[TBD: effort, owner]`
    2. **Scale on RBC:** run the next tranche of `[TBD: number]` of the ~60–70 packages, including
       a side-by-side parity run against real SSIS output. `[TBD: timeline]`
    3. **Package the offering** for other clients with SSIS estates. It already runs with GitHub
       Copilot and Claude Code, has a no-AI PowerShell pipeline for CI, and ships a
       self-contained survey `.exe` clients can run themselves.

    Replace the success measures (the >60% target is already met):
    - `[TBD: %]` of the RBC tranche generated with zero blocking gaps
    - side-by-side parity with real SSIS output on the tranche
    - bug-catch rate held at **≥78%**
    - `[TBD: effort per package vs manual]`

11. **Appendix (unchanged).** Add a ".NET 8 or .NET 10" note.

---

## Before you finish
- Check slides 7 and 8 no longer contradict each other ("3 bugs fixed" vs "0 bugs found") or
  slide 6 ("a person confirms every answer").
- List every remaining `[TBD: ...]` placeholder and any content you cut for space.
