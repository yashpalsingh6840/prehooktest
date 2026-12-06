# Emitter improvement — progress ledger
Baseline (P0): ssisx suite: Codegen 518/520 (2 golden CRLF failures: LoadEmployees AND LoadReferenceData), Extract 181, Expr 181, Svk 14, Cli 57; Etl.Core 175, LoadEmployees.Tests 11, LoadReferenceData.Tests 7; RBC own-code %: pending (wave gate); mutation pending
| Chunk | Status | Commit | Verify summary | Notes / STOP text |
|---|---|---|---|---|
| X1 | DONE | (this commit) | CMD-CORE-TEST 176/176 | S3 already case-insensitive; mirrored to SSIS_Rewrite |
| P0.2 | DONE | next | Run-Coverage.Tests PASS, Cli 57/57, fixture 5/5 | |
| P0.3 | DONE | next | DETERMINISTIC (319 files) x2 | apply-fills exit 1 on RBC not investigated |
| P0.1 | STOPPED | - | gen engine fails on SyntheticOleDbSourceTransform at 100k rows: SQL 595 'Bulk Insert with another outstanding result set should be run with XACT_ABORT on' (after 10 batches of 10k, rolled back). SyntheticConditionalSplit passed. SyntheticLookupSingle fixture is fail-on-no-match so seed's non-matching key breaks both engines. | Chunk work reverted from repo; saved in scratchpad P0.1-stopped. Real finding: bulk path with multiple batches needs XACT_ABORT (relevant to P1.x). Awaiting user decision. |
| X3 | DONE | next | build 0 err; golden 2/2 (CRLF baseline failure gone after regen); fixture 5/5; golden diff only 2 Program.cs.txt | |
| X5 | DONE | next | Core 178/178; build 0 err; golden 2/2; diff only 2 csproj.txt | |

## Wave 0 gate
Tests: ssisx all green after X3 follow-up; Etl.Core 178; RBC build 0 err, all 5 test projects green (17/15/15/9/27). Own-code line % (Etl.Core now excluded by runsettings): Package 87.6, Advanced 70.5, Exports 69.2, Legacy 94.1, Transforms 78.6. Mutation 14/18. Determinism: DETERMINISTIC (320 files). apply-fills exits 1 on RBC (open gaps; not investigated).
Open: P0.1 STOPPED (see above); Wave 1 starts without baseline perf numbers.
