<#
.SYNOPSIS
  Benchmarks generated packages: runs each generated package's own exe N times and records wall-clock
  time, peak memory, exit status, and rows loaded per step, so an AI-suggested performance change
  can be PROVEN (faster AND the same output) rather than assumed.

.DESCRIPTION
  Reads <OutputPath>\gen\generate\<Package>\ -- the folder `ssisx generate` wrote. For every generated
  package (skipping Etl.Core, Shared, and every *.Tests folder):

    1. If no built exe exists yet for the chosen -Configuration (and -Framework, when given), runs
       `dotnet build` on the package's own .csproj first. Build output goes to bench\build-<Package>.log.
    2. Runs the exe -Runs times with the environment left exactly as it is (no DOTNET_ENVIRONMENT
       override). Each run records wall-clock milliseconds (Stopwatch), exit code, and peak working
       set (sampled while the process runs, every 50 ms, because PeakWorkingSet64 is not readable
       after exit). stdout and stderr are both scanned for the generated "<Step>: N rows loaded"
       log lines, which become the per-step row counts.
    3. A package whose exe exits non-zero (typically: no database reachable) is recorded with status
       "skipped-or-failed" and its first error line, and the script CONTINUES with the next package.
       That failing package is not re-run: an unreachable database would otherwise cost one full
       connect timeout per remaining run. Without -Strict the script still exits 0.

  Writes, under <OutputPath>\gen\advisory\bench\ (created if missing, overwritten each run):
    bench-latest.json  -- per package: status, runs[], medianMs, minMs, maxMs, peakMemMb, stepRows{}
    bench-report.md    -- one table, plus deltas and output checks when a baseline exists
  With -SaveBaseline the latest results are then copied to bench-baseline.json. If a baseline already
  exists, the report compares against it BEFORE it is overwritten.

  Output check: rows-per-step equality is the minimal check that a faster version still loads the same
  data. Any step whose row count differs from the baseline (or is missing on one side) is flagged
  "OUTPUT DIFF" -- a faster but different result must be rejected. Rows-per-step is NOT a full
  data-equality proof (it cannot see a wrong value in the right number of rows); use it as the first
  gate, not the only one. A package that captured no step counts at all is reported as "no step
  counts captured", never as "match".

  A real benchmark needs the database the packages point at to be reachable. Without it, the status
  and first-error columns still say exactly why each package could not be measured.

  Only ever writes under <OutputPath>\gen\advisory\bench\ and the package bin/obj folders that
  `dotnet build` already owns. Nothing is deleted.

.PARAMETER OutputPath
  Pipeline output root containing gen\generate\<Package>\ (the folder Run-Pipeline.ps1 writes).

.PARAMETER Package
  Optional: only these packages (repeatable, comma-splittable in one value). Default: every generated package.

.PARAMETER Runs
  How many times to run each package's exe (1-50). Default 3.

.PARAMETER SaveBaseline
  Also copy bench-latest.json to bench-baseline.json after the report is written.

.PARAMETER Configuration
  Build configuration. Default Release.

.PARAMETER Framework
  net8.0 or net10.0. Optional: when omitted, the most recently built exe for -Configuration is used.

.PARAMETER Strict
  Exit 1 when any package is "skipped-or-failed" or shows an OUTPUT DIFF. Default: always exit 0
  once the report has been written.

.EXAMPLE
  .\Run-Bench.ps1 -OutputPath D:\Client\ssisx-out -Runs 5 -SaveBaseline

.EXAMPLE
  .\Run-Bench.ps1 -OutputPath D:\Client\ssisx-out -Package Package_Transforms -Runs 1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $OutputPath,

    [string[]] $Package,

    [ValidateRange(1, 50)]
    [int] $Runs = 3,

    [switch] $SaveBaseline,

    [string] $Configuration = 'Release',

    [ValidateSet('net8.0', 'net10.0')]
    [string] $Framework,

    [switch] $Strict
)

