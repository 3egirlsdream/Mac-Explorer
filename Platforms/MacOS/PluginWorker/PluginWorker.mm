#import <Foundation/Foundation.h>
#include <algorithm>
#include <atomic>
#include <cerrno>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <fcntl.h>
#include <libkern/OSCacheControl.h>
#include <mutex>
#include <string>
#include <sys/mman.h>
#include <thread>
#include <unistd.h>
#include <unordered_map>
#include <vector>

#include "wasm_export.h"

// Override WAMR's POSIX memmap PAL (posix_memmap.c.o) before linking libiwasm.a.
// Upstream WAMR 2.4.6 unconditionally sets MAP_JIT on macOS arm64 os_mmap(), which fails with
// EINVAL under Hardened Runtime / App Sandbox when com.apple.security.cs.allow-jit is absent.
// PluginWorker embeds WAMR in interpreter-only mode (no JIT/AOT), so linear memory never needs MAP_JIT.
extern "C" {

static constexpr int kWamrMmapProtRead  = 1;
static constexpr int kWamrMmapProtWrite = 2;
static constexpr int kWamrMmapProtExec  = 4;
static constexpr int kWamrMmapMapFixed  = 2;

void *os_mmap(void *hint, size_t size, int prot, int flags, int file) {
    const size_t page_size = (size_t)getpagesize();
    const size_t request_size = (size + page_size - 1) & ~(page_size - 1);
    if (request_size < size) {
        fprintf(stderr, "os_mmap failed: request size overflow due to paging\n");
        return nullptr;
    }

    constexpr size_t kMaxMmapSize = (size_t)16 * (size_t)UINT32_MAX;
    if (request_size > kMaxMmapSize) {
        fprintf(stderr, "os_mmap failed: requested size exceeds 64G limit\n");
        return nullptr;
    }

    int map_prot = PROT_NONE;
    if (prot & kWamrMmapProtRead) map_prot |= PROT_READ;
    if (prot & kWamrMmapProtWrite) map_prot |= PROT_WRITE;
    if (prot & kWamrMmapProtExec) map_prot |= PROT_EXEC;

    int map_flags = MAP_ANONYMOUS | MAP_PRIVATE;
    if (flags & kWamrMmapMapFixed) {
        map_flags |= MAP_FIXED;
    }

    int retries = 0;
    while (true) {
        void *addr = mmap(hint, request_size, map_prot, map_flags, file, 0);
        if (addr != MAP_FAILED) {
            return addr;
        }
        const int err = errno;
        if (err == EINTR) {
            continue;
        }
        if ((err == EAGAIN || err == ENOMEM) && retries < 4) {
            retries++;
            continue;
        }
        fprintf(stderr, "os_mmap failed with errno: %d, hint: %p, size: %zu, prot: %d, flags: %d\n",
                err, hint, request_size, map_prot, map_flags);
        return nullptr;
    }
}

void os_munmap(void *addr, size_t size) {
    if (!addr) return;
    const size_t page_size = (size_t)getpagesize();
    const size_t request_size = (size + page_size - 1) & ~(page_size - 1);
    if (munmap(addr, request_size) != 0) {
        fprintf(stderr, "os_munmap error addr:%p, size:0x%zx, errno:%d\n", addr, request_size, errno);
    }
}

int os_mprotect(void *addr, size_t size, int prot) {
    if (!addr) return 0;
    const size_t page_size = (size_t)getpagesize();
    const size_t request_size = (size + page_size - 1) & ~(page_size - 1);
    int map_prot = PROT_NONE;
    if (prot & kWamrMmapProtRead) map_prot |= PROT_READ;
    if (prot & kWamrMmapProtWrite) map_prot |= PROT_WRITE;
    if (prot & kWamrMmapProtExec) map_prot |= PROT_EXEC;
    return mprotect(addr, request_size, map_prot);
}

void os_dcache_flush(void) {}

void os_icache_flush(void *start, size_t len) {
    sys_icache_invalidate(start, len);
}

} // extern "C"

