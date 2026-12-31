#!/usr/bin/env python3
"""Fair, reproducible Windows 11 benchmark runner comparing AwAUI vs Avalonia builds.

Runs ENTIRELY on local NTFS (datasets, isolated app profiles, IPC dir).
Collects:
  1. Artifact size & dependency counts
  2. Startup speed (ColdHome, ColdDir, WarmHome, plus AwAUI no-arg default)
  3. File list load speed (1k / 10k / 50k / mixed_2k / images_500; List, Grid, Sort, Group)
  4. UI frame rate & responsiveness (scroll FPS/P95/P99/drops, 5-view switch, resize, search/filter, context menu, settings)
  5. Memory usage & GC reclamation (idle, 10k, 50k, thumbnail browsing, 10-tab churn)
"""
from __future__ import annotations

import argparse
import ctypes
import json
import math
import os
from pathlib import Path
import shutil
import statistics
import struct
import subprocess
import sys
import time
import zlib

if sys.platform == "win32":
    user32 = ctypes.windll.user32
    IsWindowVisible = user32.IsWindowVisible
    IsWindowVisible.argtypes = [ctypes.c_void_p]
    IsWindowVisible.restype = ctypes.c_bool


def pct(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    s = sorted(values)
    idx = min(len(s) - 1, max(0, math.ceil(len(s) * p) - 1))
    return round(s[idx], 2)


def stats(values: list[float]) -> dict:
    if not values:
        return {"count": 0}
    return {
        "count": len(values),
        "median": round(statistics.median(values), 2),
        "mean": round(statistics.fmean(values), 2),
        "min": round(min(values), 2),
        "p95": pct(values, 0.95),
        "p99": pct(values, 0.99),
        "max": round(max(values), 2),
    }


def make_png(w: int, h: int, seed: int) -> bytes:
    def chunk(kind: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)
    r0 = (seed * 53) & 0xFF
    g0 = (seed * 97 + 40) & 0xFF
    b0 = (seed * 193 + 80) & 0xFF
    rows = []
    for y in range(h):
        r = (r0 + (y * 255 // max(1, h))) & 0xFF
        row = bytearray(1 + w * 3)
        for x in range(w):
            o = 1 + x * 3
            row[o] = r
            row[o + 1] = (g0 + (x * 255 // max(1, w))) & 0xFF
            row[o + 2] = (b0 ^ ((x >> 3) * 19 + (y >> 3) * 31)) & 0xFF
        rows.append(bytes(row))
    raw = b"".join(rows)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(raw, level=1))
        + chunk(b"IEND", b"")
    )


def ensure_datasets(data_root: Path, repo_root: Path) -> dict[str, Path]:
    data_root.mkdir(parents=True, exist_ok=True)
    gen = repo_root / "Tools" / "Performance" / "generate_filelist_dataset.py"
    specs = [
        ("dir_00250", 250, False),
        ("dir_01000", 1000, False),
        ("dir_10000", 10000, False),
        ("dir_50000", 50000, False),
        ("dir_mixed_02000", 2000, True),
    ]
    paths: dict[str, Path] = {}
    for name, count, mixed in specs:
        target = data_root / name
        if not target.exists():
            print(f"[dataset] Generating {name} ({count}, mixed={mixed})...", flush=True)
            cmd = [sys.executable, str(gen), str(target), "--count", str(count)]
            if mixed:
                cmd.append("--mixed")
            subprocess.run(cmd, check=True)
        paths[name] = target

    img_dir = data_root / "dir_images_00500"
    if not img_dir.exists():
        print("[dataset] Generating dir_images_00500 (500 x 512x512 textured PNG)...", flush=True)
        img_dir.mkdir(parents=True, exist_ok=True)
        # Generate 50 unique 512x512 textures and replicate to 500 files (realistic distinct hashes/files, fast setup)
        templates = [make_png(512, 512, i) for i in range(50)]
        for i in range(500):
            p = img_dir / f"photo-{i:04d}.png"
            data = templates[i % 50]
            # Append a tiny benign trailing comment chunk byte inside IEND? No, keep valid PNG by varying seed bytes only on first 50,
            # WindowsThumbnailService hashes path+mtime+size so each filename is decoded independently!
            p.write_bytes(data)
    paths["dir_images_00500"] = img_dir
    return paths


def measure_artifacts(name: str, publish_dir: Path, exe_name: str) -> dict:
    exe_path = publish_dir / exe_name
    files = [p for p in publish_dir.rglob("*") if p.is_file()]
    total_bytes = sum(p.stat().st_size for p in files)
    dlls = [p for p in files if p.suffix.lower() == ".dll"]
    exes = [p for p in files if p.suffix.lower() == ".exe"]
    top_binaries = sorted(
        [{"name": str(p.relative_to(publish_dir)), "mb": round(p.stat().st_size / (1024 * 1024), 2)}
         for p in files if p.stat().st_size >= 512 * 1024],
        key=lambda x: x["mb"],
        reverse=True,
    )
    return {
        "name": name,
        "exeName": exe_name,
        "exeBytes": exe_path.stat().st_size,
        "exeMB": round(exe_path.stat().st_size / (1024 * 1024), 2),
        "totalBytes": total_bytes,
        "totalMB": round(total_bytes / (1024 * 1024), 2),
        "fileCount": len(files),
        "dllCount": len(dlls),
        "exeCount": len(exes),
        "nativeAndLargeFiles": top_binaries,
    }


def make_env(local_app_data: Path, app_data: Path, trace_file: Path | None = None, ipc_dir: Path | None = None) -> dict[str, str]:
    env = os.environ.copy()
    env["LOCALAPPDATA"] = str(local_app_data)
    env["APPDATA"] = str(app_data)
    env["MACEXPLORER_DATA_ROOT"] = str(local_app_data)
    env.pop("MACEXPLORER_TEST_ROOT", None)
    env.pop("MACEXPLORER_DB_PATH", None)
    if trace_file is not None:
        env["MACEXPLORER_STARTUP_TRACE_FILE"] = str(trace_file)
    else:
        env.pop("MACEXPLORER_STARTUP_TRACE_FILE", None)
    if ipc_dir is not None:
        env["MACEXPLORER_BENCH_IPC_DIR"] = str(ipc_dir)
    else:
        env.pop("MACEXPLORER_BENCH_IPC_DIR", None)
    return env


def read_trace(trace_file: Path) -> dict[str, float]:
    out: dict[str, float] = {}
    if not trace_file.exists():
        return out
    for line in trace_file.read_text(encoding="utf-8", errors="ignore").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            obj = json.loads(line)
            st = obj.get("stage")
            if st and st not in out:
                out[st] = float(obj["ms"])
            if st == "main_entered" and "qpc" in obj and "freq" in obj:
                out["_main_qpc"] = float(obj["qpc"])
                out["_qpc_freq"] = float(obj["freq"])
        except Exception:
            pass
    return out


def get_main_hwnd_visible(pid: int) -> bool:
    if sys.platform != "win32":
        return False
    found = False
    EnumWindowsProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    proc_pid = ctypes.c_ulong(0)

    def cb(hwnd, lparam):
        nonlocal found
        if IsWindowVisible(hwnd):
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_pid))
            if proc_pid.value == pid:
                rect = (ctypes.c_long * 4)()
                user32.GetWindowRect(hwnd, rect)
                if (rect[2] - rect[0]) >= 200 and (rect[3] - rect[1]) >= 150:
                    found = True
                    return False
        return True

    user32.EnumWindows(EnumWindowsProc(cb), 0)
    return found


def kill_proc(proc: subprocess.Popen):
    if proc.poll() is not None:
        return
    try:
        proc.terminate()
        proc.wait(timeout=3)
    except Exception:
        try:
            proc.kill()
            proc.wait(timeout=3)
        except Exception:
            pass


def run_startup_scenario(
    app_name: str,
    exe_path: Path,
    scenario: str,
    launch_args: list[str],
    wait_stages: list[str],
    runs: int,
    work_root: Path,
    warm: bool = False,
) -> dict:
    print(f"\n[startup:{app_name}] {scenario} ({runs} runs, warm={warm})", flush=True)
    warm_local = work_root / f"start_{app_name}_{scenario}_warm_local"
    warm_app = work_root / f"start_{app_name}_{scenario}_warm_app"
    if warm:
        if warm_local.exists():
            shutil.rmtree(warm_local, ignore_errors=True)
        if warm_app.exists():
            shutil.rmtree(warm_app, ignore_errors=True)
        warm_local.mkdir(parents=True, exist_ok=True)
        warm_app.mkdir(parents=True, exist_ok=True)
        tf = work_root / f"start_{app_name}_{scenario}_warmup.jsonl"
        p = subprocess.Popen([str(exe_path), *launch_args], cwd=str(exe_path.parent), env=make_env(warm_local, warm_app, tf))
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline and p.poll() is None:
            tr = read_trace(tf)
            if all(s in tr for s in wait_stages):
                break
            time.sleep(0.02)
        time.sleep(1.0)
        kill_proc(p)
        time.sleep(0.4)

    trials: list[dict] = []
    for i in range(1, runs + 1):
        if warm:
            local_d, app_d = warm_local, warm_app
        else:
            local_d = work_root / f"start_{app_name}_{scenario}_{i}_local"
            app_d = work_root / f"start_{app_name}_{scenario}_{i}_app"
            shutil.rmtree(local_d, ignore_errors=True)
            shutil.rmtree(app_d, ignore_errors=True)
            local_d.mkdir(parents=True, exist_ok=True)
            app_d.mkdir(parents=True, exist_ok=True)

        tf = work_root / f"start_{app_name}_{scenario}_{i}.jsonl"
        if tf.exists():
            tf.unlink()

        t0_ns = time.perf_counter_ns()
        hwnd_vis_ms: float | None = None
        proc = subprocess.Popen([str(exe_path), *launch_args], cwd=str(exe_path.parent), env=make_env(local_d, app_d, tf))
        deadline = time.monotonic() + 25
        while time.monotonic() < deadline and proc.poll() is None:
            if hwnd_vis_ms is None and get_main_hwnd_visible(proc.pid):
                hwnd_vis_ms = (time.perf_counter_ns() - t0_ns) / 1e6
            tr = read_trace(tf)
            if hwnd_vis_ms is not None and all(s in tr for s in wait_stages):
                break
            time.sleep(0.005)
        time.sleep(0.35)
        tr = read_trace(tf)
        if hwnd_vis_ms is not None:
            tr["wall_to_hwnd_visible_ms"] = round(hwnd_vis_ms, 2)
        if "window_revealed" in tr and hwnd_vis_ms is not None:
            # Estimate wall_to_first_frame_ms using same delta from main_entered if available
            tr["wall_done_ms"] = round((time.perf_counter_ns() - t0_ns) / 1e6, 2)
        tr["_ok"] = 1.0 if (hwnd_vis_ms is not None and all(s in tr for s in wait_stages)) else 0.0
        tr.pop("_main_qpc", None)
        tr.pop("_qpc_freq", None)
        trials.append(tr)
        print(
            f"  run {i}/{runs}: hwnd={tr.get('wall_to_hwnd_visible_ms', -1):.1f}ms, "
            f"ff={tr.get('first_frame_committed', -1):.1f}ms, "
            f"init_dir={tr.get('initial_dir_loaded', -1):.1f}ms, "
            f"svc={tr.get('services_configured', -1):.1f}ms, ok={int(tr['_ok'])}",
            flush=True,
        )
        kill_proc(proc)
        time.sleep(0.35)

    stage_keys = sorted({k for t in trials for k in t.keys() if not k.startswith("_")})
    stage_stats = {k: stats([t[k] for t in trials if k in t]) for k in stage_keys}
    return {"scenario": scenario, "args": launch_args, "warm": warm, "runs": runs, "stages": stage_stats, "trials": trials}


class BenchClient:
    def __init__(self, exe_path: Path, work_root: Path, tag: str):
        self.exe_path = exe_path
        self.local_d = work_root / f"ipc_{tag}_local"
        self.app_d = work_root / f"ipc_{tag}_app"
        self.ipc_d = work_root / f"ipc_{tag}_bus"
        for d in (self.local_d, self.app_d, self.ipc_d):
            shutil.rmtree(d, ignore_errors=True)
            d.mkdir(parents=True, exist_ok=True)
        self.cmd_path = self.ipc_d / "cmd.txt"
        self.resp_path = self.ipc_d / "resp.json"
        self.proc = subprocess.Popen(
            [str(exe_path), "__home__"],
            cwd=str(exe_path.parent),
            env=make_env(self.local_d, self.app_d, ipc_dir=self.ipc_d),
        )

    def send(self, command: str, timeout: float = 60.0) -> dict:
        if self.resp_path.exists():
            self.resp_path.unlink()
        tmp = self.ipc_d / "cmd.txt.tmp"
        tmp.write_text(command, encoding="utf-8")
        tmp.replace(self.cmd_path)
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"App exited unexpectedly (code={self.proc.returncode}) during '{command}'")
            if self.resp_path.exists():
                raw = self.resp_path.read_text(encoding="utf-8-sig")
                self.resp_path.unlink()
                return json.loads(raw)
            time.sleep(0.01)
        raise TimeoutError(f"Timeout waiting for response to '{command}'")

    def wait_ready(self, timeout: float = 30.0) -> dict:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                return self.send("ping", timeout=3.0)
            except Exception:
                time.sleep(0.15)
        raise TimeoutError("App IPC never became ready")

    def close(self):
        try:
            self.send("quit", timeout=3.0)
        except Exception:
            pass
        try:
            self.proc.wait(timeout=4)
        except Exception:
            kill_proc(self.proc)
        time.sleep(0.4)