# Deliberately NOT 'Stop': a failing package exe is expected, handled output here, not a script error.
# Fatal input checks below use Write-Error -ErrorAction Stop explicitly.
$ErrorActionPreference = 'Continue'

$generateDir = Join-Path $OutputPath 'gen\generate'
if (-not (Test-Path $generateDir)) {
    Write-Error "No generated output at $generateDir -- run ssisx generate (or Run-Pipeline.ps1) first." -ErrorAction Stop
}
$generateDir = (Resolve-Path $generateDir).Path

$benchDir = Join-Path $OutputPath 'gen\advisory\bench'
if (-not (Test-Path $benchDir)) { New-Item -ItemType Directory -Path $benchDir -Force | Out-Null }
$latestPath = Join-Path $benchDir 'bench-latest.json'
$baselinePath = Join-Path $benchDir 'bench-baseline.json'
$reportPath = Join-Path $benchDir 'bench-report.md'

# Same comma-split normalization as Run-Coverage.ps1: `powershell -File` may bind a comma-joined value
# as ONE array element.
$wanted = $null
if ($Package) { $wanted = @($Package | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) }

$candidates = @(Get-ChildItem -Path $generateDir -Directory | Where-Object {
    $_.Name -ne 'Etl.Core' -and
    $_.Name -ne 'Shared' -and
    $_.Name -notlike '*.Tests' -and
    (Test-Path (Join-Path $_.FullName ($_.Name + '.csproj')))
} | Sort-Object Name)

if ($wanted) {
    foreach ($w in $wanted) {
        if (-not ($candidates | Where-Object { $_.Name -eq $w })) {
            Write-Warning "-Package '$w' matched no generated package under $generateDir."
        }
    }
    $candidates = @($candidates | Where-Object { $wanted -contains $_.Name })
}

function Find-BuiltExe([string] $projDir, [string] $name) {
    $binRoot = Join-Path $projDir "bin\$Configuration"
    if (-not (Test-Path $binRoot)) { return $null }
    if ($Framework) {
        $p = Join-Path $binRoot "$Framework\$name.exe"
        if (Test-Path $p) { return $p }
        return $null
    }
    $found = @(Get-ChildItem -Path (Join-Path $binRoot "*\$name.exe") -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    if ($found.Count -gt 0) { return $found[0].FullName }
    return $null
}

function Get-FirstError([string[]] $stdoutLines, [string[]] $stderrLines, [int] $exitCode) {
    $err = @($stderrLines | Where-Object { $_ -and $_.Trim() })
    if ($err.Count -gt 0) { return $err[0].Trim() }
    $sig = @($stdoutLines | Where-Object { $_ -match '(?i)fail|error|exception' })
    if ($sig.Count -gt 0) { return $sig[0].Trim() }
    return "exit code $exitCode (no error text captured)"
}

function Invoke-PackageExe([string] $exePath) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = Split-Path -Parent $exePath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    [void]$proc.Start()
    # Both pipes drained concurrently so a full pipe buffer can never block the child.
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()

    $peak = [long]0
    while (-not $proc.WaitForExit(50)) {
        try {
            $proc.Refresh()
            $ws = $proc.PeakWorkingSet64
            if ($ws -gt $peak) { $peak = $ws }
        }
        catch { }
    }
    $sw.Stop()
    try {
        $proc.Refresh()
        if ($proc.PeakWorkingSet64 -gt $peak) { $peak = $proc.PeakWorkingSet64 }
    }
    catch { }

    $stdout = $outTask.Result
    $stderr = $errTask.Result
    $exitCode = $proc.ExitCode
    $proc.Dispose()

    $outLines = @($stdout -split "`r?`n")
    $errLines = @($stderr -split "`r?`n")

    # Generated log line: "{Step}: {Rows:N0} rows loaded". Console logging may prefix the level/category
    # on a separate line, so match the message itself; step names are sanitized identifiers.
    $stepRows = [ordered]@{}
    foreach ($line in @($outLines + $errLines)) {
        if ($line -match '(?:^|\s)(?<step>[A-Za-z_][\w .\-]*?):\s+(?<rows>[\d,]+) rows loaded') {
            $stepRows[$Matches['step'].Trim()] = [long]($Matches['rows'] -replace ',', '')
        }
    }

    return [pscustomobject]@{
        ms         = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
        exit       = $exitCode
        peakMemMb  = [math]::Round($peak / 1MB, 1)
        stepRows   = $stepRows
        firstError = if ($exitCode -ne 0) { Get-FirstError $outLines $errLines $exitCode } else { $null }
    }
}

