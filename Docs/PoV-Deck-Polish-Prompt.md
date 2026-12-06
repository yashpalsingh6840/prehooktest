# Prompt — non-RBC polish pass on SSIS_PoV.pptx (Claude for PowerPoint)

Open `SSIS_PoV.pptx` and paste everything below the line into the Claude add-in.
RBC production results and business-value figures are NOT available yet, so leave every
`[TBD: ...]` placeholder exactly as it is.

---

## Your task

Make the small factual corrections below. Change nothing else: keep the layout, colours
(blue = deterministic tool, amber = AI with human sign-off), slide numbers and speaker-note depth.

**Rules**
- Use only the facts in this message or already in the deck. Never invent numbers.
- Do not touch any `[TBD: ...]` placeholder (slides 8 and 10).
- If a number below says "confirm", show it as an amber `[TBD: confirm ...]` rather than guessing.

## Corrections

1. **Toolkit test count, slides 8 and 9 (tiles and speaker notes).**
   Replace "~1,100 automated tests" / "~1,100 toolkit regression tests" with
   "about 1,000". Reason: 973 tests were re-verified after the final merge, all passing.
   Also check the speaker notes of both slides and the title-slide notes for "1,100" and fix.

2. **Expression engine case count, slide 5 (tile and notes).**
   The slide says "136 measured cases". That figure is stale: the measured-case corpus has
   grown since (added DATEDIFF, millisecond and other cases; the expression test suite now
   runs 181 tests). Replace "136" with "180+" in the tile, the subtitle line
   ("checked against 136 measured cases") and the notes. Keep wording otherwise identical.

3. **Slide 9, "After the fixes" tiles: date-stamp the October figures.**
   "63 / 63 generated tests pass" and "44% → 85% own-code coverage; 32–83% across all five"
   come from the October run. They were re-checked in October after the later fixes and still
   hold (63 tests pass; own-code coverage 32–83% by package). Add the words "October 2026 run"
   to each tile's caption so the date is visible. Do not change the numbers.

4. **Slide 9, "Still open" box: keep, but make the packet line precise.**
   Replace "Work-packet size: −17%, short of ..." with
   "Work-packet size: −17% (packets only; −11% counting the shared testing reference), short of the original target".
   Keep the other four items unchanged.

5. **Slide 10, business-case box.** The text is cut off in the source. Confirm it still ends with the
   `[TBD: cost of keeping SSIS ...]` and `[TBD: target timeline ...]` placeholders. Do not fill them.

## Consistency checks (report, do not fix silently)
- Slides 7 and 8 must not contradict each other ("3 bugs fixed" on slide 8 happened BEFORE the
  validator's "0 translation bugs" on slide 7). Confirm the order is explicit on both.
- "A person confirms every answer" (slide 6) must not clash with "77% resolved before human review"
  (slide 7). Confirm the wording is "before human review".

## Before you finish
List every change you made (slide, old text, new text) and every remaining `[TBD: ...]`
placeholder on the deck.