namespace {

static constexpr size_t kMaxProtocolLineBytes = 8 * 1024 * 1024;
static constexpr size_t kMaxProgressBytes = 64 * 1024;
static constexpr size_t kMaxLogBytes = 2048;

// Retain resolved security-scoped URLs for the lifetime of the helper process.
static NSArray<NSURL *> *gRetainedBookmarks = nil;

static void AcquireFileBookmarks() {
    @autoreleasepool {
        const char *env = getenv("MACEXPLORER_FILE_BOOKMARKS");
        if (!env || !*env) return;
        NSData *data = [NSData dataWithBytes:env length:strlen(env)];
        id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
        if (![parsed isKindOfClass:[NSArray class]]) return;
        NSMutableArray<NSURL *> *urls = [NSMutableArray array];
        for (id item in (NSArray *)parsed) {
            if (![item isKindOfClass:[NSString class]]) continue;
            NSData *bm = [[NSData alloc] initWithBase64EncodedString:(NSString *)item options:0];
            if (!bm) continue;
            BOOL stale = NO;
            NSURL *url = [NSURL URLByResolvingBookmarkData:bm
                                                   options:NSURLBookmarkResolutionWithoutUI
                                             relativeToURL:nil
                                       bookmarkDataIsStale:&stale
                                                     error:nil];
            if (url) [urls addObject:url];
        }
        gRetainedBookmarks = urls;
    }
}

struct PendingHostCall {
    std::mutex mu;
    std::condition_variable cv;
    bool done = false;
    std::string response_json;
};

struct WorkerState {
    std::mutex stdout_mu;

    std::mutex queue_mu;
    std::condition_variable queue_cv;
    std::deque<std::string> request_queue;
    bool stdin_closed = false;

    std::mutex pending_mu;
    std::unordered_map<int64_t, std::shared_ptr<PendingHostCall>> pending_calls;
    std::atomic<int64_t> next_worker_req_id{1};

