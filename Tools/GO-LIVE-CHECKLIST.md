# Go-live checklist (per package)

Tick every box for a package before it goes live. A human ticks the boxes; the tool never does.

Package: ______________________   Reviewer: ______________________   Date: ______________

- [ ] 1. Gate 3: the `Validation/` harness has been run against a corpus captured from the real SSIS package at production-like volume, and it reports PASS.
- [ ] 2. The benchmark run (the `Run-Benchmark.ps1` equivalent) at the client's real row count has been done; duration and peak memory are recorded and are within the OCP limit.
- [ ] 3. Own-code coverage is at least 80%, and CI is green on both ubuntu and windows.
- [ ] 4. The AI review has no unacknowledged High finding.
- [ ] 5. Secrets live in OCP Secrets, and there are no `Password=` literals in any connection string or config file.
- [ ] 6. Linux overrides are set: FileSource folders, TimeZoneId, and AuthMode.
- [ ] 7. The transaction mode is deliberate. PerTask matches SSIS parity; WholePackage gives all-or-nothing. Every destination in the README's "Rerun safety" table is Safe, or the package runs WholePackage. A rerun after a forced mid-run failure (kill the pod during the largest flow) produces the same final table contents as a clean run.
- [ ] 8. The Lookup strategies have been reviewed against reference-table sizes.

Notes:
