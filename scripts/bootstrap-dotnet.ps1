#Requires -Version 5.1
param(
    [string]$Channel = "10.0",
    [string]$InstallDir = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    if ($env:SILL_DOTNET_DIR -and (Test-Path (Join-Path $env:SILL_DOTNET_DIR "dotnet.exe"))) {
        $InstallDir = $env:SILL_DOTNET_DIR
    } else {
        $localToolsDir = Join-Path $repoRoot ".tools\dotnet"
        $systemDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
        if (Test-Path (Join-Path $localToolsDir "dotnet.exe")) {
            $InstallDir = $localToolsDir
        } elseif ($systemDotnet -and $systemDotnet.Source) {
            $sdkList = & $systemDotnet.Source --list-sdks 2>$null | Out-String
            if ($sdkList -match "(?m)^$([Regex]::Escape($Channel))\.") {
                $InstallDir = Split-Path -Parent $systemDotnet.Source
            } else {
                $InstallDir = $localToolsDir
            }
        } else {
            $InstallDir = $localToolsDir
        }
    }
}

$dotnetExe = Join-Path $InstallDir "dotnet.exe"

if (-not (Test-Path $dotnetExe)) {
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    $metaPath = Join-Path $InstallDir "releases-$Channel.json"
    $metaUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$Channel/releases.json"
    Write-Host "[bootstrap-dotnet] Resolving latest .NET $Channel SDK metadata via curl.exe..." -ForegroundColor Cyan
    & C:\Windows\System32\curl.exe -fsSL --retry 3 --connect-timeout 10 -o $metaPath $metaUrl
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to fetch $metaUrl via curl.exe (exit=$LASTEXITCODE)."
    }

    $meta = Get-Content -Raw -Encoding UTF8 $metaPath | ConvertFrom-Json
    $latestSdkVersion = $meta.'latest-sdk'
    $zipUrl = $null
    foreach ($rel in $meta.releases) {
        if ($rel.sdk.version -eq $latestSdkVersion) {
            foreach ($f in $rel.sdk.files) {
                if ($f.rid -eq "win-x64" -and $f.url -like "*.zip") {
                    $zipUrl = $f.url
                    break
                }
            }
        }
        if ($zipUrl) { break }
    }
    if (-not $zipUrl) {
        $zipUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/$latestSdkVersion/dotnet-sdk-$latestSdkVersion-win-x64.zip"
    }

    $zipPath = Join-Path $InstallDir "dotnet-sdk-$latestSdkVersion-win-x64.zip"
    Write-Host "[bootstrap-dotnet] Downloading .NET SDK $latestSdkVersion ($zipUrl)..." -ForegroundColor Cyan
    & C:\Windows\System32\curl.exe -fSL --retry 3 --connect-timeout 15 -o $zipPath $zipUrl
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $zipPath)) {
        throw "Failed to download .NET SDK archive from $zipUrl (exit=$LASTEXITCODE)."
    }

    Write-Host "[bootstrap-dotnet] Extracting .NET SDK $latestSdkVersion via tar.exe..." -ForegroundColor Cyan
    & C:\Windows\System32\tar.exe -xf $zipPath -C $InstallDir
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $dotnetExe)) {
        throw "Failed to extract .NET SDK archive into $InstallDir (exit=$LASTEXITCODE)."
    }

    Remove-Item -Force $zipPath, $metaPath -ErrorAction SilentlyContinue
    Remove-Item -Force (Join-Path $InstallDir "dotnet-install.ps1") -ErrorAction SilentlyContinue
}

$env:DOTNET_ROOT = $InstallDir
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_NOLOGO = "1"
if (($env:PATH -split ';') -notcontains $InstallDir) {
    $env:PATH = "$InstallDir;$env:PATH"
}

Write-Output $dotnetExe
