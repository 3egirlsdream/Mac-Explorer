#!/usr/bin/env python3
"""
Before-vs-After 1-hour multi-tab memory & tab-switch latency benchmark runner + comparator.

Usage examples:
  # Full 1-hour apples-to-apples comparison (HEAD baseline vs current working tree):
  python3 Tools/Performance/MemoryBench/compare-tab-perf.py --minutes 60

  # Quick 1-minute smoke verification:
  python3 Tools/Performance/MemoryBench/compare-tab-perf.py --minutes 1

  # Re-analyze an existing output directory:
  python3 Tools/Performance/MemoryBench/compare-tab-perf.py --mode analyze --output outputs/tab-perf-compare-...
"""
import argparse
import datetime as dt
import json
import math
import os
import pathlib
import re
import shutil
import statistics
import subprocess
import tempfile
import time

MIB = 1024 * 1024


def utc() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat()


def parse_vmmap_size(value: str):
    match = re.fullmatch(r"([\d.]+)([KMGT])", value)
    return round(float(match[1]) * 1024 ** ("KMGT".index(match[2]) + 1)) if match else None


def capture_vmmap_footprint(pid: int, phase: str, elapsed_s: float) -> dict:
    snapshot = {"utc": utc(), "phase": phase, "elapsedSeconds": elapsed_s}
    try:
        proc = subprocess.run(["/usr/bin/vmmap", "-summary", str(pid)], capture_output=True, text=True, timeout=30)
        snapshot["exitCode"] = proc.returncode
        for line in proc.stdout.splitlines():
            m = re.fullmatch(r"Physical footprint( \(peak\))?:\s+([\d.]+[KMGT])\s*", line)
            if m:
                key = "peakFootprintBytes" if m[1] else "footprintBytes"
                snapshot[key] = parse_vmmap_size(m[2])
    except (OSError, subprocess.TimeoutExpired) as err:
        snapshot["error"] = type(err).__name__
    return snapshot


def dotnet_env() -> dict:
    env = os.environ.copy()
    dotnet_home = str(pathlib.Path.home() / ".dotnet")
    if dotnet_home not in env.get("PATH", "").split(":"):
        env["PATH"] = f"{dotnet_home}:{env.get('PATH', '')}"
    return env


def build_bench_app(repo_root: pathlib.Path, configuration: str, aot: bool = False) -> pathlib.Path:
    csproj = repo_root / "Tools/Performance/MemoryBench/MemoryBench.csproj"
    if aot:
        print(f"[build] Publishing MemoryBench NativeAOT ({configuration}) in {repo_root} ...", flush=True)
        subprocess.run(
            ["dotnet", "publish", str(csproj), "-c", configuration, "-r", "osx-arm64", "-p:PublishAot=true", "-p:SkipMacOSReleaseDMG=true", "--nologo", "-v", "minimal"],
            cwd=repo_root,
            env=dotnet_env(),
            check=True,
        )
    else:
        print(f"[build] Building MemoryBench ({configuration}) in {repo_root} ...", flush=True)
        subprocess.run(
            ["dotnet", "build", str(csproj), "-c", configuration, "-r", "osx-arm64", "-m:1", "--nologo", "-v", "minimal"],
            cwd=repo_root,
            env=dotnet_env(),
            check=True,
        )
    app_bundle = repo_root / f"Tools/Performance/MemoryBench/bin/{configuration}/net10.0/osx-arm64/MemoryBench.app"
    if not app_bundle.exists():
        raise RuntimeError(f"Expected MemoryBench.app not found at {app_bundle}")
    return app_bundle


