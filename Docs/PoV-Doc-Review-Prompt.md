# Review prompt: SSIS-to-C# PoV Word document

Paste everything below the line into the reviewing model. Attach or give it read access to the files listed.

---

You are an independent reviewer. Do not trust any claim in the document, or in my summary of it, until you have checked it against the source files. Report findings only; do not edit anything.

## What you are reviewing
`D:\PoC\SSIS\Docs\SSIS-to-CSharp-PoV.docx` (6 pages, 3 diagrams, 3 tables). It is a Point-of-View document for **internal leadership** on a toolkit that migrates SSIS packages to tested C#. It was modelled on the style of `Knowledge Graph for Legacy Application 1.docx` (a concept paper: numbered sections, bold lead-in bullets, a candid limitations section).

## Source files to check facts against
- `D:\PoC\SSIS\Docs\PoV-Consolidated-Context.md` (main fact source)
- `D:\PoC\SSIS\Docs\PoV-Deck-Update-Prompt.md` and `PoV-Deck-Polish-Prompt.md` (verified deck figures)
- `D:\PoC\SSIS\Docs\Emitter-Improvement-Progress.md` (latest ledger, Wave 5 gate dated 2026-12-07)
- `D:\PoC\SSIS\Docs\Emitter-Improvement-Plan.md` (what is built vs. planned)

## Deliberate choices (do not flag these as errors)
- No RBC production results are included, on purpose. Section 7 says so.
- Roadmap effort, owner, tranche size and timeline are `[TBD]`; author names are a placeholder.
- The "AI optimize stage" in Section 9 is a proposal, not a built feature.
- CI is not listed as an open item because the user dropped it (client template repo already has CI).

## Tasks

1. **Fact check.** List every number and factual claim (test counts, 14/18 and 22%, 66/77/23/0 over 163 checks, 82–97% coverage, 5.5 s / 4.8 s for 50 packages, 180+ measured cases, 17% / 11% packet reduction, 9 portfolios, ~45 emitters, 60–70 packages, dates 25 Sept and 12 Oct 2026). For each, mark Verified / Unverified / Contradicted and cite the source file and line.
2. **Overclaim check.** Find wording that implies more than the evidence shows. In particular: "no translation bug has been found", "matched side by side for all five", "nine portfolios built with no warnings or errors", "more than 1,200 tests", and anything implying results on the client's own estate.
3. **Consistency.** Look for internal contradictions between sections (for example the review being "re-run" versus "not yet re-run") and between the document and the diagrams.
4. **Style versus the reference.** Compare with `C:\Users\yashpal.singh01\Downloads\Knowledge Graph for Legacy Application 1.docx`: heading scheme, bullet lead-ins, table look, intro sentence before the architecture diagram, and keeping solution content out of the Problem Statement. Note deviations.
5. **Audience fit.** Is it right for internal leadership: clear without jargon, enough decision-relevant content, not too technical? Flag undefined terms (for example "Tier 3", "seam", "fills", "oracle") and anything that should be shorter or cut.
6. **Diagrams.** Check each of the three diagrams for readability, accuracy against the text, and the colour convention (blue = deterministic tool, amber = AI with human sign-off).
7. **Gaps.** What would a sceptical executive ask that the document does not answer?

## Output format
A table of findings: `# | Severity (High/Med/Low) | Section | Issue | Evidence (file:line or quote) | Suggested fix`. High means a factual error or an overclaim that could mislead leadership. Finish with a three-line overall verdict and the five most important fixes in priority order.
