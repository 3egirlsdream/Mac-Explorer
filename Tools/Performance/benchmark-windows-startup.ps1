[CmdletBinding()]
param(
    [string]$ExePath = "",
    [ValidateSet("Baseline", "After")]
    [string]$Mode = "Baseline",
    [ValidateSet("All", "ColdHome", "WarmHome", "ColdDir", "TraySummon")]
    [string]$Scenario = "All",
    [int]$Runs = 10,
    [string]$OutDir = "",
    [string]$ReportName = "",
    [ValidateSet("", "angle", "wgl", "vulkan", "software")]
    [string]$RenderMode = "",
    [ValidateSet("", "winui", "dcomp", "swapchain", "redirect")]
    [string]$CompositionMode = "",
    [switch]$FastGpuAdapter,
    [switch]$PreloadAngle,
    [switch]$DeferHomeCollections,
    [int]$TimeoutSeconds = 25,
    [switch]$CompareWithBaseline
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $repoRoot "publish\windows\win-x64\nativeaot\MExplorer.exe"
}
if (-not (Test-Path $ExePath)) {
    throw "NativeAOT executable not found: $ExePath"
}
$ExePath = (Resolve-Path $ExePath).Path

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot "publish\windows\startup-bench"
}
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$existing = Get-Process -Name "MExplorer", "MacExplorer" -ErrorAction SilentlyContinue
if ($existing) {
    $ids = ($existing | ForEach-Object { "$($_.ProcessName)($($_.Id))" }) -join ", "
    throw "Please close running instances before benchmarking (single-instance pipe interference): $ids"
}

function Get-Stats([double[]]$values) {
    if (-not $values -or $values.Count -eq 0) {
        return $null
    }
    $sorted = $values | Sort-Object
    $n = $sorted.Count
    $median = if ($n % 2 -eq 1) { $sorted[[int]($n / 2)] } else { ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2.0 }
    $p90Index = [Math]::Min($n - 1, [int][Math]::Ceiling($n * 0.9) - 1)
    return [ordered]@{
        count  = $n
        median = [Math]::Round($median, 1)
        min    = [Math]::Round($sorted[0], 1)
        max    = [Math]::Round($sorted[$n - 1], 1)
        p90    = [Math]::Round($sorted[$p90Index], 1)
    }
}

function Read-Trace([string]$tracePath) {
    $map = [ordered]@{}
    if (-not (Test-Path $tracePath)) { return $map }
    foreach ($line in Get-Content -Path $tracePath -ErrorAction SilentlyContinue) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try {
            $item = $line | ConvertFrom-Json
            if (-not $map.Contains($item.stage)) {
                $map[$item.stage] = [double]$item.ms
            }
            if ($item.stage -eq "main_entered" -and $null -ne $item.qpc -and $null -ne $item.freq) {
                $map["_main_qpc"] = [double]$item.qpc
                $map["_qpc_freq"] = [double]$item.freq
            }
        } catch { }
    }
    return $map
}

function Read-TraceEntries([string]$tracePath, [int]$skipLines = 0) {
    $list = @()
    if (-not (Test-Path $tracePath)) { return $list }
    $lines = Get-Content -Path $tracePath -ErrorAction SilentlyContinue
    if (-not $lines) { return $list }
    for ($idx = $skipLines; $idx -lt $lines.Count; $idx++) {
        $line = $lines[$idx]
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $list += ($line | ConvertFrom-Json) } catch { }
    }
    return $list
}

