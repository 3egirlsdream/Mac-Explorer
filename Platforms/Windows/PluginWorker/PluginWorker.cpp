#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <fcntl.h>
#include <io.h>

#include <algorithm>
#include <atomic>
#include <charconv>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <limits>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

#define WASM_RUNTIME_API_EXTERN
#include "wasm_export.h"

namespace {

static constexpr size_t kMaxProtocolLineBytes = 8 * 1024 * 1024;
static constexpr size_t kMaxProgressBytes = 64 * 1024;
static constexpr size_t kMaxLogBytes = 2048;
static constexpr int kMaxJsonDepth = 256;

// ---------------------------------------------------------------------------
// Minimal RFC 8259 JSON DOM (parser + serializer, UTF-8 native, zero deps)
// ---------------------------------------------------------------------------

struct JsonValue {
    enum class Type { Null, Bool, Int, Double, String, Array, Object };

    Type type = Type::Null;
    bool bool_val = false;
    int64_t int_val = 0;
    double double_val = 0.0;
    std::string str_val;
    std::vector<JsonValue> arr_val;
    std::unordered_map<std::string, JsonValue> obj_val;

    static JsonValue MakeNull() { return JsonValue{}; }

    static JsonValue MakeBool(bool v) {
        JsonValue j;
        j.type = Type::Bool;
        j.bool_val = v;
        return j;
    }

    static JsonValue MakeInt(int64_t v) {
        JsonValue j;
        j.type = Type::Int;
        j.int_val = v;
        return j;
    }

    static JsonValue MakeDouble(double v) {
        JsonValue j;
        j.type = Type::Double;
        j.double_val = v;
        return j;
    }

    static JsonValue MakeString(std::string v) {
        JsonValue j;
        j.type = Type::String;
        j.str_val = std::move(v);
        return j;
    }

    static JsonValue MakeArray() {
        JsonValue j;
        j.type = Type::Array;
        return j;
    }

    static JsonValue MakeObject() {
        JsonValue j;
        j.type = Type::Object;
        return j;
    }

    bool IsNull() const { return type == Type::Null; }
    bool IsBool() const { return type == Type::Bool; }
    bool IsNumber() const { return type == Type::Int || type == Type::Double; }
    bool IsString() const { return type == Type::String; }
    bool IsArray() const { return type == Type::Array; }
    bool IsObject() const { return type == Type::Object; }

    int64_t AsInt64(int64_t fallback = 0) const {
        if (type == Type::Int) return int_val;
        if (type == Type::Double && std::isfinite(double_val)) return (int64_t)double_val;
        return fallback;
    }

    const JsonValue *Get(const std::string &key) const {
        if (type != Type::Object) return nullptr;
        auto it = obj_val.find(key);
        return it == obj_val.end() ? nullptr : &it->second;
    }
};

class JsonParser {
public:
    explicit JsonParser(std::string_view input) : s_(input) {}

    bool Parse(JsonValue &out) {
        SkipWs();
        if (!ParseValue(out, 0)) return false;
        SkipWs();
        return pos_ == s_.size();
    }

private:
    std::string_view s_;
    size_t pos_ = 0;

    void SkipWs() {
        while (pos_ < s_.size()) {
            char c = s_[pos_];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos_++;
            else break;
        }
    }

    bool Consume(std::string_view lit) {
        if (s_.size() - pos_ < lit.size()) return false;
        if (s_.substr(pos_, lit.size()) != lit) return false;
        pos_ += lit.size();
        return true;
    }

    static bool ParseHex4(std::string_view s, size_t pos, uint32_t &out) {
        if (pos + 4 > s.size()) return false;
        uint32_t val = 0;
        for (int i = 0; i < 4; ++i) {
            char c = s[pos + i];
            val <<= 4;
            if (c >= '0' && c <= '9') val |= (uint32_t)(c - '0');
            else if (c >= 'a' && c <= 'f') val |= (uint32_t)(c - 'a' + 10);
            else if (c >= 'A' && c <= 'F') val |= (uint32_t)(c - 'A' + 10);
            else return false;
        }
        out = val;
        return true;
    }

