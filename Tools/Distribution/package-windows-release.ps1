[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$RuntimeIdentifier = "win-x64",

    [string]$Version = "",

    [ValidateSet("ReadyToRun", "NativeAot")]
    [string]$PublishMode = "ReadyToRun"
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$csproj = Join-Path $repoRoot "MacExplorer.csproj"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content $csproj -Encoding UTF8
    $Version = ($projXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Unable to resolve Version from MacExplorer.csproj"
}

$outRoot = Join-Path $repoRoot "publish\windows"
$stageDir = Join-Path $outRoot "$RuntimeIdentifier\singlefile"

if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host "[MExplorer] Publishing single-file $Version ($RuntimeIdentifier, $PublishMode)..." -ForegroundColor Cyan

$publishArgs = @(
    "publish", $csproj,
    "-c", "Release",
    "-r", $RuntimeIdentifier,
    "-o", $stageDir,
    "/nodeReuse:false",
    "-p:DistributionChannel=Website",
    "-p:Version=$Version",
    "-p:SelfContained=true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:IncludeAllContentForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugSymbols=false",
    "-p:DebugType=None"
)

if ($PublishMode -eq "NativeAot") {
    $publishArgs += "-p:PublishAot=true"
} else {
    $publishArgs += "-p:PublishAot=false"
    $publishArgs += "-p:PublishReadyToRun=true"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$builtExe = Join-Path $stageDir "MacExplorer.exe"
if (-not (Test-Path $builtExe)) {
    throw "Published single-file executable missing: $builtExe"
}

# Optional Authenticode signing when WINDOWS_SIGN_PFX / WINDOWS_SIGN_PASSWORD are configured
function Invoke-AuthenticodeSign([string]$TargetPath) {
    $pfx = $env:WINDOWS_SIGN_PFX
    if ([string]::IsNullOrWhiteSpace($pfx) -or -not (Test-Path $pfx)) { return }
    $signtool = Get-Command signtool.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $signtool) { return }
    $args = @("sign", "/fd", "SHA256", "/tr", "http://timestamp.digicert.com", "/td", "SHA256", "/f", $pfx)
    if (-not [string]::IsNullOrWhiteSpace($env:WINDOWS_SIGN_PASSWORD)) {
        $args += @("/p", $env:WINDOWS_SIGN_PASSWORD)
    }
    $args += $TargetPath
    & $signtool @args
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed for $TargetPath"
    }
}

$finalExe = Join-Path $outRoot "MExplorer-$Version-$RuntimeIdentifier.exe"
Copy-Item -Path $builtExe -Destination $finalExe -Force
Invoke-AuthenticodeSign $finalExe

$exeHash = (Get-FileHash $finalExe -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$finalExe.sha256" -Value "$exeHash  $(Split-Path $finalExe -Leaf)" -Encoding Ascii
Write-Host "[MExplorer] Single-file EXE ready: $finalExe ($('{0:N1}' -f ((Get-Item $finalExe).Length / 1MB)) MB)" -ForegroundColor Green
