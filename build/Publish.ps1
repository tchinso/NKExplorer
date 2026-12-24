<#
.SYNOPSIS
    Builds the self-contained NKExplorer executable and the Inno Setup installer.

.DESCRIPTION
    The standalone is one self-contained single-file executable. The installer is
    built from a second, folder-based self-contained publish of the same project
    and version, so the scheduled administrator task runs protected runtime files
    in Program Files instead of extracting native libraries to a user-writable
    temporary folder.

    The repository's local .NET 10 SDK and Inno Setup 6 are preferred and the tools
    on PATH are used as a fallback. Every external command is checked; a failed
    build never leaves a new file in dist.
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $root 'NKExplorer.csproj'))) {
    throw "NKExplorer.csproj was not found above the build folder: $root"
}
Push-Location $root
try {
    $stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')

    function Resolve-Tool {
        param([string] $Name, [string[]] $Candidates)
        foreach ($candidate in $Candidates) {
            if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
            if (Test-Path -LiteralPath $candidate) { return (Resolve-Path -LiteralPath $candidate).Path }
        }
        $command = Get-Command $Name -ErrorAction SilentlyContinue
        if ($command) { return $command.Source }
        throw "$Name was not found. Checked: $($Candidates -join ', ') and PATH."
    }

    $dotnet = Resolve-Tool 'dotnet' @(
        (Join-Path $root '.tools\dotnet10\dotnet.exe'),
        (Join-Path $root '.tools\dotnet\dotnet.exe')
    )
    $iscc = Resolve-Tool 'ISCC.exe' @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )

    [xml] $project = Get-Content -LiteralPath (Join-Path $root 'NKExplorer.csproj')
    $version = (@($project.Project.PropertyGroup) | Where-Object { $_.Version } | Select-Object -First 1).Version
    if ([string]::IsNullOrWhiteSpace($version)) { $version = '1.0.0' }

    $stagingRoot = Join-Path $root "artifacts\publish-$stamp"
    $publishDirectory = Join-Path $stagingRoot 'publish'
    $installedDirectory = Join-Path $stagingRoot 'installed'
    $installerDirectory = Join-Path $stagingRoot 'installer'
    $buildTemp = Join-Path $root '.tools\buildtemp'
    $nugetPackages = Join-Path $env:USERPROFILE '.nuget\packages'
    $distDirectory = Join-Path $root 'dist'
    New-Item -ItemType Directory -Force -Path $publishDirectory, $installedDirectory, $installerDirectory, $buildTemp, $distDirectory | Out-Null

    "NKExplorer $version"
    "dotnet : $dotnet"
    "ISCC   : $iscc"
    "staging: $stagingRoot"

    $previousTemp = $env:TEMP
    $previousTmp = $env:TMP
    $previousPackages = $env:NUGET_PACKAGES
    try {
        # This development profile denies writes to the user %TEMP%, which the
        # MSBuild node host needs; keep the redirect inside this process only.
        $env:TEMP = $buildTemp
        $env:TMP = $buildTemp
        $env:NUGET_PACKAGES = $nugetPackages

        & $dotnet restore (Join-Path $root 'NKExplorer.csproj') -r $Runtime `
            -p:SelfContained=true -p:PublishSingleFile=true `
            --source $nugetPackages --source (Join-Path $root '.tools\nuget') -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE." }

        & $dotnet publish (Join-Path $root 'NKExplorer.csproj') -c $Configuration -r $Runtime `
            --self-contained true --no-restore `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:PublishTrimmed=false -p:PublishReadyToRun=false `
            -p:DebugType=None -p:DebugSymbols=false -p:NuGetAudit=false `
            -o $publishDirectory
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

        # Installed folder deployment: no single-file extraction, so the elevated
        # task never loads runtime files from a user-writable temporary folder.
        & $dotnet restore (Join-Path $root 'NKExplorer.csproj') -r $Runtime `
            -p:SelfContained=true -p:PublishSingleFile=false `
            --source $nugetPackages --source (Join-Path $root '.tools\nuget') -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore (installed) failed with exit code $LASTEXITCODE." }

        & $dotnet publish (Join-Path $root 'NKExplorer.csproj') -c $Configuration -r $Runtime `
            --self-contained true --no-restore `
            -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=false -p:StartupHookSupport=false `
            -p:PublishTrimmed=false -p:PublishReadyToRun=false `
            -p:DebugType=None -p:DebugSymbols=false -p:NuGetAudit=false `
            -o $installedDirectory
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish (installed) failed with exit code $LASTEXITCODE." }
    }
    finally {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
        $env:NUGET_PACKAGES = $previousPackages
    }

    $publishedExe = Join-Path $publishDirectory 'NKExplorer.exe'
    if (-not (Test-Path -LiteralPath $publishedExe)) {
        throw "The single-file executable was not produced at $publishedExe."
    }
    $publishFiles = @(Get-ChildItem -LiteralPath $publishDirectory -File)
    if ($publishFiles.Count -ne 1) {
        throw "The publish folder should hold exactly one self-contained file but has: $(($publishFiles | ForEach-Object Name) -join ', ')."
    }
    if ((Get-Item -LiteralPath $publishedExe).Length -lt 10MB) {
        throw 'The published executable is unexpectedly small; the single-file publish probably failed.'
    }

    $installedExe = Join-Path $installedDirectory 'NKExplorer.exe'
    foreach ($required in @('NKExplorer.exe', 'NKExplorer.dll', 'NKExplorer.deps.json', 'NKExplorer.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $installedDirectory $required))) {
            throw "The installed folder publish is missing $required."
        }
    }
    $installedFiles = @(Get-ChildItem -LiteralPath $installedDirectory -File -Recurse)
    if ($installedFiles.Count -lt 10) {
        throw "The installed folder publish is unexpectedly small: $($installedFiles.Count) files."
    }
    if ((Get-Item -LiteralPath $installedExe).Length -lt 50KB) {
        throw 'The installed folder apphost is unexpectedly small.'
    }
    if (@(Get-ChildItem -LiteralPath $installedDirectory -Filter '*.pdb' -File -Recurse).Count -ne 0) {
        throw 'Symbol files leaked into the installed folder publish.'
    }

    & $iscc "/DSourceDir=$installedDirectory" "/DAppVersion=$version" "/O$installerDirectory" '/FNKExplorer-Setup' (Join-Path $root 'installer\NKExplorer.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE." }

    $setupExe = Join-Path $installerDirectory 'NKExplorer-Setup.exe'
    if (-not (Test-Path -LiteralPath $setupExe)) { throw "The installer was not produced at $setupExe." }
    if ((Get-Item -LiteralPath $setupExe).Length -lt 1MB) { throw 'The installer is unexpectedly small.' }

    $standaloneTarget = Join-Path $distDirectory 'NKExplorer-Standalone.exe'
    $setupTarget = Join-Path $distDirectory 'NKExplorer-Setup.exe'
    Copy-Item -LiteralPath $publishedExe -Destination $standaloneTarget -Force
    Copy-Item -LiteralPath $setupExe -Destination $setupTarget -Force

    Get-ChildItem -LiteralPath $distDirectory -File | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize | Out-String -Width 200
    Get-FileHash -Algorithm SHA256 -LiteralPath $standaloneTarget, $setupTarget | Select-Object Path, Hash | Format-List | Out-String -Width 200
    'done'
}
finally {
    Pop-Location
}