def run_single_benchmark(
    label: str,
    repo_root: pathlib.Path,
    app_bundle: pathlib.Path,
    output_dir: pathlib.Path,
    minutes: float,
    software_rendering: bool,
) -> dict:
    output_dir.mkdir(parents=True, exist_ok=True)
    local_bundle = output_dir / "MemoryBench.app"
    if local_bundle.exists():
        shutil.rmtree(local_bundle)
    subprocess.run(["/usr/bin/ditto", str(app_bundle), str(local_bundle)], check=True)
    executable = local_bundle / "Contents/MacOS/MemoryBench"

    cmd = [
        "bash",
        str(repo_root / "Tools/Testing/run-isolated.sh"),
        str(executable),
        str(output_dir),
        f"--tab-perf-minutes={minutes}",
    ]
    if software_rendering:
        cmd.append("--software-rendering")

    print(f"[{label}] Launching isolated benchmark for {minutes} min -> {output_dir}", flush=True)
    log_path = output_dir / "stdout.log"
    err_path = output_dir / "stderr.log"
    with log_path.open("w") as out_f, err_path.open("w") as err_f:
        child = subprocess.Popen(cmd, cwd=repo_root, stdout=out_f, stderr=err_f, env=dotnet_env())
        caffeinate = subprocess.Popen(["/usr/bin/caffeinate", "-i", "-w", str(child.pid)])
        started = time.monotonic()
        last_heartbeat = started
        last_seq = -1
        last_phase = None
        last_vmmap = 0.0
        monitor_error = None
        vmmap_log = output_dir / "vmmap-samples.jsonl"
        vmmap_interval = 30.0 if minutes < 5 else 300.0
        try:
            while child.poll() is None:
                progress_file = output_dir / "progress.json"
                progress = {}
                if progress_file.exists():
                    try:
                        progress = json.loads(progress_file.read_text())
                    except json.JSONDecodeError:
                        progress = {}
                seq = progress.get("sequence", -1)
                if seq != last_seq:
                    last_seq = seq
                    last_heartbeat = time.monotonic()
                phase = progress.get("phase")
                now = time.monotonic()
                if progress and (phase != last_phase or now - last_vmmap >= vmmap_interval):
                    target_pid = progress.get("pid") or child.pid
                    snap = capture_vmmap_footprint(target_pid, phase or "unknown", progress.get("elapsedSeconds", 0.0))
                    with vmmap_log.open("a") as vf:
                        vf.write(json.dumps(snap) + "\n")
                    last_phase = phase
                    last_vmmap = now
                    fp_mib = round(progress["footprintBytes"] / MIB, 1) if progress.get("footprintBytes") else None
                    print(
                        f"[{label}] phase={phase} elapsed={progress.get('elapsedSeconds')}s "
                        f"tabs={progress.get('openTabs')} views={progress.get('workspaceViews')} "
                        f"hibernated={progress.get('hibernatedTabs')} footprint={fp_mib}MiB",
                        flush=True,
                    )
                if now - last_heartbeat > 240:
                    monitor_error = "ui-heartbeat-timeout"
                    break
                if now - started > minutes * 60 * 1.5 + 300:
                    monitor_error = "overall-timeout"
                    break
                time.sleep(2 if minutes < 5 else 5)

            if monitor_error:
                child.terminate()
                try:
                    child.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=10)
            exit_code = child.wait()
        finally:
            try:
                if child.poll() is None:
                    child.terminate()
                    try:
                        child.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        child.kill()
                        child.wait(timeout=5)
            finally:
                if caffeinate.poll() is None:
                    caffeinate.terminate()
                    try:
                        caffeinate.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        caffeinate.kill()
                        caffeinate.wait(timeout=5)

    verification_file = output_dir / "verification.json"
    completed = verification_file.exists() and json.loads(verification_file.read_text()).get("completed") is True
    if not completed and monitor_error is None:
        monitor_error = "benchmark-failed" if (output_dir / "failure.json").exists() else "exited-before-verification"
    result = {
        "label": label,
        "finishedUtc": utc(),
        "exitCode": exit_code,
        "completed": completed,
        "monitorError": monitor_error,
        "elapsedSeconds": round(time.monotonic() - started, 2),
    }
    (output_dir / "runner-result.json").write_text(json.dumps(result, indent=2) + "\n")
    if not completed:
        raise RuntimeError(f"[{label}] Benchmark did not complete cleanly: {result}")
    return result