    std::mutex inst_mu;
    wasm_module_t module = nullptr;
    wasm_module_inst_t module_inst = nullptr;
    wasm_exec_env_t exec_env = nullptr;
    std::vector<uint8_t> wasm_bytes;
    std::vector<std::string> map_dir_storage;
    std::string last_host_response;
    std::atomic<bool> cancelled{false};
    int devnull_fd = -1;
};

static WorkerState gState;

static bool WriteJsonLine(NSDictionary *dict) {
    @autoreleasepool {
        NSError *err = nil;
        NSData *data = [NSJSONSerialization dataWithJSONObject:dict options:0 error:&err];
        if (!data || err || data.length > kMaxProtocolLineBytes) return false;
        std::lock_guard<std::mutex> lock(gState.stdout_mu);
        fwrite(data.bytes, 1, data.length, stdout);
        fputc('\n', stdout);
        fflush(stdout);
        return true;
    }
}

static void SendRpcResult(id reqId, id result) {
    if (WriteJsonLine(@{
        @"jsonrpc": @"2.0",
        @"id": reqId ?: [NSNull null],
        @"result": result ?: [NSNull null]
    })) return;
    WriteJsonLine(@{
        @"jsonrpc": @"2.0",
        @"id": reqId ?: [NSNull null],
        @"error": @{
            @"code": @(-32016),
            @"message": @"Plugin response exceeds the 8 MiB protocol limit"
        }
    });
}

static void SendRpcError(id reqId, int code, NSString *message) {
    WriteJsonLine(@{
        @"jsonrpc": @"2.0",
        @"id": reqId ?: [NSNull null],
        @"error": @{
            @"code": @(code),
            @"message": message ?: @"Unknown worker error"
        }
    });
}

static void SendNotification(NSString *method, id params) {
    WriteJsonLine(@{
        @"jsonrpc": @"2.0",
        @"method": method,
        @"params": params ?: @{}
    });
}

static NSString *BoundedUTF8String(const char *ptr, size_t length, size_t maxBytes) {
    size_t copy = std::min(length, maxBytes);
    if (length > maxBytes) {
        while (copy > 0 && (((unsigned char)ptr[copy] & 0xC0) == 0x80)) copy--;
    }
    NSString *text = [[NSString alloc] initWithBytes:ptr
                                               length:copy
                                             encoding:NSUTF8StringEncoding] ?: @"";
    return length > maxBytes ? [text stringByAppendingString:@"…"] : text;
}

// Host import: macexplorer.host_call(op_ptr, op_len, req_ptr, req_len) -> i32
static int32_t NativeHostCall(wasm_exec_env_t exec_env,
                              int32_t op_ptr, int32_t op_len,
                              int32_t req_ptr, int32_t req_len) {
    @autoreleasepool {
        wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
        if (!inst || op_len < 0 || req_len < 0) return -1;
        if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)op_ptr, (uint64_t)(uint32_t)op_len) ||
            !wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)req_ptr, (uint64_t)(uint32_t)req_len)) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Invalid guest memory pointer in host_call\"}";
            return -(int32_t)gState.last_host_response.size();
        }
        if (op_len > 1024 || (size_t)req_len > kMaxProtocolLineBytes) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Host call exceeds the 8 MiB protocol limit\"}";
            return -(int32_t)gState.last_host_response.size();
        }

        const char *op_native = (const char *)wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)op_ptr);
        const char *req_native = (const char *)wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)req_ptr);
        NSString *opStr = [[NSString alloc] initWithBytes:op_native length:(NSUInteger)op_len encoding:NSUTF8StringEncoding];
        if (!opStr) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Invalid UTF-8 op name\"}";
            return -(int32_t)gState.last_host_response.size();
        }

        id payloadObj = @{};
        if (req_len > 0) {
            NSData *reqData = [NSData dataWithBytes:req_native length:(NSUInteger)req_len];
            NSError *parseErr = nil;
            id parsed = [NSJSONSerialization JSONObjectWithData:reqData options:NSJSONReadingFragmentsAllowed error:&parseErr];
            if (parseErr || !parsed) {
                gState.last_host_response = "{\"ok\":false,\"error\":\"Invalid JSON payload in host_call\"}";
                return -(int32_t)gState.last_host_response.size();
            }
            payloadObj = parsed;
        }

        if (gState.cancelled.load()) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Plugin execution cancelled\"}";
            return -(int32_t)gState.last_host_response.size();
        }

        int64_t callId = gState.next_worker_req_id.fetch_add(1);
        auto pending = std::make_shared<PendingHostCall>();
        {
            std::lock_guard<std::mutex> lock(gState.pending_mu);
            gState.pending_calls[callId] = pending;
        }

        if (!WriteJsonLine(@{
            @"jsonrpc": @"2.0",
            @"id": @(callId),
            @"method": @"host.call",
            @"params": @{
                @"op": opStr,
                @"payload": payloadObj
            }
        })) {
            {
                std::lock_guard<std::mutex> lock(gState.pending_mu);
                gState.pending_calls.erase(callId);
            }
            gState.last_host_response = "{\"ok\":false,\"error\":\"Host call exceeds the 8 MiB protocol limit\"}";
            return -(int32_t)gState.last_host_response.size();
        }

        std::unique_lock<std::mutex> lk(pending->mu);
        pending->cv.wait(lk, [&]() { return pending->done || gState.cancelled.load() || gState.stdin_closed; });

        {
            std::lock_guard<std::mutex> lock(gState.pending_mu);
            gState.pending_calls.erase(callId);
        }

        if (!pending->done) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Host call cancelled or connection closed\"}";
            return -(int32_t)gState.last_host_response.size();
        }

        gState.last_host_response = pending->response_json;
        return (int32_t)gState.last_host_response.size();
    }
}

// Host import: macexplorer.host_read_response(dst_ptr, dst_len) -> i32
static int32_t NativeHostReadResponse(wasm_exec_env_t exec_env, int32_t dst_ptr, int32_t dst_len) {
    wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
    if (!inst || dst_len <= 0) return 0;
    size_t to_copy = std::min((size_t)dst_len, gState.last_host_response.size());
    if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)dst_ptr, (uint64_t)to_copy)) {
        return -1;
    }
    void *dst_native = wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)dst_ptr);
    if (to_copy > 0) {
        memcpy(dst_native, gState.last_host_response.data(), to_copy);
    }
    return (int32_t)to_copy;
}

