[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$RuntimeIdentifier,

    [Parameter(Mandatory = $true)]
    [string]$OutputPath
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$wamrLib = Join-Path $repoRoot "ThirdParty\WAMR\$RuntimeIdentifier\libiwasm.lib"
$wamrInclude = Join-Path $repoRoot "ThirdParty\WAMR\include"
$sourceCpp = Join-Path $repoRoot "Platforms\Windows\PluginWorker\PluginWorker.cpp"
$arm64Asm = Join-Path $repoRoot "Platforms\Windows\PluginWorker\invokeNative_arm64.asm"
$manifestPath = Join-Path $repoRoot "Platforms\Windows\PluginWorker\PluginWorker.manifest"

if (-not (Test-Path $wamrLib)) {
    throw "Missing WAMR static library for ${RuntimeIdentifier}: $wamrLib"
}

$resolvedOutput = $OutputPath
if (-not [System.IO.Path]::IsPathRooted($resolvedOutput)) {
    $resolvedOutput = Join-Path $repoRoot $resolvedOutput
}
$outputDir = Split-Path -Parent $resolvedOutput
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

$objDir = Join-Path $repoRoot "obj\PluginWorker\$RuntimeIdentifier\build-$PID"
New-Item -ItemType Directory -Path $objDir -Force | Out-Null
$objFile = Join-Path $objDir "PluginWorker.obj"
$stagedExe = Join-Path $objDir "MacExplorer.PluginWorker.exe"

$vcvarsArch = switch ($RuntimeIdentifier) {
    "win-x64"   { "amd64" }
    "win-arm64" {
        if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) { "arm64" }
        else { "amd64_arm64" }
    }
    default     { throw "Unsupported Windows RuntimeIdentifier: $RuntimeIdentifier" }
}

function Find-VsDevEnv {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($installPath) {
            $vcvarsall = Join-Path $installPath "VC\Auxiliary\Build\vcvarsall.bat"
            if (Test-Path $vcvarsall) { return $vcvarsall }
        }
        $fallbackPath = & $vswhere -latest -products * -property installationPath 2>$null
        if ($fallbackPath) {
            $vcvarsall = Join-Path $fallbackPath "VC\Auxiliary\Build\vcvarsall.bat"
            if (Test-Path $vcvarsall) { return $vcvarsall }
        }
    }
    return $null
}

$extraObjs = @()
$arm64Obj = Join-Path $objDir "invokeNative_arm64.obj"
if ($RuntimeIdentifier -eq "win-arm64") {
    $extraObjs += "`"$arm64Obj`""
}

$clArgs = @(
    "/nologo",
    "/std:c++17",
    "/O2",
    "/MT",
    "/EHsc",
    "/utf-8",
    "/W3",
    "/I`"$wamrInclude`"",
    "/Fo`"$objFile`"",
    "/Fe`"$stagedExe`"",
    "`"$sourceCpp`""
) + $extraObjs + @(
    "`"$wamrLib`"",
    "/link",
    "/SUBSYSTEM:CONSOLE",
    "/IMPLIB:`"$objDir\MacExplorer.PluginWorker.lib`"",
    "/MANIFEST:EMBED",
    "/MANIFESTINPUT:`"$manifestPath`"",
    "ws2_32.lib",
    "pathcch.lib",
    "bcrypt.lib",
    "ntdll.lib",
    "kernel32.lib"
) -join " "

$buildSteps = @()
if ($RuntimeIdentifier -eq "win-arm64") {
    $buildSteps += "armasm64.exe -nologo -o `"$arm64Obj`" `"$arm64Asm`""
}
$buildSteps += "cl.exe $clArgs"
$buildCmd = $buildSteps -join " && "

$clInPath = Get-Command cl.exe -ErrorAction SilentlyContinue
if ($clInPath -and ($RuntimeIdentifier -ne "win-arm64" -or (Get-Command armasm64.exe -ErrorAction SilentlyContinue))) {
    $cmdLine = $buildCmd
} else {
    $vcvarsall = Find-VsDevEnv
    if (-not $vcvarsall) {
        throw "Visual Studio C++ build tools (cl.exe / vcvarsall.bat) not found."
    }
    $cmdLine = "`"$vcvarsall`" $vcvarsArch >nul && $buildCmd"
}

Write-Host "[Windows] Building MacExplorer.PluginWorker.exe ($RuntimeIdentifier)..."
try {
    & cmd.exe /c $cmdLine
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to compile MacExplorer.PluginWorker.exe (exit code $LASTEXITCODE)"
    }

    if (-not (Test-Path $stagedExe)) {
        throw "Expected worker binary was not produced: $stagedExe"
    }

    Copy-Item -Path $stagedExe -Destination $resolvedOutput -Force
} finally {
    Remove-Item -Path $objDir -Recurse -Force -ErrorAction SilentlyContinue
}
