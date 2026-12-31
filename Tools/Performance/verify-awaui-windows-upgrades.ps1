[CmdletBinding()]
param(
    [string]$Src = "\\Mac\Home\Documents\FKFinder",
    [string]$Dst = "C:\dev\FKFinder-awaui-bench",
    [string]$OutDir = "C:\dev\bench-out\awaui-aot"
)

$ErrorActionPreference = "Stop"

Write-Host "=== 1. SYNC SOURCE ===" -ForegroundColor Cyan
robocopy $Src $Dst /MIR /NFL /NDL /NJH /NJS /NC /NS /NP /MT:8 /XD bin obj .git publish outputs node_modules target dist_cache .vs | Out-Null
Write-Host "Robocopy exit=$LASTEXITCODE"

Set-Location $Dst
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

Write-Host "=== 2. PUBLISH AWAUI NativeAOT win-arm64 (with PluginWorker + IndexService) ===" -ForegroundColor Cyan
$sw = [System.Diagnostics.Stopwatch]::StartNew()
dotnet publish "AwAUI\MacExplorer.AwAUI.csproj" `
    -c Release -r win-arm64 -o $OutDir /nodeReuse:false `
    -p:DistributionChannel=Website -p:SelfContained=true `
    -p:DebugSymbols=false -p:DebugType=None `
    -p:AllowedReferenceRelatedFileExtensions=none `
    -p:PublishAot=true -p:IlcDehydrate=false 2>&1 |
    Tee-Object -FilePath "C:\dev\bench-out\awaui-upgrade-publish.log" |
    Select-Object -Last 35
if ($LASTEXITCODE -ne 0) {
    throw "AwAUI publish failed with exit code $LASTEXITCODE"
}
Write-Host ("Publish succeeded in " + [math]::Round($sw.Elapsed.TotalSeconds, 1) + "s") -ForegroundColor Green

# Strip pdb/xml
Get-ChildItem -Path $OutDir -Recurse -Include "*.pdb","*.xml" -File -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "`n=== 3. VERIFY STAGED BINARIES ===" -ForegroundColor Cyan
Get-ChildItem $OutDir -File | Sort-Object Length -Descending |
    Select-Object Name, @{n='MiB';e={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize

foreach ($req in @("MacExplorer.AwAUI.exe", "MacExplorer.PluginWorker.exe", "MExplorer.IndexService.exe")) {
    $p = Join-Path $OutDir $req
    if (-not (Test-Path $p)) { throw "MISSING REQUIRED BINARY: $p" }
}
Write-Host "[OK] All 3 binaries present: MacExplorer.AwAUI.exe, MacExplorer.PluginWorker.exe, MExplorer.IndexService.exe" -ForegroundColor Green

# Ensure no stray instances
Get-Process MExplorer, MacExplorer, MacExplorer.AwAUI -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill(); [void]$_.WaitForExit(3000) } catch {}
}
Start-Sleep -Milliseconds 300

$awExe = Join-Path $OutDir "MacExplorer.AwAUI.exe"
$tmpRoot = "C:\bench-verify-upgrades"
if (Test-Path $tmpRoot) { Remove-Item $tmpRoot -Recurse -Force }
New-Item -ItemType Directory -Path $tmpRoot -Force | Out-Null

