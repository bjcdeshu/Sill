#Requires -Version 5.1
param(
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot
$distExe = Join-Path $repoRoot "dist\Sill.exe"

$dotnetExe = (& "$PSScriptRoot\bootstrap-dotnet.ps1" | Select-Object -Last 1).Trim()
$env:DOTNET_ROOT = Split-Path -Parent $dotnetExe
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_NOLOGO = "1"

# Gate 1: Full Debug + Release Build & Portable dist/ Publish
if (-not $SkipBuild) {
    & "$PSScriptRoot\build.ps1" -Configuration Both
}

# Gate 2: Run all 4 xUnit test suites in Release mode
$testSuites = @(
    "tests\Sill.Core.Media.Tests\Sill.Core.Media.Tests.csproj",
    "tests\Sill.Core.Lyrics.Tests\Sill.Core.Lyrics.Tests.csproj",
    "tests\Sill.Overlay.Tests\Sill.Overlay.Tests.csproj",
    "tests\Sill.App.Tests\Sill.App.Tests.csproj"
)

foreach ($relSuite in $testSuites) {
    $suitePath = Join-Path $repoRoot $relSuite
    Write-Host "[verify] Running xUnit suite: $relSuite..." -ForegroundColor Cyan
    & $dotnetExe test $suitePath -c Release --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) {
        throw "xUnit suite failed: $relSuite (exit=$LASTEXITCODE)."
    }
}

# Gate 3: Non-intrusive --headless-smoke against standalone portable dist\Sill.exe
if (-not (Test-Path $distExe)) {
    throw "Portable executable not found at '$distExe'."
}

if (-not ("SillFocusGuard" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class SillFocusGuard {
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
}
"@
}

$fgBefore = [SillFocusGuard]::GetForegroundWindow()

Write-Host "[verify] Running standalone portable --headless-smoke (DOTNET_ROOT cleared to verify zero-runtime portability)..." -ForegroundColor Cyan
$savedDotnetRoot = $env:DOTNET_ROOT
$savedOutputEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $env:DOTNET_ROOT = ""
    $smokeOutput = & $distExe --headless-smoke 2>&1 | Out-String
    $smokeExit = $LASTEXITCODE
}
finally {
    $env:DOTNET_ROOT = $savedDotnetRoot
    [Console]::OutputEncoding = $savedOutputEncoding
}

Write-Host $smokeOutput.Trim()

if ($smokeExit -ne 0) {
    throw "--headless-smoke exited with non-zero code $smokeExit."
}

$requiredTokens = @(
    "Success=True",
    "D3D11_D2D1=True",
    "HostBackdrop=True",
    "Target=True",
    "ExStyles=True",
    "SmtcManager=True",
    "FocusPreserved=True"
)

foreach ($token in $requiredTokens) {
    if ($smokeOutput -notmatch [Regex]::Escape($token)) {
        throw "--headless-smoke output missing required verification token '$token'."
    }
}

$fgAfter = [SillFocusGuard]::GetForegroundWindow()
$fgAfterPid = [uint32]0
if ($fgAfter -ne [IntPtr]::Zero) {
    [void][SillFocusGuard]::GetWindowThreadProcessId($fgAfter, [ref]$fgAfterPid)
}

if ($fgBefore -ne $fgAfter) {
    throw "Foreground focus changed during --headless-smoke ($fgBefore -> $fgAfter, pid=$fgAfterPid)!"
}

Write-Host "[verify] All 3 gates PASSED (Debug+Release build, 4/4 xUnit suites, portable --headless-smoke with foreground focus preserved: $fgBefore -> $fgAfter)." -ForegroundColor Green