function New-ProcessStartInfo(
    [string]$localAppData,
    [string]$appData,
    [string]$traceFile,
    [string[]]$launchArgs
) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $ExePath
    $psi.WorkingDirectory = Split-Path $ExePath -Parent
    $psi.UseShellExecute = $false
    if ($launchArgs -and $launchArgs.Count -gt 0) {
        $psi.Arguments = (($launchArgs | ForEach-Object { Format-CommandArg $_ }) -join ' ')
    }
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $localAppData
    $psi.EnvironmentVariables["APPDATA"] = $appData
    $psi.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $localAppData
    if (-not [string]::IsNullOrWhiteSpace($traceFile)) {
        $psi.EnvironmentVariables["MACEXPLORER_STARTUP_TRACE_FILE"] = $traceFile
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_STARTUP_TRACE_FILE")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_STARTUP_TRACE_FILE")
    }
    if (-not [string]::IsNullOrWhiteSpace($RenderMode)) {
        $psi.EnvironmentVariables["MACEXPLORER_WIN32_RENDER_MODE"] = $RenderMode
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_WIN32_RENDER_MODE")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_WIN32_RENDER_MODE")
    }
    if (-not [string]::IsNullOrWhiteSpace($CompositionMode)) {
        $psi.EnvironmentVariables["MACEXPLORER_WIN32_COMP_MODE"] = $CompositionMode
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_WIN32_COMP_MODE")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_WIN32_COMP_MODE")
    }
    if ($FastGpuAdapter) {
        $psi.EnvironmentVariables["MACEXPLORER_FAST_GPU_ADAPTER"] = "1"
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_FAST_GPU_ADAPTER")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_FAST_GPU_ADAPTER")
    }
    if ($PreloadAngle) {
        $psi.EnvironmentVariables["MACEXPLORER_PRELOAD_ANGLE"] = "1"
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_PRELOAD_ANGLE")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_PRELOAD_ANGLE")
    }
    if ($DeferHomeCollections) {
        $psi.EnvironmentVariables["MACEXPLORER_DEFER_HOME_COLLECTIONS"] = "1"
    } elseif ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_DEFER_HOME_COLLECTIONS")) {
        [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_DEFER_HOME_COLLECTIONS")
    }
    if ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_TEST_ROOT")) { [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_TEST_ROOT") }
    if ($psi.EnvironmentVariables.ContainsKey("MACEXPLORER_DB_PATH")) { [void]$psi.EnvironmentVariables.Remove("MACEXPLORER_DB_PATH") }
    return $psi
}

function Stop-BenchmarkProcess([System.Diagnostics.Process]$proc) {
    if ($proc.HasExited) { return }
    try {
        [void]$proc.CloseMainWindow()
        if (-not $proc.WaitForExit(3000)) {
            $proc.Kill()
            [void]$proc.WaitForExit(3000)
        }
    } catch {
        try { $proc.Kill() } catch { }
    }
}

function Format-CommandArg([string]$arg) {
    if ($arg -match '[\s"]') {
        return '"' + ($arg -replace '"', '\"') + '"'
    }
    return $arg
}

function Invoke-LaunchTrial(
    [string]$localAppData,
    [string]$appData,
    [string]$traceFile,
    [string[]]$launchArgs,
    [string[]]$waitStages,
    [int]$extraWaitMs = 250
) {
    if (Test-Path $traceFile) { Remove-Item $traceFile -Force }
    $psi = New-ProcessStartInfo -localAppData $localAppData -appData $appData -traceFile $traceFile -launchArgs $launchArgs

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $launchQpc = [System.Diagnostics.Stopwatch]::GetTimestamp()
    $proc = [System.Diagnostics.Process]::Start($psi)
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $allSeen = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($proc.HasExited) { break }
        $trace = Read-Trace $traceFile
        $missing = $false
        foreach ($st in $waitStages) {
            if (-not $trace.Contains($st)) { $missing = $true; break }
        }
        if (-not $missing) {
            $allSeen = $true
            break
        }
        Start-Sleep -Milliseconds 30
    }
    if ($extraWaitMs -gt 0) { Start-Sleep -Milliseconds $extraWaitMs }
    $wallMs = $sw.Elapsed.TotalMilliseconds
    $finalTrace = Read-Trace $traceFile
    if ($finalTrace.Contains("_main_qpc") -and $finalTrace.Contains("_qpc_freq") -and $finalTrace["_qpc_freq"] -gt 0) {
        $p2m = ([double]$finalTrace["_main_qpc"] - $launchQpc) * 1000.0 / [double]$finalTrace["_qpc_freq"]
        if ($p2m -ge 0 -and $p2m -lt 60000) {
            $finalTrace["process_to_main_ms"] = [Math]::Round($p2m, 1)
            if ($finalTrace.Contains("window_revealed")) {
                $finalTrace["wall_to_revealed_ms"] = [Math]::Round($p2m + [double]$finalTrace["window_revealed"], 1)
            }
        }
        $finalTrace.Remove("_main_qpc")
        $finalTrace.Remove("_qpc_freq")
    }
    $finalTrace["_wall_done"] = [Math]::Round($wallMs, 1)
    $finalTrace["_completed_all_stages"] = if ($allSeen) { 1.0 } else { 0.0 }
    Stop-BenchmarkProcess $proc
    Start-Sleep -Milliseconds 250
    return $finalTrace
}

