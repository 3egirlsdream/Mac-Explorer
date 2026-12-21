# WebAssembly Micro Runtime (WAMR) 2.4.6

Upstream repository: https://github.com/bytecodealliance/wasm-micro-runtime
Tag: `WAMR-2.4.6` (`0fa421193212b3fb45c7f59ec53662cc2851fcc7`)

The macOS `arm64` / `x86_64` static libraries (`libiwasm.a`) and Windows `x64` / `arm64`
static libraries (`libiwasm.lib`) are compiled from unmodified upstream source
using CMake Release builds (macOS 14.0 deployment target on macOS; static CRT
`/MT` via `CMAKE_POLICY_DEFAULT_CMP0091=NEW` + `CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded`
on Windows, built from `product-mini/platforms/windows` with
`-DWAMR_BUILD_TARGET=AARCH64 -A ARM64 -DWAMR_BUILD_INVOKE_NATIVE_GENERAL=1`
for `win-arm64`, then removing `vmlib.dir\Release\invokeNative_general.obj`
with `lib.exe /REMOVE` because `invokeNative_general.c` truncates 64-bit
`exec_env` pointers on ARM64 Windows; `Platforms/Windows/PluginWorker/invokeNative_arm64.asm`
provides the AAPCS64 `invokeNative` trampoline linked by `build-plugin-worker.ps1`):

- `WAMR_BUILD_INTERP=1`, `WAMR_BUILD_FAST_INTERP=1`
- `WAMR_BUILD_AOT=0`, `WAMR_BUILD_JIT=0`, `WAMR_BUILD_FAST_JIT=0`
- `WAMR_BUILD_LIBC_WASI=1`, `WAMR_BUILD_LIBC_BUILTIN=0`
- `WAMR_BUILD_REF_TYPES=1`, `WAMR_BUILD_BULK_MEMORY=1`, `WAMR_BUILD_SIMD=0`
- `WAMR_DISABLE_HW_BOUND_CHECK=1`, `WAMR_BUILD_MULTI_MODULE=0`

See `LICENSE` for the Apache-2.0 WITH LLVM-exception terms.
