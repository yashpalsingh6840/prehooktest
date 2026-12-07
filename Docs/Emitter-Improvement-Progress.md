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
| P1.1 | DONE | wave1 | Core BulkOptions 5/5 | static ToSqlBulkCopyOptions used (SqlTransaction not fakeable) |
| P1.2 | DONE | wave1 | BranchFlush 5/5; benchmark skipped (no harness, P0.1 STOPPED) | SCD test 3 uses Historical cmd+insert; FlatFile BOM gated on overwrite && !_hasWritten |
| P1.3 | DONE | wave1 | Accumulator 21/21 | added missing using in appendix code |
| P1.6 | DONE | wave1 | FlatFile/Csv 15/15 | test uses é (plan literal was mojibake) |
| P1.10 | DONE | wave1 | Core 227/227 | generated packages now succeed on zero rows; nothing wires PipelineOptions yet (P2.4) |
| X2 | DONE | wave1 | validator 2 + hints 5 | S3 skip via IFileStore type; StorageOptions has no mode |
| P1.4 | DONE | wave1 | Core 231/231, Codegen 520/520, fixture SyntheticOleDbCommand 4/4 live | SqlCommand.PrepareAsync failed (untyped params) -> used A.3 fallback: reused command, no Prepare. null->DBNull and ScdBranch prepared path not live-verified |
| P1.5 | DONE | wave1 | Core 234/234 (mirror repo), Codegen 520/520, SyntheticErrorRedirect 3/3 | Mirror had stale comment diff on UnitOfWork.cs; Tools bytes won. Benchmark skipped (no harness) |
| P1.7 | DONE | wave1 | 15 failures -> 10 warnings test passes | in same edit as P1.5 |
| P1.8 | DONE | wave1 | Rewrite repo 237+11+7, Codegen 520/520 | goldens: only 2 FakeUnitOfWork (+1 line) |
| P1.9 | DONE | wave1 | Rewrite repo Core 252/252 incl. live Integration OPENJSON test | no ordinalRecheck flag (E.2 says none) |

## Wave 1 gate
ssisx Codegen 520, Extract 181, Expr 181, Svk 14, Cli 57 all green; Etl.Core (rewrite repo) 252 + LoadEmployees 11 + LoadReferenceData 7. RBC regenerate+build 0 err, tests 17/15/15/9/27 green. Own-code %: Package 87.6, Advanced 70.5, Exports 69.2, Legacy 94.1, Transforms 78.6 (unchanged; Wave 1 is runtime only). Mutation 14/18 (same survivors). Determinism: DETERMINISTIC (330 files). Benchmarks skipped (P0.1 STOPPED). Generated packages unchanged until Wave 2 wires options.
Open: P0.1 STOPPED; P1.4 PrepareAsync fallback; P1.10 zero-row behaviour change not yet wired (P2.4).
| P2.1 | DONE | wave2 | Codegen 530/530, Core 252, RBC build 0 err + 5 test projs green | goldens: only LoadEmployees/LoadReferenceData .cs + appsettings. Behaviour: OLE DB dest without TABLOCK now UseTableLock=false; ADO NET dests no entry |
| P2.2 | DONE | wave2 | Codegen 530/530, golden 2/2, RBC build 0 err, 84 tests green | Hit rule-11 STOP (5 stale text assertions in untouched tests); orchestrator approved updating them under autopilot. Default mode PerTask; WholePackage only if Required. No Required in corpus |
| P2.2b | DONE | wave2 | Codegen 545/545, RerunSafety 15/15, RBC build 0 err + 5 projs green | Orchestrator approved (autopilot): +1 on 49 gap-count assertions (new non-blocking RerunSafety advisory), per-line TRUNCATE match fix. Plan contradiction: SyntheticLookupNoMatchIsLive expected Safe, D10 rule gives Unsafe (asserted Unsafe). RBC: Advanced and Legacy WholePackage (OLECMD_SetFlag, FFDST_AuditTrail_APPEND) |
| P2.3 | DONE | wave2 | Codegen 545/545, SyntheticAggregate East=2/West=1 and SyntheticLookupThenAggregate Asia=1/NA=2 match dtexec, RBC 84 tests green | STOP (spec lacked source CLR type) resolved by orchestrator under autopilot: added SourceClrType/OutputClrType to aggregate specs. 4 tests updated for intended text drift. Benchmark skipped |
| P2.4 | DONE | wave2 | Run-Tests exit 0, Core 252, RBC build 0 err + 5 projs green | 6 goldens only; no emitted empty-source throw assertions found |
| P2.5 | DONE | wave2 | Run-Tests green (Codegen 549), RBC 0/0 + 84 tests, lookup fixtures live FullCache==Batched | OPEN: Batched fetch has no ORDER BY so SSIS first-duplicate-wins not guaranteed under Batched (FullCache keeps it); Auto default not exercised live; two-live-destination lookup parity shape not generatable. FixtureBuilder gained SyntheticLookupCaseProbe |
| P2.6 | PARTIAL | wave2 | Steps A/B done: IsSorted/SortKeyPosition read, StreamingMergeJoinRowSource + StreamingMergeInterleaveRowSource (7 tests, Core 259), ssisx green | STOP at Step C: plan premise (Merge Join input straight from SQL source) unreachable; planner only accepts Source->[DataConv]->Sort->MergeJoin, Sort non-nullable. Orchestrator chose to leave Step C OUT under autopilot (option b): ORDER BY uses SQL collation vs in-memory Comparer, string keys could throw 'not sorted'. Streaming runtime types exist but are not emitted. Needs user decision if wanted |
| P2.7 | DONE | wave2 | Codegen 553/553, Core 259, RBC 0/0 + tests green | Followed trigger rules (SyntheticMulticast/Aggregate have no Performance section: 2 branches, Count not CountDistinct) though plan said all three. Redirect chunk size fixed 10,000 (no Pipeline setting). CountDistinct advisory untested by fixture. Pre-existing: SyntheticMulticast generated project has 2 flat-file-destination test failures also on HEAD |
| X4 | DONE | wave2 | Codegen 553/553, Core 261 (2 flaky tests on first full run, pass on rerun), RBC 0/0 + 84 tests | Orchestrator approved (autopilot) edits to 4 step files not in plan list (DataFlow/ConditionalSplit/Multicast/Scd pass StartedAtLocal), control-flow GETDATE uses _load.StartedAtLocal. Fixtures do not discriminate local vs UTC (same date); control-flow GETDATE only text-asserted. Flaky: LookupStrategyTests.OpenJsonBatchQuery, SecondaryConnectionSqlStepTests.RunAsync_NeverTouchesTheUnitOfWork |
| X6 | DONE | wave2 | Codegen 554/554, golden regen only 2 .cs.txt | README OCP/Linux bullet skipped (X7 adds section) |

