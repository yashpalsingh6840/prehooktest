<#
.SYNOPSIS
  Style gate for a generated solution (P3.8, Docs/Emitter-Improvement-Plan.md).

.DESCRIPTION
  Checks the output of `ssisx generate` (the <out>\generate folder). Four checks:

    1. dotnet format whitespace --verify-no-changes on Generated.slnx. REPORTED ONLY, never fails
       the gate: it can list files that differ in whitespace, and that is advisory.
    2. Any line over 160 characters in a generated .cs file. Test projects (*.Tests folders), the shipped
       Etl.Core\ library copy, and bin/obj output are excluded. FAILS the gate.
    3. With -Naming domain: any public/internal class, record or static class whose name starts with
       an SSIS component prefix (FF_SRC_, OLEDST_, DFT_, DER_, CSPLIT_, LKP_, AGG_, MRG_, DCONV_, SORT_).
       FAILS the gate. Excludes test projects and bin/obj as above.
    4. A hard-coded Windows drive path ("C:\") or a double-backslash path literal ("\\") in any
       non-test .cs file (D8, cross-platform rule). FAILS the gate.

  Exit code 0 = every failing-capable check is clean. Exit 1 = at least one FAILING check found.
  Exit 2 = bad input (GeneratePath missing).

.PARAMETER GeneratePath
  The generate folder (contains Generated.slnx and the per-package folders).

.PARAMETER Naming
  domain (default; check 3 runs) or ssis (check 3 is skipped).

.EXAMPLE
  & Tools\SsisExtractor\scripts\Check-GeneratedStyle.ps1 -GeneratePath D:\tmp\eip-P3.8-rbc\generate -Naming domain
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GeneratePath,
    [ValidateSet('ssis', 'domain')][string]$Naming = 'domain'
)

$ErrorActionPreference = 'Continue'

if (-not (Test-Path -LiteralPath $GeneratePath -PathType Container)) {
    Write-Host "error: GeneratePath not found: $GeneratePath"
    exit 2
}
$root = (Resolve-Path -LiteralPath $GeneratePath).Path.TrimEnd('\', '/')

# All .cs files under the generate folder, minus build output.
$allCs = Get-ChildItem -LiteralPath $root -Recurse -File -Filter *.cs |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }

function Get-RelativePath([System.IO.FileInfo]$f) { $f.FullName.Substring($root.Length + 1) }
function Test-IsTestFile([System.IO.FileInfo]$f) { (Get-RelativePath $f) -match '(^|[\\/])[^\\/]+\.Tests[\\/]' }

# Shipped library copy (<dir>\Etl.Core\**) is excluded from the line-length and D8 checks: it is a library, not generated output.
function Test-IsLibraryFile([System.IO.FileInfo]$f) { (Get-RelativePath $f) -match '^Etl\.Core[\\/]' }

$nonTest = @($allCs | Where-Object { -not (Test-IsTestFile $_) })
$nonTestNonLib = @($nonTest | Where-Object { -not (Test-IsLibraryFile $_) })

# ---- 1. dotnet format whitespace (report only) --------------------------------------------------
$formatSummary = 'skipped (no Generated.slnx)'
$slnx = Join-Path $root 'Generated.slnx'
if (Test-Path -LiteralPath $slnx) {
    $formatOut = & dotnet format whitespace $slnx --verify-no-changes 2>&1 | ForEach-Object { "$_" }
    $formatExit = $LASTEXITCODE
    $formatFiles = @($formatOut | Where-Object { $_ -match '\.cs' }).Count
    $formatSummary = "exit $formatExit, $formatFiles line(s) naming .cs files (reported only, not a gate)"
    foreach ($line in ($formatOut | Where-Object { $_ -match '\.cs' } | Select-Object -First 20)) {
        Write-Host "  [format] $line"
    }
}

# ---- 2. lines over 160 characters ---------------------------------------------------------------
# Fill files (<Package>\Fills\*.cs) are excluded: they are human-written Tier-2 ports, copied as-is by
# apply-fills, not generated. Their long lines (the `// ssisx-fill:` provenance header) are not ours to wrap.
$longLines = New-Object System.Collections.Generic.List[string]
foreach ($f in ($nonTestNonLib | Where-Object { (Get-RelativePath $_) -notmatch '(^|[\\/])Fills[\\/]' })) {
    $n = 0
    foreach ($line in [System.IO.File]::ReadLines($f.FullName)) {
        $n++
        if ($line.Length -gt 160) { $longLines.Add("$(Get-RelativePath $f):$n ($($line.Length) chars)") }
    }
}
$longFiles = @($longLines | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique).Count

# ---- 3. SSIS-prefixed type names under -Naming domain -------------------------------------------
$namingHits = New-Object System.Collections.Generic.List[string]
if ($Naming -eq 'domain') {
    $namingPattern = '(public|internal) (sealed )?(class|record|static class) (FF_SRC|OLEDST|DFT|DER|CSPLIT|LKP|AGG|MRG|DCONV|SORT)_'
    foreach ($f in $nonTest) {
        $n = 0
        foreach ($line in [System.IO.File]::ReadLines($f.FullName)) {
            $n++
            if ($line -cmatch $namingPattern) { $namingHits.Add("$(Get-RelativePath $f):$n  $($line.Trim())") }
        }
    }
}
$namingFiles = @($namingHits | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique).Count
$namingSummary = if ($Naming -eq 'domain') { "$($namingHits.Count) hit(s) in $namingFiles file(s)" } else { 'skipped (-Naming ssis)' }

# ---- 4. hard-coded Windows paths (D8) -----------------------------------------------------------
$pathHits = New-Object System.Collections.Generic.List[string]
foreach ($f in @($allCs | Where-Object { -not (Test-IsTestFile $_) -and -not (Test-IsLibraryFile $_) })) {
    $n = 0
    foreach ($line in [System.IO.File]::ReadLines($f.FullName)) {
        $n++
        if ($line -match '[A-Za-z]:\\' -or $line -match '\\\\') {
            $pathHits.Add("$(Get-RelativePath $f):$n  $($line.Trim())")
        }
    }
}
$pathFiles = @($pathHits | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique).Count

# ---- report -------------------------------------------------------------------------------------
foreach ($h in ($longLines | Select-Object -First 40)) { Write-Host "  [line>160] $h" }
foreach ($h in ($namingHits | Select-Object -First 40)) { Write-Host "  [naming] $h" }
foreach ($h in ($pathHits | Select-Object -First 40)) { Write-Host "  [D8 path] $h" }

$failLong = $longLines.Count -gt 0
$failNaming = $namingHits.Count -gt 0
$failPath = $pathHits.Count -gt 0
$pass = -not ($failLong -or $failNaming -or $failPath)

$verdict = if ($pass) { 'PASS' } else { 'FAIL' }
Write-Host ("Style gate [{0}]: format(report) {1} | lines>160 {2} in {3} file(s) | naming {4} | D8 path literals {5} in {6} file(s) | {7}" -f `
    $Naming, $formatSummary, $longLines.Count, $longFiles, $namingSummary, $pathHits.Count, $pathFiles, $verdict)

if ($pass) { exit 0 } else { exit 1 }
