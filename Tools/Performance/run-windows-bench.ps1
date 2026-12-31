[CmdletBinding()]
param(
    [string]$AwAuiDir = "C:\dev\bench-out\awaui-aot",
    [string]$AvaloniaDir = "C:\dev\bench-out\avalonia-aot",
    [string]$RepoRoot = "C:\dev\FKFinder-awaui-bench",
    [string]$DataRoot = "C:\bench-data",
    [string]$WorkRoot = "C:\bench-work",
    [int]$StartupRuns = 7,
    [switch]$SmokeOnly,
    [switch]$SkipStartup,
    [switch]$SkipInteractive,
    [switch]$CleanupTempData
)

$ErrorActionPreference = "Stop"

# 1. Strip debug symbols and XML docs identically from both publish directories (matches package-windows-release.ps1)
foreach ($d in @($AwAuiDir, $AvaloniaDir)) {
    if (Test-Path $d) {
        Get-ChildItem -Path $d -Recurse -Include "*.pdb", "*.xml" -File -ErrorAction SilentlyContinue | Remove-Item -Force
    }
}

Write-Host "=== AWAUI PUBLISH DIR ===" -ForegroundColor Cyan
Get-ChildItem $AwAuiDir -File | Sort-Object Length -Descending |
    Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize

Write-Host "=== AVALONIA PUBLISH DIR ===" -ForegroundColor Cyan
Get-ChildItem $AvaloniaDir -File | Sort-Object Length -Descending |
    Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize

# 2. Close pre-existing MExplorer / MacExplorer instances to avoid pipe or RAM interference
Get-Process MExplorer, MacExplorer, MacExplorer.AwAUI -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "Stopping existing process: $($_.ProcessName) (PID=$($_.Id)) Path=$($_.Path)" -ForegroundColor Yellow
    try { $_.Kill(); [void]$_.WaitForExit(3000) } catch { }
}
Start-Sleep -Milliseconds 500

# 3. Quick smoke check of both executables
function Test-AppSmoke([string]$Name, [string]$ExePath) {
    $smk = Join-Path $WorkRoot "_smoke_$Name"
    if (Test-Path $smk) { Remove-Item $smk -Recurse -Force }
    $loc = Join-Path $smk "local"
    $app = Join-Path $smk "app"
    $bus = Join-Path $smk "bus"
    New-Item -ItemType Directory -Path $loc, $app, $bus -Force | Out-Null

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $ExePath
    $psi.WorkingDirectory = Split-Path $ExePath -Parent
    $psi.Arguments = "__home__"
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $loc
    $psi.EnvironmentVariables["APPDATA"] = $app
    $psi.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $loc
    $psi.EnvironmentVariables["MACEXPLORER_BENCH_IPC_DIR"] = $bus

    $proc = [System.Diagnostics.Process]::Start($psi)
    $ok = $false
    for ($i = 0; $i -lt 75; $i++) {
        if ($proc.HasExited) {
            Write-Host "[$Name] EXITED EARLY code=$($proc.ExitCode)" -ForegroundColor Red
            break
        }
        if ($i -in @(4, 15, 30, 50)) {
            [System.IO.File]::WriteAllText((Join-Path $bus "cmd.txt"), "ping")
        }
        $respFile = Join-Path $bus "resp.json"
        if (Test-Path $respFile) {
            $resp = Get-Content $respFile -Raw
            Write-Host "[$Name] SMOKE OK: $resp" -ForegroundColor Green
            $ok = $true
            break
        }
        Start-Sleep -Milliseconds 200
    }
    if (-not $ok) {
        Write-Host "[$Name] SMOKE FAILED/TIMEOUT" -ForegroundColor Red
        Get-ChildItem $loc -Recurse -File -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
        Get-ChildItem $loc -Recurse -Filter "*.log" -ErrorAction SilentlyContinue | ForEach-Object {
            Write-Host "--- LOG: $($_.FullName) ---"
            Get-Content $_.FullName -ErrorAction SilentlyContinue | Select-Object -Last 30
        }
    }
    if (-not $proc.HasExited) {
        try { $proc.Kill(); [void]$proc.WaitForExit(3000) } catch { }
    }
    Remove-Item $smk -Recurse -Force -ErrorAction SilentlyContinue
    return $ok
}

$awOk = Test-AppSmoke -Name "awaui" -ExePath (Join-Path $AwAuiDir "MacExplorer.AwAUI.exe")
$avOk = Test-AppSmoke -Name "avalonia" -ExePath (Join-Path $AvaloniaDir "MacExplorer.exe")

if ($SmokeOnly) {
    if (-not ($awOk -and $avOk)) { exit 1 }
    exit 0
}
if (-not ($awOk -and $avOk)) {
    throw "Smoke check failed (awaui=$awOk, avalonia=$avOk)"
}

# 4. Run full Python benchmark suite
$pyScript = Join-Path $RepoRoot "Tools\Performance\bench-awaui-vs-avalonia.py"
Copy-Item "\\Mac\Home\Documents\FKFinder\Tools\Performance\bench-awaui-vs-avalonia.py" $pyScript -Force
$outJson = Join-Path $WorkRoot "comparison_results.json"

$pyArgs = @(
    $pyScript,
    "--awaui-dir", $AwAuiDir,
    "--avalonia-dir", $AvaloniaDir,
    "--data-root", $DataRoot,
    "--work-root", $WorkRoot,
    "--repo-root", $RepoRoot,
    "--out-json", $outJson,
    "--startup-runs", "$StartupRuns"
)
if ($SkipStartup) { $pyArgs += "--skip-startup" }
if ($SkipInteractive) { $pyArgs += "--skip-interactive" }

Write-Host "`n=== RUNNING FULL BENCHMARK SUITE ===" -ForegroundColor Cyan
& python @pyArgs
if ($LASTEXITCODE -ne 0) {
    throw "Benchmark script failed with exit code $LASTEXITCODE"
}

# Copy raw JSON back to shared workspace so host can generate charts & report
$sharedResultsDir = "\\Mac\Home\Documents\FKFinder\outputs\windows-bench"
New-Item -ItemType Directory -Path $sharedResultsDir -Force | Out-Null
Copy-Item $outJson (Join-Path $sharedResultsDir "comparison_results.json") -Force
Write-Host "Copied results to $sharedResultsDir\comparison_results.json" -ForegroundColor Green

if ($CleanupTempData) {
    Write-Host "Cleaning up temporary large NTFS datasets..." -ForegroundColor Yellow
    if (Test-Path $DataRoot) { Remove-Item $DataRoot -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $WorkRoot) { Remove-Item $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
