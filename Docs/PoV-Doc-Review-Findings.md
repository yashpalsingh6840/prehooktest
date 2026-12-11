# Review of `SSIS-to-CSharp-PoV.docx` — findings (2026-12-07)

Method: extracted docx text, read all three diagram images, checked claims against `PoV-Consolidated-Context.md`, `PoV-Deck-Update-Prompt.md`, `PoV-Deck-Polish-Prompt.md`, `PoV-Deck-Addendum-Extract-Validate.md`, `Independent-Review-Report-2026-09-25.md`, `Emitter-Improvement-Progress.md`; compared style with the Knowledge Graph reference. Nothing was edited.

## 1. Fact check

| Claim | Status | Source |
|---|---|---|
| 14/18 caught (78%); 4/18 (22%) at first; 60% target | Verified | Progress:101; Context:293; Update-Prompt:8, 60 |
| 163 checks: 66% tool-proven, 23% human review, 0 translation bugs | Verified (arithmetic) | Addendum:210 (108/163, 38/163). "Zero" is the source's wording; see finding 3 |
| 77% resolved before human review | Verified | 108+1+16 = 125/163 = 76.7% (Addendum:210-212) |
| 82–97% own-code coverage, December run | Verified, with caveat | Progress:100: 89.9 / 82.1 / 85.3 / 97.2 / 85.4; caveat in finding 8 |
| 5.5 s extract / 4.8 s generate, 50 packages | Verified but stale | Review-Report:564 (September); ledger says benchmarks skipped (Progress:16, 96) |
| 180+ measured cases | Verified | Polish-Prompt:27-30 (181) |
| Packets 17% / 11% smaller | Verified | Polish-Prompt:39-40 |
| 9 public portfolios, built 0/0 | Verified as sourced, hedged | Update-Prompt:49-51; September runs predate Waves 1–5 |
| ~45 emitters | Verified, loosely | 45 `*Emitter*.cs` files (files, not component types) |
| 60–70 packages | Verified | Update-Prompt:34, 96 |
| 25 Sept and 12 Oct 2026 | Verified | Update-Prompt:55-56 |
| "More than 1,200 tests" | Unverified; conflicts with deck | Deck says ~1,000 (973), deliberately lowered from 1,100 (Polish-Prompt:22-23). Latest ledger sums to ~1,400 (Progress:82, 119) |
| Linux container run "scheduled, not yet recorded" | **Contradicted** | Progress:118: X9 DONE, 8 rows identical to Windows, 19/21/17/12/54 tests pass in container |
| "Matched side by side for all five" | Verified but unqualified | Update-Prompt:149: 5/5 matched, 3 byte-for-byte |

## 2. Findings