def prepare_baseline_worktree(project_root: pathlib.Path, baseline_ref: str) -> pathlib.Path:
    worktree = pathlib.Path(tempfile.mkdtemp(prefix="fkfinder-tabperf-baseline-")).resolve()
    print(f"[baseline] Creating detached git worktree for {baseline_ref} at {worktree}", flush=True)
    subprocess.run(["git", "worktree", "add", "--detach", str(worktree), baseline_ref], cwd=project_root, check=True)

    # Inject ONLY the benchmark harness source files into the baseline worktree so the MacExplorer
    # app code and the baseline's MemoryBench.csproj GC/font-memory policy flags stay untouched.
    for rel in (
        "Tools/Performance/MemoryBench/TabPerformanceBenchmark.cs",
        "Tools/Performance/MemoryBench/Program.cs",
        "Tools/Performance/MemoryBench/MemorySoak.cs",
        "Tools/Performance/MemoryBench/AotRoots.xml",
        "Tools/Performance/MemoryBench/BenchJson.cs",
    ):
        shutil.copy2(project_root / rel, worktree / rel)
    baseline_csproj = worktree / "Tools/Performance/MemoryBench/MemoryBench.csproj"
    if not baseline_csproj.exists():
        shutil.copy2(project_root / "Tools/Performance/MemoryBench/MemoryBench.csproj", baseline_csproj)
    else:
        print(f"[baseline] Preserving baseline MemoryBench.csproj build/GC flags at {baseline_csproj}", flush=True)
    return worktree


def cleanup_worktree(project_root: pathlib.Path, worktree: pathlib.Path):
    try:
        subprocess.run(["git", "worktree", "remove", "--force", str(worktree)], cwd=project_root, check=False)
    finally:
        if worktree.exists():
            shutil.rmtree(worktree, ignore_errors=True)


def percentile(values: list[float], p: float):
    if not values:
        return None
    s = sorted(values)
    k = (len(s) - 1) * (p / 100.0)
    f = math.floor(k)
    c = math.ceil(k)
    if f == c:
        return round(s[int(k)], 3)
    return round(s[f] * (c - k) + s[c] * (k - f), 3)


def linear_slope_mib_per_hour(samples: list[dict], key: str):
    valid = [s for s in samples if s.get(key) is not None]
    if len(valid) < 3 or valid[-1]["elapsedSeconds"] - valid[0]["elapsedSeconds"] < 30:
        return None
    xs = [s["elapsedSeconds"] for s in valid]
    ys = [s[key] / MIB for s in valid]
    mx = sum(xs) / len(xs)
    my = sum(ys) / len(ys)
    denom = sum((x - mx) ** 2 for x in xs)
    if denom == 0:
        return None
    return round(sum((x - mx) * (y - my) for x, y in zip(xs, ys)) / denom * 3600.0, 2)


def mib(value):
    return round(value / MIB, 2) if value is not None else None


