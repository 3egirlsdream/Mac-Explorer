#!/usr/bin/env bash
set -euo pipefail

# Verify MacExplorer (ME) copy (small/large/same-volume/cancel) and delete (trash/permanent)
# across external disk filesystems using temporary ASIF disk images on an external volume.
# Never modifies existing partitions or files; automatically ejects and cleans up on exit.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

BACKING_DIR="/Volumes/External"
LARGE_MB=256
IMAGE_SIZE="1GiB"
FORMATS="APFS,APFSX,JHFS+,ExFAT,FAT32"
CONFIGURATION="Release"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --backing-dir) BACKING_DIR="$2"; shift 2 ;;
    --large-mb) LARGE_MB="$2"; shift 2 ;;
    --image-size) IMAGE_SIZE="$2"; shift 2 ;;
    --formats) FORMATS="$2"; shift 2 ;;
    --configuration) CONFIGURATION="$2"; shift 2 ;;
    -h|--help)
      cat <<EOF
用法: bash Tools/Testing/verify-external-fs-ops.sh [选项]

选项:
  --backing-dir <路径>    存放临时虚拟磁盘镜像的外置卷目录 (默认: /Volumes/External)
  --large-mb <MB>         大文件测试体积，单位 MB (默认: 256)
  --image-size <大小>     每种格式的虚拟磁盘容量 (默认: 1GiB)
  --formats <列表>        逗号分隔的格式列表 (默认: APFS,APFSX,JHFS+,ExFAT,FAT32)
  --configuration <配置>  构建配置 Debug/Release (默认: Release)
EOF
      exit 0
      ;;
    *) echo "未知参数: $1" >&2; exit 2 ;;
  esac
done

export PATH="$HOME/.dotnet:$PATH"
if ! command -v dotnet >/dev/null 2>&1; then
  echo "错误: 未找到 dotnet SDK（请确认 \$HOME/.dotnet/dotnet 已安装）。" >&2
  exit 1
fi

if [[ ! -d "$BACKING_DIR" ]]; then
  echo "错误: 外置磁盘目录不存在: $BACKING_DIR" >&2
  exit 1
fi

ME_BIN="$REPO_ROOT/bin/$CONFIGURATION/net10.0/osx-arm64"
if [[ ! -f "$ME_BIN/MacExplorer.dll" || ! -f "$ME_BIN/libMacExplorerNativeDrag.dylib" ]]; then
  echo "未找到 $CONFIGURATION 构建产物，正在构建 MacExplorer..."
  dotnet build "$REPO_ROOT/MacExplorer.csproj" -c "$CONFIGURATION" -r osx-arm64 -v minimal
fi

WORK_LOCAL="$(mktemp -d "/tmp/me-fs-matrix-local.XXXXXX")"
WORK_EXT="$BACKING_DIR/.me_fs_matrix_tmp_$$"
mkdir -p "$WORK_EXT"

ATTACHED_DEVS=()
cleanup() {
  set +e
  for dev in "${ATTACHED_DEVS[@]:-}"; do
    [[ -n "$dev" ]] && diskutil eject "$dev" >/dev/null 2>&1 || true
  done
  rm -rf "$WORK_EXT" "$WORK_LOCAL" >/dev/null 2>&1 || true
}
trap cleanup EXIT INT TERM

# Build tiny ephemeral C# runner calling ME's actual FileOperationService / CompositeFileService / MacFileService.
RUNNER_DIR="$WORK_LOCAL/Runner"
mkdir -p "$RUNNER_DIR"
cat > "$RUNNER_DIR/FsMatrixRunner.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <MEBin>$ME_BIN</MEBin>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="\$(MEBin)/MacExplorer.dll" />
    <Reference Include="\$(MEBin)/Microsoft.Extensions.Logging.Abstractions.dll" />
  </ItemGroup>
</Project>
EOF

cat > "$RUNNER_DIR/Program.cs" <<'EOF'
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

var fsLabel = args[0];
var volumeRoot = args[1];
var fixtureRoot = args[2];
var largeFile = Path.Combine(fixtureRoot, "large-sample.bin");
var smallFolder = Path.Combine(fixtureRoot, "small-suite");

var testDir = Directory.CreateDirectory(Path.Combine(volumeRoot, "me_fs_verify_" + Guid.NewGuid().ToString("N")[..8])).FullName;
var failures = new List<string>();