// Host import: macexplorer.host_progress(json_ptr, json_len)
static void NativeHostProgress(wasm_exec_env_t exec_env, int32_t json_ptr, int32_t json_len) {
    @autoreleasepool {
        wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
        if (!inst || json_len <= 0 || (size_t)json_len > kMaxProgressBytes) return;
        if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)json_ptr, (uint64_t)(uint32_t)json_len)) return;
        const void *ptr = wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)json_ptr);
        NSData *data = [NSData dataWithBytes:ptr length:(NSUInteger)json_len];
        id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
        if ([parsed isKindOfClass:[NSDictionary class]]) {
            SendNotification(@"plugin.progress", parsed);
        }
    }
}

// Host import: macexplorer.host_log(level, msg_ptr, msg_len)
static void NativeHostLog(wasm_exec_env_t exec_env, int32_t level, int32_t msg_ptr, int32_t msg_len) {
    @autoreleasepool {
        wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
        if (!inst || msg_len < 0) return;
        if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)msg_ptr, (uint64_t)(uint32_t)msg_len)) return;
        const char *ptr = (const char *)wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)msg_ptr);
        NSString *msg = BoundedUTF8String(ptr, (size_t)msg_len, kMaxLogBytes);
        SendNotification(@"plugin.log", @{ @"level": @(level), @"message": msg });
    }
}

static NativeSymbol gHostSymbols[] = {
    { "host_call", (void *)NativeHostCall, "(iiii)i", nullptr },
    { "host_read_response", (void *)NativeHostReadResponse, "(ii)i", nullptr },
    { "host_progress", (void *)NativeHostProgress, "(ii)", nullptr },
    { "host_log", (void *)NativeHostLog, "(iii)", nullptr }
};

static void UnloadModuleLocked() {
    if (gState.exec_env) {
        wasm_runtime_destroy_exec_env(gState.exec_env);
        gState.exec_env = nullptr;
    }
    if (gState.module_inst) {
        wasm_runtime_deinstantiate(gState.module_inst);
        gState.module_inst = nullptr;
    }
    if (gState.module) {
        wasm_runtime_unload(gState.module);
        gState.module = nullptr;
    }
    gState.wasm_bytes.clear();
    gState.map_dir_storage.clear();
}