def summarize_run(run_dir: pathlib.Path) -> dict:
    mem_samples = [json.loads(line) for line in (run_dir / "tab-perf-samples.jsonl").read_text().splitlines() if line.strip()]
    sw_samples = [json.loads(line) for line in (run_dir / "switch-latencies.jsonl").read_text().splitlines() if line.strip()]
    vmmap_file = run_dir / "vmmap-samples.jsonl"
    vmmap_samples = (
        [json.loads(line) for line in vmmap_file.read_text().splitlines() if line.strip()]
        if vmmap_file.exists()
        else []
    )

    by_phase = {}
    for s in mem_samples:
        by_phase[s["phase"]] = s

    def phase_mem(phase: str):
        s = by_phase.get(phase)
        if not s:
            return None
        return {
            "footprintMiB": mib(s.get("footprintBytes")),
            "rssMiB": mib(s.get("rssBytes")),
            "managedMiB": mib(s.get("managedBytes")),
            "heapMiB": mib(s.get("heapBytes")),
            "fragmentedMiB": mib(s.get("fragmentedBytes")),
            "liveAfterGcMiB": mib(s.get("liveAfterGcBytes")),
            "skiaCpuMiB": mib(s.get("skiaCpuBytes")),
            "workspaceViews": s.get("workspaceViews"),
            "hibernatedTabs": s.get("hibernatedTabs"),
            "openTabs": s.get("openTabs"),
        }

    soak_samples = [s for s in mem_samples if s["phase"].startswith("soak.")]
    soak_footprints = [s["footprintBytes"] / MIB for s in soak_samples if s.get("footprintBytes") is not None]
    soak_frags = [s["fragmentedBytes"] / MIB for s in soak_samples if s.get("fragmentedBytes") is not None]

    vmmap_peaks = [s["peakFootprintBytes"] for s in vmmap_samples if s.get("peakFootprintBytes")]
    vmmap_curr = [s["footprintBytes"] for s in vmmap_samples if s.get("footprintBytes")]

    def switch_stats(predicate):
        rows = [r for r in sw_samples if predicate(r)]
        ui = [r["uiSwitchMs"] for r in rows]
        settled = [r["settledMs"] for r in rows]
        wake = [r["wakeReadyMs"] for r in rows if r.get("wakeReadyMs") is not None]
        return {
            "count": len(rows),
            "uiMeanMs": round(statistics.fmean(ui), 3) if ui else None,
            "uiP50Ms": percentile(ui, 50),
            "uiP95Ms": percentile(ui, 95),
            "uiP99Ms": percentile(ui, 99),
            "uiMaxMs": round(max(ui), 3) if ui else None,
            "settledP50Ms": percentile(settled, 50),
            "settledP95Ms": percentile(settled, 95),
            "wakeReadyP50Ms": percentile(wake, 50),
            "wakeReadyP95Ms": percentile(wake, 95),
            "hibernatedCount": sum(1 for r in rows if r.get("wasHibernated")),
        }

    close_before = phase_mem("close.before")
    close_after_5s = phase_mem("close.after-5s")
    close_after_30s = phase_mem("close.after-30s")
    reclaimed_30s = (
        round(close_before["footprintMiB"] - close_after_30s["footprintMiB"], 2)
        if close_before and close_after_30s and close_before["footprintMiB"] is not None and close_after_30s["footprintMiB"] is not None
        else None
    )

    return {
        "elapsedMinutes": round(mem_samples[-1]["elapsedSeconds"] / 60.0, 2) if mem_samples else 0,
        "memorySampleCount": len(mem_samples),
        "switchSampleCount": len(sw_samples),
        "maxWorkspaceViews": max((s.get("workspaceViews", 0) for s in mem_samples), default=0),
        "singlePaneMaxWorkspaceViews": max(
            (s.get("workspaceViews", 0) for s in mem_samples if not s["phase"].startswith("split.4panes")),
            default=0,
        ),
        "maxHibernatedTabs": max((s.get("hibernatedTabs", 0) for s in mem_samples), default=0),
        "peakFootprintMiB": mib(max((s["footprintBytes"] for s in mem_samples if s.get("footprintBytes")), default=None)),
        "vmmapPeakFootprintMiB": mib(max(vmmap_peaks)) if vmmap_peaks else (mib(max(vmmap_curr)) if vmmap_curr else None),
        "phases": {
            phase: phase_mem(phase)
            for phase in (
                "baseline.1tab",
                "4tabs.steady",
                "8tabs.steady",
                "split.4panes",
                "split.after-shrink",
                "close.before",
                "close.immediate",
                "close.after-5s",
                "close.after-30s",
                "close.after-forced-gc",
            )
        },
        "soak": {
            "samples": len(soak_samples),
            "meanFootprintMiB": round(statistics.fmean(soak_footprints), 2) if soak_footprints else None,
            "p95FootprintMiB": percentile(soak_footprints, 95),
            "peakFootprintMiB": round(max(soak_footprints), 2) if soak_footprints else None,
            "meanFragmentedMiB": round(statistics.fmean(soak_frags), 2) if soak_frags else None,
            "footprintSlopeMiBPerHour": linear_slope_mib_per_hour(soak_samples, "footprintBytes"),
            "managedSlopeMiBPerHour": linear_slope_mib_per_hour(soak_samples, "managedBytes"),
        },
        "reclaimedAfterClose30sMiB": reclaimed_30s,
        "switches": {
            "hot-4tabs": switch_stats(lambda r: r["scenario"] == "hot-4tabs"),
            "hot-8tabs": switch_stats(lambda r: r["scenario"] == "hot-8tabs"),
            "soak-hot": switch_stats(lambda r: r["scenario"] == "soak-hot"),
            "cold-wake-all": switch_stats(lambda r: r["scenario"] == "cold-wake"),
            "cold-wake-hibernated": switch_stats(lambda r: r["scenario"] == "cold-wake" and r.get("wasHibernated")),
        },
    }