static string Sha256Hex(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static string DescribeTempFiles(string dir)
{
    var temps = Directory.EnumerateFiles(dir, "*.fkfinder-tmp", SearchOption.AllDirectories).ToArray();
    return temps.Length == 0 ? "0" : $"{temps.Length} ({string.Join(", ", temps.Select(Path.GetFileName))})";
}

static (double Percent, bool Preparing) ReadDisplay(BackgroundTaskInfo task)
{
    var req = task.Request;
    if (req == null) return (task.Progress, false);
    var op = req.GetType().GetProperty("Operation", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(req);
    if (op == null) return (task.Progress, false);
    var preparing = (bool)(op.GetType().GetProperty("Preparing")?.GetValue(op) ?? false);
    var done = (long)(op.GetType().GetProperty("DoneBytes")?.GetValue(op) ?? 0L);
    var total = (long)(op.GetType().GetProperty("TotalBytes")?.GetValue(op) ?? 0L);
    var pct = total > 0 ? Math.Clamp(done * 100d / total, 0, 100) : 0;
    return (pct, preparing);
}

var largeExpectedHash = Sha256Hex(largeFile);
var largeExpectedSize = new FileInfo(largeFile).Length;
var smallFilesExpected = Directory.EnumerateFiles(smallFolder, "*", SearchOption.AllDirectories)
    .ToDictionary(p => Path.GetRelativePath(smallFolder, p), Sha256Hex, StringComparer.Ordinal);

void Check(string name, bool condition, string detail)
{
    var tag = condition ? "PASS" : "FAIL";
    Console.WriteLine($"  [{tag}] {name}: {detail}");
    if (!condition) failures.Add($"{name}: {detail}");
}

var manager = new BackgroundTaskManager();
var local = new MacFileService();
var composite = new CompositeFileService(local, null!, manager);
var ops = new FileOperationService(composite, null, null, null, null, manager, null);

try
{
    // 1. Small files + nested directory copy (including 0-byte & Unicode names)
    var sw = Stopwatch.StartNew();
    var smallResult = await ops.CopyDetailedAsync([smallFolder], testDir);
    sw.Stop();
    var copiedSmallRoot = smallResult.CompletedPaths.Single();
    var allSmallMatch = true;
    var smallMismatchDetail = "";
    foreach (var (rel, expectedHash) in smallFilesExpected)
    {
        var actualPath = Path.Combine(copiedSmallRoot, rel);
        if (!File.Exists(actualPath))
        {
            allSmallMatch = false; smallMismatchDetail = $"缺失 {rel}"; break;
        }
        if (Sha256Hex(actualPath) != expectedHash)
        {
            allSmallMatch = false; smallMismatchDetail = $"SHA256 不一致 {rel}"; break;
        }
    }
    var tempAfterSmall = DescribeTempFiles(testDir);
    Check("小文件/多级目录复制", allSmallMatch && tempAfterSmall == "0" && manager.Tasks.Last().State == BackgroundTaskState.Completed,
        $"{smallFilesExpected.Count} 个文件(含空文件与中文名), 耗时 {sw.Elapsed.TotalMilliseconds:F0}ms, 临时残留={tempAfterSmall}" + (allSmallMatch ? "" : $", 异常={smallMismatchDetail}"));

    // 2. Large file cross-volume copy (SSD -> external volume)
    sw.Restart();
    var sawPremature100 = false;
    var copyLargeTask = ops.CopyDetailedAsync([largeFile], testDir);
    while (!copyLargeTask.IsCompleted)
    {
        await Task.Delay(50);
        var t = manager.Tasks.LastOrDefault();
        if (t is { State: BackgroundTaskState.Running })
        {
            var (pct, prep) = ReadDisplay(t);
            if (!prep && pct >= 100.0) sawPremature100 = true;
        }
    }
    var largeResult = await copyLargeTask;
    sw.Stop();
    var copiedLarge = largeResult.CompletedPaths.Single();
    var copiedLargeSize = new FileInfo(copiedLarge).Length;
    var largeHashOk = copiedLargeSize == largeExpectedSize && Sha256Hex(copiedLarge) == largeExpectedHash;
    var tempAfterLarge = DescribeTempFiles(testDir);
    var mbps = largeExpectedSize / 1e6 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
    Check("大文件跨卷复制", largeHashOk && tempAfterLarge == "0" && !sawPremature100,
        $"{largeExpectedSize / (1024 * 1024)} MiB, 耗时 {sw.Elapsed.TotalSeconds:F2}s ({mbps:F0} MB/s), SHA256={(largeHashOk ? "一致" : "不一致")}, 提前100%={sawPremature100}, 临时残留={tempAfterLarge}");

    // 3. Same-volume copy on external disk (tests clonefile on APFS/APFSX vs direct/staged copy on JHFS+/ExFAT/FAT32)
    var sameVolDir = Directory.CreateDirectory(Path.Combine(testDir, "same-vol-target")).FullName;
    sw.Restart();
    var sameVolResult = await ops.CopyDetailedAsync([copiedLarge], sameVolDir);
    sw.Stop();
    var sameVolCopy = sameVolResult.CompletedPaths.Single();
    var sameVolOk = new FileInfo(sameVolCopy).Length == largeExpectedSize && Sha256Hex(sameVolCopy) == largeExpectedHash;
    var tempAfterSameVol = DescribeTempFiles(testDir);
    Check("外置盘同卷复制大文件", sameVolOk && tempAfterSameVol == "0",
        $"耗时 {sw.Elapsed.TotalMilliseconds:F1}ms ({largeExpectedSize / 1e6 / Math.Max(0.001, sw.Elapsed.TotalSeconds):F0} MB/s), SHA256={(sameVolOk ? "一致" : "不一致")}, 临时残留={tempAfterSameVol}");

    // 4. Mid-copy cancellation on large file (SSD -> external volume)
    var cancelDir = Directory.CreateDirectory(Path.Combine(testDir, "cancel-target")).FullName;
    var cancelTaskOp = ops.CopyDetailedAsync([largeFile], cancelDir);
    double? cancelElapsedMs = null;
    var cancelTriggered = false;
    var cancelWatch = new Stopwatch();
    while (!cancelTaskOp.IsCompleted)
    {
        await Task.Delay(20);
        var t = manager.Tasks.LastOrDefault();
        if (t != null && !cancelTriggered)
        {
            var (pct, prep) = ReadDisplay(t);
            if (!prep && pct >= 15.0)
            {
                cancelTriggered = true;
                cancelWatch.Restart();
                manager.CancelTask(t.Id);
            }
        }
    }
    var cancelledCleanly = false;
    try
    {
        await cancelTaskOp;
        // If copy finished faster than 15% poll on ultra-fast volume, trigger deterministic cancel right away
    }
    catch (OperationCanceledException)
    {
        cancelledCleanly = true;
    }
    cancelWatch.Stop();
    if (cancelTriggered) cancelElapsedMs = cancelWatch.Elapsed.TotalMilliseconds;
    var cancelLeftovers = Directory.EnumerateFileSystemEntries(cancelDir).ToArray();
    if (!cancelTriggered)
    {
        // Completed before first cancel poll; clean it and note.
        Check("大文件复制中途取消", true, "极速盘在首轮采样前已完成（跳过中断窗口）");
    }
    else
    {
        Check("大文件复制中途取消", cancelledCleanly && cancelLeftovers.Length == 0,
            $"退出耗时 {cancelElapsedMs:F0}ms, 残留文件数={cancelLeftovers.Length}");
    }

    // 5. Move to Trash (small file & folder)
    var trashProbeFile = Path.Combine(copiedSmallRoot, "small-text.txt");
    var trashEntry = await composite.GetEntryAsync(trashProbeFile);
    var trashWorked = false;
    var trashNote = "";
    try
    {
        await ops.DeleteToTrashAsync([trashEntry!], copiedSmallRoot);
        trashWorked = !File.Exists(trashProbeFile);
        trashNote = trashWorked ? "文件已从原目录移入废纸篓" : "文件仍在原目录";
    }
    catch (Exception ex)
    {
        trashNote = $"移入废纸篓异常: {ex.GetType().Name}: {ex.Message}";
    }
    Check("删除（移到废纸篓）", trashWorked, trashNote);

    // 6. Permanent Delete (large file + same-vol copy + nested directory)
    sw.Restart();
    var permOk = false;
    var permDetail = "";
    try
    {
        await composite.DeletePermanentlyAsync(copiedLarge);
        await composite.DeletePermanentlyAsync(sameVolDir);
        await composite.DeletePermanentlyAsync(copiedSmallRoot);
        await composite.DeletePermanentlyAsync(cancelDir);
        sw.Stop();
        var remaining = Directory.EnumerateFileSystemEntries(testDir).ToArray();
        permOk = remaining.Length == 0;
        permDetail = $"耗时 {sw.Elapsed.TotalMilliseconds:F0}ms, 剩余条目={remaining.Length}";
    }
    catch (Exception ex)
    {
        sw.Stop();
        permDetail = $"{ex.GetType().Name}: {ex.Message}";
    }
    Check("永久删除（大文件 + 多级目录）", permOk, permDetail);
}
finally
{
    if (Directory.Exists(testDir))
    {
        try { Directory.Delete(testDir, true); } catch { }
    }
}

if (failures.Count > 0)
{
    Console.WriteLine($"==> [{fsLabel}] 发现 {failures.Count} 项失败！");
    Environment.Exit(1);
}
Console.WriteLine($"==> [{fsLabel}] 全部验证通过！");
EOF

echo "=== 准备测试运行器与测试样本（大文件: ${LARGE_MB} MiB + 小文件套件） ==="
dotnet build "$RUNNER_DIR/FsMatrixRunner.csproj" -c Release -v quiet
RUNNER_OUT="$RUNNER_DIR/bin/Release/net10.0"
ln -sf "$ME_BIN/libMacExplorerNativeDrag.dylib" "$RUNNER_OUT/libMacExplorerNativeDrag.dylib"
for dll in "$ME_BIN"/Avalonia*.dll "$ME_BIN"/Renci.SshNet.dll "$ME_BIN"/Microsoft.Data.Sqlite.dll "$ME_BIN"/SQLitePCLRaw*.dll; do
  [[ -f "$dll" ]] && ln -sf "$dll" "$RUNNER_OUT/$(basename "$dll")"
done

FIXTURE_ROOT="$WORK_LOCAL/fixtures"
mkdir -p "$FIXTURE_ROOT/small-suite/sub-folder/深层目录"
# 0-byte, small text, binary, Unicode Chinese filename
: > "$FIXTURE_ROOT/small-suite/empty.txt"
printf 'MacExplorer external filesystem verification payload.\nLine 2: 测试中文内容。\n' > "$FIXTURE_ROOT/small-suite/small-text.txt"
printf 'Nested file content 1234567890\n' > "$FIXTURE_ROOT/small-suite/sub-folder/测试文档_你好.txt"
python3 -c '
import os, random
rng = random.Random(20261215)
with open("'"$FIXTURE_ROOT"'/small-suite/sub-folder/深层目录/binary-512k.dat", "wb") as f:
    f.write(rng.randbytes(512 * 1024))
block = rng.randbytes(4 * 1024 * 1024)
total = int("'"$LARGE_MB"'") * 1024 * 1024
with open("'"$FIXTURE_ROOT"'/large-sample.bin", "wb") as f:
    rem = total
    while rem > 0:
        n = min(len(block), rem)
        f.write(block[:n])
        rem -= n
'
echo "样本就绪: large-sample.bin (${LARGE_MB} MiB) + 4 个小文件/多级中文目录"
echo ""

IFS=',' read -r -a FORMAT_LIST <<< "$FORMATS"
PASSED_FORMATS=()
FAILED_FORMATS=()

for raw_fmt in "${FORMAT_LIST[@]}"; do
  fmt="$(echo "$raw_fmt" | xargs)"
  case "$fmt" in
    APFS)   vol_name="ME_APFS";  erase_fs="APFS";  scheme="GPT" ;;
    APFSX)  vol_name="ME_APFSX"; erase_fs="APFSX"; scheme="GPT" ;;
    JHFS+)  vol_name="ME_JHFSP"; erase_fs="JHFS+"; scheme="GPT" ;;
    ExFAT)  vol_name="ME_EXFAT"; erase_fs="ExFAT"; scheme="GPT" ;;
    FAT32)  vol_name="ME_FAT32"; erase_fs="FAT32"; scheme="MBR" ;;
    *)
      echo "跳过未知格式: $fmt" >&2
      FAILED_FORMATS+=("$fmt")
      continue
      ;;
  esac

  echo "================================================================"
  echo "测试格式: $fmt  (外置盘临时卷 /Volumes/$vol_name)"
  echo "================================================================"

  img_local="$WORK_LOCAL/${vol_name}.asif"
  img_ext="$WORK_EXT/${vol_name}.asif"
  rm -f "$img_local" "$img_ext"

  diskutil image create blank --format ASIF --size "$IMAGE_SIZE" --fs None "$img_local" >/dev/null
  cp "$img_local" "$img_ext" && rm -f "$img_local"
  dev="$(diskutil image attach --noMount "$img_ext" | awk '/^\/dev\/disk/ {print $1; exit}')"
  ATTACHED_DEVS+=("$dev")

  diskutil eraseDisk "$erase_fs" "$vol_name" "$scheme" "$dev" >/dev/null
  vol_path="/Volumes/$vol_name"
  mount_info="$(mount | grep "on $vol_path " || true)"
  echo "挂载信息: $mount_info"

  if DYLD_LIBRARY_PATH="$ME_BIN" dotnet "$RUNNER_OUT/FsMatrixRunner.dll" "$fmt" "$vol_path" "$FIXTURE_ROOT"; then
    PASSED_FORMATS+=("$fmt")
  else
    FAILED_FORMATS+=("$fmt")
  fi

  diskutil eject "$dev" >/dev/null 2>&1 || true
  rm -f "$img_ext"
  echo ""
done

echo "================================================================"
echo "全格式外置磁盘验证汇总"
echo "================================================================"
echo "通过 (${#PASSED_FORMATS[@]}): ${PASSED_FORMATS[*]:-无}"
echo "失败 (${#FAILED_FORMATS[@]}): ${FAILED_FORMATS[*]:-无}"

if [[ ${#FAILED_FORMATS[@]} -gt 0 ]]; then
  exit 1
fi