# Load the previous baseline (if any) BEFORE anything is written, so the report compares against it.
$baseline = $null
if (Test-Path $baselinePath) {
    try { $baseline = Get-Content $baselinePath -Raw | ConvertFrom-Json }
    catch { Write-Warning "Could not read existing baseline $baselinePath -- report will not compare against it. $_" }
}

Write-Host "Benchmarking $($candidates.Count) generated package(s), $Runs run(s) each, configuration $Configuration$(if ($Framework) { ", framework $Framework" })."

$results = @()
foreach ($cand in $candidates) {
    $name = $cand.Name
    $projDir = $cand.FullName
    Write-Host ""
    Write-Host "=== $name ===" -ForegroundColor Cyan

    $exe = Find-BuiltExe $projDir $name
    $buildExit = $null
    if (-not $exe) {
        $buildLog = Join-Path $benchDir ("build-" + $name + ".log")
        $buildArgs = @('build', (Join-Path $projDir ($name + '.csproj')), '-c', $Configuration, '-nologo', '-v', 'q')
        if ($Framework) { $buildArgs += @('-f', $Framework) }
        Write-Host "  no built exe -- dotnet build (log: $buildLog)"
        & dotnet @buildArgs *> $buildLog
        $buildExit = $LASTEXITCODE
        $exe = Find-BuiltExe $projDir $name
    }

    if (-not $exe) {
        $reason = if ($null -ne $buildExit -and $buildExit -ne 0) { "dotnet build failed (exit $buildExit) -- see bench\build-$name.log" } else { 'no executable found after build' }
        Write-Host "  skipped-or-failed: $reason" -ForegroundColor Yellow
        $results += [pscustomobject]@{
            package = $name; status = 'skipped-or-failed'; firstError = $reason; buildExit = $buildExit
            exePath = $null; runs = @(); medianMs = $null; minMs = $null; maxMs = $null; peakMemMb = $null
            stepRows = [ordered]@{}
        }
        continue
    }

    $runList = @()
    for ($i = 1; $i -le $Runs; $i++) {
        $r = Invoke-PackageExe $exe
        $runList += $r
        Write-Host ("  run {0}/{1}: {2} ms, exit {3}, peak {4} MB" -f $i, $Runs, $r.ms, $r.exit, $r.peakMemMb)
        if ($r.exit -ne 0) { break }
    }

    $okRuns = @($runList | Where-Object { $_.exit -eq 0 })
    $status = if ($okRuns.Count -gt 0 -and $okRuns.Count -eq $runList.Count) { 'ok' } else { 'skipped-or-failed' }
    $firstError = $null
    if ($status -ne 'ok') {
        $bad = @($runList | Where-Object { $_.exit -ne 0 })
        if ($bad.Count -gt 0) { $firstError = $bad[0].firstError }
    }

    $sorted = @($okRuns | ForEach-Object { [double]$_.ms } | Sort-Object)
    $n = $sorted.Count
    $median = $null; $minMs = $null; $maxMs = $null
    if ($n -gt 0) {
        $minMs = $sorted[0]; $maxMs = $sorted[$n - 1]
        if ($n % 2 -eq 1) { $median = $sorted[[int](($n - 1) / 2)] }
        else { $median = ($sorted[[int]($n / 2) - 1] + $sorted[[int]($n / 2)]) / 2 }
        $median = [math]::Round($median, 1)
    }
    $peakMem = $null
    if ($runList.Count -gt 0) { $peakMem = ($runList | Measure-Object -Property peakMemMb -Maximum).Maximum }
    $lastRun = $runList[$runList.Count - 1]

    $results += [pscustomobject]@{
        package = $name; status = $status; firstError = $firstError; buildExit = $buildExit
        exePath = $exe
        runs = @($runList | ForEach-Object { [ordered]@{ ms = $_.ms; exit = $_.exit; peakMemMb = $_.peakMemMb; stepRows = $_.stepRows } })
        medianMs = $median; minMs = $minMs; maxMs = $maxMs; peakMemMb = $peakMem
        stepRows = $lastRun.stepRows
    }
}

