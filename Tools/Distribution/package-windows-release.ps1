[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$RuntimeIdentifier = "win-x64",

    [string]$Version = "",

    [ValidateSet("NativeAot", "ReadyToRun")]
    [string]$PublishMode = "NativeAot",

    [ValidateSet("", "Speed", "Size")]
    [string]$OptimizationPreference = "",

    [string]$StageSubDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$csproj = Join-Path $repoRoot "MacExplorer.csproj"
$indexServiceCsproj = Join-Path $repoRoot "Tools\WindowsIndexService\MExplorer.IndexService.csproj"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content $csproj -Encoding UTF8
    $Version = ($projXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Unable to resolve Version from MacExplorer.csproj"
}

$outRoot = Join-Path $repoRoot "publish\windows"
$stageDir = if ([string]::IsNullOrWhiteSpace($StageSubDir)) {
    Join-Path $outRoot "$RuntimeIdentifier\$($PublishMode.ToLowerInvariant())"
} else {
    Join-Path $outRoot $StageSubDir
}

if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host "[MExplorer] Publishing $Version ($RuntimeIdentifier, $PublishMode)..." -ForegroundColor Cyan

$publishArgs = @(
    "publish", $csproj,
    "-c", "Release",
    "-r", $RuntimeIdentifier,
    "-o", $stageDir,
    "/nodeReuse:false",
    "-p:DistributionChannel=Website",
    "-p:Version=$Version",
    "-p:SelfContained=true",
    "-p:DebugSymbols=false",
    "-p:DebugType=None",
    "-p:AllowedReferenceRelatedFileExtensions=none"
)

if ($PublishMode -eq "NativeAot") {
    $publishArgs += "-p:PublishAot=true"
    $publishArgs += "-p:IlcDehydrate=false"
    if (-not [string]::IsNullOrWhiteSpace($OptimizationPreference)) {
        $publishArgs += "-p:OptimizationPreference=$OptimizationPreference"
        Write-Host "[MExplorer] OptimizationPreference=$OptimizationPreference" -ForegroundColor DarkCyan
    }
} else {
    $publishArgs += "-p:PublishAot=false"
    $publishArgs += "-p:PublishReadyToRun=true"
    $publishArgs += "-p:PublishSingleFile=true"
    $publishArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
    $publishArgs += "-p:IncludeAllContentForSelfExtract=true"
    $publishArgs += "-p:EnableCompressionInSingleFile=true"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$builtExe = Join-Path $stageDir "MacExplorer.exe"
if (-not (Test-Path $builtExe)) {
    throw "Published executable missing: $builtExe"
}

# Remove debug symbol & XML doc files shipped by third-party native NuGets (e.g. libSkiaSharp.pdb ~80MB).
Get-ChildItem -Path $stageDir -Recurse -Include "*.pdb","*.xml" -File -ErrorAction SilentlyContinue | Remove-Item -Force

# Optional Authenticode signing when WINDOWS_SIGN_PFX / WINDOWS_SIGN_PASSWORD are configured
function Invoke-AuthenticodeSign([string]$TargetPath) {
    $pfx = $env:WINDOWS_SIGN_PFX
    if ([string]::IsNullOrWhiteSpace($pfx) -or -not (Test-Path $pfx)) { return }
    $signtool = Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $signtool) { return }
    $signArgs = @("sign", "/fd", "SHA256", "/tr", "http://timestamp.digicert.com", "/td", "SHA256", "/f", $pfx)
    if (-not [string]::IsNullOrWhiteSpace($env:WINDOWS_SIGN_PASSWORD)) {
        $signArgs += @("/p", $env:WINDOWS_SIGN_PASSWORD)
    }
    $signArgs += $TargetPath
    & $signtool @signArgs
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed for $TargetPath"
    }
}

