$ErrorActionPreference = "Continue"
Write-Host "=== CHECK THUMBNAIL CACHES ==="
foreach ($app in @("avalonia", "awaui")) {
    $loc = "C:\bench-work\ipc_${app}_local"
    Write-Host "--- $app ($loc) ---"
    $files = Get-ChildItem $loc -Recurse -File -ErrorAction SilentlyContinue
    $thumbs = $files | Where-Object { $_.FullName -match "thumb" }
    Write-Host ("Total profile files=" + ($files | Measure-Object).Count + " | Thumb files=" + ($thumbs | Measure-Object).Count + " | ThumbMB=" + [math]::Round((($thumbs | Measure-Object Length -Sum).Sum)/1MB,2))
    $files | Where-Object { $_.Extension -eq ".log" } | ForEach-Object {
        Write-Host ("LOG: " + $_.FullName)
        Get-Content $_.FullName -ErrorAction SilentlyContinue | Select-Object -Last 20
    }
}

Write-Host "`n=== CHECK AWAUI DEFAULT NO-ARG LAUNCH (5x) ==="
$awExe = "C:\dev\bench-out\awaui-aot\MacExplorer.AwAUI.exe"
for ($i = 1; $i -le 5; $i++) {
    $loc = "C:\bench-work\noarg_loc_$i"
    $app = "C:\bench-work\noarg_app_$i"
    $tf = "C:\bench-work\noarg_$i.jsonl"
    Remove-Item $loc, $app -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $loc, $app -Force | Out-Null
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $awExe
    $psi.WorkingDirectory = Split-Path $awExe -Parent
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $loc
    $psi.EnvironmentVariables["APPDATA"] = $app
    $psi.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $loc
    $psi.EnvironmentVariables["MACEXPLORER_STARTUP_TRACE_FILE"] = $tf
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    for ($j = 0; $j -lt 100; $j++) {
        if ($p.HasExited) { break }
        if (Test-Path $tf) {
            $c = Get-Content $tf -Raw
            if ($c -match "first_frame_committed" -and $c -match "initial_dir_loaded") { break }
        }
        Start-Sleep -Milliseconds 15
    }
    Start-Sleep -Milliseconds 250
    Write-Host ("NoArg run $i wall=" + [math]::Round($sw.Elapsed.TotalMilliseconds, 1) + "ms")
    if (Test-Path $tf) {
        Get-Content $tf | Select-String "services_configured|window_created|first_frame_committed|initial_dir_loaded"
    }
    if (-not $p.HasExited) { try { $p.Kill(); [void]$p.WaitForExit(2000) } catch {} }
    Start-Sleep -Milliseconds 200
}

Write-Host "`n=== CHECK AWAUI GPU/D3D11 RENDERER & MODULES LOADED ==="
$loc = "C:\bench-work\modcheck_loc"; $app = "C:\bench-work\modcheck_app"
New-Item -ItemType Directory -Path $loc, $app -Force | Out-Null
foreach ($entry in @(@("awaui", "C:\dev\bench-out\awaui-aot\MacExplorer.AwAUI.exe"), @("avalonia", "C:\dev\bench-out\avalonia-aot\MacExplorer.exe"))) {
    $name = $entry[0]; $exe = $entry[1]
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $exe; $psi.WorkingDirectory = Split-Path $exe -Parent; $psi.Arguments = "__home__"; $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $loc; $psi.EnvironmentVariables["APPDATA"] = $app; $psi.EnvironmentVariables["MACEXPLORER_DATA_ROOT"] = $loc
    $p = [System.Diagnostics.Process]::Start($psi)
    Start-Sleep -Milliseconds 2500
    $p.Refresh()
    $mods = $p.Modules | Where-Object { $_.ModuleName -match "d3d|dxgi|gles|egl|vulkan|skia|opengl|dcomp|harfbuzz|sqlite" } | Select-Object -ExpandProperty ModuleName | Sort-Object
    Write-Host "[$name] Loaded graphics/native modules: $($mods -join ', ')"
    if (-not $p.HasExited) { try { $p.Kill(); [void]$p.WaitForExit(2000) } catch {} }
}
Remove-Item $loc, $app -Recurse -Force -ErrorAction SilentlyContinue