# Compare each package against the baseline (if one exists).
function Get-BaseEntry([string] $name) {
    if (-not $baseline) { return $null }
    return @($baseline.packages) | Where-Object { $_.package -eq $name } | Select-Object -First 1
}
function Get-Delta($new, $old) {
    if ($null -eq $new -or $null -eq $old -or [double]$old -eq 0) { return $null }
    return [math]::Round((([double]$new - [double]$old) / [double]$old) * 100, 1)
}

$rows = @()
foreach ($r in $results) {
    $base = Get-BaseEntry $r.package
    $deltaMs = $null; $deltaMem = $null; $outCheck = 'no baseline'
    if ($base) {
        if ($base.status -eq 'ok' -and $r.status -eq 'ok') {
            $deltaMs = Get-Delta $r.medianMs $base.medianMs
            $deltaMem = Get-Delta $r.peakMemMb $base.peakMemMb
            $baseRows = @{}
            if ($base.stepRows) { foreach ($p in $base.stepRows.PSObject.Properties) { $baseRows[$p.Name] = [long]$p.Value } }
            $newRows = @{}
            foreach ($k in $r.stepRows.Keys) { $newRows[$k] = [long]$r.stepRows[$k] }
            $allKeys = @(@($baseRows.Keys) + @($newRows.Keys) | Sort-Object -Unique)
            if ($allKeys.Count -eq 0) { $outCheck = 'no step counts captured' }
            else {
                $diffs = @()
                foreach ($k in $allKeys) {
                    $a = $baseRows[$k]; $b = $newRows[$k]
                    if ($null -eq $a -or $null -eq $b) { $diffs += "$k (present on one side only)" }
                    elseif ($a -ne $b) { $diffs += "$k $a -> $b" }
                }
                $outCheck = if ($diffs.Count -eq 0) { 'match' } else { 'OUTPUT DIFF: ' + ($diffs -join '; ') }
            }
        }
        else { $outCheck = 'n/a (status not ok on both sides)' }
    }
    elseif ($r.status -ne 'ok') { $outCheck = 'n/a (not measured)' }
    elseif ($r.stepRows.Count -eq 0) { $outCheck = 'no step counts captured' }

    $rows += [pscustomobject]@{
        Package = $r.package; Status = $r.status; MedianMs = $r.medianMs; MinMs = $r.minMs; MaxMs = $r.maxMs
        PeakMemMb = $r.peakMemMb; DeltaMedianPct = $deltaMs; DeltaPeakPct = $deltaMem
        BaseMedianMs = if ($base) { $base.medianMs } else { $null }
        OutputCheck = $outCheck; FirstError = $r.firstError; StepRows = $r.stepRows
    }
}

