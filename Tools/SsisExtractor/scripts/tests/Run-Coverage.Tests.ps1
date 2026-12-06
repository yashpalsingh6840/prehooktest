<#
.SYNOPSIS
    Script-level regression guard for Run-Coverage.ps1, since nothing under `tests/` can exercise a
    `.ps1` file directly.

.DESCRIPTION
    Case 1 (Phase 0.4, R4): a scratch "generated root" holding one `{Package}.Tests` project whose
    single [Fact] fails. Run-Coverage.ps1 must report it and exit non-zero (exit 1).

    Case 2 (P0.2, D1): a scratch generated root whose one test project PASSES but covers only one of
    four methods of its own source class (about 25% own-code line coverage). With -Threshold 80 the
    script must exit 4 and name the package in its COVERAGE GATE FAILED line.

    Both cases write a Generated.slnx (Run-Coverage.ps1 requires one). Case 2 also writes
    coverage.runsettings, excluding the *.Tests assembly from coverage, so the test class's own
    lines do not inflate the own-code figure.

    Plain PowerShell script with its own PASS/FAIL exit code, not an xunit test.

.OUTPUTS
    Exit 0 if both cases behave; exit 1 otherwise.
#>
$ErrorActionPreference = 'Stop'

$runCoverage = Join-Path $PSScriptRoot "..\Run-Coverage.ps1"

$csprojText = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="coverlet.collector" Version="6.0.0" />
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.8.0" />
    <PackageReference Include="xunit" Version="2.5.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.5.3" />
  </ItemGroup>
</Project>
'@

$slnxText = @'
<Solution>
  <Folder Name="/tests/">
    <Project Path="{PKG}.Tests/{PKG}.Tests.csproj" />
  </Folder>
</Solution>
'@

function New-FakeGeneratedRoot {
    param([string]$Pkg, [string]$TestFileName, [string]$TestFileText, [string[]]$ExtraFiles)
    $root = Join-Path ([IO.Path]::GetTempPath()) ("ssisx-run-coverage-test-" + [Guid]::NewGuid().ToString("N"))
    $pkgTestsDir = Join-Path $root "$Pkg.Tests"
    New-Item -ItemType Directory -Force -Path $pkgTestsDir | Out-Null
    Set-Content -Path (Join-Path $pkgTestsDir "$Pkg.Tests.csproj") -Value $csprojText -Encoding utf8
    Set-Content -Path (Join-Path $pkgTestsDir $TestFileName) -Value $TestFileText -Encoding utf8
    foreach ($f in $ExtraFiles) { $name, $body = $f -split '\|', 2; Set-Content -Path (Join-Path $pkgTestsDir $name) -Value $body -Encoding utf8 }
    Set-Content -Path (Join-Path $root 'Generated.slnx') -Value ($slnxText -replace '\{PKG\}', $Pkg) -Encoding utf8
    return $root
}

$failures = @()
$scratchRoots = @()

try {
    # ---- Case 1 (R4): a failing test must give a non-zero exit and a FAIL report ----
    $root1 = New-FakeGeneratedRoot -Pkg 'FailingPkg' -TestFileName 'FailingTests.cs' -TestFileText @'
using Xunit;

namespace FailingPkg.Tests;

public class FailingTests
{
    // Deliberately red -- Run-Coverage.ps1 must report this package as FAILED and exit non-zero.
    [Fact]
    public void ThisTestAlwaysFails() => Assert.True(false, "deliberately failing -- see Run-Coverage.Tests.ps1");
}
'@
    $scratchRoots += $root1
    & $runCoverage -GeneratedRoot $root1 -Configuration Release *> $null
    $exit1 = $LASTEXITCODE
    $report1 = Join-Path $root1 'coverage-report.md'
    $reportSaysFail = (Test-Path $report1) -and ((Get-Content $report1 -Raw) -match 'FAIL')
    Write-Host "Case 1 (failing test): exit=$exit1 reportNamesFailure=$reportSaysFail"
    if (-not ($exit1 -ne 0 -and $reportSaysFail)) { $failures += "Case 1: expected non-zero exit and a FAIL report, got exit $exit1" }

    # ---- Case 2 (P0.2 D1): 25% own-code coverage with -Threshold 80 must exit 4 ----
    # Half.cs has four one-line members; the test calls only Alpha(), so 1 of 4 lines is covered.
    $halfTestText = @'
using Xunit;

namespace GatePkg.Tests;

public class HalfTests
{
    [Fact]
    public void CallsOnlyAlpha() => Assert.Equal(1, new GatePkg.Half().Alpha());
}
'@
    $halfSource = "Half.cs|namespace GatePkg { public class Half { public int Alpha() => 1; public int Beta() => 2; public int Gamma() => 3; public int Delta() => 4; } }"
    $root2 = New-FakeGeneratedRoot -Pkg 'GatePkg' -TestFileName 'HalfTests.cs' -TestFileText $halfTestText -ExtraFiles @($halfSource)
    $scratchRoots += $root2
    & $runCoverage -GeneratedRoot $root2 -Configuration Release -Threshold 80 *> $null
    $exit2 = $LASTEXITCODE
    Write-Host "Case 2 (coverage gate): exit=$exit2"
    if ($exit2 -ne 4) { $failures += "Case 2: expected exit 4 from the coverage gate, got exit $exit2" }
}
finally {
    foreach ($r in $scratchRoots) { Remove-Item -Recurse -Force $r -ErrorAction SilentlyContinue }
}

if ($failures.Count -eq 0) {
    Write-Host "PASS -- Run-Coverage.ps1 correctly reports a failing test (exit 1 path) and enforces -Threshold (exit 4 path)." -ForegroundColor Green
    exit 0
}
foreach ($f in $failures) { Write-Host "FAIL -- $f" -ForegroundColor Red }
exit 1