$benchRoot = Join-Path $OutDir "_tmp_$Mode"
if (Test-Path $benchRoot) { Remove-Item $benchRoot -Recurse -Force }
New-Item -ItemType Directory -Path $benchRoot -Force | Out-Null

# Prepare deterministic 250-file fixture directory for ColdDir scenario
$dirFixture = Join-Path $benchRoot "fixture_250"
New-Item -ItemType Directory -Path $dirFixture -Force | Out-Null
1..250 | ForEach-Object {
    $name = "file_{0:D3}.txt" -f $_
    Set-Content -Path (Join-Path $dirFixture $name) -Value "benchmark item $_" -Encoding Ascii
}

$scenariosToRun = if ($Scenario -eq "All") { @("ColdHome", "WarmHome", "ColdDir", "TraySummon") } else { @($Scenario) }
$results = [ordered]@{
    mode          = $Mode
    renderMode    = if ([string]::IsNullOrWhiteSpace($RenderMode)) { "default" } else { $RenderMode }
    exePath       = $ExePath
    exeSizeMB     = [Math]::Round((Get-Item $ExePath).Length / 1MB, 2)
    runs          = $Runs
    timestampUtc  = [DateTime]::UtcNow.ToString("o")
    note          = "Application-level cold launch (isolated MACEXPLORER_DATA_ROOT, real Windows drives & Home; OS file cache not purged)."
    scenarios     = [ordered]@{}
}

$allStages = @(
    "process_to_main_ms",
    "single_instance_done",
    "builder_configured",
    "after_setup_done",
    "app_init_entered",
    "app_xaml_loaded",
    "services_configured",
    "db_schema_done",
    "settings_loaded",
    "di_filelist_subvms_done",
    "di_filelist_ctor_done",
    "filelist_vm_created",
    "mw_xaml_loaded",
    "mw_ctor_done",
    "window_created",
    "app_post_window_done",
    "show_called",
    "window_opened",
    "first_frame_committed",
    "window_revealed",
    "wall_to_revealed_ms",
    "sidebar_volumes_ready",
    "sidebar_pins_tags_ready",
    "home_snap_storage_done",
    "home_snap_workspaces_done",
    "home_snap_inbox_done",
    "home_snap_collections_done",
    "home_snapshot_rendered",
    "home_storage_ready",
    "home_workspaces_ready",
    "home_inbox_ready",
    "home_collections_ready",
    "home_collections_rebuilt",
    "initial_dir_loaded",
    "tray_summon_pipe_ms",
    "tray_summon_render_ms",
    "tray_summon_wall_ms"
)

