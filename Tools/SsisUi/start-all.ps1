<#
Starts SsisUi (API + client), and optionally the Modernization Platform's backend and frontend,
each in its own PowerShell window so the logs stay visible.

  .\start-all.ps1                                   # SsisUi only
  .\start-all.ps1 -PlatformRoot C:\MP\client\modernization-platform

Ports: platform backend 8001, platform frontend 5174. SsisUi must not use 5174, so it
defaults to API 5180 and client 5181. Override with -SsisApiPort / -SsisClientPort.
#>
param(
    [string]$PlatformRoot = "",
    [int]$SsisApiPort = 5180,
    [int]$SsisClientPort = 5181
)

$ErrorActionPreference = 'Stop'
$ssisUi = $PSScriptRoot

function Start-Window([string]$title, [string]$dir, [string]$command) {
    $full = "`$Host.UI.RawUI.WindowTitle = '$title'; Set-Location '$dir'; $command"
    Start-Process powershell -ArgumentList '-NoExit', '-Command', $full | Out-Null
}

if (-not (Test-Path (Join-Path $ssisUi 'node_modules'))) {
    throw "Run 'npm install' in $ssisUi first."
}

if ($PlatformRoot) {
    $backend  = Join-Path $PlatformRoot 'backend'
    $frontend = Join-Path $PlatformRoot 'frontend'
    $python   = Join-Path $backend '.venv\Scripts\python.exe'
    foreach ($p in @($python, $frontend)) {
        if (-not (Test-Path $p)) { throw "Not found: $p. Check -PlatformRoot, and run the platform's bootstrap first." }
    }
    Start-Window 'Platform backend'  $backend  "& '$python' -m uvicorn app.main:app --host 127.0.0.1 --port 8001"
    Start-Window 'Platform frontend' $frontend 'npm run dev -- --port 5174 --strictPort'
}

$env:SSISUI_PORT = $SsisApiPort
$env:SSISUI_CLIENT_PORT = $SsisClientPort
Start-Window 'SsisUi API'    (Join-Path $ssisUi 'server') "`$env:SSISUI_PORT=$SsisApiPort; npm run dev"
Start-Window 'SsisUi client' (Join-Path $ssisUi 'client') "`$env:SSISUI_PORT=$SsisApiPort; `$env:SSISUI_CLIENT_PORT=$SsisClientPort; npm run dev -- --strictPort"

Write-Host "SsisUi:   http://localhost:$SsisClientPort"
if ($PlatformRoot) { Write-Host "Platform: http://localhost:5174" }