# Publish and stage the lightweight read-only NTFS index helper service alongside the main executable.
$indexServiceStage = Join-Path $outRoot "$RuntimeIdentifier\index-service-$($PublishMode.ToLowerInvariant())"
if (Test-Path $indexServiceStage) { Remove-Item $indexServiceStage -Recurse -Force }
$indexPublishArgs = @(
    "publish", $indexServiceCsproj,
    "-c", "Release",
    "-r", $RuntimeIdentifier,
    "-o", $indexServiceStage,
    "/nodeReuse:false",
    "-p:Version=$Version",
    "-p:SelfContained=true",
    "-p:DebugSymbols=false",
    "-p:DebugType=None"
)
if ($PublishMode -eq "NativeAot") {
    $indexPublishArgs += @("-p:PublishAot=true", "-p:IlcDehydrate=false")
    if (-not [string]::IsNullOrWhiteSpace($OptimizationPreference)) {
        $indexPublishArgs += "-p:OptimizationPreference=$OptimizationPreference"
    }
} else {
    $indexPublishArgs += @(
        "-p:PublishAot=false",
        "-p:PublishReadyToRun=true",
        "-p:PublishSingleFile=true",
        "-p:EnableCompressionInSingleFile=true"
    )
}
Write-Host "[MExplorer] Publishing MExplorer.IndexService ($RuntimeIdentifier, $PublishMode)..." -ForegroundColor Cyan
& dotnet @indexPublishArgs
if ($LASTEXITCODE -ne 0) {
    throw "MExplorer.IndexService publish failed with exit code $LASTEXITCODE"
}
$indexServiceExe = Join-Path $indexServiceStage "MExplorer.IndexService.exe"
if (-not (Test-Path $indexServiceExe)) {
    throw "Published index service executable missing: $indexServiceExe"
}
$stagedIndexService = Join-Path $stageDir "MExplorer.IndexService.exe"
Copy-Item -Path $indexServiceExe -Destination $stagedIndexService -Force
Invoke-AuthenticodeSign $stagedIndexService

if ($PublishMode -eq "NativeAot") {
    # Rename primary entry point to MExplorer.exe so portable archive UX matches product branding.
    $brandedExe = Join-Path $stageDir "MExplorer.exe"
    if (Test-Path $brandedExe) { Remove-Item $brandedExe -Force }
    Move-Item -Path $builtExe -Destination $brandedExe -Force

    # Verify essential native runtime libraries exist alongside the NativeAOT binary.
    foreach ($req in @("MExplorer.exe", "MExplorer.IndexService.exe", "libSkiaSharp.dll", "av_libglesv2.dll", "e_sqlite3.dll", "libHarfBuzzSharp.dll")) {
        $reqPath = Join-Path $stageDir $req
        if (-not (Test-Path $reqPath)) {
            throw "Required NativeAOT runtime file missing from stage directory: $req"
        }
    }

    Invoke-AuthenticodeSign $brandedExe
    $workerExe = Join-Path $stageDir "MacExplorer.PluginWorker.exe"
    if (Test-Path $workerExe) {
        Invoke-AuthenticodeSign $workerExe
    }

    $finalZip = Join-Path $outRoot "MExplorer-$Version-$RuntimeIdentifier.zip"
    if (Test-Path $finalZip) { Remove-Item $finalZip -Force }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageDir,
        $finalZip,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $zipHash = (Get-FileHash $finalZip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$finalZip.sha256" -Value "$zipHash  $(Split-Path $finalZip -Leaf)" -Encoding Ascii

    $exeMb = (Get-Item $brandedExe).Length / 1MB
    $unpackedMb = ((Get-ChildItem -Path $stageDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB
    $zipMb = (Get-Item $finalZip).Length / 1MB
    Write-Host "[MExplorer] NativeAOT portable ZIP ready: $finalZip ($('{0:N2}' -f $exeMb) MB exe, $('{0:N1}' -f $zipMb) MB zip, $('{0:N1}' -f $unpackedMb) MB unpacked)" -ForegroundColor Green
} else {
    $finalExe = Join-Path $outRoot "MExplorer-$Version-$RuntimeIdentifier.exe"
    Copy-Item -Path $builtExe -Destination $finalExe -Force
    Invoke-AuthenticodeSign $finalExe

    $exeHash = (Get-FileHash $finalExe -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$finalExe.sha256" -Value "$exeHash  $(Split-Path $finalExe -Leaf)" -Encoding Ascii
    Write-Host "[MExplorer] Single-file EXE ready: $finalExe ($('{0:N1}' -f ((Get-Item $finalExe).Length / 1MB)) MB)" -ForegroundColor Green
}