try {
    Write-Host "`n=== 4. VERIFY NO-ARG DEFAULT LAUNCH (5x, now defaults to VirtualPath.Home) ===" -ForegroundColor Cyan
    $ffList = @()
    $hwndList = @()
    for ($i = 1; $i -le 5; $i++) {
        $loc = Join-Path $tmpRoot "noarg_loc_$i"
        $app = Join-Path $tmpRoot "noarg_app_$i"
        $tf  = Join-Path $tmpRoot "noarg_$i.jsonl"
        New-Item -ItemType Directory -Path $loc, $app -Force | Out-Null
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $awExe
        $psi.WorkingDirectory = $OutDir
        $psi.UseShellExecute = $false
        $psi.EnvironmentVariables["LOCALAPPDATA"] = $loc
        $psi.EnvironmentVariables["APPDATA"] = $app
        $psi.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $loc
        $psi.EnvironmentVariables["MACEXPLORER_STARTUP_TRACE_FILE"] = $tf
        $t0 = [System.Diagnostics.Stopwatch]::StartNew()
        $p = [System.Diagnostics.Process]::Start($psi)
        $hwndMs = $null
        for ($j = 0; $j -lt 300; $j++) {
            if ($p.HasExited) { break }
            $p.Refresh()
            if ($null -eq $hwndMs -and $p.MainWindowHandle -ne [IntPtr]::Zero) {
                $hwndMs = [math]::Round($t0.Elapsed.TotalMilliseconds, 1)
            }
            if (Test-Path $tf) {
                $raw = Get-Content $tf -Raw
                if ($raw -match '"first_frame_committed"' -and $raw -match '"initial_dir_loaded"') { break }
            }
            Start-Sleep -Milliseconds 10
        }
        Start-Sleep -Milliseconds 250
        $stages = @{}
        if (Test-Path $tf) {
            foreach ($line in Get-Content $tf) {
                try { $o = $line | ConvertFrom-Json; if (-not $stages.ContainsKey($o.stage)) { $stages[$o.stage] = [double]$o.ms } } catch {}
            }
        }
        $ff = $stages["first_frame_committed"]
        $id = $stages["initial_dir_loaded"]
        $si = $stages["single_instance_done"]
        if ($null -ne $ff) { $ffList += $ff }
        if ($null -ne $hwndMs) { $hwndList += $hwndMs }
        Write-Host ("  Run {0}/5: single_inst={1}ms, hwnd={2}ms, first_frame={3}ms, initial_dir_loaded={4}ms" -f $i, $si, $hwndMs, $ff, $id)
        if (-not $p.HasExited) { try { $p.Kill(); [void]$p.WaitForExit(3000) } catch {} }
        Start-Sleep -Milliseconds 250
    }
    $sortedFf = $ffList | Sort-Object
    $medFf = $sortedFf[[int]($sortedFf.Count / 2)]
    Write-Host ("  => No-Arg Default Launch median first_frame_committed = {0} ms (was ~453.8 ms!)" -f $medFf) -ForegroundColor Green

    Write-Host "`n=== 5. VERIFY SINGLE-INSTANCE NAMED PIPE FORWARDING ===" -ForegroundColor Cyan
    $siLoc = Join-Path $tmpRoot "si_loc"
    $siApp = Join-Path $tmpRoot "si_app"
    $siTrace = Join-Path $tmpRoot "si_primary.jsonl"
    New-Item -ItemType Directory -Path $siLoc, $siApp -Force | Out-Null

    $psi1 = [System.Diagnostics.ProcessStartInfo]::new()
    $psi1.FileName = $awExe
    $psi1.WorkingDirectory = $OutDir
    $psi1.UseShellExecute = $false
    $psi1.EnvironmentVariables["LOCALAPPDATA"] = $siLoc
    $psi1.EnvironmentVariables["APPDATA"] = $siApp
    $psi1.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $siLoc
    $psi1.EnvironmentVariables["MACEXPLORER_STARTUP_TRACE_FILE"] = $siTrace
    $p1 = [System.Diagnostics.Process]::Start($psi1)
    for ($j = 0; $j -lt 100; $j++) {
        if ((Test-Path $siTrace) -and ((Get-Content $siTrace -Raw) -match '"first_frame_committed"')) { break }
        Start-Sleep -Milliseconds 25
    }
    Start-Sleep -Milliseconds 500
    if ($p1.HasExited) { throw "Primary instance exited unexpectedly!" }
    Write-Host "  Primary instance alive: PID=$($p1.Id)"

    # Secondary launch with directory arg -> should forward via pipe and exit fast
    $psi2 = [System.Diagnostics.ProcessStartInfo]::new()
    $psi2.FileName = $awExe
    $psi2.WorkingDirectory = $OutDir
    $psi2.Arguments = "`"C:\Windows`""
    $psi2.UseShellExecute = $false
    $psi2.EnvironmentVariables["LOCALAPPDATA"] = $siLoc
    $psi2.EnvironmentVariables["APPDATA"] = $siApp
    $psi2.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $siLoc
    $sw2 = [System.Diagnostics.Stopwatch]::StartNew()
    $p2 = [System.Diagnostics.Process]::Start($psi2)
    $exited2 = $p2.WaitForExit(4000)
    $sw2.Stop()
    if (-not $exited2) { $p2.Kill(); throw "Secondary instance did NOT forward and exit!" }
    Start-Sleep -Milliseconds 350
    $traceText = Get-Content $siTrace -Raw
    $receivedSummon = $traceText -match '"tray_summon_received"'
    Write-Host ("  Secondary instance forwarded & exited in {0}ms (exitCode={1}), primary received summon={2}, primary still alive={3}" -f [math]::Round($sw2.Elapsed.TotalMilliseconds, 1), $p2.ExitCode, $receivedSummon, (-not $p1.HasExited)) -ForegroundColor Green
    if (-not $receivedSummon -or $p1.HasExited) { throw "Single-instance forwarding check failed!" }

    # Third launch with --exit-background -> should cleanly close primary
    $psi3 = [System.Diagnostics.ProcessStartInfo]::new()
    $psi3.FileName = $awExe
    $psi3.WorkingDirectory = $OutDir
    $psi3.Arguments = "--exit-background"
    $psi3.UseShellExecute = $false
    $psi3.EnvironmentVariables["LOCALAPPDATA"] = $siLoc
    $psi3.EnvironmentVariables["APPDATA"] = $siApp
    $psi3.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $siLoc
    $p3 = [System.Diagnostics.Process]::Start($psi3)
    [void]$p3.WaitForExit(3000)
    $p1Closed = $p1.WaitForExit(4000)
    if (-not $p1Closed) { $p1.Kill(); throw "Primary did not exit cleanly on --exit-background!" }
    Write-Host "  [OK] Primary exited cleanly via --exit-background pipe command!" -ForegroundColor Green
} finally {
    Get-Process MacExplorer.AwAUI -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill() } catch {} }
    Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
}
