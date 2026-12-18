# WebAssembly Micro Runtime (WAMR) 2.4.6

Upstream repository: https://github.com/bytecodealliance/wasm-micro-runtime
Tag: `WAMR-2.4.6` (`0fa421193212b3fb45c7f59ec53662cc2851fcc7`)

The macOS `arm64` / `x86_64` static libraries (`libiwasm.a`) and Windows `x64`
static library (`libiwasm.lib`) are compiled from unmodified upstream source
using CMake Release builds (macOS 14.0 deployment target on macOS; static CRT
`/MT` via `CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded` on Windows):

- `WAMR_BUILD_INTERP=1`, `WAMR_BUILD_FAST_INTERP=1`
- `WAMR_BUILD_AOT=0`, `WAMR_BUILD_JIT=0`, `WAMR_BUILD_FAST_JIT=0`
- `WAMR_BUILD_LIBC_WASI=1`, `WAMR_BUILD_LIBC_BUILTIN=0`
- `WAMR_BUILD_REF_TYPES=1`, `WAMR_BUILD_BULK_MEMORY=1`, `WAMR_BUILD_SIMD=0`
- `WAMR_DISABLE_HW_BOUND_CHECK=1`, `WAMR_BUILD_MULTI_MODULE=0`

See `LICENSE` for the Apache-2.0 WITH LLVM-exception terms.
