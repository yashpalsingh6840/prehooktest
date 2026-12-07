---
mode: agent
description: Raise a generated package's own-code coverage to the target by writing behaviour-asserting unit tests.
---
Inputs: out folder (default .\out), fills folder (default .\fills-library), package (blank = all), target (default 80).
Loop at most 3 rounds:
 1. Run: .\SsisExtractor\scripts\Run-Coverage.ps1 -GeneratePath <out>\generate
 2. Run: ssisx coverage-gaps --out <out> --target <target> [--package <p>]
 3. If no packet was written: stop, report coverage table.
 4. For each <out>\coverage-gaps\<Package>.md: read it whole, then read <out>\generate\<Package>\README.md
    method table and <out>\gaps\TESTING-API.md once. Write one test file per target method under
    <fills>\<Package>\MoreTests\, first line exactly as the packet says.
 5. Run: ssisx apply-tests --out <out> --fills <fills> --strict ; fix any reported rule violation.
 6. Run: dotnet test <out>\generate\Generated.slnx --filter Category!=Integration ; fix failing NEW tests only.
Rules: never edit anything under <out>\generate; never delete or weaken an existing test; every test asserts a
concrete value (rows written, values mapped, SQL text, routed branch, variable set); use FakeUnitOfWork /
PackageHarness / FakeRowSource / InMemoryFileStore, never a real database or file; a test that needs real I/O is
[Trait("Category","Integration")] and does not count. If a method cannot be tested without changing generated
code, list it under "Needs a seam" in the final report instead of hacking around it.
Final report: per package before/after %, tests added, "Needs a seam" list.