def fmt_delta(before, after, unit: str = "", lower_is_better: bool = True) -> str:
    if before is None or after is None:
        return "—"
    diff = after - before
    pct = (diff / before * 100.0) if before != 0 else 0.0
    sign = "+" if diff > 0 else ""
    return f"{sign}{diff:.2f}{unit} ({sign}{pct:.1f}%)"


def fmt_val(v, unit: str = "") -> str:
    return "—" if v is None else f"{v}{unit}"


def render_markdown(before: dict, after: dict, baseline_ref: str, minutes: float) -> str:
    lines = [
        f"# 多页签内存与切换性能 1 小时前后对比报告",
        "",
        f"- **基线版本 (Before)**: `{baseline_ref}`（实测时长 `{before['elapsedMinutes']} min`）",
        f"- **优化版本 (After)**: 当前工作区（实测时长 `{after['elapsedMinutes']} min`）",
        f"- **目标单轮时长**: `{minutes} min`",
        "",
        "## 1. 内存表现对比（Physical Footprint / MiB，越低越好）",
        "",
        "| 指标 / 阶段 | Before (优化前) | After (优化后) | 变化 (Δ / %) |",
        "| :--- | ---: | ---: | ---: |",
    ]

    def add_row(name, b, a, unit=" MiB"):
        lines.append(f"| {name} | {fmt_val(b, unit)} | {fmt_val(a, unit)} | {fmt_delta(b, a, unit)} |")

    add_row("单窗格最大工作区视图数 (`ExplorerWorkspaceView`)", before["singlePaneMaxWorkspaceViews"], after["singlePaneMaxWorkspaceViews"], "")
    add_row("1h 全程峰值 Footprint (进程采样)", before["peakFootprintMiB"], after["peakFootprintMiB"])
    add_row("1h 全程峰值 Footprint (`vmmap` OS 统计)", before["vmmapPeakFootprintMiB"], after["vmmapPeakFootprintMiB"])

    phase_labels = [
        ("baseline.1tab", "1 页签基线 (`baseline.1tab`)"),
        ("4tabs.steady", "4 页签常驻 (`4tabs.steady`)"),
        ("8tabs.steady", "8 页签常驻 (`8tabs.steady`)"),
        ("split.4panes", "4 分屏展开 (`split.4panes`)"),
        ("split.after-shrink", "退出分屏回收后 (`split.after-shrink`)"),
        ("close.before", "关闭页签前 9 页签 (`close.before`)"),
        ("close.immediate", "关闭 8 页签瞬间 (`close.immediate`)"),
        ("close.after-5s", "关闭后 5 秒 (`close.after-5s`)"),
        ("close.after-30s", "关闭后 30 秒 (`close.after-30s`)"),
        ("close.after-forced-gc", "最终强制压缩 GC 后 (`close.after-forced-gc`)"),
    ]
    for key, label in phase_labels:
        b_fp = (before["phases"].get(key) or {}).get("footprintMiB")
        a_fp = (after["phases"].get(key) or {}).get("footprintMiB")
        add_row(label, b_fp, a_fp)

    add_row("关闭 8 页签 30s 内净回收内存 (越大越好)", before["reclaimedAfterClose30sMiB"], after["reclaimedAfterClose30sMiB"])
    add_row("1h 长跑平均 Footprint", before["soak"]["meanFootprintMiB"], after["soak"]["meanFootprintMiB"])
    add_row("1h 长跑 P95 Footprint", before["soak"]["p95FootprintMiB"], after["soak"]["p95FootprintMiB"])
    add_row("1h 长跑平均 GC 碎片 (`FragmentedBytes`)", before["soak"]["meanFragmentedMiB"], after["soak"]["meanFragmentedMiB"])
    add_row("1h 长跑内存斜率 (`MiB/hour`)", before["soak"]["footprintSlopeMiBPerHour"], after["soak"]["footprintSlopeMiBPerHour"], " MiB/h")
    add_row("长跑期间最高休眠落盘页签数", before["maxHibernatedTabs"], after["maxHibernatedTabs"], "")

    lines += [
        "",
        "## 2. 页签切换性能对比（UI 渲染完成延迟 `uiSwitchMs`，越低越好）",
        "",
        "| 切换场景 | 样本数 (B/A) | Before P50 | After P50 | Before P95 | After P95 | P95 变化 | Before Max | After Max |",
        "| :--- | :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]

    switch_labels = [
        ("hot-4tabs", "4 页签热切 (`hot-4tabs`)"),
        ("hot-8tabs", "8 页签全切 (`hot-8tabs`)"),
        ("soak-hot", "1h 长跑期间热切 (`soak-hot`)"),
        ("cold-wake-all", "久置页签切回 (`cold-wake`)"),
        ("cold-wake-hibernated", "休眠落盘页签唤醒 (`wasHibernated=true`)"),
    ]
    for key, label in switch_labels:
        bs = before["switches"][key]
        as_ = after["switches"][key]
        lines.append(
            f"| {label} | {bs['count']}/{as_['count']} | "
            f"{fmt_val(bs['uiP50Ms'], ' ms')} | {fmt_val(as_['uiP50Ms'], ' ms')} | "
            f"{fmt_val(bs['uiP95Ms'], ' ms')} | {fmt_val(as_['uiP95Ms'], ' ms')} | "
            f"{fmt_delta(bs['uiP95Ms'], as_['uiP95Ms'], ' ms')} | "
            f"{fmt_val(bs['uiMaxMs'], ' ms')} | {fmt_val(as_['uiMaxMs'], ' ms')} |"
        )

    hib = after["switches"]["cold-wake-hibernated"]
    if hib["count"] > 0:
        lines += [
            "",
            f"> **休眠唤醒说明**：优化后版本共触发 `{hib['count']}` 次落盘页签唤醒，外壳切换 P50 = `{hib['uiP50Ms']} ms` / P95 = `{hib['uiP95Ms']} ms`，目录完整重载就绪 `wakeReadyMs` P50 = `{hib['wakeReadyP50Ms']} ms` / P95 = `{hib['wakeReadyP95Ms']} ms`。",
        ]

    lines.append("")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description="1-hour before-vs-after tab memory & switch latency benchmark")
    parser.add_argument("--minutes", type=float, default=60.0, help="Duration per run in minutes (default: 60)")
    parser.add_argument("--baseline-ref", default="HEAD", help="Git ref for the BEFORE baseline (default: HEAD)")
    parser.add_argument("--configuration", choices=("Debug", "Release"), default="Release")
    parser.add_argument("--mode", choices=("compare", "before", "after", "analyze"), default="compare")
    parser.add_argument("--output", type=pathlib.Path, default=None)
    parser.add_argument("--software-rendering", action="store_true")
    parser.add_argument("--aot", action="store_true")
    args = parser.parse_args()

    project_root = pathlib.Path(__file__).resolve().parents[3]
    timestamp = dt.datetime.now().strftime("%Y%m%d-%H%M%S")
    out_root = (args.output or (project_root / "outputs" / f"tab-perf-compare-{timestamp}")).resolve()
    before_dir = out_root / "before"
    after_dir = out_root / "after"

    if args.mode in ("compare", "before"):
        worktree = prepare_baseline_worktree(project_root, args.baseline_ref)
        try:
            before_app = build_bench_app(worktree, args.configuration, args.aot)
            run_single_benchmark("before", worktree, before_app, before_dir, args.minutes, args.software_rendering)
        finally:
            cleanup_worktree(project_root, worktree)

    if args.mode in ("compare", "after"):
        after_app = build_bench_app(project_root, args.configuration, args.aot)
        run_single_benchmark("after", project_root, after_app, after_dir, args.minutes, args.software_rendering)

    if args.mode in ("compare", "analyze"):
        before_summary = summarize_run(before_dir)
        after_summary = summarize_run(after_dir)
        comparison = {
            "generatedUtc": utc(),
            "baselineRef": args.baseline_ref,
            "requestedMinutes": args.minutes,
            "before": before_summary,
            "after": after_summary,
        }
        (out_root / "comparison.json").write_text(json.dumps(comparison, indent=2) + "\n")
        report_md = render_markdown(before_summary, after_summary, args.baseline_ref, args.minutes)
        (out_root / "comparison.md").write_text(report_md)
        print("\n" + report_md, flush=True)
        print(f"Saved report to: {out_root / 'comparison.md'}", flush=True)


if __name__ == "__main__":
    main()