static void HandleInit(id reqId, NSDictionary *params) {
    @autoreleasepool {
        NSString *wasmPath = params[@"wasmPath"];
        NSString *workDir = params[@"workDirectory"];
        NSString *dataDir = params[@"dataDirectory"];
        NSArray *mounts = params[@"inputMounts"];
        NSNumber *maxMemNum = params[@"maxMemoryMb"];
        int maxMemMb = maxMemNum ? maxMemNum.intValue : 256;
        if (maxMemMb < 16) maxMemMb = 16;
        if (maxMemMb > 512) maxMemMb = 512;

        if (![wasmPath isKindOfClass:[NSString class]] || wasmPath.length == 0) {
            SendRpcError(reqId, -32602, @"Missing wasmPath");
            return;
        }

        NSError *readErr = nil;
        NSData *fileData = [NSData dataWithContentsOfFile:wasmPath options:0 error:&readErr];
        if (!fileData || readErr || fileData.length < 8) {
            SendRpcError(reqId, -32001, readErr.localizedDescription ?: @"Failed to read wasm binary");
            return;
        }

        std::lock_guard<std::mutex> lock(gState.inst_mu);
        UnloadModuleLocked();
        gState.cancelled.store(false);

        gState.wasm_bytes.assign((const uint8_t *)fileData.bytes, (const uint8_t *)fileData.bytes + fileData.length);

        char error_buf[512] = {0};
        gState.module = wasm_runtime_load(gState.wasm_bytes.data(), (uint32_t)gState.wasm_bytes.size(), error_buf, sizeof(error_buf));
        if (!gState.module) {
            SendRpcError(reqId, -32002, [NSString stringWithFormat:@"WAMR load failed: %s", error_buf]);
            return;
        }

        if ([workDir isKindOfClass:[NSString class]] && workDir.length > 0) {
            gState.map_dir_storage.push_back(std::string("/work::") + workDir.UTF8String);
        }
        if ([dataDir isKindOfClass:[NSString class]] && dataDir.length > 0) {
            gState.map_dir_storage.push_back(std::string("/data::") + dataDir.UTF8String);
        }
        if ([mounts isKindOfClass:[NSArray class]]) {
            for (id item in mounts) {
                if (![item isKindOfClass:[NSDictionary class]]) continue;
                NSString *vpath = item[@"virtualPath"];
                NSString *hpath = item[@"hostPath"];
                if ([vpath isKindOfClass:[NSString class]] && [hpath isKindOfClass:[NSString class]] &&
                    vpath.length > 0 && hpath.length > 0) {
                    gState.map_dir_storage.push_back(std::string(vpath.UTF8String) + "::" + hpath.UTF8String);
                }
            }
        }

        std::vector<const char *> map_dirs;
        map_dirs.reserve(gState.map_dir_storage.size());
        for (const auto &s : gState.map_dir_storage) map_dirs.push_back(s.c_str());

        const char *env_list[] = { "RUST_BACKTRACE=0" };
        char *argv_list[] = { (char *)"plugin.wasm" };
        wasm_runtime_set_wasi_args_ex(
            gState.module,
            nullptr, 0,
            map_dirs.empty() ? nullptr : map_dirs.data(), (uint32_t)map_dirs.size(),
            env_list, 1,
            argv_list, 1,
            gState.devnull_fd, gState.devnull_fd, STDERR_FILENO);

        struct InstantiationArgs2 *inst_args = nullptr;
        if (!wasm_runtime_instantiation_args_create(&inst_args)) {
            UnloadModuleLocked();
            SendRpcError(reqId, -32003, @"Failed to allocate WAMR instantiation args");
            return;
        }
        wasm_runtime_instantiation_args_set_default_stack_size(inst_args, 2 * 1024 * 1024);
        wasm_runtime_instantiation_args_set_host_managed_heap_size(inst_args, 0);
        wasm_runtime_instantiation_args_set_max_memory_pages(inst_args, (uint32_t)maxMemMb * 16u);

        gState.module_inst = wasm_runtime_instantiate_ex2(gState.module, inst_args, error_buf, sizeof(error_buf));
        wasm_runtime_instantiation_args_destroy(inst_args);
        if (!gState.module_inst) {
            UnloadModuleLocked();
            SendRpcError(reqId, -32004, [NSString stringWithFormat:@"WAMR instantiate failed: %s", error_buf]);
            return;
        }

        gState.exec_env = wasm_runtime_create_exec_env(gState.module_inst, 2 * 1024 * 1024);
        if (!gState.exec_env) {
            UnloadModuleLocked();
            SendRpcError(reqId, -32005, @"Failed to create WAMR execution environment");
            return;
        }

        // Call WASI reactor _initialize if exported.
        wasm_function_inst_t initFn = wasm_runtime_lookup_function(gState.module_inst, "_initialize");
        if (initFn) {
            if (!wasm_runtime_call_wasm(gState.exec_env, initFn, 0, nullptr)) {
                const char *exc = wasm_runtime_get_exception(gState.module_inst);
                NSString *msg = [NSString stringWithFormat:@"Plugin _initialize failed: %s", exc ? exc : "unknown"];
                UnloadModuleLocked();
                SendRpcError(reqId, -32006, msg);
                return;
            }
        }

        SendRpcResult(reqId, @{ @"apiVersion": @3, @"processId": @(getpid()) });
    }
}

static bool CallGuestAlloc(wasm_module_inst_t inst, wasm_exec_env_t env, uint32_t size, uint32_t *outPtr) {
    wasm_function_inst_t allocFn = wasm_runtime_lookup_function(inst, "mep_alloc");
    if (!allocFn) return false;
    uint32_t argv[1] = { size };
    if (!wasm_runtime_call_wasm(env, allocFn, 1, argv)) return false;
    *outPtr = argv[0];
    return *outPtr != 0;
}

