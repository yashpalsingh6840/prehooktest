<#
One-step setup and launch: build the .NET tools, set up the Python validator, install the UI's npm
packages, then start SsisUi (start-all.ps1).

  .\setup-all.ps1                       # everything, then start the UI
  .\setup-all.ps1 -NoStart              # set up only
  .\setup-all.ps1 -SkipTests            # skip the validator's pytest run
  .\setup-all.ps1 -PlatformRoot C:\MP\client\modernization-platform   # also start the platform (passed to start-all.ps1)

Re-runnable: it reuses an existing .venv and only builds what changed. Nothing is deleted.
Python packages come from PyPI; if that fails and Tools\wheelhouse exists, it installs from there instead.
#>
param(
    [string]$PlatformRoot = "",
    [switch]$SkipTests,
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'
$tools = $PSScriptRoot

function Step([string]$n, [string]$text) { Write-Host "`n=== $n  $text ===" -ForegroundColor Cyan }
function Check([string]$what) { if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" } }

# 1. .NET tools. Publish-Survey rebuilds ssisx.exe / svk.exe (gitignored, so a git pull alone leaves stale ones).
Step '1/4' 'Building the .NET tools'
Push-Location $tools
try {
    dotnet build Tools.slnx -c Release; Check 'dotnet build'
    & (Join-Path $tools 'SsisExtractor\scripts\Publish-Survey.ps1'); Check 'Publish-Survey.ps1'
} finally { Pop-Location }

# 2. Python validator
Step '2/4' 'Python validator (SSIS_RewriteValidationTool)'
Push-Location (Join-Path $tools 'SSIS_RewriteValidationTool')
try {
    $py = '.venv\Scripts\python.exe'
    if (-not (Test-Path $py)) { python -m venv .venv; Check 'python -m venv' }
    & $py -m pip install -e ".[dev]"
    if ($LASTEXITCODE -ne 0) {
        $wheels = Join-Path $tools 'wheelhouse'
        if (-not (Test-Path $wheels)) { throw "pip install failed and $wheels does not exist" }
        Write-Host "pip could not reach PyPI -- installing from $wheels" -ForegroundColor Yellow
        & $py -m pip install --no-index --find-links $wheels -e ".[dev]"; Check 'pip install (wheelhouse)'
    }
    if (-not $SkipTests) { & $py -m pytest tests/ -q; Check 'pytest' }
} finally { Pop-Location }

# 3. UI packages
Step '3/4' 'SsisUi npm install'
Push-Location (Join-Path $tools 'SsisUi')
try { npm install; Check 'npm install' } finally { Pop-Location }

# 4. Start
if ($NoStart) { Write-Host "`nSetup complete (not starting, -NoStart)." -ForegroundColor Green; return }
Step '4/4' 'Starting SsisUi'
$startArgs = @{}
if ($PlatformRoot) { $startArgs.PlatformRoot = $PlatformRoot }
& (Join-Path $tools 'SsisUi\start-all.ps1') @startArgs