## Wave 2 gate
ssisx Expr 181, Extract 181, Svk 14, Cli 57, Codegen 554; Etl.Core (rewrite repo) 261, LoadEmployees 11, LoadReferenceData 7. RBC regenerate+build 0 err, tests green. Own-code %: Package 86.7, Advanced 69.4, Exports 70.0, Legacy 90.9, Transforms 73.8 (slightly down from Wave 0: more generated code). Mutation 14/18 after updating F1 row for the accumulator shape (P2.3 had broken the old pattern; gate showed 13/18 NOT-APPLIED before the fix). Determinism: DETERMINISTIC (333 files). Benchmarks skipped.
Open: P0.1 STOPPED; P2.6 step C deferred; P2.5 batched first-duplicate ordering; Run-MutationSuite ExpectedKillToday stale for 9 rows.
| U1 | DONE | waveU | Run-Tests green (Codegen 554), RBC 0/0 + 5 projs green, fixtures MergeJoin 6/6, UnionTwoSources 4/4, LookupThenAggregate 1/1 | Extra fix: union flat-file sink registered as FlatFileSinkCandidate. README unit column matches duplicate default names positionally (no RefId on ComponentMethodEntry). apply-tests Targets warning for Package_Legacy MulticastOutput2 predates (seen at P2.4) |
| U2 | DONE | waveU | Run-Tests green (Codegen 554), RBC 0/0 + 5 projs green (18/16/16/35/11), fixtures built+green | Error-redirect error sinks excluded from options test. SyntheticMulticast 2 pre-existing failures |
| U3 | DONE | waveU | Codegen 554, RBC 0/0 + 5 projs green, DataConversion fixture live matches dtexec, determinism 328 files | DER-references-DCONV, SCD attribute path, Merge Join DCONV left inline (not in scope). SyntheticDataConversionSplit live run not done |
| U4 | DONE | waveU | Codegen 558, SyntheticAggregate 8/8, RBC 0/0 + 5 projs green | Scope gap: no accumulator test for Aggregate grouped by Lookup-copied column (RBC AGG_ByRegion); CountDistinct/Sum/Min/Max unit-tested only |
| U5 | DONE | waveU | Codegen 558, Lookup fixtures 12/12 8/8 8/8, RBC 0/0 + 5 projs green; Package_Transforms own-code 83.1% | Scope gap: live DB run and CMD-MUTATION (F2 kill) not run, check at Wave U gate |
| U6 | DONE | waveU | Codegen 568, Sort/Merge fixtures green, RBC 0/0 + 114 tests green, goldens unchanged | Decisions: Sort ascending single-key only (descending/multi-key unevidenced); Union All README "no logic" only; no ordinal-compare change (production keeps Comparer.Default). Remerge Sort/Merge get no unit |
