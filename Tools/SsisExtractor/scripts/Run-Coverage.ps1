<#
.SYNOPSIS
  Runs every generated `{Package}.Tests` project's UNIT tests (every test except those tagged
  Category=Integration, which need a real database or real files) with code-coverage
  collection, and writes one combined coverage-report.md next to the generated solution.

.DESCRIPTION
  Every generated `{Package}.Tests.csproj` already references `coverlet.collector` (wired in by
  `ssisx generate` itself, `TestProjectEmitter.cs`/`GenerateCommand.BuildDirectoryPackagesProps`),
  so `dotnet test --collect:"XPlat Code Coverage"` works out of the box with no manual patching.
  This script just runs it per package, parses each `coverage.cobertura.xml` (plain XML, no
  external tool needed), and reports line/branch coverage split into "this package's own
  generated code" vs. "the shared Etl.Core library" -- the blended total is dragged down by
  Etl.Core's own infrastructure (SQL bulk-copy paths, Excel readers, ...) that a starter test
  suite was never meant to fully exercise, so the split is the more honest number.

  Only ever ADDS files under each project's own `TestResults\` folder -- never deletes anything.
  If a project has been tested before, `TestResults\` may already hold older runs; this script
  picks the MOST RECENTLY WRITTEN `coverage.cobertura.xml` per project rather than clearing
  anything out first, so re-running this is always safe and never destructive.

.PARAMETER GeneratedRoot
  The `generate` folder produced by `ssisx generate --out <dir>` (i.e. `<out>\generate`,
  the folder containing `Generated.slnx`).

.PARAMETER Package
  Optional: only these packages' own `.Tests` projects (repeatable). Default: every
  `*.Tests\*.Tests.csproj` found directly under -GeneratedRoot.

.PARAMETER Configuration
  Build configuration to test. Default: Release.

.EXAMPLE
  .\Run-Coverage.ps1 -GeneratedRoot D:\tmp\sandeep-e2e\gen\generate

.EXAMPLE
  .\Run-Coverage.ps1 -GeneratedRoot D:\tmp\sandeep-e2e\gen\generate -Package Package_Advanced,Package_Legacy

.NOTES
  Exit codes: 0 = every test project passed; 1 = at least one test project failed; 4 = -Threshold
  given and a package's own-code line % is below it (checked only when no test failed); 2 = no
  `{Package}.Tests.csproj` exists at all (or none matched -Package) -- expected, not an error,
  whenever 0 packages fully generated a wired Program.cs (every flow in the portfolio was blocked
  on a Tier-3/unfilled-seam gap). This is a plain exit code, never a terminating error -- a caller
  invoking this via `& Run-Coverage.ps1 ...` from another script must not have that script's own
  execution aborted just because there was nothing to cover.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $GeneratedRoot,

    [string[]] $Package,

    [string] $Configuration = 'Release',

    # P0.2 (D1): when > 0, exit 4 if any package's own-generated-code line % is below it.
    [double] $Threshold = 0
)

# Deliberately NOT 'Stop': a native command's stderr (e.g. dotnet test's own [FAIL] lines,
# which are expected, handled output here, not a script error) would otherwise be upgraded
# into a terminating exception. Fatal checks below use Write-Error -ErrorAction Stop explicitly.
$ErrorActionPreference = 'Continue'

if (-not (Test-Path $GeneratedRoot)) { Write-Error "GeneratedRoot not found: $GeneratedRoot" -ErrorAction Stop }
$GeneratedRoot = (Resolve-Path $GeneratedRoot).Path

# Phase 3.1 (R2): read the project list from Generated.slnx itself, not a filesystem glob -- a
# stale *.Tests.csproj left on disk from a renamed/removed package (ssisx generate now cleans a
# package's OWN prior output, but a whole folder for a package no longer generated at all is
# reported, not deleted -- see GenerateCommand.ReportStalePackageFolders) must not be picked up
# here and tested against code that no longer matches what ssisx actually produced this run.
$slnxPath = Join-Path $GeneratedRoot 'Generated.slnx'
if (-not (Test-Path $slnxPath)) { Write-Error "Generated.slnx not found under $GeneratedRoot -- run 'ssisx generate' first." -ErrorAction Stop }
[xml]$slnx = Get-Content $slnxPath -Raw
$testProjects = $slnx.SelectNodes('//Project') |
    Where-Object { $_.Path -like '*.Tests/*.Tests.csproj' } |
    ForEach-Object { Get-Item (Join-Path $GeneratedRoot ($_.Path -replace '/', '\')) }

if ($Package) {
    # Normalize by splitting every element on ',' too, not just joining -- when this script (or
    # Run-Pipeline.ps1, which forwards -Package straight through) is invoked via `powershell -File`
    # with a comma-joined value (e.g. `-Package Package_Advanced,Package_Transforms`), PowerShell's
    # own argument parser does NOT reliably split that into a multi-element array for a [string[]]
    # parameter the way it would from an interactive prompt -- it can bind the whole comma-joined
    # text as ONE array element instead. An exact `-contains` match against that then silently
    # matches nothing. Splitting defensively here handles both shapes correctly either way.
    $requestedPackages = $Package | ForEach-Object { $_ -split ',' } | Where-Object { $_ }
    $testProjects = $testProjects | Where-Object {
        $pkgName = $_.BaseName -replace '\.Tests$', ''
        $requestedPackages -contains $pkgName
    }
}

if (-not $testProjects) {
    # Deliberately NOT -ErrorAction Stop, and deliberately not treated as a failure (exit 1) --
    # this happens whenever 0 packages in the portfolio fully generated a wired Program.cs (every
    # flow blocked on a Tier-3 gap or an unfilled seam), which is a normal, expected outcome for a
    # real-world portfolio, not a script error. A caller invoking this script via `& ...` (e.g.
    # Run-Pipeline.ps1) must be able to read this exit code and continue -- a terminating error
    # here would otherwise unwind out of that `&` call and kill the CALLER's own script too,
    # before it ever reaches its own final summary. Still writes a coverage-report.md (below,
    # with an empty $rows) so a reader has one consistent file to check regardless of outcome.
    Write-Warning "No {Package}.Tests.csproj found directly under $GeneratedRoot (or none matched -Package) -- nothing to test or cover. Expected when 0 packages fully generated; see generate-report.md for why."
    $reportPath = Join-Path $GeneratedRoot 'coverage-report.md'
    Set-Content -Path $reportPath -Value (@(
        '# Code coverage report',
        '',
        "No ``{Package}.Tests.csproj`` was found under ``$GeneratedRoot``$(if ($Package) { " (or none matched -Package $($Package -join ','))" }) -- nothing to test or cover.",
        '',
        'This means 0 packages in this portfolio fully generated a wired `Program.cs` (every flow was',
        'blocked on a Tier-3 gap or an unfilled Tier-1/2 seam). See `generate-report.md` in this same',
        'folder for why. This is not a script failure.'
    ) -join "`r`n") -Encoding utf8
    Write-Host "Coverage report written: $reportPath" -ForegroundColor Green
    exit 2
}

$rows = @()
foreach ($proj in $testProjects) {
    $pkgName = $proj.BaseName -replace '\.Tests$', ''
    Write-Host ""
    Write-Host "=== $pkgName ===" -ForegroundColor Cyan

    $runStartUtc = [DateTime]::UtcNow
    # P0.2: the generated solution ships coverage.runsettings (ssisx generate); use it when present.
    $settingsArgs = @()
    $runSettingsPath = Join-Path $GeneratedRoot 'coverage.runsettings'
    if (Test-Path $runSettingsPath) { $settingsArgs = @('--settings', $runSettingsPath) }
    & dotnet test $proj.FullName -c $Configuration -nodeReuse:false --filter 'Category!=Integration' --collect:"XPlat Code Coverage" @settingsArgs |
        ForEach-Object { Write-Host $_ }
    $testExit = $LASTEXITCODE

    $resultsDir = Join-Path $proj.Directory.FullName 'TestResults'
    $coverageFile = $null
    if (Test-Path $resultsDir) {
        # Only a file THIS run produced -- an older TestResults\ folder from a prior run (this
        # script never deletes one, by design) can otherwise be picked up instead, showing stale
        # percentages next to a run that just failed before ever reaching coverage collection.
        $coverageFile = Get-ChildItem -Path $resultsDir -Filter 'coverage.cobertura.xml' -Recurse |
            Where-Object { $_.LastWriteTimeUtc -ge $runStartUtc } |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    }

    if (-not $coverageFile) {
        Write-Warning "$pkgName -- no coverage.cobertura.xml produced (test run may have failed before collection)."
        $rows += [pscustomobject]@{ Package = $pkgName; TestExit = $testExit; LinePct = $null; BranchPct = $null; OwnPct = $null; CorePct = $null }
        continue
    }

    [xml]$cov = Get-Content $coverageFile.FullName -Raw
    $lineRate = [double]$cov.coverage.'line-rate'
    $branchRate = [double]$cov.coverage.'branch-rate'

    $ownCovered = 0; $ownValid = 0; $coreCovered = 0; $coreValid = 0
    foreach ($class in $cov.SelectNodes('//class')) {
        $isCore = $class.filename -match 'Etl\.Core'
        $lines = $class.SelectNodes('lines/line')
        $valid = $lines.Count
        # @(...) : a Where-Object result with exactly one match is unwrapped to a bare element
        # with no .Count member (PowerShell 5.1) -- silently reading $null as the covered count
        # for a class with exactly 1 covered line, understating its own coverage. Same bug as R4.
        $covered = @($lines | Where-Object { [int]$_.hits -gt 0 }).Count
        if ($isCore) { $coreCovered += $covered; $coreValid += $valid }
        else { $ownCovered += $covered; $ownValid += $valid }
    }
    $ownPct = if ($ownValid -gt 0) { [math]::Round(100.0 * $ownCovered / $ownValid, 1) } else { $null }
    $corePct = if ($coreValid -gt 0) { [math]::Round(100.0 * $coreCovered / $coreValid, 1) } else { $null }

    $rows += [pscustomobject]@{
        Package   = $pkgName
        TestExit  = $testExit
        LinePct   = [math]::Round($lineRate * 100, 1)
        BranchPct = [math]::Round($branchRate * 100, 1)
        OwnPct    = $ownPct
        CorePct   = $corePct
    }
}

Write-Host ""
Write-Host "=== Coverage summary (Category!=Integration) ===" -ForegroundColor Cyan
$rows | Format-Table Package, @{L='Test'; E={ if ($_.TestExit -eq 0) {'PASS'} else {'FAIL'} }}, @{L='Line %'; E={$_.LinePct}}, @{L='Branch %'; E={$_.BranchPct}}, @{L='Own code %'; E={$_.OwnPct}}, @{L='Etl.Core %'; E={$_.CorePct}} -AutoSize

$reportPath = Join-Path $GeneratedRoot 'coverage-report.md'
$lines = @(
    '# Code coverage report',
    '',
    "Generated by `Run-Coverage.ps1` against ``$GeneratedRoot``, `dotnet test --filter Category!=Integration --collect:""XPlat Code Coverage""` per package.",
    '',
    '**Scope: unit tests only.** Integration-tagged tests (real database / real files) are excluded from these numbers.',
    '',
    '| Package | Test result | Line % | Branch % | Own generated code | Shared Etl.Core |',
    '|---|---|---|---|---|---|'
)
foreach ($r in $rows) {
    $testResult = if ($r.TestExit -eq 0) { 'PASS' } else { "FAIL (exit $($r.TestExit))" }
    $lines += "| $($r.Package) | $testResult | $($r.LinePct)% | $($r.BranchPct)% | $($r.OwnPct)% | $($r.CorePct)% |"
}
$lines += ''
$lines += '"Own generated code" is the more honest figure for a starter-test baseline -- the blended'
$lines += '"Line %" column is dragged down by Etl.Core, a large shared library whose own Integration-only'
$lines += 'code paths (SQL bulk-copy, Excel/fixed-width readers, ...) a starter suite was never meant to'
$lines += 'fully exercise. This report never deletes any prior `TestResults\` output -- each run adds a'
$lines += 'fresh, GUID-named result folder alongside whatever was already there.'
Set-Content -Path $reportPath -Value ($lines -join "`r`n") -Encoding utf8

Write-Host ""
Write-Host "Coverage report written: $reportPath" -ForegroundColor Green

# R4: with exactly one row (one package), a Where-Object match unwraps to a bare PSCustomObject
# with no .Count member, so the old `(...).Count -gt 0` compared `$null -gt 0` (always false) and
# this script silently exited 0 even though that one package's own test run just failed. @(...)
# forces a real array, whose .Count is always correct regardless of match count.
$anyTestFailed = @($rows | Where-Object { $_.TestExit -ne 0 }).Count -gt 0
if ($anyTestFailed) { exit 1 }

# P0.2 (D1): coverage gate, checked only after test failures (exit 1 beats exit 4). A package with
# no coverage file at all counts as 0%.
if ($Threshold -gt 0) {
    $belowGate = @($rows | Where-Object { $null -eq $_.OwnPct -or $_.OwnPct -lt $Threshold })
    foreach ($r in $belowGate) {
        $pct = if ($null -eq $r.OwnPct) { 0 } else { $r.OwnPct }
        Write-Host "COVERAGE GATE FAILED: $($r.Package) $pct% < $Threshold%" -ForegroundColor Red
    }
    if ($belowGate.Count -gt 0) { exit 4 }
}
exit 0