foreach ($sc in $scenariosToRun) {
    Write-Host "`n[Bench:$Mode] Scenario: $sc ($Runs runs)..." -ForegroundColor Cyan
    $trials = @()
    $warmLocal = Join-Path $benchRoot "warm_local"
    $warmApp = Join-Path $benchRoot "warm_app"

    if ($sc -eq "TraySummon") {
        $trayLocal = Join-Path $benchRoot "tray_local"
        $trayApp = Join-Path $benchRoot "tray_app"
        New-Item -ItemType Directory -Path $trayLocal, $trayApp -Force | Out-Null
        $warmupTrace = Join-Path $benchRoot "tray_warmup.jsonl"
        Write-Host "  Warming profile and enabling keep_running_background..." -ForegroundColor DarkGray
        [void](Invoke-LaunchTrial -localAppData $trayLocal -appData $trayApp -traceFile $warmupTrace `
            -launchArgs @() -waitStages @("window_revealed", "home_collections_ready") -extraWaitMs 1000)
        $dbPath = Join-Path $trayLocal "MExplorer\index.db"
        if (-not (Test-Path $dbPath)) { throw "TraySummon DB missing: $dbPath" }
        & python -c "import sqlite3,sys; c=sqlite3.connect(sys.argv[1]); c.execute('INSERT OR REPLACE INTO app_settings(key,value) VALUES(?,?)', ('keep_running_background','True')); c.commit(); c.close()" $dbPath
        if ($LASTEXITCODE -ne 0) { throw "Failed to seed keep_running_background in $dbPath" }

        $trayTrace = Join-Path $benchRoot "tray_resident.jsonl"
        $residentPsi = New-ProcessStartInfo -localAppData $trayLocal -appData $trayApp -traceFile $trayTrace -launchArgs @()
        $resident = [System.Diagnostics.Process]::Start($residentPsi)
        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        while ([DateTime]::UtcNow -lt $deadline -and -not $resident.HasExited) {
            $rt = Read-Trace $trayTrace
            if ($rt.Contains("window_revealed")) { break }
            Start-Sleep -Milliseconds 30
        }
        Start-Sleep -Milliseconds 500
        $resident.Refresh()
        [void]$resident.CloseMainWindow()
        $closeDeadline = [DateTime]::UtcNow.AddSeconds(3)
        while ([DateTime]::UtcNow -lt $closeDeadline -and -not $resident.HasExited) {
            $resident.Refresh()
            if ($resident.MainWindowHandle -eq [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 50
        }
        Start-Sleep -Milliseconds 250
        if ($resident.HasExited) { throw "Resident process exited unexpectedly after CloseMainWindow (keep_running_background failed)." }

        for ($i = 1; $i -le $Runs; $i++) {
            $existingLines = (Get-Content -Path $trayTrace -ErrorAction SilentlyContinue | Measure-Object).Count
            $summonQpc = [System.Diagnostics.Stopwatch]::GetTimestamp()
            $stubPsi = New-ProcessStartInfo -localAppData $trayLocal -appData $trayApp -traceFile "" -launchArgs @()
            $stub = [System.Diagnostics.Process]::Start($stubPsi)
            $recvQpc = $null
            $revQpc = $null
            $freq = [double][System.Diagnostics.Stopwatch]::Frequency
            $sDeadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $sDeadline) {
                $entries = Read-TraceEntries -tracePath $trayTrace -skipLines $existingLines
                foreach ($entry in $entries) {
                    if ($entry.stage -eq "tray_summon_received" -and $null -eq $recvQpc -and $null -ne $entry.qpc) {
                        $recvQpc = [double]$entry.qpc
                        if ($null -ne $entry.freq) { $freq = [double]$entry.freq }
                    }
                    if ($entry.stage -eq "tray_summon_revealed" -and $null -eq $revQpc -and $null -ne $entry.qpc) {
                        $revQpc = [double]$entry.qpc
                        if ($null -ne $entry.freq) { $freq = [double]$entry.freq }
                    }
                }
                if ($null -ne $recvQpc -and $null -ne $revQpc) { break }
                Start-Sleep -Milliseconds 20
            }
            if (-not $stub.HasExited) { [void]$stub.WaitForExit(2000) }
            $trial = [ordered]@{}
            if ($null -ne $recvQpc -and $null -ne $revQpc -and $freq -gt 0) {
                $pipeMs = [Math]::Round(($recvQpc - $summonQpc) * 1000.0 / $freq, 1)
                $renderMs = [Math]::Round(($revQpc - $recvQpc) * 1000.0 / $freq, 1)
                $wallMs = [Math]::Round(($revQpc - $summonQpc) * 1000.0 / $freq, 1)
                $trial["tray_summon_pipe_ms"] = $pipeMs
                $trial["tray_summon_render_ms"] = $renderMs
                $trial["tray_summon_wall_ms"] = $wallMs
                $trial["_completed_all_stages"] = 1.0
                Write-Host ("  Run {0,2}/{1}: pipe={2}ms, render={3}ms, total={4}ms [OK]" -f $i, $Runs, $pipeMs, $renderMs, $wallMs)
            } else {
                $trial["_completed_all_stages"] = 0.0
                Write-Host ("  Run {0,2}/{1}: incomplete summon trace [PARTIAL]" -f $i, $Runs)
            }
            $trials += $trial
            Start-Sleep -Milliseconds 250
            $resident.Refresh()
            [void]$resident.CloseMainWindow()
            $closeDeadline = [DateTime]::UtcNow.AddSeconds(3)
            while ([DateTime]::UtcNow -lt $closeDeadline -and -not $resident.HasExited) {
                $resident.Refresh()
                if ($resident.MainWindowHandle -eq [IntPtr]::Zero) { break }
                Start-Sleep -Milliseconds 50
            }
            Start-Sleep -Milliseconds 250
        }

        # Clean explicit exit via named pipe --exit-background
        $exitPsi = New-ProcessStartInfo -localAppData $trayLocal -appData $trayApp -traceFile "" -launchArgs @("--exit-background")
        $exitStub = [System.Diagnostics.Process]::Start($exitPsi)
        [void]$exitStub.WaitForExit(5000)
        if (-not $resident.WaitForExit(5000)) {
            $resident.Kill()
            throw "Resident process did not exit cleanly on --exit-background."
        }
        Write-Host "  Resident exited cleanly via --exit-background." -ForegroundColor DarkGreen

        $stageStats = [ordered]@{}
        foreach ($st in $allStages) {
            $vals = @()
            foreach ($t in $trials) {
                if ($t.Contains($st)) { $vals += [double]$t[$st] }
            }
            if ($vals.Count -gt 0) { $stageStats[$st] = Get-Stats $vals }
        }
        $results.scenarios[$sc] = [ordered]@{ stages = $stageStats; trials = $trials }
        continue
    }

    if ($sc -eq "WarmHome") {
        New-Item -ItemType Directory -Path $warmLocal, $warmApp -Force | Out-Null
        $warmupTrace = Join-Path $benchRoot "warmup.jsonl"
        Write-Host "  Warming profile to populate DB and startup snapshot..." -ForegroundColor DarkGray
        [void](Invoke-LaunchTrial -localAppData $warmLocal -appData $warmApp -traceFile $warmupTrace `
            -launchArgs @() `
            -waitStages @("first_frame_committed", "home_storage_ready", "home_collections_ready", "sidebar_pins_tags_ready") `
            -extraWaitMs 1500)
        $snapPath = Join-Path $warmLocal "MExplorer\Cache\startup_snapshot_v1.json"
        if (Test-Path $snapPath) {
            Write-Host "  Snapshot created: $([Math]::Round((Get-Item $snapPath).Length / 1KB, 1)) KB" -ForegroundColor DarkGreen
        } else {
            Write-Host "  Snapshot not present (expected for Baseline)." -ForegroundColor DarkYellow
        }
    }

    for ($i = 1; $i -le $Runs; $i++) {
        if ($sc -eq "WarmHome") {
            $runLocal = $warmLocal
            $runApp = $warmApp
        } else {
            $runLocal = Join-Path $benchRoot "${sc}_local_$i"
            $runApp = Join-Path $benchRoot "${sc}_app_$i"
            if (Test-Path $runLocal) { Remove-Item $runLocal -Recurse -Force }
            if (Test-Path $runApp) { Remove-Item $runApp -Recurse -Force }
            New-Item -ItemType Directory -Path $runLocal, $runApp -Force | Out-Null
        }

        $traceFile = Join-Path $benchRoot "${sc}_run_$i.jsonl"
        switch ($sc) {
            "ColdHome" {
                $launchArgs = @()
                $waitStages = @("first_frame_committed", "window_revealed", "home_storage_ready", "home_collections_ready", "sidebar_pins_tags_ready", "sidebar_volumes_ready")
                $extra = 400
            }
            "WarmHome" {
                $launchArgs = @()
                $waitStages = @("first_frame_committed", "window_revealed", "home_storage_ready", "home_collections_ready", "sidebar_pins_tags_ready", "sidebar_volumes_ready")
                $extra = 400
            }
            "ColdDir" {
                $launchArgs = @($dirFixture)
                $waitStages = @("first_frame_committed", "window_revealed", "initial_dir_loaded", "sidebar_volumes_ready")
                $extra = 250
            }
        }

        $t = Invoke-LaunchTrial -localAppData $runLocal -appData $runApp -traceFile $traceFile `
            -launchArgs $launchArgs -waitStages $waitStages -extraWaitMs $extra
        $trials += $t
        $ff = if ($t.Contains("first_frame_committed")) { "$($t['first_frame_committed'])" } else { "-" }
        $hc = if ($t.Contains("home_collections_ready")) { "$($t['home_collections_ready'])" } elseif ($t.Contains("initial_dir_loaded")) { "$($t['initial_dir_loaded'])" } else { "-" }
        $ok = if ($t["_completed_all_stages"] -eq 1.0) { "OK" } else { "PARTIAL" }
        Write-Host ("  Run {0,2}/{1}: first_frame={2}ms, content={3}ms [{4}]" -f $i, $Runs, $ff, $hc, $ok)
    }

    $stageStats = [ordered]@{}
    foreach ($st in $allStages) {
        $vals = @()
        foreach ($t in $trials) {
            if ($t.Contains($st)) { $vals += [double]$t[$st] }
        }
        if ($vals.Count -gt 0) {
            $stageStats[$st] = Get-Stats $vals
        }
    }
    $results.scenarios[$sc] = [ordered]@{
        stages = $stageStats
        trials = $trials
    }
}

$fileName = if ([string]::IsNullOrWhiteSpace($ReportName)) { "$($Mode.ToLowerInvariant()).json" } else { $ReportName }
$outJson = Join-Path $OutDir $fileName
$results | ConvertTo-Json -Depth 8 | Set-Content -Path $outJson -Encoding UTF8
Write-Host "`n[Bench:$Mode] Saved report: $outJson" -ForegroundColor Green

foreach ($sc in $scenariosToRun) {
    Write-Host "`n=== $Mode :: $sc (ms) ===" -ForegroundColor Yellow
    $stages = $results.scenarios[$sc].stages
    foreach ($key in $stages.Keys) {
        $s = $stages[$key]
        Write-Host ("  {0,-28} med={1,7}  min={2,7}  max={3,7}  p90={4,7}  (n={5})" -f $key, $s.median, $s.min, $s.max, $s.p90, $s.count)
    }
}

$baselineJson = Join-Path $OutDir "baseline.json"
if ($CompareWithBaseline -and $Mode -eq "After" -and (Test-Path $baselineJson)) {
    $base = Get-Content -Path $baselineJson -Raw | ConvertFrom-Json
    Write-Host "`n=== COMPARISON: Baseline vs After (median ms) ===" -ForegroundColor Cyan
    foreach ($sc in $scenariosToRun) {
        $baseSc = $base.scenarios.$sc
        if (-not $baseSc) { continue }
        Write-Host "`n[$sc]" -ForegroundColor Yellow
        $afterStages = $results.scenarios[$sc].stages
        foreach ($key in $afterStages.Keys) {
            $b = $baseSc.stages.$key
            $a = $afterStages[$key]
            if ($b) {
                $delta = [Math]::Round($a.median - $b.median, 1)
                $pct = if ($b.median -gt 0) { [Math]::Round(($delta / $b.median) * 100.0, 1) } else { 0 }
                $sign = if ($delta -gt 0) { "+" } else { "" }
                Write-Host ("  {0,-28} {1,7} -> {2,7}  ({3}{4}ms, {3}{5}%)" -f $key, $b.median, $a.median, $sign, $delta, $pct)
            } else {
                Write-Host ("  {0,-28}       - -> {1,7}  (new)" -f $key, $a.median)
            }
        }
    }
}

Remove-Item $benchRoot -Recurse -Force -ErrorAction SilentlyContinue