# bench-latest.json
$doc = [ordered]@{
    generated     = (Get-Date).ToString('s')
    outputPath    = $OutputPath
    runsRequested = $Runs
    configuration = $Configuration
    framework     = $Framework
    packages      = @($results | ForEach-Object {
        [ordered]@{
            package = $_.package; status = $_.status; firstError = $_.firstError; buildExit = $_.buildExit
            exePath = $_.exePath; runs = $_.runs; medianMs = $_.medianMs; minMs = $_.minMs; maxMs = $_.maxMs
            peakMemMb = $_.peakMemMb; stepRows = $_.stepRows
        }
    })
}
$json = $doc | ConvertTo-Json -Depth 8
Set-Content -Path $latestPath -Value $json -Encoding utf8

# bench-report.md
$lines = @(
    '# Generated package benchmark',
    '',
    "Generated $($doc.generated) from ``$OutputPath``. Runs per package: $Runs. Configuration: $Configuration$(if ($Framework) { ", framework $Framework" }).",
    '',
    'Output check = rows loaded per step compared with bench-baseline.json. Rows-per-step equality is the',
    'minimal output-diff check, not a full data-equality proof. A faster result with an OUTPUT DIFF must',
    'be rejected.',
    '',
    '| Package | Status | Median ms | Min ms | Max ms | Peak MB | Median vs baseline | Peak MB vs baseline | Output check |',
    '|---|---|---|---|---|---|---|---|---|'
)
foreach ($row in $rows) {
    $dm = if ($null -ne $row.DeltaMedianPct) { "$($row.DeltaMedianPct)%" } else { '-' }
    $dp = if ($null -ne $row.DeltaPeakPct) { "$($row.DeltaPeakPct)%" } else { '-' }
    $lines += "| $($row.Package) | $($row.Status) | $(if ($null -ne $row.MedianMs) { $row.MedianMs } else { '-' }) | $(if ($null -ne $row.MinMs) { $row.MinMs } else { '-' }) | $(if ($null -ne $row.MaxMs) { $row.MaxMs } else { '-' }) | $(if ($null -ne $row.PeakMemMb) { $row.PeakMemMb } else { '-' }) | $dm | $dp | $($row.OutputCheck) |"
}
$lines += ''
foreach ($row in $rows) {
    $lines += "## $($row.Package)"
    $lines += ''
    if ($row.Status -ne 'ok') { $lines += "Not measured: $($row.FirstError)"; $lines += '' }
    if ($row.StepRows -and $row.StepRows.Count -gt 0) {
        $lines += 'Rows loaded per step (last run):'
        $lines += ''
        foreach ($k in $row.StepRows.Keys) { $lines += "- ``$k``: $($row.StepRows[$k])" }
        $lines += ''
    }
}
if (-not $baseline) {
    $lines += 'No bench-baseline.json existed, so no deltas or output checks were computed. Re-run with -SaveBaseline to record one.'
}
Set-Content -Path $reportPath -Value ($lines -join "`r`n") -Encoding utf8

if ($SaveBaseline) {
    Copy-Item -Path $latestPath -Destination $baselinePath -Force
    Write-Host "Baseline saved: $baselinePath"
}

# Console summary.
Write-Host ""
Write-Host "=== Benchmark summary ===" -ForegroundColor Cyan
foreach ($row in $rows) {
    if ($row.Status -eq 'ok') {
        $extra = ''
        if ($null -ne $row.DeltaMedianPct) { $extra = " (median $($row.DeltaMedianPct)% vs baseline)" }
        Write-Host ("  {0}: ok, median {1} ms, peak {2} MB{3}; output: {4}" -f $row.Package, $row.MedianMs, $row.PeakMemMb, $extra, $row.OutputCheck)
    }
    else {
        Write-Host ("  {0}: {1} -- {2}" -f $row.Package, $row.Status, $row.FirstError) -ForegroundColor Yellow
    }
}
Write-Host ""
Write-Host "Report: $reportPath"
Write-Host "Latest: $latestPath"

if ($Strict) {
    $bad = @($rows | Where-Object { $_.Status -ne 'ok' -or $_.OutputCheck -like 'OUTPUT DIFF*' })
    if ($bad.Count -gt 0) { exit 1 }
}
exit 0