static void CallGuestFree(wasm_module_inst_t inst, wasm_exec_env_t env, uint32_t ptr, uint32_t size) {
    if (ptr == 0 || size == 0) return;
    wasm_function_inst_t freeFn = wasm_runtime_lookup_function(inst, "mep_free");
    if (!freeFn) return;
    uint32_t argv[2] = { ptr, size };
    wasm_runtime_call_wasm(env, freeFn, 2, argv);
}

static void HandleInvoke(id reqId, NSDictionary *params) {
    @autoreleasepool {
        wasm_module_inst_t inst = nullptr;
        wasm_exec_env_t env = nullptr;
        {
            std::lock_guard<std::mutex> lock(gState.inst_mu);
            inst = gState.module_inst;
            env = gState.exec_env;
        }
        if (!inst || !env) {
            SendRpcError(reqId, -32010, @"Wasm module is not initialized");
            return;
        }

        NSString *action = params[@"action"];
        id payload = params[@"payload"] ?: @{};
        if (![action isKindOfClass:[NSString class]] || action.length == 0) {
            SendRpcError(reqId, -32602, @"Missing invoke action");
            return;
        }

        NSError *serErr = nil;
        NSData *payloadData = [NSJSONSerialization dataWithJSONObject:payload options:0 error:&serErr];
        if (!payloadData || serErr) {
            SendRpcError(reqId, -32602, @"Failed to serialize invoke payload");
            return;
        }
        NSData *actionData = [action dataUsingEncoding:NSUTF8StringEncoding];

        wasm_function_inst_t invokeFn = wasm_runtime_lookup_function(inst, "mep_invoke");
        if (!invokeFn) {
            SendRpcError(reqId, -32011, @"Plugin does not export mep_invoke");
            return;
        }

        uint32_t actionPtr = 0, reqPtr = 0;
        const uint32_t actionLen = (uint32_t)actionData.length;
        const uint32_t reqLen = (uint32_t)std::max<NSUInteger>(1, payloadData.length);
        if (!CallGuestAlloc(inst, env, actionLen, &actionPtr)) {
            const char *exc = wasm_runtime_get_exception(inst);
            std::string errorMessage = exc ? exc : "OOM";
            wasm_runtime_clear_exception(inst);
            SendRpcError(reqId, -32012, [NSString stringWithFormat:@"Guest allocation failed: %s", errorMessage.c_str()]);
            return;
        }
        if (!CallGuestAlloc(inst, env, reqLen, &reqPtr)) {
            const char *exc = wasm_runtime_get_exception(inst);
            std::string errorMessage = exc ? exc : "OOM";
            wasm_runtime_clear_exception(inst);
            CallGuestFree(inst, env, actionPtr, actionLen);
            wasm_runtime_clear_exception(inst);
            SendRpcError(reqId, -32012, [NSString stringWithFormat:@"Guest allocation failed: %s", errorMessage.c_str()]);
            return;
        }

        if (!wasm_runtime_validate_app_addr(inst, actionPtr, (uint64_t)actionLen) ||
            !wasm_runtime_validate_app_addr(inst, reqPtr, (uint64_t)reqLen)) {
            CallGuestFree(inst, env, actionPtr, actionLen);
            CallGuestFree(inst, env, reqPtr, reqLen);
            wasm_runtime_clear_exception(inst);
            SendRpcError(reqId, -32012, @"Guest returned invalid memory address");
            return;
        }

        memcpy(wasm_runtime_addr_app_to_native(inst, actionPtr), actionData.bytes, actionData.length);
        if (payloadData.length > 0) {
            memcpy(wasm_runtime_addr_app_to_native(inst, reqPtr), payloadData.bytes, payloadData.length);
        }

        uint32_t argv[4] = {
            actionPtr,
            actionLen,
            reqPtr,
            (uint32_t)payloadData.length
        };

        bool ok = wasm_runtime_call_wasm(env, invokeFn, 4, argv);
        if (!ok) {
            const char *exc = wasm_runtime_get_exception(inst);
            std::string errorMessage = exc ? exc : "unknown";
            wasm_runtime_clear_exception(inst);
            CallGuestFree(inst, env, actionPtr, actionLen);
            CallGuestFree(inst, env, reqPtr, reqLen);
            wasm_runtime_clear_exception(inst);
            int code = gState.cancelled.load() ? -32099 : -32013;
            NSString *msg = gState.cancelled.load()
                ? @"Plugin execution cancelled"
                : [NSString stringWithFormat:@"Wasm trap: %s", errorMessage.c_str()];
            SendRpcError(reqId, code, msg);
            return;
        }
        CallGuestFree(inst, env, actionPtr, actionLen);
        CallGuestFree(inst, env, reqPtr, reqLen);

        uint64_t packed = ((uint64_t)argv[1] << 32) | (uint64_t)argv[0];
        uint32_t respPtr = (uint32_t)(packed >> 32);
        uint32_t respLen = (uint32_t)(packed & 0xFFFFFFFFu);

        if (respPtr == 0 || respLen == 0 ||
            !wasm_runtime_validate_app_addr(inst, respPtr, respLen)) {
            SendRpcError(reqId, -32014, @"Plugin returned invalid response buffer");
            return;
        }
        if (respLen > kMaxProtocolLineBytes) {
            CallGuestFree(inst, env, respPtr, respLen);
            SendRpcError(reqId, -32016, @"Plugin response exceeds the 8 MiB protocol limit");
            return;
        }

        const void *respNative = wasm_runtime_addr_app_to_native(inst, respPtr);
        NSData *respData = [NSData dataWithBytes:respNative length:respLen];
        CallGuestFree(inst, env, respPtr, respLen);

        NSError *parseErr = nil;
        id envelope = [NSJSONSerialization JSONObjectWithData:respData options:0 error:&parseErr];
        if (parseErr || ![envelope isKindOfClass:[NSDictionary class]]) {
            SendRpcError(reqId, -32015, @"Plugin returned invalid JSON response");
            return;
        }

        NSNumber *okFlag = envelope[@"ok"];
        if (okFlag && okFlag.boolValue) {
            SendRpcResult(reqId, envelope[@"result"] ?: [NSNull null]);
        } else {
            NSString *errMsg = [envelope[@"error"] isKindOfClass:[NSString class]] ? envelope[@"error"] : @"Plugin returned an error";
            SendRpcError(reqId, -32020, errMsg);
        }
    }
}

