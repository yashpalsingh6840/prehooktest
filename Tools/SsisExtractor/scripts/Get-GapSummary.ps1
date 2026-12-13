<#
.SYNOPSIS
  Compact tool-gap report from one or more ssisx generate outputs (reads gaps.json only; never writes
  to, deletes or regenerates anything except its own summary file).

.EXAMPLE
  .\Get-GapSummary.ps1 -Root D:\PoC\Tools\out
  .\Get-GapSummary.ps1 -Root D:\PoC\SSIS_Packages_From_GitHub\Output -Top 12
  .\Get-GapSummary.ps1 -Root D:\PoC\Tools\out -Package Package_Legacy   # show full reasons for one package

.NOTES
  -Root    any folder; every gaps.json beneath it is read (so a whole batch Output folder works).
  -Top     how many grouped Tier-3 causes to print (default 15).
  -Package only list this package's blocking gaps in full (for drilling in).
  Writes <Root>\gap-summary.txt so you can screenshot or paste it.
#>
param(
    [Parameter(Mandatory)][string]$Root,
    [int]$Top = 15,
    [string]$Package
)
$ErrorActionPreference = 'Stop'

$files = Get-ChildItem -Path $Root -Recurse -Filter gaps.json -File -ErrorAction SilentlyContinue
if (-not $files) { Write-Error "No gaps.json found under $Root (run ssisx generate first)." }

$rows = foreach ($f in $files) {
    $proj = Split-Path (Split-Path $f.FullName -Parent) -Parent | Split-Path -Leaf
    # ConvertFrom-Json on PS 5.1 returns an array as one object; unroll it.
    $items = Get-Content $f.FullName -Raw | ConvertFrom-Json
    foreach ($g in @($items | ForEach-Object { $_ })) {
        [pscustomobject]@{
            Project = $proj; Package = $g.Package; Kind = $g.Kind; Tier = $g.Tier
            Blocking = [bool]$g.IsBlocking; Location = $g.Location; Reason = [string]$g.Reason
        }
    }
}

# Collapse a reason into a stable "cause" so identical problems group together.
function Get-Cause([string]$r) {
    $c = $r -replace "'[^']*'", "'_'" -replace '\([^)]*\)', '(_)' -replace '\d+', 'N' -replace '\s+', ' '
    if ($c.Length -gt 110) { $c = $c.Substring(0, 110) + '...' }
    $c
}

$out = New-Object System.Collections.Generic.List[string]
function Emit([string]$s) { $out.Add($s); Write-Host $s }

$pkgs = $rows | Select-Object -Expand Package -Unique
$t3 = @($rows | Where-Object { $_.Tier -eq 'MissingToolSupport' -and $_.Blocking })
Emit ("GAP SUMMARY  {0:yyyy-MM-dd HH:mm}  root={1}" -f (Get-Date), $Root)
Emit ("gaps.json files: {0}   packages with gaps: {1}   total gaps: {2}" -f $files.Count, $pkgs.Count, $rows.Count)
Emit ""
Emit "BY TIER (blocking / total)"
foreach ($t in 'MissingToolSupport', 'MissingLogic', 'MissingDatum', 'Advisory') {
    $s = @($rows | Where-Object Tier -eq $t)
    Emit ("  {0,-20} {1,4} / {2,4}" -f $t, @($s | Where-Object Blocking).Count, $s.Count)
}
Emit ""
Emit "TIER-3 TOOL GAPS (blocking) -- grouped by cause, top $Top"
$grp = $t3 | Group-Object { Get-Cause $_.Reason } | Sort-Object Count -Descending | Select-Object -First $Top
foreach ($g in $grp) {
    $np = ($g.Group | Select-Object -Expand Package -Unique).Count
    Emit ("  {0,3}x in {1,2} pkg  {2}" -f $g.Count, $np, $g.Name)
}
Emit ""
Emit "COMPONENT-PORT / SCRIPT SEAMS (AI-fillable, blocking)"
$seams = @($rows | Where-Object { $_.Tier -eq 'MissingLogic' -and $_.Blocking } | Group-Object Kind)
if ($seams) { foreach ($s in $seams) { Emit ("  {0,-24} {1}" -f $s.Name, $s.Count) } } else { Emit "  (none)" }
Emit ""
Emit "PER PACKAGE (blocking: tier3 / fillable)  -- 0/0 = generatable"
$per = $rows | Group-Object Project, Package | ForEach-Object {
    $b = @($_.Group | Where-Object Blocking)
    [pscustomobject]@{
        Name = ($_.Name -replace ', ', '/')
        T3 = @($b | Where-Object Tier -eq 'MissingToolSupport').Count
        Fill = @($b | Where-Object Tier -in 'MissingLogic', 'MissingDatum').Count
    }
} | Sort-Object @{e = 'T3'; Descending = $true }, @{e = 'Fill'; Descending = $true }
$show = $per | Select-Object -First 25
foreach ($p in $show) { Emit ("  {0,2}/{1,-2}  {2}" -f $p.T3, $p.Fill, $p.Name) }
if (@($per).Count -gt 25) { Emit ("  ... {0} more (use -Package to drill in)" -f (@($per).Count - 25)) }
$gen = @($per | Where-Object { $_.T3 -eq 0 -and $_.Fill -eq 0 }).Count
Emit ""
Emit ("GENERATABLE (0 blocking gaps): {0} of {1} packages" -f $gen, @($per).Count)

if ($Package) {
    Emit ""
    Emit "BLOCKING GAPS FOR $Package"
    foreach ($r in ($rows | Where-Object { $_.Package -eq $Package -and $_.Blocking })) {
        Emit ("  [{0}] {1}: {2}" -f $r.Kind, $r.Location, $r.Reason)
    }
}

$dest = Join-Path $Root 'gap-summary.txt'
$out | Set-Content -Path $dest -Encoding UTF8
Write-Host "`nSaved: $dest"
