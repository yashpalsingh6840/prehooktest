<#
.SYNOPSIS
  D10a determinism check: two `ssisx generate` runs over the same input must produce byte-identical trees.

.DESCRIPTION
  Generates twice into -OutA and -OutB (sequentially, A then B), each followed by apply-fills and
  apply-tests, then compares the two trees file by file. Before comparing, every occurrence of the
  literal OutA or OutB path inside a file is replaced with the token <OUT>, so the two different
  output folders are not counted as a difference.

  Excluded from comparison: generate.log, apply-fills.log, any bin/obj/TestResults folder.
  Both OutA and OutB are deleted first, so they must be under D:\tmp\ (the script refuses otherwise).

  Exit 0 = DETERMINISTIC. Exit 1 = differences (up to 20 listed, with the first differing line).

.EXAMPLE
  & Tools\SsisExtractor\scripts\Test-Determinism.ps1 -OutA "D:\tmp\eip-P0.3-detA" -OutB "D:\tmp\eip-P0.3-detB"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutA,
    [Parameter(Mandatory = $true)][string]$OutB,
    # Named InputPath with alias Input: PowerShell's automatic $input variable shadows a parameter called $Input.
    [Alias('Input')][string]$InputPath = 'D:\PoC\SSIS_Packages\SSIS_From_Sandeep\RBC_Demo_ETL\RBC_Demo_ETL',
    [string]$Fills = 'D:\Out\RBC_Demo_ETL\fills'
)

$ErrorActionPreference = 'Stop'

$inputPath = $InputPath
$fillsPath = $Fills
$repoTools = Resolve-Path (Join-Path $PSScriptRoot '..\..')   # Tools\
$ssisx     = Join-Path $PSScriptRoot '..\src\Ssis.Extract.Cli\bin\Debug\net8.0\ssisx.exe'
$etlCore   = Join-Path $repoTools 'Etl.Core'
if (-not (Test-Path $ssisx)) { throw "ssisx.exe not found at $ssisx -- build CMD-BUILD first." }

$scratchRoot = [IO.Path]::GetFullPath('D:\tmp\')
$fullA = [IO.Path]::GetFullPath($OutA).TrimEnd('\')
$fullB = [IO.Path]::GetFullPath($OutB).TrimEnd('\')
foreach ($p in @($fullA, $fullB)) {
    if (-not $p.StartsWith($scratchRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to run: '$p' is not under D:\tmp\ (this script deletes its output folders)."
    }
}

function Invoke-Generation {
    param([string]$Out)
    if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
    # Exit codes are not fatal here: generate exits 3 while gaps remain, which is a normal state.
    & $ssisx generate --input $inputPath --recursive --out $Out --etl-core $etlCore --fills $fillsPath | Out-Null
    "  generate exit $LASTEXITCODE"
    & $ssisx apply-fills --out $Out --fills $fillsPath | Out-Null
    "  apply-fills exit $LASTEXITCODE"
    & $ssisx apply-tests --out $Out --fills $fillsPath | Out-Null
    "  apply-tests exit $LASTEXITCODE"
}

Write-Host "Generating A: $fullA"
Invoke-Generation -Out $fullA
Write-Host "Generating B: $fullB"
Invoke-Generation -Out $fullB

function Get-RelativeFiles {
    param([string]$Root)
    Get-ChildItem -LiteralPath $Root -Recurse -File |
        Where-Object {
            $rel = $_.FullName.Substring($Root.Length).TrimStart('\')
            $parts = $rel -split '\\'
            -not ($parts | Where-Object { $_ -in @('bin', 'obj', 'TestResults') }) -and
            $_.Name -notin @('generate.log', 'apply-fills.log')
        } |
        ForEach-Object { $_.FullName.Substring($Root.Length).TrimStart('\') }
}

# Returns the normalized text of a file: the OutA/OutB paths replaced by <OUT>.
function Get-NormalizedText {
    param([string]$Path, [string[]]$Roots)
    $text = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    foreach ($root in $Roots) {
        $text = $text.Replace($root, '<OUT>')
        $text = $text.Replace($root.Replace('\', '/'), '<OUT>')
    }
    return $text
}

function Get-TextHash {
    param([string]$Text)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
    $ms = New-Object IO.MemoryStream (, $bytes)
    try { return (Get-FileHash -InputStream $ms -Algorithm SHA256).Hash } finally { $ms.Dispose() }
}

$relA = @(Get-RelativeFiles -Root $fullA)
$relB = @(Get-RelativeFiles -Root $fullB)
$roots = @($fullA, $fullB)

$onlyA = @($relA | Where-Object { $_ -notin $relB })
$onlyB = @($relB | Where-Object { $_ -notin $relA })
$diffs = New-Object System.Collections.Generic.List[string]

foreach ($rel in $onlyA) { $diffs.Add("$rel  (only in A)") }
foreach ($rel in $onlyB) { $diffs.Add("$rel  (only in B)") }

foreach ($rel in ($relA | Where-Object { $_ -in $relB })) {
    $textA = Get-NormalizedText -Path (Join-Path $fullA $rel) -Roots $roots
    $textB = Get-NormalizedText -Path (Join-Path $fullB $rel) -Roots $roots
    if ((Get-TextHash $textA) -eq (Get-TextHash $textB)) { continue }
    $linesA = $textA -split "`r?`n"
    $linesB = $textB -split "`r?`n"
    $firstDiff = '(no differing line; line-ending difference)'
    $max = [Math]::Max($linesA.Count, $linesB.Count)
    for ($i = 0; $i -lt $max; $i++) {
        $la = if ($i -lt $linesA.Count) { $linesA[$i] } else { '<EOF>' }
        $lb = if ($i -lt $linesB.Count) { $linesB[$i] } else { '<EOF>' }
        if ($la -cne $lb) { $firstDiff = "line $($i + 1): A='$la' | B='$lb'"; break }
    }
    $diffs.Add("$rel  -- $firstDiff")
}

$count = $relA.Count
if ($diffs.Count -eq 0) {
    Write-Host "DETERMINISTIC ($count files)"
    exit 0
}

Write-Host "NOT DETERMINISTIC: $($diffs.Count) differing path(s), $count files in A, $($relB.Count) in B"
$diffs | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" }
if ($diffs.Count -gt 20) { Write-Host "  ... and $($diffs.Count - 20) more" }
exit 1