static void CancelExecution() {
    gState.cancelled.store(true);
    {
        std::lock_guard<std::mutex> lock(gState.inst_mu);
        if (gState.module_inst) {
            wasm_runtime_terminate(gState.module_inst);
        }
    }
    std::lock_guard<std::mutex> plock(gState.pending_mu);
    for (auto &kv : gState.pending_calls) {
        std::lock_guard<std::mutex> lk(kv.second->mu);
        kv.second->cv.notify_all();
    }
}

static void StdinReaderLoop() {
    std::string line;
    char buf[4096];
    while (fgets(buf, sizeof(buf), stdin) != nullptr) {
        line.append(buf);
        if (line.size() > kMaxProtocolLineBytes) {
            fprintf(stderr, "Plugin worker input line exceeds %zu bytes\n", kMaxProtocolLineBytes);
            line.clear();
            break;
        }
        if (!line.empty() && line.back() == '\n') {
            while (!line.empty() && (line.back() == '\n' || line.back() == '\r')) line.pop_back();
            if (!line.empty()) {
                @autoreleasepool {
                    NSData *data = [NSData dataWithBytes:line.data() length:line.size()];
                    id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
                    if ([parsed isKindOfClass:[NSDictionary class]]) {
                        NSDictionary *msg = (NSDictionary *)parsed;
                        NSString *method = [msg[@"method"] isKindOfClass:[NSString class]] ? msg[@"method"] : nil;
                        if (method == nil && msg[@"id"] != nil) {
                            // Response to a pending host.call from worker -> host
                            int64_t respId = [msg[@"id"] longLongValue];
                            std::shared_ptr<PendingHostCall> pending;
                            {
                                std::lock_guard<std::mutex> lock(gState.pending_mu);
                                auto it = gState.pending_calls.find(respId);
                                if (it != gState.pending_calls.end()) pending = it->second;
                            }
                            if (pending) {
                                NSDictionary *envelope = nil;
                                if (msg[@"error"] && ![msg[@"error"] isKindOfClass:[NSNull class]]) {
                                    NSString *errText = [msg[@"error"] isKindOfClass:[NSDictionary class]]
                                        ? (msg[@"error"][@"message"] ?: @"Host call failed")
                                        : @"Host call failed";
                                    envelope = @{ @"ok": @NO, @"error": errText };
                                } else {
                                    id res = msg[@"result"];
                                    if ([res isKindOfClass:[NSDictionary class]] && res[@"ok"] != nil) {
                                        envelope = (NSDictionary *)res;
                                    } else {
                                        envelope = @{ @"ok": @YES, @"result": res ?: [NSNull null] };
                                    }
                                }
                                NSData *envData = [NSJSONSerialization dataWithJSONObject:envelope options:0 error:nil];
                                std::lock_guard<std::mutex> lk(pending->mu);
                                if (envData) {
                                    pending->response_json.assign((const char *)envData.bytes, envData.length);
                                }
                                pending->done = true;
                                pending->cv.notify_all();
                            }
                        } else if ([method isEqualToString:@"cancel"]) {
                            CancelExecution();
                        } else {
                            std::lock_guard<std::mutex> lock(gState.queue_mu);
                            gState.request_queue.push_back(line);
                            gState.queue_cv.notify_one();
                        }
                    }
                }
            }
            line.clear();
        }
    }

    {
        std::lock_guard<std::mutex> lock(gState.queue_mu);
        gState.stdin_closed = true;
        gState.queue_cv.notify_all();
    }
    CancelExecution();
}

} // namespace

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        AcquireFileBookmarks();
        gState.devnull_fd = open("/dev/null", O_RDWR);

        RuntimeInitArgs init_args;
        memset(&init_args, 0, sizeof(init_args));
        init_args.mem_alloc_type = Alloc_With_System_Allocator;
        init_args.n_native_symbols = sizeof(gHostSymbols) / sizeof(gHostSymbols[0]);
        init_args.native_module_name = "macexplorer";
        init_args.native_symbols = gHostSymbols;

        if (!wasm_runtime_full_init(&init_args)) {
            fprintf(stderr, "Failed to initialize WAMR runtime\n");
            return 1;
        }

        std::thread reader(StdinReaderLoop);

        while (true) {
            std::string raw;
            {
                std::unique_lock<std::mutex> lock(gState.queue_mu);
                gState.queue_cv.wait(lock, []() { return !gState.request_queue.empty() || gState.stdin_closed; });
                if (gState.request_queue.empty()) break;
                raw = std::move(gState.request_queue.front());
                gState.request_queue.pop_front();
            }

            @autoreleasepool {
                NSData *data = [NSData dataWithBytes:raw.data() length:raw.size()];
                NSDictionary *msg = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
                if (![msg isKindOfClass:[NSDictionary class]]) continue;
                id reqId = msg[@"id"];
                NSString *method = msg[@"method"];
                NSDictionary *params = [msg[@"params"] isKindOfClass:[NSDictionary class]] ? msg[@"params"] : @{};

                if ([method isEqualToString:@"init"]) {
                    HandleInit(reqId, params);
                } else if ([method isEqualToString:@"invoke"]) {
                    HandleInvoke(reqId, params);
                } else if ([method isEqualToString:@"shutdown"]) {
                    SendRpcResult(reqId, @{ @"ok": @YES });
                    break;
                } else {
                    SendRpcError(reqId, -32601, [NSString stringWithFormat:@"Unknown method: %@", method ?: @""]);
                }
            }
        }

        {
            std::lock_guard<std::mutex> lock(gState.inst_mu);
            UnloadModuleLocked();
        }
        wasm_runtime_destroy();
        if (gState.devnull_fd >= 0) close(gState.devnull_fd);
        if (reader.joinable()) reader.detach();
        return 0;
    }
}