| # | Sev | Section | Issue | Evidence | Fix |
|---|---|---|---|---|---|
| 1 | High | 8 | Linux run called "scheduled, not recorded"; it was done and passed. Understates a positive result, misstates status. | Progress:118 (Progress:103 is superseded) | State that the Linux container run of Package_Exports passed with identical output and green tests. |
| 2 | High | 1, 7 | "Matched side by side for all five" omits that only 3/5 were byte-for-byte and the run used a demo database; sits next to "not run against client data" in Section 8. | Update-Prompt:149 | "5 of 5 matched (3 byte-for-byte) on a sample database with real SSIS". |
| 3 | High | 1, 7 | "No translation bug found" overstates. 38/163 (23%) still need human review; 6 on `Package` are suspected discrepancies awaiting a decision; "validator limits" is the author's analysis; validator resolved only 10 of 82 originally unverifiable findings. | Addendum:210-217; Context:185-186 | "No confirmed translation bug; 38 items await human review." Mention the 3 earlier bugs in the Exec Summary. |
| 4 | High | 7 | Headline parity results are September-era; Waves 1–5 (Dec) changed Lookup, Aggregate, Merge Join, transactions, concurrency, naming. Not stated as re-run on that code, yet presented as current. | Progress:31-38, 44-50, 58-66 | Date each result; add "validator and side-by-side not re-run on the December generator". |
| 5 | Med | 8 | Open items omit ledger-listed risks: Lookup duplicate ordering under batched fetch, partial Merge Join streaming (P2.6), 4 surviving mutants, branch coverage 50–70%. Section 3 touts the Lookup duplicate rule as measured. | Progress:35, 36, 100, 101 | Add a "known residual risks" line; qualify the Lookup claim. |
| 6 | Med | 7 | ">1,200 tests" conflicts with the verified deck figure (~1,000 / 973). Etl.Core tests are in a sibling repo mirror. | Polish-Prompt:22-23; Progress:119 | Align with deck or cite a dated count and basis. |
| 7 | Med | 6 | "5.5 s / 4.8 s" is a September pre-fix measurement shown as current; "benchmark skipped" not mentioned. | Review-Report:564; Progress:96 | Date it (Sept 2026, 50 × 341 KB, linear). |
| 8 | Med | 7 | 82–97% is line coverage only, may include coverage-loop "MoreTests"; branch coverage 50–70%. Framed as starter-test coverage. | Progress:79, 100 | Say "line coverage, includes added tests"; give branch range. |
| 9 | Med | 7 | "Every package that generated built clean" has no denominator; several portfolios generated 0, and RBC read "0 of 5 generatable" due to encrypted-secret acknowledgements. | Context:287-288; Update-Prompt:49-51 | Add "X of Y packages generated across nine portfolios". |
| 10 | Med | 1, 7 | Provenance of the five-package suite inconsistent across sources ("built to mirror client patterns" vs "real third-party portfolio"). | Addendum:202; Update-Prompt:47 | Pick one description and state its origin once. |
| 11 | Med | 1, 3 | "Clean package costs no AI" has no evidence of how many packages are clean (RBC: 48 gaps over 5 packages). No AI cost or effort figure anywhere. | Progress:99 | Give gaps-per-package average or soften. |
| 12 | Med | 5–7 | Undefined jargon: Tier 3, seam, fills, oracle-verified, work packet, coercion, own-code coverage, mutation; "seams" and "tiered gap" used before defined; Fig 2 shows "fills file", "spec.json". | Sections 1, 3, 6 | Add a glossary box or plain-word replacements on first use. |
| 13 | Med | 6 Fig 3 | Inaccurate: Original feeds only Gate 1, Generated only Gate 3, caption arrow only Gate 2; result arrows start only from Gate 2; shows 2 outcomes vs four in text. | Fig 3 vs "Four outcomes" | Redraw: both inputs into all gates; gates feed four outcomes. |
| 14 | Low | 6 Figs 1–3 | Colour convention partial: Fig 1 legend omits green/grey; Figs 2–3 have no legend; Tier 3 is red; walkthrough box floats unconnected; "unproven items" ambiguous; apply-fills step missing. | Images | One shared legend; add apply arrow. |
| 15 | Low | 7 | Review table too technical for leadership. | Section 7 table | Reduce to outcomes ("test strength 22% → 78%"). |
| 16 | Low | 7 | Typo "and and". | Section 7 | Fix. |
| 17 | Low | Style | Matches reference (numbering, em-dash lead-ins, use-case table, architecture intro, candid considerations). Deviations: long title, comparison table + boxes in Sec 3, extra Sec 7/9, missing "Challenges with…" subheading in Sec 2, last Problem bullet leans to solution. | Reference extraction | Optional tidy-ups. |
| 18 | Low | 1 | "Byte-identical output" holds for generated code; `generate.log` carries timings. | CLAUDE.md 2026-09-22 | Add "generated code" qualifier. |

## 3. Questions a sceptical executive would ask (unanswered)
- Cost and time per package versus a manual rewrite (all effort/timeline figures TBD).
- How many RBC packages need a person, and for how long (no gaps-per-package or hours-per-gap).
- Runtime behaviour: parallelism, transactions, partial failure (December changes not mentioned).
- Who signs off equivalence; the acceptance bar for retiring an SSIS package.
- Size of the first-run backlog (48 gaps on the five-package suite is a usable signal).
- AI stage run cost and data-handling position (is client XML sent to an LLM?).

## Verdict
- Numbers are almost all traceable, but the doc overclaims on proof ("no translation bug", "matched side by side") and presents pre-December results as current.
- One status item is stale and wrong (Linux run); several known open risks are missing from Section 8.
- Structure and style match the reference; main readability issues are undefined jargon and a misleading Figure 3.

## Top five fixes (priority order)
1. Reword "no translation bug found" to the evidence: no confirmed bug, 38 items awaiting review, 6 suspected discrepancies; add the 3 earlier bugs to the Exec Summary.
2. Date every result; state which were not re-run on the December generator (validator, side-by-side, nine portfolios, speed).
3. Fix Section 8: Linux run passed; add Lookup duplicate ordering, surviving mutants, 50–70% branch coverage.
4. Qualify "5 of 5 matched" (3 byte-for-byte, sample DB); add generated/total denominator for the nine portfolios; settle the suite's origin description.
5. Redraw Figure 3, add a shared legend, add a glossary for Tier / seam / fill / oracle; align test count with the deck (~1,000) or cite a dated basis.
