<#
.SYNOPSIS
  One-go collection of the package details the ssisx maintainers still need for the client gap backlog.
  Runs Get-GapDetails.ps1 on the listed packages, finds the package behind a table name, and prints the first
  few lines of each input data file. Read-only. Output is printed and saved to <OutDir>\gap-details-all.txt.

.EXAMPLE
  .\Collect-GapDetails.ps1 -OutDir C:\Projs\out
  .\Collect-GapDetails.ps1 -OutDir C:\Projs\out -SampleLines 0     # print NO data lines
  .\Collect-GapDetails.ps1 -OutDir C:\Projs\out -Wiring MarginReport,MODCashFlow

.NOTES
  -OutDir       the output folder that contains extract\packages\*.spec.json
  -SampleLines  data lines printed per input file (default 3; 0 = none). Review before sharing: these are real data.
  -Wiring       packages whose Data Flow wiring is printed (default: the four still needed)
  -SourceSql    package and source-name text for the Header Row query (default AccountInfoExport / 'Header Row')
  -TableLookup  a table name; the package(s) that mention it are found from the specs (default PerformanceStaging)
  -DataPackages packages whose input data files are sampled (in addition to the TableLookup ones)
#>
param(
    [Parameter(Mandatory)][string]$OutDir,
    [int]$SampleLines = 3,
    [string[]]$Wiring = @('MODReportDaily_DI', 'MODCashFlow', 'N600CashFlow', 'SFReport'),
    [string]$SourceSqlPackage = 'AccountInfoExport',
    [string]$SourceSqlName = 'Header Row',
    [string]$TableLookup = 'PerformanceStaging',
    [string[]]$DataPackages = @('ImportTradeCount', 'PN6OPTDN', 'PN6BRRSP')
)
$ErrorActionPreference = 'Stop'

$gd = Join-Path $PSScriptRoot 'Get-GapDetails.ps1'
# -OutDir may be the output folder, its 'extract' folder, or the 'packages' folder itself.
if (-not (Test-Path $gd)) { throw "not found: $gd" }
$o = (Resolve-Path $OutDir).Path.TrimEnd('\')
if (@(Get-ChildItem -LiteralPath $o -Filter '*.spec.json' -File -ErrorAction SilentlyContinue).Count) {
    $pk = $o; $ex = Split-Path $o -Parent; $saveDir = Split-Path $ex -Parent       # the packages folder
} elseif (Test-Path (Join-Path $o 'packages')) {
    $ex = $o; $pk = Join-Path $o 'packages'; $saveDir = Split-Path $o -Parent      # the extract folder
} elseif (Test-Path (Join-Path $o 'extract\packages')) {
    $ex = Join-Path $o 'extract'; $pk = Join-Path $ex 'packages'; $saveDir = $o     # the output folder
} else { throw "no *.spec.json found under $o (give the output folder, its extract folder, or extract\packages)" }

& {
    "##### 1. wiring: $($Wiring -join ', ')"
    & $gd -ExtractDir $ex -Name $Wiring -Wiring

    "##### 2. $SourceSqlPackage source SQL ($SourceSqlName)"
    & $gd -ExtractDir $ex -Name $SourceSqlPackage -SourceSql $SourceSqlName

    "##### 3. package(s) that use the table $TableLookup"
    $found = @(Select-String -Path (Join-Path $pk '*.spec.json') -Pattern ([regex]::Escape($TableLookup)) -List |
        ForEach-Object { $_.Filename -replace '\.spec\.json$', '' })
    if ($found) { $found; & $gd -ExtractDir $ex -Name $found } else { "(none found)" }

    if ($SampleLines -gt 0) {
        "##### 4. first $SampleLines lines of each input data file (review before sharing)"
        foreach ($n in (@($found) + $DataPackages | Select-Object -Unique)) {
            $spec = Join-Path $pk "$n.spec.json"
            if (-not (Test-Path $spec)) { continue }
            $txt = Get-Content -LiteralPath $spec -Raw
            $files = [regex]::Matches($txt, '"([A-Za-z]:\\\\[^"]*?\.(?:csv|txt|dat))"') |
                ForEach-Object { $_.Groups[1].Value -replace '\\\\', '\' } | Select-Object -Unique
            foreach ($f in $files) {
                "--- $n : $f"
                if (Test-Path -LiteralPath $f) { Get-Content -LiteralPath $f -TotalCount $SampleLines } else { "(file not found on this machine)" }
            }
        }
    }
} *>&1 | Tee-Object -FilePath (Join-Path $saveDir 'gap-details-all.txt')

"`nSaved: $(Join-Path $saveDir 'gap-details-all.txt')"