    static void AppendUtf8(std::string &out, uint32_t cp) {
        if (cp <= 0x7F) {
            out.push_back((char)cp);
        } else if (cp <= 0x7FF) {
            out.push_back((char)(0xC0 | ((cp >> 6) & 0x1F)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        } else if (cp <= 0xFFFF) {
            out.push_back((char)(0xE0 | ((cp >> 12) & 0x0F)));
            out.push_back((char)(0x80 | ((cp >> 6) & 0x3F)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        } else if (cp <= 0x10FFFF) {
            out.push_back((char)(0xF0 | ((cp >> 18) & 0x07)));
            out.push_back((char)(0x80 | ((cp >> 12) & 0x3F)));
            out.push_back((char)(0x80 | ((cp >> 6) & 0x3F)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        }
    }

    bool ParseString(std::string &out) {
        if (pos_ >= s_.size() || s_[pos_] != '"') return false;
        pos_++;
        out.clear();
        while (pos_ < s_.size()) {
            unsigned char c = (unsigned char)s_[pos_++];
            if (c == '"') return true;
            if (c < 0x20) return false;
            if (c != '\\') {
                out.push_back((char)c);
                continue;
            }
            if (pos_ >= s_.size()) return false;
            char esc = s_[pos_++];
            switch (esc) {
                case '"': out.push_back('"'); break;
                case '\\': out.push_back('\\'); break;
                case '/': out.push_back('/'); break;
                case 'b': out.push_back('\b'); break;
                case 'f': out.push_back('\f'); break;
                case 'n': out.push_back('\n'); break;
                case 'r': out.push_back('\r'); break;
                case 't': out.push_back('\t'); break;
                case 'u': {
                    uint32_t hi = 0;
                    if (!ParseHex4(s_, pos_, hi)) return false;
                    pos_ += 4;
                    if (hi >= 0xD800 && hi <= 0xDBFF) {
                        if (pos_ + 6 <= s_.size() && s_[pos_] == '\\' && s_[pos_ + 1] == 'u') {
                            uint32_t lo = 0;
                            if (ParseHex4(s_, pos_ + 2, lo) && lo >= 0xDC00 && lo <= 0xDFFF) {
                                pos_ += 6;
                                uint32_t cp = 0x10000u + (((hi - 0xD800u) << 10) | (lo - 0xDC00u));
                                AppendUtf8(out, cp);
                                break;
                            }
                        }
                        AppendUtf8(out, 0xFFFDu);
                    } else if (hi >= 0xDC00 && hi <= 0xDFFF) {
                        AppendUtf8(out, 0xFFFDu);
                    } else {
                        AppendUtf8(out, hi);
                    }
                    break;
                }
                default: return false;
            }
        }
        return false;
    }

    bool ParseNumber(JsonValue &out) {
        const size_t start = pos_;
        if (pos_ < s_.size() && s_[pos_] == '-') pos_++;
        if (pos_ >= s_.size()) return false;
        if (s_[pos_] == '0') {
            pos_++;
        } else if (s_[pos_] >= '1' && s_[pos_] <= '9') {
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') pos_++;
        } else {
            return false;
        }
        bool is_float = false;
        if (pos_ < s_.size() && s_[pos_] == '.') {
            is_float = true;
            pos_++;
            if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') return false;
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') pos_++;
        }
        if (pos_ < s_.size() && (s_[pos_] == 'e' || s_[pos_] == 'E')) {
            is_float = true;
            pos_++;
            if (pos_ < s_.size() && (s_[pos_] == '+' || s_[pos_] == '-')) pos_++;
            if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') return false;
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') pos_++;
        }

        const char *begin = s_.data() + start;
        const char *end = s_.data() + pos_;
        if (!is_float) {
            int64_t iv = 0;
            auto res = std::from_chars(begin, end, iv);
            if (res.ec == std::errc() && res.ptr == end) {
                out = JsonValue::MakeInt(iv);
                return true;
            }
        }
        double dv = 0.0;
        auto res = std::from_chars(begin, end, dv);
        if (res.ec != std::errc() || res.ptr != end || !std::isfinite(dv)) {
            std::string tmp(begin, end);
            char *ep = nullptr;
            dv = std::strtod(tmp.c_str(), &ep);
            if (!ep || ep != tmp.c_str() + tmp.size() || !std::isfinite(dv)) return false;
        }
        out = JsonValue::MakeDouble(dv);
        return true;
    }

    bool ParseValue(JsonValue &out, int depth) {
        if (depth > kMaxJsonDepth) return false;
        SkipWs();
        if (pos_ >= s_.size()) return false;
        char c = s_[pos_];
        if (c == 'n') {
            if (!Consume("null")) return false;
            out = JsonValue::MakeNull();
            return true;
        }
        if (c == 't') {
            if (!Consume("true")) return false;
            out = JsonValue::MakeBool(true);
            return true;
        }
        if (c == 'f') {
            if (!Consume("false")) return false;
            out = JsonValue::MakeBool(false);
            return true;
        }
        if (c == '"') {
            std::string s;
            if (!ParseString(s)) return false;
            out = JsonValue::MakeString(std::move(s));
            return true;
        }
        if (c == '[') {
            pos_++;
            out = JsonValue::MakeArray();
            SkipWs();
            if (pos_ < s_.size() && s_[pos_] == ']') {
                pos_++;
                return true;
            }
            while (true) {
                JsonValue elem;
                if (!ParseValue(elem, depth + 1)) return false;
                out.arr_val.push_back(std::move(elem));
                SkipWs();
                if (pos_ >= s_.size()) return false;
                if (s_[pos_] == ']') {
                    pos_++;
                    return true;
                }
                if (s_[pos_] != ',') return false;
                pos_++;
            }
        }
        if (c == '{') {
            pos_++;
            out = JsonValue::MakeObject();
            SkipWs();
            if (pos_ < s_.size() && s_[pos_] == '}') {
                pos_++;
                return true;
            }
            while (true) {
                SkipWs();
                std::string key;
                if (!ParseString(key)) return false;
                SkipWs();
                if (pos_ >= s_.size() || s_[pos_] != ':') return false;
                pos_++;
                JsonValue val;
                if (!ParseValue(val, depth + 1)) return false;
                out.obj_val[std::move(key)] = std::move(val);
                SkipWs();
                if (pos_ >= s_.size()) return false;
                if (s_[pos_] == '}') {
                    pos_++;
                    return true;
                }
                if (s_[pos_] != ',') return false;
                pos_++;
            }
        }
        if (c == '-' || (c >= '0' && c <= '9')) {
            return ParseNumber(out);
        }
        return false;
    }
};

static bool ParseJson(std::string_view text, JsonValue &out) {
    JsonParser parser(text);
    return parser.Parse(out);
}

static void AppendEscapedJsonString(std::string &out, std::string_view s) {
    out.push_back('"');
    static constexpr char kHex[] = "0123456789abcdef";
    for (unsigned char c : s) {
        switch (c) {
            case '"': out.append("\\\""); break;
            case '\\': out.append("\\\\"); break;
            case '\b': out.append("\\b"); break;
            case '\f': out.append("\\f"); break;
            case '\n': out.append("\\n"); break;
            case '\r': out.append("\\r"); break;
            case '\t': out.append("\\t"); break;
            default:
                if (c < 0x20) {
                    out.append("\\u00");
                    out.push_back(kHex[(c >> 4) & 0xF]);
                    out.push_back(kHex[c & 0xF]);
                } else {
                    out.push_back((char)c);
                }
                break;
        }
    }
    out.push_back('"');
}

static void SerializeJsonImpl(const JsonValue &v, std::string &out) {
    switch (v.type) {
        case JsonValue::Type::Null:
            out.append("null");
            break;
        case JsonValue::Type::Bool:
            out.append(v.bool_val ? "true" : "false");
            break;
        case JsonValue::Type::Int: {
            char buf[32];
            auto res = std::to_chars(buf, buf + sizeof(buf), v.int_val);
            out.append(buf, res.ptr);
            break;
        }
        case JsonValue::Type::Double: {
            if (!std::isfinite(v.double_val)) {
                out.append("null");
                break;
            }
            char buf[64];
            auto res = std::to_chars(buf, buf + sizeof(buf), v.double_val);
            if (res.ec == std::errc()) {
                out.append(buf, res.ptr);
            } else {
                int n = std::snprintf(buf, sizeof(buf), "%.17g", v.double_val);
                if (n > 0) out.append(buf, (size_t)n);
                else out.append("0");
            }
            break;
        }
        case JsonValue::Type::String:
            AppendEscapedJsonString(out, v.str_val);
            break;
        case JsonValue::Type::Array: {
            out.push_back('[');
            bool first = true;
            for (const auto &elem : v.arr_val) {
                if (!first) out.push_back(',');
                first = false;
                SerializeJsonImpl(elem, out);
            }
            out.push_back(']');
            break;
        }
        case JsonValue::Type::Object: {
            out.push_back('{');
            bool first = true;
            for (const auto &kv : v.obj_val) {
                if (!first) out.push_back(',');
                first = false;
                AppendEscapedJsonString(out, kv.first);
                out.push_back(':');
                SerializeJsonImpl(kv.second, out);
            }
            out.push_back('}');
            break;
        }
    }
}

static std::string SerializeJson(const JsonValue &v) {
    std::string out;
    out.reserve(256);
    SerializeJsonImpl(v, out);
    return out;
}

static bool IsValidUtf8(const char *data, size_t len) {
    size_t i = 0;
    while (i < len) {
        unsigned char c = (unsigned char)data[i];
        if (c <= 0x7F) {
            i++;
        } else if ((c & 0xE0) == 0xC0) {
            if (i + 1 >= len) return false;
            unsigned char c1 = (unsigned char)data[i + 1];
            if ((c1 & 0xC0) != 0x80) return false;
            uint32_t cp = ((uint32_t)(c & 0x1F) << 6) | (c1 & 0x3F);
            if (cp < 0x80) return false;
            i += 2;
        } else if ((c & 0xF0) == 0xE0) {
            if (i + 2 >= len) return false;
            unsigned char c1 = (unsigned char)data[i + 1];
            unsigned char c2 = (unsigned char)data[i + 2];
            if ((c1 & 0xC0) != 0x80 || (c2 & 0xC0) != 0x80) return false;
            uint32_t cp = ((uint32_t)(c & 0x0F) << 12) | ((uint32_t)(c1 & 0x3F) << 6) | (c2 & 0x3F);
            if (cp < 0x800 || (cp >= 0xD800 && cp <= 0xDFFF)) return false;
            i += 3;
        } else if ((c & 0xF8) == 0xF0) {
            if (i + 3 >= len) return false;
            unsigned char c1 = (unsigned char)data[i + 1];
            unsigned char c2 = (unsigned char)data[i + 2];
            unsigned char c3 = (unsigned char)data[i + 3];
            if ((c1 & 0xC0) != 0x80 || (c2 & 0xC0) != 0x80 || (c3 & 0xC0) != 0x80) return false;
            uint32_t cp = ((uint32_t)(c & 0x07) << 18) | ((uint32_t)(c1 & 0x3F) << 12) |
                          ((uint32_t)(c2 & 0x3F) << 6) | (c3 & 0x3F);
            if (cp < 0x10000 || cp > 0x10FFFF) return false;
            i += 4;
        } else {
            return false;
        }
    }
    return true;
}

static std::string BoundedUtf8String(const char *ptr, size_t length, size_t maxBytes) {
    size_t copy = std::min(length, maxBytes);
    if (length > maxBytes) {
        while (copy > 0 && (((unsigned char)ptr[copy] & 0xC0) == 0x80)) copy--;
    }
    std::string out;
    out.reserve(copy + 4);
    size_t i = 0;
    while (i < copy) {
        unsigned char c = (unsigned char)ptr[i];
        size_t seq = 1;
        if (c <= 0x7F) seq = 1;
        else if ((c & 0xE0) == 0xC0) seq = 2;
        else if ((c & 0xF0) == 0xE0) seq = 3;
        else if ((c & 0xF8) == 0xF0) seq = 4;
        else {
            out.append("\xEF\xBF\xBD");
            i++;
            continue;
        }
        if (i + seq <= copy && IsValidUtf8(ptr + i, seq)) {
            out.append(ptr + i, seq);
            i += seq;
        } else {
            out.append("\xEF\xBF\xBD");
            i++;
        }
    }
    if (length > maxBytes) out.append("\xE2\x80\xA6"); // UTF-8 ellipsis
    return out;
}

static std::wstring Utf8ToWide(std::string_view utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), (int)utf8.size(), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring wide((size_t)needed, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), (int)utf8.size(), wide.data(), needed);
    return wide;
}

static bool ReadFileBytesUtf8Path(std::string_view utf8Path, std::vector<uint8_t> &out, std::string &errOut) {
    std::wstring wpath = Utf8ToWide(utf8Path);
    if (wpath.empty()) {
        errOut = "Invalid UTF-8 wasmPath";
        return false;
    }
    HANDLE h = CreateFileW(
        wpath.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        DWORD code = GetLastError();
        errOut = "Failed to open wasm binary (Win32 error " + std::to_string(code) + ")";
        return false;
    }
    LARGE_INTEGER fileSize{};
    if (!GetFileSizeEx(h, &fileSize) || fileSize.QuadPart < 8 || fileSize.QuadPart > 256LL * 1024 * 1024) {
        CloseHandle(h);
        errOut = "Failed to read wasm binary: invalid file size";
        return false;
    }
    out.resize((size_t)fileSize.QuadPart);
    size_t totalRead = 0;
    while (totalRead < out.size()) {
        DWORD chunk = (DWORD)std::min<size_t>(out.size() - totalRead, 4 * 1024 * 1024);
        DWORD got = 0;
        if (!ReadFile(h, out.data() + totalRead, chunk, &got, nullptr) || got == 0) {
            DWORD code = GetLastError();
            CloseHandle(h);
            out.clear();
            errOut = "Failed to read wasm binary (Win32 error " + std::to_string(code) + ")";
            return false;
        }
        totalRead += got;
    }
    CloseHandle(h);
    return true;
}

// ---------------------------------------------------------------------------
// Worker state and JSON-RPC messaging
// ---------------------------------------------------------------------------

struct PendingHostCall {
    std::mutex mu;
    std::condition_variable cv;
    bool done = false;
    std::string response_json;
};

struct WorkerState {
    std::mutex stdout_mu;
    FILE *rpc_out = nullptr;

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
    HANDLE nul_handle = INVALID_HANDLE_VALUE;
};

static WorkerState gState;

static bool WriteJsonLine(const JsonValue &obj) {
    std::string data = SerializeJson(obj);
    if (data.size() > kMaxProtocolLineBytes) return false;
    std::lock_guard<std::mutex> lock(gState.stdout_mu);
    FILE *out = gState.rpc_out ? gState.rpc_out : stdout;
    std::fwrite(data.data(), 1, data.size(), out);
    std::fputc('\n', out);
    std::fflush(out);
    return true;
}

static void SendRpcResult(const JsonValue &reqId, JsonValue result) {
    JsonValue msg = JsonValue::MakeObject();
    msg.obj_val["jsonrpc"] = JsonValue::MakeString("2.0");
    msg.obj_val["id"] = reqId;
    msg.obj_val["result"] = std::move(result);
    if (WriteJsonLine(msg)) return;

    JsonValue errObj = JsonValue::MakeObject();
    errObj.obj_val["code"] = JsonValue::MakeInt(-32016);
    errObj.obj_val["message"] = JsonValue::MakeString("Plugin response exceeds the 8 MiB protocol limit");

    JsonValue fallback = JsonValue::MakeObject();
    fallback.obj_val["jsonrpc"] = JsonValue::MakeString("2.0");
    fallback.obj_val["id"] = reqId;
    fallback.obj_val["error"] = std::move(errObj);
    WriteJsonLine(fallback);
}

static void SendRpcError(const JsonValue &reqId, int code, const std::string &message) {
    JsonValue errObj = JsonValue::MakeObject();
    errObj.obj_val["code"] = JsonValue::MakeInt(code);
    errObj.obj_val["message"] = JsonValue::MakeString(message.empty() ? "Unknown worker error" : message);

    JsonValue msg = JsonValue::MakeObject();
    msg.obj_val["jsonrpc"] = JsonValue::MakeString("2.0");
    msg.obj_val["id"] = reqId;
    msg.obj_val["error"] = std::move(errObj);
    WriteJsonLine(msg);
}

static void SendNotification(const std::string &method, JsonValue params) {
    JsonValue msg = JsonValue::MakeObject();
    msg.obj_val["jsonrpc"] = JsonValue::MakeString("2.0");
    msg.obj_val["method"] = JsonValue::MakeString(method);
    msg.obj_val["params"] = std::move(params);
    WriteJsonLine(msg);
}

// ---------------------------------------------------------------------------
// Host imports exposed to Wasm guest under module "macexplorer"
// ---------------------------------------------------------------------------

// Host import: macexplorer.host_call(op_ptr, op_len, req_ptr, req_len) -> i32
static int32_t NativeHostCall(wasm_exec_env_t exec_env,
                              int32_t op_ptr, int32_t op_len,
                              int32_t req_ptr, int32_t req_len) {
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
    if (!IsValidUtf8(op_native, (size_t)op_len)) {
        gState.last_host_response = "{\"ok\":false,\"error\":\"Invalid UTF-8 op name\"}";
        return -(int32_t)gState.last_host_response.size();
    }
    std::string opStr(op_native, (size_t)op_len);

    JsonValue payloadObj = JsonValue::MakeObject();
    if (req_len > 0) {
        if (!ParseJson(std::string_view(req_native, (size_t)req_len), payloadObj)) {
            gState.last_host_response = "{\"ok\":false,\"error\":\"Invalid JSON payload in host_call\"}";
            return -(int32_t)gState.last_host_response.size();
        }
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

    JsonValue callParams = JsonValue::MakeObject();
    callParams.obj_val["op"] = JsonValue::MakeString(std::move(opStr));
    callParams.obj_val["payload"] = std::move(payloadObj);

    JsonValue callMsg = JsonValue::MakeObject();
    callMsg.obj_val["jsonrpc"] = JsonValue::MakeString("2.0");
    callMsg.obj_val["id"] = JsonValue::MakeInt(callId);
    callMsg.obj_val["method"] = JsonValue::MakeString("host.call");
    callMsg.obj_val["params"] = std::move(callParams);

    if (!WriteJsonLine(callMsg)) {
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

    gState.last_host_response = std::move(pending->response_json);
    return (int32_t)gState.last_host_response.size();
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
        std::memcpy(dst_native, gState.last_host_response.data(), to_copy);
    }
    return (int32_t)to_copy;
}

// Host import: macexplorer.host_progress(json_ptr, json_len)
static void NativeHostProgress(wasm_exec_env_t exec_env, int32_t json_ptr, int32_t json_len) {
    wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
    if (!inst || json_len <= 0 || (size_t)json_len > kMaxProgressBytes) return;
    if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)json_ptr, (uint64_t)(uint32_t)json_len)) return;
    const char *ptr = (const char *)wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)json_ptr);
    JsonValue parsed;
    if (ParseJson(std::string_view(ptr, (size_t)json_len), parsed) && parsed.IsObject()) {
        SendNotification("plugin.progress", std::move(parsed));
    }
}

// Host import: macexplorer.host_log(level, msg_ptr, msg_len)
static void NativeHostLog(wasm_exec_env_t exec_env, int32_t level, int32_t msg_ptr, int32_t msg_len) {
    wasm_module_inst_t inst = wasm_runtime_get_module_inst(exec_env);
    if (!inst || msg_len < 0) return;
    if (!wasm_runtime_validate_app_addr(inst, (uint64_t)(uint32_t)msg_ptr, (uint64_t)(uint32_t)msg_len)) return;
    const char *ptr = (const char *)wasm_runtime_addr_app_to_native(inst, (uint64_t)(uint32_t)msg_ptr);
    std::string msg = BoundedUtf8String(ptr, (size_t)msg_len, kMaxLogBytes);
    JsonValue params = JsonValue::MakeObject();
    params.obj_val["level"] = JsonValue::MakeInt(level);
    params.obj_val["message"] = JsonValue::MakeString(std::move(msg));
    SendNotification("plugin.log", std::move(params));
}

static NativeSymbol gHostSymbols[] = {
    { "host_call", (void *)NativeHostCall, "(iiii)i", nullptr },
    { "host_read_response", (void *)NativeHostReadResponse, "(ii)i", nullptr },
    { "host_progress", (void *)NativeHostProgress, "(ii)", nullptr },
    { "host_log", (void *)NativeHostLog, "(iii)", nullptr }
};

// ---------------------------------------------------------------------------
// Module lifecycle and RPC handlers
// ---------------------------------------------------------------------------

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

static void HandleInit(const JsonValue &reqId, const JsonValue &params) {
    const JsonValue *wasmPathVal = params.Get("wasmPath");
    const JsonValue *workDirVal = params.Get("workDirectory");
    const JsonValue *dataDirVal = params.Get("dataDirectory");
    const JsonValue *mountsVal = params.Get("inputMounts");
    const JsonValue *maxMemVal = params.Get("maxMemoryMb");

    int maxMemMb = (maxMemVal && maxMemVal->IsNumber()) ? (int)maxMemVal->AsInt64(256) : 256;
    if (maxMemMb < 16) maxMemMb = 16;
    if (maxMemMb > 512) maxMemMb = 512;

    if (!wasmPathVal || !wasmPathVal->IsString() || wasmPathVal->str_val.empty()) {
        SendRpcError(reqId, -32602, "Missing wasmPath");
        return;
    }

    std::vector<uint8_t> fileData;
    std::string readErr;
    if (!ReadFileBytesUtf8Path(wasmPathVal->str_val, fileData, readErr)) {
        SendRpcError(reqId, -32001, readErr);
        return;
    }

    std::lock_guard<std::mutex> lock(gState.inst_mu);
    UnloadModuleLocked();
    gState.cancelled.store(false);
    gState.wasm_bytes = std::move(fileData);

    char error_buf[512] = {0};
    gState.module = wasm_runtime_load(
        gState.wasm_bytes.data(),
        (uint32_t)gState.wasm_bytes.size(),
        error_buf,
        sizeof(error_buf));
    if (!gState.module) {
        SendRpcError(reqId, -32002, std::string("WAMR load failed: ") + error_buf);
        return;
    }

    if (workDirVal && workDirVal->IsString() && !workDirVal->str_val.empty()) {
        gState.map_dir_storage.push_back("/work::" + workDirVal->str_val);
    }
    if (dataDirVal && dataDirVal->IsString() && !dataDirVal->str_val.empty()) {
        gState.map_dir_storage.push_back("/data::" + dataDirVal->str_val);
    }
    if (mountsVal && mountsVal->IsArray()) {
        for (const auto &item : mountsVal->arr_val) {
            if (!item.IsObject()) continue;
            const JsonValue *vpath = item.Get("virtualPath");
            const JsonValue *hpath = item.Get("hostPath");
            if (vpath && vpath->IsString() && !vpath->str_val.empty() &&
                hpath && hpath->IsString() && !hpath->str_val.empty()) {
                gState.map_dir_storage.push_back(vpath->str_val + "::" + hpath->str_val);
            }
        }
    }

    std::vector<const char *> map_dirs;
    map_dirs.reserve(gState.map_dir_storage.size());
    for (const auto &s : gState.map_dir_storage) map_dirs.push_back(s.c_str());

    const char *env_list[] = { "RUST_BACKTRACE=0" };
    char *argv_list[] = { (char *)"plugin.wasm" };

    // On Windows (native libc-wasi), os_raw_file_handle is HANDLE.
    // Redirect guest stdin/stdout to NUL so guest prints never corrupt the JSON-RPC stdout pipe.
    HANDLE stderrHandle = GetStdHandle(STD_ERROR_HANDLE);
    if (stderrHandle == nullptr || stderrHandle == INVALID_HANDLE_VALUE) {
        stderrHandle = gState.nul_handle;
    }
    wasm_runtime_set_wasi_args_ex(
        gState.module,
        nullptr, 0,
        map_dirs.empty() ? nullptr : map_dirs.data(), (uint32_t)map_dirs.size(),
        env_list, 1,
        argv_list, 1,
        (int64_t)(intptr_t)gState.nul_handle,
        (int64_t)(intptr_t)gState.nul_handle,
        (int64_t)(intptr_t)stderrHandle);

    struct InstantiationArgs2 *inst_args = nullptr;
    if (!wasm_runtime_instantiation_args_create(&inst_args)) {
        UnloadModuleLocked();
        SendRpcError(reqId, -32003, "Failed to allocate WAMR instantiation args");
        return;
    }
    wasm_runtime_instantiation_args_set_default_stack_size(inst_args, 2 * 1024 * 1024);
    wasm_runtime_instantiation_args_set_host_managed_heap_size(inst_args, 0);
    wasm_runtime_instantiation_args_set_max_memory_pages(inst_args, (uint32_t)maxMemMb * 16u);

    gState.module_inst = wasm_runtime_instantiate_ex2(gState.module, inst_args, error_buf, sizeof(error_buf));
    wasm_runtime_instantiation_args_destroy(inst_args);
    if (!gState.module_inst) {
        UnloadModuleLocked();
        SendRpcError(reqId, -32004, std::string("WAMR instantiate failed: ") + error_buf);
        return;
    }

    gState.exec_env = wasm_runtime_create_exec_env(gState.module_inst, 2 * 1024 * 1024);
    if (!gState.exec_env) {
        UnloadModuleLocked();
        SendRpcError(reqId, -32005, "Failed to create WAMR execution environment");
        return;
    }

    // Call WASI reactor _initialize if exported.
    wasm_function_inst_t initFn = wasm_runtime_lookup_function(gState.module_inst, "_initialize");
    if (initFn) {
        if (!wasm_runtime_call_wasm(gState.exec_env, initFn, 0, nullptr)) {
            const char *exc = wasm_runtime_get_exception(gState.module_inst);
            std::string msg = std::string("Plugin _initialize failed: ") + (exc ? exc : "unknown");
            UnloadModuleLocked();
            SendRpcError(reqId, -32006, msg);
            return;
        }
    }

    JsonValue res = JsonValue::MakeObject();
    res.obj_val["apiVersion"] = JsonValue::MakeInt(3);
    res.obj_val["processId"] = JsonValue::MakeInt((int64_t)GetCurrentProcessId());
    SendRpcResult(reqId, std::move(res));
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

static void HandleInvoke(const JsonValue &reqId, const JsonValue &params) {
    wasm_module_inst_t inst = nullptr;
    wasm_exec_env_t env = nullptr;
    {
        std::lock_guard<std::mutex> lock(gState.inst_mu);
        inst = gState.module_inst;
        env = gState.exec_env;
    }
    if (!inst || !env) {
        SendRpcError(reqId, -32010, "Wasm module is not initialized");
        return;
    }

    const JsonValue *actionVal = params.Get("action");
    if (!actionVal || !actionVal->IsString() || actionVal->str_val.empty()) {
        SendRpcError(reqId, -32602, "Missing invoke action");
        return;
    }
    const JsonValue *payloadVal = params.Get("payload");
    JsonValue emptyObj = JsonValue::MakeObject();
    std::string payloadData = SerializeJson(payloadVal ? *payloadVal : emptyObj);
    const std::string &actionData = actionVal->str_val;

    wasm_function_inst_t invokeFn = wasm_runtime_lookup_function(inst, "mep_invoke");
    if (!invokeFn) {
        SendRpcError(reqId, -32011, "Plugin does not export mep_invoke");
        return;
    }

    uint32_t actionPtr = 0, reqPtr = 0;
    const uint32_t actionLen = (uint32_t)actionData.size();
    const uint32_t reqLen = (uint32_t)std::max<size_t>(1, payloadData.size());
    if (!CallGuestAlloc(inst, env, actionLen, &actionPtr)) {
        const char *exc = wasm_runtime_get_exception(inst);
        std::string errorMessage = exc ? exc : "OOM";
        wasm_runtime_clear_exception(inst);
        SendRpcError(reqId, -32012, "Guest allocation failed: " + errorMessage);
        return;
    }
    if (!CallGuestAlloc(inst, env, reqLen, &reqPtr)) {
        const char *exc = wasm_runtime_get_exception(inst);
        std::string errorMessage = exc ? exc : "OOM";
        wasm_runtime_clear_exception(inst);
        CallGuestFree(inst, env, actionPtr, actionLen);
        wasm_runtime_clear_exception(inst);
        SendRpcError(reqId, -32012, "Guest allocation failed: " + errorMessage);
        return;
    }

    if (!wasm_runtime_validate_app_addr(inst, actionPtr, (uint64_t)actionLen) ||
        !wasm_runtime_validate_app_addr(inst, reqPtr, (uint64_t)reqLen)) {
        CallGuestFree(inst, env, actionPtr, actionLen);
        CallGuestFree(inst, env, reqPtr, reqLen);
        wasm_runtime_clear_exception(inst);
        SendRpcError(reqId, -32012, "Guest returned invalid memory address");
        return;
    }

    std::memcpy(wasm_runtime_addr_app_to_native(inst, actionPtr), actionData.data(), actionData.size());
    if (!payloadData.empty()) {
        std::memcpy(wasm_runtime_addr_app_to_native(inst, reqPtr), payloadData.data(), payloadData.size());
    }

    uint32_t argv[4] = {
        actionPtr,
        actionLen,
        reqPtr,
        (uint32_t)payloadData.size()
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
        std::string msg = gState.cancelled.load()
            ? "Plugin execution cancelled"
            : ("Wasm trap: " + errorMessage);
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
        SendRpcError(reqId, -32014, "Plugin returned invalid response buffer");
        return;
    }
    if (respLen > kMaxProtocolLineBytes) {
        CallGuestFree(inst, env, respPtr, respLen);
        SendRpcError(reqId, -32016, "Plugin response exceeds the 8 MiB protocol limit");
        return;
    }

    const char *respNative = (const char *)wasm_runtime_addr_app_to_native(inst, respPtr);
    std::string respCopy(respNative, respLen);
    CallGuestFree(inst, env, respPtr, respLen);

    JsonValue envelope;
    if (!ParseJson(respCopy, envelope) || !envelope.IsObject()) {
        SendRpcError(reqId, -32015, "Plugin returned invalid JSON response");
        return;
    }

    const JsonValue *okFlag = envelope.Get("ok");
    if (okFlag && okFlag->IsBool() && okFlag->bool_val) {
        const JsonValue *resVal = envelope.Get("result");
        SendRpcResult(reqId, resVal ? *resVal : JsonValue::MakeNull());
    } else {
        const JsonValue *errVal = envelope.Get("error");
        std::string errMsg = (errVal && errVal->IsString()) ? errVal->str_val : "Plugin returned an error";
        SendRpcError(reqId, -32020, errMsg);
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
    while (std::fgets(buf, sizeof(buf), stdin) != nullptr) {
        line.append(buf);
        if (line.size() > kMaxProtocolLineBytes) {
            std::fprintf(stderr, "Plugin worker input line exceeds %zu bytes\n", kMaxProtocolLineBytes);
            line.clear();
            break;
        }
        if (!line.empty() && line.back() == '\n') {
            while (!line.empty() && (line.back() == '\n' || line.back() == '\r')) line.pop_back();
            if (!line.empty()) {
                JsonValue parsed;
                if (ParseJson(line, parsed) && parsed.IsObject()) {
                    const JsonValue *methodVal = parsed.Get("method");
                    const JsonValue *idVal = parsed.Get("id");
                    if ((!methodVal || !methodVal->IsString()) && idVal && !idVal->IsNull()) {
                        // Response to a pending host.call from worker -> host
                        int64_t respId = idVal->AsInt64(0);
                        std::shared_ptr<PendingHostCall> pending;
                        {
                            std::lock_guard<std::mutex> lock(gState.pending_mu);
                            auto it = gState.pending_calls.find(respId);
                            if (it != gState.pending_calls.end()) pending = it->second;
                        }
                        if (pending) {
                            JsonValue envelope = JsonValue::MakeObject();
                            const JsonValue *errVal = parsed.Get("error");
                            if (errVal && !errVal->IsNull()) {
                                std::string errText = "Host call failed";
                                if (errVal->IsObject()) {
                                    const JsonValue *errMsg = errVal->Get("message");
                                    if (errMsg && errMsg->IsString()) errText = errMsg->str_val;
                                }
                                envelope.obj_val["ok"] = JsonValue::MakeBool(false);
                                envelope.obj_val["error"] = JsonValue::MakeString(std::move(errText));
                            } else {
                                const JsonValue *resVal = parsed.Get("result");
                                if (resVal && resVal->IsObject() && resVal->Get("ok") != nullptr) {
                                    envelope = *resVal;
                                } else {
                                    envelope.obj_val["ok"] = JsonValue::MakeBool(true);
                                    envelope.obj_val["result"] = resVal ? *resVal : JsonValue::MakeNull();
                                }
                            }
                            std::string envJson = SerializeJson(envelope);
                            std::lock_guard<std::mutex> lk(pending->mu);
                            pending->response_json = std::move(envJson);
                            pending->done = true;
                            pending->cv.notify_all();
                        }
                    } else if (methodVal && methodVal->IsString() && methodVal->str_val == "cancel") {
                        CancelExecution();
                    } else {
                        std::lock_guard<std::mutex> lock(gState.queue_mu);
                        gState.request_queue.push_back(line);
                        gState.queue_cv.notify_one();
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

int main() {
    // Keep stdin/stdout/stderr in binary mode so UTF-8 JSON lines use raw LF without CRLF translation.
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);

    // Reserve a dedicated handle for JSON-RPC output and route any stray C/WAMR stdout logs to stderr.
    int rpcFd = _dup(_fileno(stdout));
    if (rpcFd >= 0) {
        _setmode(rpcFd, _O_BINARY);
        gState.rpc_out = _fdopen(rpcFd, "wb");
        if (gState.rpc_out) {
            _dup2(_fileno(stderr), _fileno(stdout));
        } else {
            _close(rpcFd);
        }
    }

    gState.nul_handle = CreateFileW(
        L"NUL",
        GENERIC_READ | GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (gState.nul_handle == INVALID_HANDLE_VALUE) {
        std::fprintf(stderr, "Failed to open NUL device (Win32 error %lu)\n", GetLastError());
        return 1;
    }

    RuntimeInitArgs init_args;
    std::memset(&init_args, 0, sizeof(init_args));
    init_args.mem_alloc_type = Alloc_With_System_Allocator;
    init_args.n_native_symbols = sizeof(gHostSymbols) / sizeof(gHostSymbols[0]);
    init_args.native_module_name = "macexplorer";
    init_args.native_symbols = gHostSymbols;

    if (!wasm_runtime_full_init(&init_args)) {
        std::fprintf(stderr, "Failed to initialize WAMR runtime\n");
        CloseHandle(gState.nul_handle);
        return 1;
    }
    wasm_runtime_set_log_level(WASM_LOG_LEVEL_ERROR);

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

        JsonValue msg;
        if (!ParseJson(raw, msg) || !msg.IsObject()) continue;
        const JsonValue *reqIdPtr = msg.Get("id");
        JsonValue reqId = reqIdPtr ? *reqIdPtr : JsonValue::MakeNull();
        const JsonValue *methodVal = msg.Get("method");
        std::string method = (methodVal && methodVal->IsString()) ? methodVal->str_val : "";
        const JsonValue *paramsPtr = msg.Get("params");
        JsonValue emptyParams = JsonValue::MakeObject();
        const JsonValue &params = (paramsPtr && paramsPtr->IsObject()) ? *paramsPtr : emptyParams;

        if (method == "init") {
            HandleInit(reqId, params);
        } else if (method == "invoke") {
            HandleInvoke(reqId, params);
        } else if (method == "shutdown") {
            JsonValue ok = JsonValue::MakeObject();
            ok.obj_val["ok"] = JsonValue::MakeBool(true);
            SendRpcResult(reqId, std::move(ok));
            break;
        } else {
            SendRpcError(reqId, -32601, "Unknown method: " + method);
        }
    }

    {
        std::lock_guard<std::mutex> lock(gState.inst_mu);
        UnloadModuleLocked();
    }
    wasm_runtime_destroy();
    if (gState.rpc_out) {
        std::fflush(gState.rpc_out);
        std::fclose(gState.rpc_out);
        gState.rpc_out = nullptr;
    }
    if (gState.nul_handle != INVALID_HANDLE_VALUE) {
        CloseHandle(gState.nul_handle);
        gState.nul_handle = INVALID_HANDLE_VALUE;
    }
    if (reader.joinable()) reader.detach();
    return 0;
}
