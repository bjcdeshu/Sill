#Requires -Version 5.1
param(
    [ValidateSet("Debug", "Release", "Both")]
    [string]$Configuration = "Both",
    [switch]$SkipPublish,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "Sill.sln"
$appProjPath = Join-Path $repoRoot "src\Sill.App\Sill.App.csproj"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "dist"
}
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)

$dotnetExe = (& "$PSScriptRoot\bootstrap-dotnet.ps1" | Select-Object -Last 1).Trim()
if (-not (Test-Path $dotnetExe)) {
    throw "Portable dotnet.exe not found at '$dotnetExe'."
}

$env:DOTNET_ROOT = Split-Path -Parent $dotnetExe
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:DOTNET_NOLOGO = "1"

$configs = if ($Configuration -eq "Both") { @("Debug", "Release") } else { @($Configuration) }

Write-Host "[build] Restoring NuGet packages for Sill.sln..." -ForegroundColor Cyan
& $dotnetExe restore $slnPath -r win-x64 --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed (exit=$LASTEXITCODE)."
}

foreach ($cfg in $configs) {
    Write-Host "[build] Building Sill.sln ($cfg | x64)..." -ForegroundColor Cyan
    & $dotnetExe build $slnPath -c $cfg --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build -c $cfg failed (exit=$LASTEXITCODE)."
    }
}

if (-not $SkipPublish) {
    # Never delete existing working Sill.exe before publish succeeds; stage on the same volume first, validate, then swap atomically
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $resolvedOutputDir = (Resolve-Path -LiteralPath $OutputDir).Path

    $stageDir = Join-Path $resolvedOutputDir ".publish-stage-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    try {
        Write-Host "[build] Publishing portable self-contained win-x64 build to '$resolvedOutputDir'..." -ForegroundColor Cyan
        & $dotnetExe publish $appProjPath `
            -c Release `
            -r win-x64 `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true `
            -p:DebugType=embedded `
            -o $stageDir `
            --nologo

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed (exit=$LASTEXITCODE)."
        }

        $stagedExe = Join-Path $stageDir "Sill.exe"
        if (-not (Test-Path -LiteralPath $stagedExe)) {
            throw "Expected staged executable '$stagedExe' was not created."
        }

        $stagedNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        Get-ChildItem -LiteralPath $stageDir -File | ForEach-Object {
            [void]$stagedNames.Add($_.Name)
            $destFile = Join-Path $resolvedOutputDir $_.Name
            if (Test-Path -LiteralPath $destFile) {
                $backupFile = "$destFile.prev-bak"
                [System.IO.File]::Replace($_.FullName, $destFile, $backupFile, $true)
                if (Test-Path -LiteralPath $backupFile) {
                    Remove-Item -LiteralPath $backupFile -Force -ErrorAction SilentlyContinue
                }
            }
            else {
                [System.IO.File]::Move($_.FullName, $destFile)
            }
        }

        foreach ($staleArtifact in @("Sill.pdb", "Sill.dll", "Sill.deps.json", "Sill.runtimeconfig.json")) {
            if (-not $stagedNames.Contains($staleArtifact)) {
                $stalePath = Join-Path $resolvedOutputDir $staleArtifact
                if (Test-Path -LiteralPath $stalePath) {
                    Remove-Item -LiteralPath $stalePath -Force
                }
            }
        }
    }
    finally {
        if (Test-Path -LiteralPath $stageDir) {
            Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $publishedExe = Join-Path $OutputDir "Sill.exe"
    if (-not (Test-Path -LiteralPath $publishedExe)) {
        throw "Expected portable executable '$publishedExe' was not created."
    }

    $sizeMb = [Math]::Round((Get-Item -LiteralPath $publishedExe).Length / 1MB, 2)
    Write-Host "[build] Portable executable ready: $publishedExe ($sizeMb MB)" -ForegroundColor Green
}