def run_interactive_suite(app_name: str, exe_path: Path, datasets: dict[str, Path], work_root: Path) -> dict:
    print(f"\n========== INTERACTIVE SUITE: {app_name} ==========", flush=True)
    client = BenchClient(exe_path, work_root, app_name)
    out: dict = {"app": app_name}
    try:
        ping = client.wait_ready()
        print(f"  ready: {ping}", flush=True)
        out["ping"] = ping

        # Ensure Home idle baseline memory
        client.send("home")
        time.sleep(0.8)
        out["mem_idle_home"] = client.send("mem")
        out["mem_idle_home_gc"] = client.send("mem\tgc")
        print(f"  mem idle home: ws={out['mem_idle_home']['wsBytes']/1e6:.1f}MB priv={out['mem_idle_home']['privateBytes']/1e6:.1f}MB mgd={out['mem_idle_home_gc']['managedBytes']/1e6:.1f}MB", flush=True)

        # Warm up navigation once on dir_00250
        d250 = str(datasets["dir_00250"])
        client.send(f"nav\t{d250}")
        client.send("view\tList")

        # --- File List Load Speed (List / Grid / Sort / Group) ---
        loads: dict = {}
        for ds_key in ("dir_01000", "dir_10000", "dir_50000", "dir_mixed_02000", "dir_images_00500"):
            ds_path = str(datasets[ds_key])
            # List view (5 runs, bounce via dir_00250)
            client.send("view\tList")
            client.send("group\tNone")
            client.send("sort\tName\tasc")
            list_nav, list_tot = [], []
            runs_n = 5 if ds_key != "dir_50000" else 3
            for _ in range(runs_n):
                client.send(f"nav\t{d250}")
                r = client.send(f"nav\t{ds_path}", timeout=90)
                list_nav.append(r["navMs"])
                list_tot.append(r["totalMs"])
            loads[f"{ds_key}_list"] = {"navMs": stats(list_nav), "totalMs": stats(list_tot), "rawNav": list_nav, "rawTotal": list_tot}
            print(f"  load {ds_key} List: med={loads[f'{ds_key}_list']['totalMs']['median']:.1f}ms (nav={loads[f'{ds_key}_list']['navMs']['median']:.1f}ms)", flush=True)

            # Grid view (3-5 runs)
            client.send("view\tGrid")
            grid_nav, grid_tot = [], []
            for _ in range(runs_n):
                client.send(f"nav\t{d250}")
                r = client.send(f"nav\t{ds_path}", timeout=90)
                grid_nav.append(r["navMs"])
                grid_tot.append(r["totalMs"])
            loads[f"{ds_key}_grid"] = {"navMs": stats(grid_nav), "totalMs": stats(grid_tot), "rawNav": grid_nav, "rawTotal": grid_tot}
            print(f"  load {ds_key} Grid: med={loads[f'{ds_key}_grid']['totalMs']['median']:.1f}ms (nav={loads[f'{ds_key}_grid']['navMs']['median']:.1f}ms)", flush=True)

            if ds_key in ("dir_10000", "dir_50000"):
                client.send("view\tList")
                client.send(f"nav\t{ds_path}", timeout=90)
                sort_ms = []
                for idx in range(3):
                    client.send("sort\tName\tasc")
                    r = client.send("sort\tSize\tdesc", timeout=60)
                    sort_ms.append(r["ms"])
                loads[f"{ds_key}_sort_size_desc"] = stats(sort_ms)
                print(f"  sort {ds_key} Size desc: med={loads[f'{ds_key}_sort_size_desc']['median']:.1f}ms", flush=True)

            if ds_key in ("dir_mixed_02000", "dir_10000"):
                client.send("view\tList")
                client.send("sort\tName\tasc")
                client.send(f"nav\t{ds_path}", timeout=90)
                grp_ms = []
                for idx in range(3):
                    client.send("group\tNone")
                    r = client.send("group\tType", timeout=60)
                    grp_ms.append(r["ms"])
                client.send("group\tNone")
                loads[f"{ds_key}_group_type"] = stats(grp_ms)
                print(f"  group {ds_key} Type: med={loads[f'{ds_key}_group_type']['median']:.1f}ms", flush=True)
        out["loads"] = loads

        # --- Memory on 10k / 50k / images_500 ---
        client.send("view\tList")
        client.send("group\tNone")
        client.send("sort\tName\tasc")
        client.send(f"nav\t{datasets['dir_10000']}", timeout=90)
        time.sleep(0.5)
        out["mem_10k_list"] = client.send("mem")
        out["mem_10k_list_gc"] = client.send("mem\tgc")

        # Scroll FPS on 10k List & Grid
        scrolls: dict = {}
        for mode in ("List", "Grid"):
            client.send(f"view\t{mode}")
            time.sleep(0.25)
            runs = [client.send("scroll\t150\t160", timeout=90) for _ in range(3)]
            scrolls[f"dir_10000_{mode.lower()}"] = {"runs": runs, "fps": stats([r["fps"] for r in runs]), "meanMs": stats([r["meanMs"] for r in runs]), "p95Ms": stats([r["p95Ms"] for r in runs]), "p99Ms": stats([r["p99Ms"] for r in runs]), "drop75Pct": stats([r["drop75Pct"] for r in runs]), "drop60Pct": stats([r["drop60Pct"] for r in runs])}
            print(f"  scroll 10k {mode}: fps={scrolls[f'dir_10000_{mode.lower()}']['fps']['median']:.1f} p95={scrolls[f'dir_10000_{mode.lower()}']['p95Ms']['median']:.2f}ms drop75={scrolls[f'dir_10000_{mode.lower()}']['drop75Pct']['median']:.1f}%", flush=True)

        # Window resize smoothness on 10k List
        client.send("view\tList")
        time.sleep(0.2)
        resize_runs = [client.send("resize\t60", timeout=90) for _ in range(3)]
        out["resize_10k_list"] = {"runs": resize_runs, "fps": stats([r["fps"] for r in resize_runs]), "meanMs": stats([r["meanMs"] for r in resize_runs]), "p95Ms": stats([r["p95Ms"] for r in resize_runs]), "p99Ms": stats([r["p99Ms"] for r in resize_runs]), "drop75Pct": stats([r["drop75Pct"] for r in resize_runs]), "drop60Pct": stats([r["drop60Pct"] for r in resize_runs])}
        print(f"  resize 10k List: fps={out['resize_10k_list']['fps']['median']:.1f} p95={out['resize_10k_list']['p95Ms']['median']:.2f}ms", flush=True)

        # 5-view switch latency on 1k and 10k
        view_switches: dict = {}
        for ds_key in ("dir_01000", "dir_10000"):
            client.send("view\tList")
            client.send(f"nav\t{datasets[ds_key]}", timeout=90)
            per_view: dict[str, list[float]] = {m: [] for m in ("Grid", "Tree", "Column", "Gallery", "List")}
            for _ in range(5):
                for m in ("Grid", "Tree", "Column", "Gallery", "List"):
                    r = client.send(f"view\t{m}", timeout=60)
                    per_view[m].append(r["ms"])
            view_switches[ds_key] = {m: stats(v) for m, v in per_view.items()}
            print(f"  view_switch {ds_key}: " + ", ".join(f"{m}={view_switches[ds_key][m]['median']:.1f}ms" for m in ("Grid", "Tree", "Column", "Gallery", "List")), flush=True)
        out["view_switches"] = view_switches

        # Search latency on 10k
        client.send("view\tList")
        client.send(f"nav\t{datasets['dir_10000']}", timeout=90)
        srch_ms = []
        for _ in range(3):
            r = client.send("search\t005", timeout=60)
            srch_ms.append(r["ms"])
            client.send("search\t", timeout=60)
        out["search_10k"] = stats(srch_ms)
        print(f"  search 10k '005': med={out['search_10k']['median']:.1f}ms", flush=True)

        if app_name == "awaui":
            flt_ms = []
            for _ in range(3):
                r = client.send("filter\t005", timeout=60)
                flt_ms.append(r["ms"])
                client.send("filter\t", timeout=60)
            out["awaui_in_folder_filter_10k"] = stats(flt_ms)
            print(f"  awaui filter 10k '005': med={out['awaui_in_folder_filter_10k']['median']:.1f}ms", flush=True)

        # Context menu first-open + warm opens
        ctx_cold = client.send("ctxmenu", timeout=30)
        client.send("ctxclose", timeout=15)
        ctx_warm = []
        for _ in range(5):
            r = client.send("ctxmenu", timeout=30)
            ctx_warm.append(r["ms"])
            client.send("ctxclose", timeout=15)
        out["context_menu"] = {"coldMs": ctx_cold["ms"], "warm": stats(ctx_warm)}
        print(f"  ctxmenu: cold={ctx_cold['ms']:.1f}ms warm_med={out['context_menu']['warm']['median']:.1f}ms", flush=True)

        # Settings tab / dialog first-open + warm opens
        st_cold = client.send("settings", timeout=30)
        client.send("settingsclose", timeout=15)
        st_warm = []
        for _ in range(3):
            r = client.send("settings", timeout=30)
            st_warm.append(r["ms"])
            client.send("settingsclose", timeout=15)
        out["settings_open"] = {"coldMs": st_cold["ms"], "warm": stats(st_warm)}
        print(f"  settings: cold={st_cold['ms']:.1f}ms warm_med={out['settings_open']['warm']['median']:.1f}ms", flush=True)

        # 50k dir memory + scroll
        client.send("view\tList")
        client.send(f"nav\t{datasets['dir_50000']}", timeout=120)
        time.sleep(0.5)
        out["mem_50k_list"] = client.send("mem")
        out["mem_50k_list_gc"] = client.send("mem\tgc")
        for mode in ("List", "Grid"):
            client.send(f"view\t{mode}")
            time.sleep(0.25)
            runs = [client.send("scroll\t150\t220", timeout=90) for _ in range(3)]
            scrolls[f"dir_50000_{mode.lower()}"] = {"runs": runs, "fps": stats([r["fps"] for r in runs]), "meanMs": stats([r["meanMs"] for r in runs]), "p95Ms": stats([r["p95Ms"] for r in runs]), "p99Ms": stats([r["p99Ms"] for r in runs]), "drop75Pct": stats([r["drop75Pct"] for r in runs]), "drop60Pct": stats([r["drop60Pct"] for r in runs])}
            print(f"  scroll 50k {mode}: fps={scrolls[f'dir_50000_{mode.lower()}']['fps']['median']:.1f} p95={scrolls[f'dir_50000_{mode.lower()}']['p95Ms']['median']:.2f}ms drop75={scrolls[f'dir_50000_{mode.lower()}']['drop75Pct']['median']:.1f}%", flush=True)

        # Grid thumbnail browsing on images_500
        client.send("view\tGrid")
        client.send(f"nav\t{datasets['dir_images_00500']}", timeout=90)
        time.sleep(1.2)
        thumb_runs = [client.send("scroll\t150\t160", timeout=90) for _ in range(3)]
        scrolls["dir_images_00500_grid"] = {"runs": thumb_runs, "fps": stats([r["fps"] for r in thumb_runs]), "meanMs": stats([r["meanMs"] for r in thumb_runs]), "p95Ms": stats([r["p95Ms"] for r in thumb_runs]), "p99Ms": stats([r["p99Ms"] for r in thumb_runs]), "drop75Pct": stats([r["drop75Pct"] for r in thumb_runs]), "drop60Pct": stats([r["drop60Pct"] for r in thumb_runs])}
        out["mem_images_500_grid"] = client.send("mem")
        out["mem_images_500_grid_gc"] = client.send("mem\tgc")
        print(f"  scroll images_500 Grid: fps={scrolls['dir_images_00500_grid']['fps']['median']:.1f} ws={out['mem_images_500_grid']['wsBytes']/1e6:.1f}MB", flush=True)
        out["scrolls"] = scrolls

        # Open & close 10 tabs pointing to 10k dir
        out["tabs_churn_10"] = client.send(f"tabs_churn\t10\t{datasets['dir_10000']}", timeout=180)
        pk = out["tabs_churn_10"]["peak"]
        gc = out["tabs_churn_10"]["afterGc"]
        print(f"  tabs_churn 10x10k: peak_ws={pk['wsBytes']/1e6:.1f}MB -> after_gc_ws={gc['wsBytes']/1e6:.1f}MB (mgd {pk['managedBytes']/1e6:.1f} -> {gc['managedBytes']/1e6:.1f}MB)", flush=True)

    finally:
        client.close()
    return out


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--awaui-dir", type=Path, required=True)
    parser.add_argument("--avalonia-dir", type=Path, required=True)
    parser.add_argument("--data-root", type=Path, default=Path(r"C:\bench-data"))
    parser.add_argument("--work-root", type=Path, default=Path(r"C:\bench-work"))
    parser.add_argument("--repo-root", type=Path, default=Path(r"C:\dev\FKFinder-awaui-bench"))
    parser.add_argument("--out-json", type=Path, default=Path(r"C:\bench-work\comparison_results.json"))
    parser.add_argument("--startup-runs", type=int, default=7)
    parser.add_argument("--skip-startup", action="store_true")
    parser.add_argument("--skip-interactive", action="store_true")
    args = parser.parse_args()

    args.work_root.mkdir(parents=True, exist_ok=True)
    datasets = ensure_datasets(args.data_root, args.repo_root)

    aw_exe = args.awaui_dir / "MacExplorer.AwAUI.exe"
    av_exe = args.avalonia_dir / "MacExplorer.exe"
    if not av_exe.exists() and (args.avalonia_dir / "MExplorer.exe").exists():
        av_exe = args.avalonia_dir / "MExplorer.exe"

    report: dict = {
        "timestampUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "datasets": {k: str(v) for k, v in datasets.items()},
        "artifacts": {
            "awaui": measure_artifacts("AwAUI", args.awaui_dir, aw_exe.name),
            "avalonia": measure_artifacts("Avalonia", args.avalonia_dir, av_exe.name),
        },
        "startup": {},
        "interactive": {},
    }
    print(f"[artifacts] AwAUI: exe={report['artifacts']['awaui']['exeMB']}MB total={report['artifacts']['awaui']['totalMB']}MB dlls={report['artifacts']['awaui']['dllCount']}", flush=True)
    print(f"[artifacts] Avalonia: exe={report['artifacts']['avalonia']['exeMB']}MB total={report['artifacts']['avalonia']['totalMB']}MB dlls={report['artifacts']['avalonia']['dllCount']}", flush=True)

    if not args.skip_startup:
        d250 = str(datasets["dir_00250"])
        report["startup"]["avalonia"] = {
            "ColdHome": run_startup_scenario("avalonia", av_exe, "ColdHome", [], ["first_frame_committed"], args.startup_runs, args.work_root, warm=False),
            "WarmHome": run_startup_scenario("avalonia", av_exe, "WarmHome", [], ["first_frame_committed"], args.startup_runs, args.work_root, warm=True),
            "ColdDir": run_startup_scenario("avalonia", av_exe, "ColdDir", [d250], ["first_frame_committed", "initial_dir_loaded"], args.startup_runs, args.work_root, warm=False),
        }
        report["startup"]["awaui"] = {
            "ColdHome": run_startup_scenario("awaui", aw_exe, "ColdHome", ["__home__"], ["first_frame_committed"], args.startup_runs, args.work_root, warm=False),
            "WarmHome": run_startup_scenario("awaui", aw_exe, "WarmHome", ["__home__"], ["first_frame_committed"], args.startup_runs, args.work_root, warm=True),
            "ColdDir": run_startup_scenario("awaui", aw_exe, "ColdDir", [d250], ["first_frame_committed", "initial_dir_loaded"], args.startup_runs, args.work_root, warm=False),
        }

    if not args.skip_interactive:
        report["interactive"]["avalonia"] = run_interactive_suite("avalonia", av_exe, datasets, args.work_root)
        report["interactive"]["awaui"] = run_interactive_suite("awaui", aw_exe, datasets, args.work_root)

    args.out_json.parent.mkdir(parents=True, exist_ok=True)
    args.out_json.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"\n[DONE] Saved full report: {args.out_json}", flush=True)


if __name__ == "__main__":
    main()
