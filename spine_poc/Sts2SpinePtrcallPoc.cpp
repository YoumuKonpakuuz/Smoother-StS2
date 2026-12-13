#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include "SpineAttributeHistory.h"

namespace {

typedef int64_t GDExtensionInt;
typedef uint8_t GDExtensionBool;
typedef void* GDExtensionObjectPtr;
typedef void* GDExtensionTypePtr;
typedef const void* GDExtensionConstTypePtr;
typedef void* GDExtensionUninitializedTypePtr;
typedef const void* GDExtensionMethodBindPtr;
typedef void* GDExtensionClassLibraryPtr;
typedef const void* GDExtensionConstStringNamePtr;
typedef void* GDExtensionUninitializedStringNamePtr;
typedef void* GDExtensionUninitializedStringPtr;
typedef void* GDExtensionVariantPtr;
typedef const void* GDExtensionConstVariantPtr;
typedef void* GDExtensionUninitializedVariantPtr;

enum GDExtensionInitializationLevel {
    GDEXTENSION_INITIALIZATION_CORE = 0,
    GDEXTENSION_INITIALIZATION_SERVERS = 1,
    GDEXTENSION_INITIALIZATION_SCENE = 2,
    GDEXTENSION_INITIALIZATION_EDITOR = 3,
    GDEXTENSION_MAX_INITIALIZATION_LEVEL = 4
};

enum GDExtensionVariantType {
    GDEXTENSION_VARIANT_TYPE_NIL = 0,
    GDEXTENSION_VARIANT_TYPE_BOOL = 1,
    GDEXTENSION_VARIANT_TYPE_INT = 2,
    GDEXTENSION_VARIANT_TYPE_STRING = 4,
    GDEXTENSION_VARIANT_TYPE_STRING_NAME = 21,
    GDEXTENSION_VARIANT_TYPE_RID = 23,
    GDEXTENSION_VARIANT_TYPE_DICTIONARY = 27,
    GDEXTENSION_VARIANT_TYPE_ARRAY = 28,
    GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY = 29,
    GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY = 30,
    GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY = 35,
    GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY = 37
};

typedef void (*GDExtensionInitializeCallback)(void* p_userdata, GDExtensionInitializationLevel p_level);
typedef void (*GDExtensionDeinitializeCallback)(void* p_userdata, GDExtensionInitializationLevel p_level);

typedef struct {
    GDExtensionInitializationLevel minimum_initialization_level;
    void* userdata;
    GDExtensionInitializeCallback initialize;
    GDExtensionDeinitializeCallback deinitialize;
} GDExtensionInitialization;

typedef void (*GDExtensionInterfaceFunctionPtr)();
typedef GDExtensionInterfaceFunctionPtr (*GDExtensionInterfaceGetProcAddress)(const char* p_function_name);

typedef void (*GDExtensionInterfaceObjectMethodBindPtrcall)(
    GDExtensionMethodBindPtr p_method_bind,
    GDExtensionObjectPtr p_instance,
    const GDExtensionConstTypePtr* p_args,
    GDExtensionTypePtr r_ret);

typedef GDExtensionObjectPtr (*GDExtensionInterfaceGlobalGetSingleton)(GDExtensionConstStringNamePtr p_name);

typedef GDExtensionMethodBindPtr (*GDExtensionInterfaceClassdbGetMethodBind)(
    GDExtensionConstStringNamePtr p_classname,
    GDExtensionConstStringNamePtr p_methodname,
    GDExtensionInt p_hash);

typedef void (*GDExtensionInterfaceStringNameNewWithLatin1Chars)(
    GDExtensionUninitializedStringNamePtr r_dest,
    const char* p_contents,
    GDExtensionBool p_is_static);

typedef void (*GDExtensionInterfaceStringNewWithLatin1Chars)(
    GDExtensionUninitializedStringPtr r_dest,
    const char* p_contents);

typedef void (*GDExtensionPtrConstructor)(GDExtensionUninitializedTypePtr p_base, const GDExtensionConstTypePtr* p_args);
typedef void (*GDExtensionPtrDestructor)(GDExtensionTypePtr p_base);
typedef void (*GDExtensionPtrBuiltInMethod)(
    GDExtensionTypePtr p_base,
    const GDExtensionConstTypePtr* p_args,
    GDExtensionTypePtr r_return,
    int p_argument_count);

typedef GDExtensionPtrConstructor (*GDExtensionInterfaceVariantGetPtrConstructor)(GDExtensionVariantType p_type, int32_t p_constructor);
typedef GDExtensionPtrBuiltInMethod (*GDExtensionInterfaceVariantGetPtrBuiltinMethod)(
    GDExtensionVariantType p_type,
    GDExtensionConstStringNamePtr p_method,
    GDExtensionInt p_hash);
typedef GDExtensionPtrDestructor (*GDExtensionInterfaceVariantGetPtrDestructor)(GDExtensionVariantType p_type);

typedef void (*GDExtensionVariantFromTypeConstructorFunc)(GDExtensionUninitializedVariantPtr r_dest, GDExtensionTypePtr p_src);
typedef void (*GDExtensionTypeFromVariantConstructorFunc)(GDExtensionUninitializedTypePtr r_dest, GDExtensionVariantPtr p_src);
typedef GDExtensionVariantFromTypeConstructorFunc (*GDExtensionInterfaceGetVariantFromTypeConstructor)(GDExtensionVariantType p_type);
typedef GDExtensionTypeFromVariantConstructorFunc (*GDExtensionInterfaceGetVariantToTypeConstructor)(GDExtensionVariantType p_type);

typedef void (*GDExtensionInterfaceVariantNewCopy)(GDExtensionUninitializedVariantPtr r_dest, GDExtensionConstVariantPtr p_src);
typedef void (*GDExtensionInterfaceVariantDestroy)(GDExtensionVariantPtr p_self);
typedef GDExtensionVariantType (*GDExtensionInterfaceVariantGetType)(GDExtensionConstVariantPtr p_self);

typedef GDExtensionVariantPtr (*GDExtensionInterfaceArrayOperatorIndexConst)(GDExtensionConstTypePtr p_self, GDExtensionInt p_index);
typedef GDExtensionVariantPtr (*GDExtensionInterfaceDictionaryOperatorIndexConst)(GDExtensionConstTypePtr p_self, GDExtensionConstVariantPtr p_key);
typedef GDExtensionTypePtr (*GDExtensionInterfacePackedVector2ArrayOperatorIndex)(GDExtensionTypePtr p_self, GDExtensionInt p_index);
typedef GDExtensionTypePtr (*GDExtensionInterfacePackedColorArrayOperatorIndex)(GDExtensionTypePtr p_self, GDExtensionInt p_index);
typedef int32_t* (*GDExtensionInterfacePackedInt32ArrayOperatorIndex)(GDExtensionTypePtr p_self, GDExtensionInt p_index);

struct alignas(8) StringNameStorage { uint8_t opaque[8]; };
struct alignas(8) StringStorage { uint8_t opaque[8]; };
struct alignas(8) DictionaryStorage { uint8_t opaque[8]; };
struct alignas(8) ArrayStorage { uint8_t opaque[8]; };
struct alignas(8) PackedStorage { uint8_t opaque[16]; };
struct alignas(8) VariantStorage { uint8_t opaque[24]; };

// Verified official libspine_godot (854D827B) RVAs and Godot 4.5.1 constants
constexpr uint64_t kAddRet0Rva = 0xD16E9ULL;
constexpr uint64_t kAddCallerRva = 0xA58F2ULL;
constexpr uint64_t kGetRet0Rva = 0xD191AULL;
constexpr uint64_t kGetCallerRva = 0xA591BULL;

constexpr int64_t kPrimitiveTriangles = 3LL;
constexpr int64_t kArrayVertex = 0LL;
constexpr int64_t kArrayColor = 3LL;
constexpr int64_t kArrayTexUv = 4LL;
constexpr int64_t kArrayIndex = 12LL;
constexpr int64_t kArrayMax = 13LL;
constexpr int64_t kMaxVertexCount = 1048576LL;

constexpr uint64_t kArrayFormatVertex = 1ULL;
constexpr uint64_t kArrayFormatColor = 8ULL;
constexpr uint64_t kArrayFormatTexUv = 16ULL;
constexpr uint64_t kArrayFormatIndex = 4096ULL;
constexpr uint64_t kArrayFlagUse2dVertices = 1ULL << 25;
constexpr uint64_t kArrayFlagUseDynamicUpdate = 1ULL << 26; // 0x04000000
constexpr uint64_t kArrayFlagFormatVersionMask = 255ULL << 35;
constexpr uint64_t kExpectedBaseFormat =
    kArrayFormatVertex |
    kArrayFormatColor |
    kArrayFormatTexUv |
    kArrayFormatIndex |
    kArrayFlagUse2dVertices |
    kArrayFlagUseDynamicUpdate; // 0x06001019

constexpr uint64_t kVertexStrideBytes = 8ULL;
constexpr uint64_t kAttributeStrideBytes = 12ULL;

// Verified Godot 4.5.1 MethodBind & builtin hashes
constexpr GDExtensionInt kHashMeshCreate = 529393457LL;
constexpr GDExtensionInt kHashFreeRid = 2722037293LL;
constexpr GDExtensionInt kHashMeshAddSurfaceFromArrays = 2342446560LL;
constexpr GDExtensionInt kHashMeshGetSurface = 186674697LL;
constexpr GDExtensionInt kHashMeshGetSurfaceCount = 2198884583LL;
constexpr GDExtensionInt kHashMeshGetFormatOffset = 2981368685LL;
constexpr GDExtensionInt kHashMeshGetFormatStride = 3188363337LL;

constexpr GDExtensionInt kHashBuiltinSize = 3173160232LL;
constexpr GDExtensionInt kHashBuiltinIsEmpty = 3918633141LL;
constexpr GDExtensionInt kHashBuiltinResize = 848867239LL;
constexpr GDExtensionInt kHashArraySet = 3798478031LL;
constexpr GDExtensionInt kHashDictHas = 3680194679LL;
constexpr GDExtensionInt kHashDictSet = 2175348267LL;
constexpr GDExtensionInt kHashDictMakeReadOnly = 3218959716LL;

template <typename FnPtr>
inline FnPtr fn_from_proc(GDExtensionInterfaceGetProcAddress get_proc, const char* name) {
    if (!get_proc) return nullptr;
    GDExtensionInterfaceFunctionPtr raw = get_proc(name);
    if (!raw) return nullptr;
    FnPtr out = nullptr;
    static_assert(sizeof(out) == sizeof(raw), "Function pointer size mismatch");
    std::memcpy(&out, &raw, sizeof(out));
    return out;
}

template <typename FnPtr>
inline void* ptr_from_fn(FnPtr fn) {
    void* out = nullptr;
    static_assert(sizeof(out) == sizeof(fn), "Function pointer size mismatch");
    std::memcpy(&out, &fn, sizeof(out));
    return out;
}

struct TlsThreadState {
    uint64_t last_mesh_rid;
    int64_t last_vertex_count;
    uint8_t last_was_add;
    uint8_t in_dispatch;
    uint8_t reentered_in_scope;
};

constexpr size_t kMaxTrackedThreads = 128;
DWORD g_tls_index = TLS_OUT_OF_INDEXES;
LONG g_tls_next_slot = 0;
TlsThreadState g_tls_pool[kMaxTrackedThreads] = {};

inline TlsThreadState* get_tls_state() {
    DWORD idx = __atomic_load_n(&g_tls_index, __ATOMIC_ACQUIRE);
    if (idx == TLS_OUT_OF_INDEXES) return nullptr;
    void* existing = TlsGetValue(idx);
    if (existing) return static_cast<TlsThreadState*>(existing);
    LONG claimed = InterlockedIncrement(&g_tls_next_slot);
    if (claimed <= 0 || static_cast<size_t>(claimed) > kMaxTrackedThreads) {
        return nullptr;
    }
    TlsThreadState* slot = &g_tls_pool[claimed - 1];
    slot->last_mesh_rid = 0;
    slot->last_vertex_count = 0;
    slot->last_was_add = 0;
    slot->in_dispatch = 0;
    slot->reentered_in_scope = 0;
    return TlsSetValue(idx, slot) ? slot : nullptr;
}

inline void clear_tls_pair(TlsThreadState* tls) {
    if (tls) {
        tls->last_mesh_rid = 0;
        tls->last_vertex_count = 0;
        tls->last_was_add = 0;
    }
}

struct AtomicUsHistogram {
    uint64_t calls;
    uint64_t total_ticks;
    uint64_t max_us;
    uint64_t buckets[64];
};

uint64_t g_qpc_freq = 0;

inline uint64_t query_qpc_freq() {
    uint64_t f = __atomic_load_n(&g_qpc_freq, __ATOMIC_ACQUIRE);
    if (f != 0) return f;
    LARGE_INTEGER li = {};
    if (QueryPerformanceFrequency(&li) && li.QuadPart > 0) {
        f = static_cast<uint64_t>(li.QuadPart);
        __atomic_store_n(&g_qpc_freq, f, __ATOMIC_RELEASE);
    }
    return f;
}

inline uint64_t query_qpc_now() {
    LARGE_INTEGER li = {};
    QueryPerformanceCounter(&li);
    return li.QuadPart > 0 ? static_cast<uint64_t>(li.QuadPart) : 0ULL;
}

inline uint64_t ticks_to_us(uint64_t ticks, uint64_t freq) {
    if (ticks == 0 || freq == 0) return 0ULL;
    uint64_t q = ticks / freq;
    uint64_t r = ticks % freq;
    return q * 1000000ULL + (r * 1000000ULL) / freq;
}

inline size_t us_to_bucket(uint64_t us) {
    if (us < 32ULL) return static_cast<size_t>(us);
    if (us < 288ULL) return 32U + static_cast<size_t>((us - 32ULL) >> 4);
    if (us < 1312ULL) return 48U + static_cast<size_t>((us - 288ULL) >> 7);
    if (us < 8480ULL) return 56U + static_cast<size_t>((us - 1312ULL) >> 10);
    return 63U;
}

inline uint64_t bucket_upper_us(size_t b) {
    if (b < 32U) return static_cast<uint64_t>(b);
    if (b < 48U) return 32ULL + (static_cast<uint64_t>(b - 31U) << 4);
    if (b < 56U) return 288ULL + (static_cast<uint64_t>(b - 47U) << 7);
    if (b < 63U) return 1312ULL + (static_cast<uint64_t>(b - 55U) << 10);
    return ~0ULL;
}

inline void atomic_update_max_u64(uint64_t* target, uint64_t val) {
    uint64_t cur = __atomic_load_n(target, __ATOMIC_RELAXED);
    while (val > cur) {
        if (__atomic_compare_exchange_n(target, &cur, val, true, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
            break;
        }
    }
}

inline void record_hist_sample(AtomicUsHistogram* hist, uint64_t dt_ticks) {
    uint64_t freq = query_qpc_freq();
    uint64_t us = ticks_to_us(dt_ticks, freq);
    size_t bucket = us_to_bucket(us);
    __atomic_add_fetch(&hist->calls, 1ULL, __ATOMIC_RELAXED);
    __atomic_add_fetch(&hist->total_ticks, dt_ticks, __ATOMIC_RELAXED);
    atomic_update_max_u64(&hist->max_us, us);
    __atomic_add_fetch(&hist->buckets[bucket], 1ULL, __ATOMIC_RELAXED);
}

inline void reset_hist(AtomicUsHistogram* hist) {
    __atomic_store_n(&hist->calls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&hist->total_ticks, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&hist->max_us, 0ULL, __ATOMIC_RELAXED);
    for (size_t i = 0; i < 64; ++i) {
        __atomic_store_n(&hist->buckets[i], 0ULL, __ATOMIC_RELAXED);
    }
}

inline uint64_t compute_hist_quantile(const uint64_t counts[64], uint64_t total, uint64_t max_us, uint64_t pct_num, uint64_t pct_den) {
    if (total == 0) return 0ULL;
    uint64_t target = (total * pct_num + pct_den - 1ULL) / pct_den;
    if (target == 0) target = 1ULL;
    uint64_t cum = 0ULL;
    for (size_t i = 0; i < 64; ++i) {
        cum += counts[i];
        if (cum >= target) {
            uint64_t up = bucket_upper_us(i);
            return (up > max_us) ? max_us : up;
        }
    }
    return max_us;
}

inline void snapshot_hist(
    const AtomicUsHistogram* hist,
    uint64_t* out_calls,
    uint64_t* out_total_ticks,
    uint64_t* out_max_us,
    uint64_t* out_p95_us,
    uint64_t* out_p99_us) {
    uint64_t counts[64] = {};
    uint64_t bucket_sum = 0ULL;
    for (size_t i = 0; i < 64; ++i) {
        counts[i] = __atomic_load_n(&hist->buckets[i], __ATOMIC_RELAXED);
        bucket_sum += counts[i];
    }
    uint64_t calls = __atomic_load_n(&hist->calls, __ATOMIC_RELAXED);
    uint64_t total_ticks = __atomic_load_n(&hist->total_ticks, __ATOMIC_RELAXED);
    uint64_t max_us = __atomic_load_n(&hist->max_us, __ATOMIC_RELAXED);
    uint64_t denom = bucket_sum > 0 ? bucket_sum : calls;

    *out_calls = calls;
    *out_total_ticks = total_ticks;
    *out_max_us = max_us;
    *out_p95_us = compute_hist_quantile(counts, denom, max_us, 95ULL, 100ULL);
    *out_p99_us = compute_hist_quantile(counts, denom, max_us, 99ULL, 100ULL);
}

// Required Phase 1 GDExtension procs
void* g_proc_call = nullptr;
void* g_proc_ptrcall = nullptr;
void* g_proc_destroy = nullptr;
void* g_proc_get_singleton = nullptr;
GDExtensionInterfaceGlobalGetSingleton g_fn_get_singleton = nullptr;
GDExtensionInterfaceClassdbGetMethodBind g_proc_get_method_bind = nullptr;
GDExtensionInterfaceStringNameNewWithLatin1Chars g_proc_sn_latin1 = nullptr;
GDExtensionInterfaceVariantGetPtrDestructor g_proc_get_destructor = nullptr;

// Additional Phase 2 GDExtension procs
GDExtensionInterfaceStringNewWithLatin1Chars g_proc_str_latin1 = nullptr;
GDExtensionInterfaceVariantGetPtrConstructor g_proc_get_ctor = nullptr;
GDExtensionInterfaceVariantGetPtrBuiltinMethod g_proc_get_builtin = nullptr;
GDExtensionInterfaceGetVariantFromTypeConstructor g_proc_get_from_var = nullptr;
GDExtensionInterfaceGetVariantToTypeConstructor g_proc_get_to_var = nullptr;
GDExtensionInterfaceVariantNewCopy g_proc_var_copy = nullptr;
GDExtensionInterfaceVariantDestroy g_proc_var_destroy = nullptr;
GDExtensionInterfaceVariantGetType g_proc_var_type = nullptr;
GDExtensionInterfaceArrayOperatorIndexConst g_proc_arr_idx_const = nullptr;
GDExtensionInterfaceDictionaryOperatorIndexConst g_proc_dict_idx_const = nullptr;
GDExtensionInterfacePackedVector2ArrayOperatorIndex g_proc_pvec2_idx = nullptr;
GDExtensionInterfacePackedColorArrayOperatorIndex g_proc_pcol_idx = nullptr;
GDExtensionInterfacePackedInt32ArrayOperatorIndex g_proc_pint32_idx = nullptr;

// Resolved RenderingServer singleton + MethodBinds
GDExtensionObjectPtr g_rs_singleton = nullptr;
GDExtensionInterfaceObjectMethodBindPtrcall g_orig_ptrcall = nullptr;
GDExtensionMethodBindPtr g_mb_add = nullptr;
GDExtensionMethodBindPtr g_mb_get = nullptr;
GDExtensionMethodBindPtr g_mb_mesh_create = nullptr;
GDExtensionMethodBindPtr g_mb_free_rid = nullptr;
GDExtensionMethodBindPtr g_mb_surface_count = nullptr;
GDExtensionMethodBindPtr g_mb_fmt_offset = nullptr;
GDExtensionMethodBindPtr g_mb_fmt_vstride = nullptr;
GDExtensionMethodBindPtr g_mb_fmt_astride = nullptr;

// Resolved Variant & Builtin method bindings (bound distinctly per Variant type)
GDExtensionPtrConstructor g_dict_ctor_0 = nullptr;
GDExtensionPtrConstructor g_dict_ctor_copy = nullptr;
GDExtensionPtrDestructor g_dict_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_dict_size = nullptr;
GDExtensionPtrBuiltInMethod g_dict_is_empty = nullptr;
GDExtensionPtrBuiltInMethod g_dict_has = nullptr;
GDExtensionPtrBuiltInMethod g_dict_set = nullptr;
GDExtensionPtrBuiltInMethod g_dict_make_read_only = nullptr;

GDExtensionPtrConstructor g_arr_ctor_0 = nullptr;
GDExtensionPtrDestructor g_arr_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_arr_size = nullptr;
GDExtensionPtrBuiltInMethod g_arr_is_empty = nullptr;
GDExtensionPtrBuiltInMethod g_arr_resize = nullptr;
GDExtensionPtrBuiltInMethod g_arr_set = nullptr;

GDExtensionPtrConstructor g_pba_ctor_0 = nullptr;
GDExtensionPtrDestructor g_pba_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_pba_size = nullptr;
GDExtensionPtrBuiltInMethod g_pba_resize = nullptr;

GDExtensionPtrConstructor g_pint32_ctor_0 = nullptr;
GDExtensionPtrDestructor g_pint32_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_pint32_size = nullptr;
GDExtensionPtrBuiltInMethod g_pint32_resize = nullptr;

GDExtensionPtrConstructor g_pvec2_ctor_0 = nullptr;
GDExtensionPtrDestructor g_pvec2_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_pvec2_size = nullptr;
GDExtensionPtrBuiltInMethod g_pvec2_resize = nullptr;

GDExtensionPtrConstructor g_pcol_ctor_0 = nullptr;
GDExtensionPtrDestructor g_pcol_dtor = nullptr;
GDExtensionPtrBuiltInMethod g_pcol_size = nullptr;
GDExtensionPtrBuiltInMethod g_pcol_resize = nullptr;

GDExtensionPtrDestructor g_str_dtor = nullptr;

GDExtensionVariantFromTypeConstructorFunc g_var_from_int = nullptr;
GDExtensionTypeFromVariantConstructorFunc g_var_to_int = nullptr;
GDExtensionVariantFromTypeConstructorFunc g_var_from_str = nullptr;
GDExtensionVariantFromTypeConstructorFunc g_var_from_pba = nullptr;
GDExtensionTypeFromVariantConstructorFunc g_var_to_pba = nullptr;
GDExtensionVariantFromTypeConstructorFunc g_var_from_pint32 = nullptr;
GDExtensionTypeFromVariantConstructorFunc g_var_to_pint32 = nullptr;
GDExtensionVariantFromTypeConstructorFunc g_var_from_pvec2 = nullptr;
GDExtensionTypeFromVariantConstructorFunc g_var_to_pvec2 = nullptr;
GDExtensionVariantFromTypeConstructorFunc g_var_from_pcol = nullptr;
GDExtensionTypeFromVariantConstructorFunc g_var_to_pcol = nullptr;

// Immutable pre-built Dictionary keys (populated once during init before bypass activation)
bool g_keys_initialized = false;
VariantStorage g_key_format = {};
VariantStorage g_key_vertex_data = {};
VariantStorage g_key_attribute_data = {};

// Runtime status & telemetry
int32_t g_entry_called = 0;
int32_t g_get_proc_ok = 0;
int32_t g_bypass_procs_ok = 0;
int32_t g_mb_add_ok = 0;
int32_t g_mb_get_ok = 0;
int32_t g_mb_extras_ok = 0;
int32_t g_installed = 0;
int32_t g_pinned_until_exit = 0;
int32_t g_mode = 0; // 0 = passthrough, 1 = bypass
int32_t g_bypass_active = 0;
int32_t g_selftest_passed = 0;
int32_t g_selftest_fault_inject_tested = 0;
int32_t g_selftest_fault_inject_passed = 0;
int32_t g_deinit_seen = 0;
int32_t g_deinit_sidecar_written = 0;
int32_t g_status_code = 1;
uint32_t g_match_count = 0;

uint64_t g_slot_rva = 0;
uint64_t g_module_base = 0;
uint64_t g_module_size = 0;
uint64_t g_resolved_format = 0;

uint64_t g_total_ptrcalls = 0;
uint64_t g_mesh_add_calls = 0;
uint64_t g_mesh_get_calls = 0;
uint64_t g_paired_mesh_get_calls = 0;
uint64_t g_bypass_hits = 0;
uint64_t g_bypass_fallback_calls = 0;
uint64_t g_surface_count_rejects = 0;
uint64_t g_callsite_rejects = 0;
uint64_t g_arg_shape_rejects = 0;
uint64_t g_reentrancy_skips = 0;
uint32_t g_nested_mesh_get = 0;
uint64_t g_mesh_add_ret_rva = 0;
uint64_t g_mesh_add_caller_rva = 0;
uint64_t g_mesh_get_ret_rva = 0;
uint64_t g_mesh_get_caller_rva = 0;

AtomicUsHistogram g_sc_hist = {};
AtomicUsHistogram g_sw_hist = {};

wchar_t g_deinit_report_path[512] = {};

inline uint64_t addr_to_module_rva(const void* addr, uint64_t mod_base, uint64_t mod_size) {
    if (!addr || !mod_base || !mod_size) return 0;
    uintptr_t u = reinterpret_cast<uintptr_t>(addr);
    uintptr_t b = static_cast<uintptr_t>(mod_base);
    uintptr_t e = b + static_cast<uintptr_t>(mod_size);
    if (u >= b && u < e) return static_cast<uint64_t>(u - b);
    return 0;
}

inline void capture_once_u64(uint64_t* target, uint64_t val) {
    if (val == 0) return;
    if (__atomic_load_n(target, __ATOMIC_RELAXED) != 0) return;
    uint64_t expected = 0;
    __atomic_compare_exchange_n(target, &expected, val, false, __ATOMIC_RELAXED, __ATOMIC_RELAXED);
}

#ifdef __GNUC__
#define STS2_NOINLINE __attribute__((noinline))
#else
#define STS2_NOINLINE __declspec(noinline)
#endif

STS2_NOINLINE bool verify_exact_callsite_with_walk(
    const void* ret0,
    uint64_t expected_ret0_rva,
    uint64_t expected_caller_rva,
    uint64_t mod_base,
    uint64_t mod_size,
    uint64_t* out_ret0_rva,
    uint64_t* out_caller_rva) {
    uint64_t ret0_rva = addr_to_module_rva(ret0, mod_base, mod_size);
    if (out_ret0_rva) *out_ret0_rva = ret0_rva;
    if (out_caller_rva) *out_caller_rva = 0;
    if (ret0_rva == 0 || ret0_rva != expected_ret0_rva) {
        return false;
    }

    void* frames[8] = {};
    uint64_t t0 = query_qpc_now();
    USHORT count = CaptureStackBackTrace(0, 8, frames, nullptr);
    uint64_t t1 = query_qpc_now();
    if (t1 >= t0) {
        record_hist_sample(&g_sw_hist, t1 - t0);
    }

    for (USHORT i = 0; i < count; ++i) {
        uint64_t rva_i = addr_to_module_rva(frames[i], mod_base, mod_size);
        if (frames[i] == ret0 || rva_i == expected_ret0_rva) {
            if (static_cast<USHORT>(i + 1U) < count) {
                uint64_t next_rva = addr_to_module_rva(frames[i + 1U], mod_base, mod_size);
                if (out_caller_rva) *out_caller_rva = next_rva;
                return next_rva == expected_caller_rva;
            }
            return false;
        }
    }
    return false;
}

inline int64_t call_packed_size(GDExtensionPtrBuiltInMethod fn_size, const PackedStorage* p) {
    int64_t n = -1;
    fn_size(const_cast<PackedStorage*>(p), nullptr, &n, 0);
    return n;
}

inline int64_t call_packed_resize(GDExtensionPtrBuiltInMethod fn_resize, PackedStorage* p, int64_t new_size) {
    int64_t err = -1;
    const void* args[1] = { &new_size };
    fn_resize(p, args, &err, 1);
    return err;
}

inline int64_t call_array_size(const void* arr_ptr) {
    int64_t n = -1;
    g_arr_size(const_cast<void*>(arr_ptr), nullptr, &n, 0);
    return n;
}

inline bool call_array_is_empty(const void* arr_ptr) {
    uint8_t empty = 0;
    g_arr_is_empty(const_cast<void*>(arr_ptr), nullptr, &empty, 0);
    return empty != 0;
}

inline bool call_dict_is_empty(const void* dict_ptr) {
    uint8_t empty = 0;
    g_dict_is_empty(const_cast<void*>(dict_ptr), nullptr, &empty, 0);
    return empty != 0;
}

inline int64_t call_dict_size(const void* dict_ptr) {
    int64_t n = -1;
    g_dict_size(const_cast<void*>(dict_ptr), nullptr, &n, 0);
    return n;
}

inline bool call_dict_has(const void* dict_ptr, const VariantStorage* key) {
    uint8_t has = 0;
    const void* args[1] = { key };
    g_dict_has(const_cast<void*>(dict_ptr), args, &has, 1);
    return has != 0;
}

inline bool call_dict_set(void* dict_ptr, const VariantStorage* key, const VariantStorage* val) {
    uint8_t ok = 0;
    const void* args[2] = { key, val };
    g_dict_set(dict_ptr, args, &ok, 2);
    return ok != 0;
}

inline bool inspect_add_arrays_shape(const void* arrays_ptr, int64_t* out_vcount) {
    if (out_vcount) *out_vcount = 0;
    if (!arrays_ptr || !g_arr_size || !g_proc_arr_idx_const || !g_proc_var_type) return false;

    const int64_t arr_len = call_array_size(arrays_ptr);
    if (arr_len != kArrayMax) return false;

    int64_t n_pos = -1;
    int64_t n_col = -1;
    int64_t n_uv = -1;
    int64_t n_idx = -1;

    for (int64_t i = 0; i < kArrayMax; ++i) {
        GDExtensionVariantPtr elem = g_proc_arr_idx_const(arrays_ptr, i);
        if (!elem) return false;
        GDExtensionVariantType vtype = g_proc_var_type(elem);

        if (i == kArrayVertex) {
            if (vtype != GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY) return false;
            PackedStorage tmp = {};
            g_var_to_pvec2(&tmp, elem);
            n_pos = call_packed_size(g_pvec2_size, &tmp);
            g_pvec2_dtor(&tmp);
        } else if (i == kArrayColor) {
            if (vtype != GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY) return false;
            PackedStorage tmp = {};
            g_var_to_pcol(&tmp, elem);
            n_col = call_packed_size(g_pcol_size, &tmp);
            g_pcol_dtor(&tmp);
        } else if (i == kArrayTexUv) {
            if (vtype != GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY) return false;
            PackedStorage tmp = {};
            g_var_to_pvec2(&tmp, elem);
            n_uv = call_packed_size(g_pvec2_size, &tmp);
            g_pvec2_dtor(&tmp);
        } else if (i == kArrayIndex) {
            if (vtype != GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY) return false;
            PackedStorage tmp = {};
            g_var_to_pint32(&tmp, elem);
            n_idx = call_packed_size(g_pint32_size, &tmp);
            g_pint32_dtor(&tmp);
        } else {
            if (vtype != GDEXTENSION_VARIANT_TYPE_NIL) return false;
        }
    }

    if (n_pos <= 0 || n_pos > kMaxVertexCount) return false;
    if (n_col != n_pos || n_uv != n_pos) return false;
    if (n_idx <= 0) return false;
    if (out_vcount) *out_vcount = n_pos;
    return true;
}

// Local atomic Dictionary construction with strict initialized/uninitialized Variant contracts.
// On any failure, r_ret is untouched; on 100% success, r_ret is replaced via dtor + copy_ctor.
bool synthesize_surface_dict_into(
    GDExtensionTypePtr r_ret,
    uint64_t format_val,
    int64_t v_bytes,
    int64_t a_bytes,
    int fault_inject_mode) {

    if (!r_ret || !g_keys_initialized || v_bytes <= 0 || a_bytes <= 0) return false;
    if (static_cast<uint64_t>(v_bytes) > static_cast<uint64_t>(kMaxVertexCount) * kVertexStrideBytes) return false;
    if (static_cast<uint64_t>(a_bytes) > static_cast<uint64_t>(kMaxVertexCount) * kAttributeStrideBytes) return false;

    DictionaryStorage temp_dict = {};
    PackedStorage v_buf = {};
    PackedStorage a_buf = {};
    VariantStorage v_fmt = {};
    VariantStorage v_vd = {};
    VariantStorage v_ad = {};

    bool has_temp_dict = false;
    bool has_v_buf = false;
    bool has_a_buf = false;
    bool has_var_fmt = false;
    bool has_var_vd = false;
    bool has_var_ad = false;
    bool ok = false;

    g_dict_ctor_0(&temp_dict, nullptr);
    has_temp_dict = true;
    g_pba_ctor_0(&v_buf, nullptr);
    has_v_buf = true;
    g_pba_ctor_0(&a_buf, nullptr);
    has_a_buf = true;

    const int64_t req_v_bytes = (fault_inject_mode == 1) ? -1LL : v_bytes;
    if (call_packed_resize(g_pba_resize, &v_buf, req_v_bytes) != 0 || call_packed_size(g_pba_size, &v_buf) != v_bytes) {
        goto cleanup;
    }
    if (call_packed_resize(g_pba_resize, &a_buf, a_bytes) != 0 || call_packed_size(g_pba_size, &a_buf) != a_bytes) {
        goto cleanup;
    }

    {
        GDExtensionInt fmt_i64 = static_cast<GDExtensionInt>(format_val);
        g_var_from_int(&v_fmt, &fmt_i64);
        has_var_fmt = true;
        g_var_from_pba(&v_vd, &v_buf);
        has_var_vd = true;
        g_var_from_pba(&v_ad, &a_buf);
        has_var_ad = true;
    }

    if (!call_dict_set(&temp_dict, &g_key_format, &v_fmt)) {
        goto cleanup;
    }
    if (fault_inject_mode == 2) {
        g_dict_make_read_only(&temp_dict, nullptr, nullptr, 0);
    }
    if (!call_dict_set(&temp_dict, &g_key_vertex_data, &v_vd)) {
        goto cleanup;
    }
    if (!call_dict_set(&temp_dict, &g_key_attribute_data, &v_ad)) {
        goto cleanup;
    }

    // Commit atomically into caller's already-initialized Dictionary slot.
    g_dict_dtor(r_ret);
    {
        const void* copy_args[1] = { &temp_dict };
        g_dict_ctor_copy(r_ret, copy_args);
    }
    ok = true;

cleanup:
    if (has_var_ad) g_proc_var_destroy(&v_ad);
    if (has_var_vd) g_proc_var_destroy(&v_vd);
    if (has_var_fmt) g_proc_var_destroy(&v_fmt);
    if (has_a_buf) g_pba_dtor(&a_buf);
    if (has_v_buf) g_pba_dtor(&v_buf);
    if (has_temp_dict) g_dict_dtor(&temp_dict);
    return ok;
}

// Only dynamic Spine surfaces that passed the readback self-test and pairing
// checks may enter this path. Position data and material changes are untouched.
namespace attr {
using ReadBytes = const uint8_t* (*)(GDExtensionConstTypePtr, GDExtensionInt);
ReadBytes read_bytes = nullptr;
GDExtensionMethodBindPtr update = nullptr, remove_surface = nullptr, raw_add = nullptr, clear_mesh = nullptr;
TlsThreadState* owner = nullptr;
SpineAttributeHistory history = {};
uint64_t generation = 1;
uint64_t seen = 0, eligible = 0, avoided = 0;
static_assert(SpineAttributeHistory::Stride == kAttributeStrideBytes);

inline uint64_t epoch() { return __atomic_load_n(&generation, __ATOMIC_ACQUIRE); }
inline bool modifies(GDExtensionMethodBindPtr mb) {
    return mb==update || mb==g_mb_free_rid || mb==g_mb_add || mb==clear_mesh || mb==remove_surface || mb==raw_add;
}
inline void revoke() {
    __atomic_add_fetch(&generation, 1ULL, __ATOMIC_ACQ_REL);
}
bool requested() {
    // Support independent A/B checks without modifying the saved configuration.
    wchar_t mode[2] = {};
    return GetEnvironmentVariableW(L"STS2_SPINE_ATTRIBUTE_DEDUP", mode, 2) != 1 || mode[0] != L'0';
}
void activate() {
    if (read_bytes && g_pba_size && update && remove_surface && raw_add && clear_mesh && g_mb_free_rid)
        owner = get_tls_state();
}
// Called from the Spine dispatch only, with the original RenderingServer.
bool skip(TlsThreadState* tls, GDExtensionMethodBindPtr mb,
          const GDExtensionConstTypePtr* args, GDExtensionTypePtr ret) {
    // Deinitialization closes the same gate as the existing readback bypass.
    if (!modifies(mb) || !__atomic_load_n(&g_bypass_active, __ATOMIC_ACQUIRE)) return false;
    if (tls!=owner || !args || !args[0]) { revoke(); return false; }
    uint64_t rid = 0;
    std::memcpy(&rid, args[0], sizeof(rid));
    if (mb!=update) {
        history.forget(rid);
        return false;
    }
    ++seen;
    const uint64_t version = epoch();
    auto* e = history.find(rid, version);
    if (!e) return false;
    if (ret || !args[1] || !args[2] || !args[3]) { history.forget(rid); return false; }

    int64_t surface = -1, offset = -1;
    std::memcpy(&surface, args[1], sizeof(surface));
    std::memcpy(&offset, args[2], sizeof(offset));
    if (surface!=0 || offset!=0 ||
        call_packed_size(g_pba_size, static_cast<const PackedStorage*>(args[3])) != e->bytes) {
        history.forget(rid);
        return false;
    }
    ++eligible;
    // A changed payload is copied and forwarded synchronously. Any nested
    // mutation revokes the snapshot before another lookup can reuse it.
    const uint8_t* bytes = read_bytes(args[3],0);
    if (!history.unchanged(*e,bytes) || epoch()!=version) return false;
    ++avoided;
    return true;
}
} // namespace attr

void ptrcall_dispatch(
    GDExtensionMethodBindPtr p_method_bind,
    GDExtensionObjectPtr p_instance,
    const GDExtensionConstTypePtr* p_args,
    GDExtensionTypePtr r_ret) {

    GDExtensionInterfaceObjectMethodBindPtrcall orig = __atomic_load_n(&g_orig_ptrcall, __ATOMIC_ACQUIRE);
    __atomic_add_fetch(&g_total_ptrcalls, 1ULL, __ATOMIC_RELAXED);

    TlsThreadState* tls = get_tls_state();
    if (tls && tls->in_dispatch != 0) {
        tls->reentered_in_scope = 1;
        __atomic_add_fetch(&g_reentrancy_skips, 1ULL, __ATOMIC_RELAXED);
        if (p_method_bind && p_method_bind==g_mb_get) __atomic_add_fetch(&g_nested_mesh_get,1U,__ATOMIC_RELAXED);
        if (attr::owner && p_instance==g_rs_singleton && attr::modifies(p_method_bind)) attr::revoke();
        clear_tls_pair(tls);
        if (orig) orig(p_method_bind, p_instance, p_args, r_ret);
        return;
    }
    if (tls) {
        tls->reentered_in_scope = 0;
        tls->in_dispatch = 1;
    }

    if (p_instance==g_rs_singleton && attr::owner && orig && attr::skip(tls,p_method_bind,p_args,r_ret)) {
        clear_tls_pair(tls);
        tls->reentered_in_scope = 0;
        tls->in_dispatch = 0;
        return;
    }

    GDExtensionMethodBindPtr mb_add = __atomic_load_n(&g_mb_add, __ATOMIC_ACQUIRE);
    GDExtensionMethodBindPtr mb_get = __atomic_load_n(&g_mb_get, __ATOMIC_ACQUIRE);
    const int32_t mode = __atomic_load_n(&g_mode, __ATOMIC_ACQUIRE);

    if (p_method_bind && p_method_bind == mb_add) {
        clear_tls_pair(tls);
        __atomic_add_fetch(&g_mesh_add_calls, 1ULL, __ATOMIC_RELAXED);

        const void* ret0 = __builtin_return_address(0);
        const uint64_t mod_base = __atomic_load_n(&g_module_base, __ATOMIC_ACQUIRE);
        const uint64_t mod_size = __atomic_load_n(&g_module_size, __ATOMIC_ACQUIRE);

        uint64_t rid = 0;
        if (p_args && p_args[0]) {
            std::memcpy(&rid, p_args[0], sizeof(rid));
        }

        uint64_t obs_ret0 = 0;
        uint64_t obs_caller = 0;
        bool callsite_ok = verify_exact_callsite_with_walk(
            ret0, kAddRet0Rva, kAddCallerRva, mod_base, mod_size, &obs_ret0, &obs_caller);
        capture_once_u64(&g_mesh_add_ret_rva, obs_ret0);
        capture_once_u64(&g_mesh_add_caller_rva, obs_caller);
        if (!callsite_ok) {
            __atomic_add_fetch(&g_callsite_rejects, 1ULL, __ATOMIC_RELAXED);
        }

        const bool rs_ok = (p_instance != nullptr) && (p_instance == __atomic_load_n(&g_rs_singleton, __ATOMIC_ACQUIRE));
        bool eligible = (rid != 0ULL) && rs_ok && callsite_ok;
        int64_t vcount = 0;

        if (eligible && mode == 1) {
            bool shape_ok = false;
            if (p_args && p_args[1] && p_args[2] && p_args[3] && p_args[4] && p_args[5]) {
                int64_t prim = -1;
                uint64_t compress = 0;
                std::memcpy(&prim, p_args[1], sizeof(prim));
                std::memcpy(&compress, p_args[5], sizeof(compress));
                if (prim == kPrimitiveTriangles &&
                    compress == kArrayFlagUseDynamicUpdate &&
                    call_array_is_empty(p_args[3]) &&
                    call_dict_is_empty(p_args[4])) {
                    shape_ok = inspect_add_arrays_shape(p_args[2], &vcount);
                }
            }
            if (!shape_ok) {
                eligible = false;
                __atomic_add_fetch(&g_arg_shape_rejects, 1ULL, __ATOMIC_RELAXED);
            }
        }

        // Invoke original mesh_add_surface_from_arrays FIRST; establish pairing only after return.
        if (orig) {
            orig(p_method_bind, p_instance, p_args, r_ret);
        }
        const bool reentered = (tls != nullptr) && (tls->reentered_in_scope != 0);
        if (tls && eligible && !reentered) {
            tls->last_mesh_rid = rid;
            tls->last_vertex_count = vcount;
            tls->last_was_add = 1;
        } else {
            clear_tls_pair(tls);
        }
        if (tls) {
            tls->reentered_in_scope = 0;
            tls->in_dispatch = 0;
        }
        return;
    }

    if (p_method_bind && p_method_bind == mb_get) {
        const uint8_t was_add = tls ? tls->last_was_add : 0;
        const uint64_t paired_rid = tls ? tls->last_mesh_rid : 0ULL;
        const int64_t paired_vcount = tls ? tls->last_vertex_count : 0LL;
        clear_tls_pair(tls);

        __atomic_add_fetch(&g_mesh_get_calls, 1ULL, __ATOMIC_RELAXED);

        const void* ret0 = __builtin_return_address(0);
        const uint64_t mod_base = __atomic_load_n(&g_module_base, __ATOMIC_ACQUIRE);
        const uint64_t mod_size = __atomic_load_n(&g_module_size, __ATOMIC_ACQUIRE);

        uint64_t rid = 0;
        int64_t surface = -1;
        if (p_args && p_args[0] && p_args[1]) {
            std::memcpy(&rid, p_args[0], sizeof(rid));
            std::memcpy(&surface, p_args[1], sizeof(surface));
        }

        uint64_t obs_ret0 = 0;
        uint64_t obs_caller = 0;
        bool callsite_ok = verify_exact_callsite_with_walk(
            ret0, kGetRet0Rva, kGetCallerRva, mod_base, mod_size, &obs_ret0, &obs_caller);
        capture_once_u64(&g_mesh_get_ret_rva, obs_ret0);
        capture_once_u64(&g_mesh_get_caller_rva, obs_caller);
        if (!callsite_ok) {
            __atomic_add_fetch(&g_callsite_rejects, 1ULL, __ATOMIC_RELAXED);
        }

        const bool rs_ok = (p_instance != nullptr) && (p_instance == __atomic_load_n(&g_rs_singleton, __ATOMIC_ACQUIRE));
        const bool is_paired = (was_add != 0) && (surface == 0LL) && (rid != 0ULL) && (rid == paired_rid) && rs_ok && callsite_ok;
        if (is_paired) {
            __atomic_add_fetch(&g_paired_mesh_get_calls, 1ULL, __ATOMIC_RELAXED);
        }

        if (is_paired && __atomic_load_n(&g_bypass_active, __ATOMIC_ACQUIRE) != 0) {
            bool synthesized = false;
            if (r_ret != nullptr && paired_vcount > 0 && paired_vcount <= kMaxVertexCount) {
                int64_t surf_count = 0;
                const void* sc_args[1] = { &rid };
                GDExtensionMethodBindPtr mb_sc = __atomic_load_n(&g_mb_surface_count, __ATOMIC_ACQUIRE);
                if (orig && mb_sc) {
                    uint64_t t0 = query_qpc_now();
                    orig(mb_sc, p_instance, sc_args, &surf_count);
                    uint64_t t1 = query_qpc_now();
                    if (t1 >= t0) record_hist_sample(&g_sc_hist, t1 - t0);
                }

                const bool reentered = (tls != nullptr) && (tls->reentered_in_scope != 0);
                if (reentered) {
                    // Reentrancy during surface_count query invalidates bypass synthesis for this call.
                } else if (surf_count != 1LL) {
                    __atomic_add_fetch(&g_surface_count_rejects, 1ULL, __ATOMIC_RELAXED);
                } else {
                    const uint64_t fmt = __atomic_load_n(&g_resolved_format, __ATOMIC_ACQUIRE);
                    const int64_t v_bytes = paired_vcount * static_cast<int64_t>(kVertexStrideBytes);
                    const int64_t a_bytes = paired_vcount * static_cast<int64_t>(kAttributeStrideBytes);
                    if (synthesize_surface_dict_into(r_ret, fmt, v_bytes, a_bytes, 0)) {
                        __atomic_add_fetch(&g_bypass_hits, 1ULL, __ATOMIC_RELAXED);
                        if (tls && tls==attr::owner) attr::history.attach(paired_rid,attr::epoch(),paired_vcount);
                        synthesized = true;
                    }
                }
            }
            if (synthesized) {
                if (tls) {
                    tls->reentered_in_scope = 0;
                    tls->in_dispatch = 0;
                }
                return;
            }
            __atomic_add_fetch(&g_bypass_fallback_calls, 1ULL, __ATOMIC_RELAXED);
        }

        if (orig) {
            orig(p_method_bind, p_instance, p_args, r_ret);
        }
        if (tls) {
            tls->reentered_in_scope = 0;
            tls->in_dispatch = 0;
        }
        return;
    }

    clear_tls_pair(tls);
    if (orig) {
        orig(p_method_bind, p_instance, p_args, r_ret);
    }
    if (tls) {
        tls->reentered_in_scope = 0;
        tls->in_dispatch = 0;
    }
}

inline void append_raw_str(char* buf, size_t cap, size_t* pos, const char* s) {
    if (!buf || !pos || !s) return;
    while (*s && *pos + 1 < cap) {
        buf[(*pos)++] = *s++;
    }
    buf[*pos] = '\0';
}

inline void append_raw_u64(char* buf, size_t cap, size_t* pos, uint64_t v) {
    char tmp[24];
    size_t n = 0;
    if (v == 0) {
        tmp[n++] = '0';
    } else {
        while (v > 0 && n < sizeof(tmp)) {
            tmp[n++] = static_cast<char>('0' + (v % 10ULL));
            v /= 10ULL;
        }
    }
    while (n > 0 && *pos + 1 < cap) {
        buf[(*pos)++] = tmp[--n];
    }
    buf[*pos] = '\0';
}

inline void append_raw_i32(char* buf, size_t cap, size_t* pos, int32_t v) {
    if (v < 0) {
        append_raw_str(buf, cap, pos, "-");
        uint64_t mag = static_cast<uint64_t>(-static_cast<int64_t>(v));
        append_raw_u64(buf, cap, pos, mag);
    } else {
        append_raw_u64(buf, cap, pos, static_cast<uint64_t>(v));
    }
}

void write_deinit_sidecar_if_configured(GDExtensionInitializationLevel level) {
    if (g_deinit_report_path[0] == L'\0') return;
    HANDLE hFile = CreateFileW(
        g_deinit_report_path,
        GENERIC_WRITE,
        FILE_SHARE_READ,
        nullptr,
        CREATE_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) return;

    char json[1024];
    size_t pos = 0;
    json[0] = '\0';
    append_raw_str(json, sizeof(json), &pos, "{\n  \"deinitSeen\": ");
    append_raw_i32(json, sizeof(json), &pos, __atomic_load_n(&g_deinit_seen, __ATOMIC_ACQUIRE));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"deinitLevel\": ");
    append_raw_i32(json, sizeof(json), &pos, static_cast<int32_t>(level));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"bypassActive\": ");
    append_raw_i32(json, sizeof(json), &pos, __atomic_load_n(&g_bypass_active, __ATOMIC_ACQUIRE));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"mode\": ");
    append_raw_i32(json, sizeof(json), &pos, __atomic_load_n(&g_mode, __ATOMIC_ACQUIRE));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"totalPtrcalls\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_total_ptrcalls, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"meshAddCalls\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_mesh_add_calls, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"meshGetCalls\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_mesh_get_calls, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"nestedMeshGets\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_nested_mesh_get, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"pairedMeshGetCalls\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_paired_mesh_get_calls, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"bypassHits\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_bypass_hits, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, ",\n  \"bypassFallbackCalls\": ");
    append_raw_u64(json, sizeof(json), &pos, __atomic_load_n(&g_bypass_fallback_calls, __ATOMIC_RELAXED));
    append_raw_str(json, sizeof(json), &pos, "\n}\n");

    DWORD written = 0;
    if (WriteFile(hFile, json, static_cast<DWORD>(pos), &written, nullptr) && written == static_cast<DWORD>(pos)) {
        __atomic_store_n(&g_deinit_sidecar_written, 1, __ATOMIC_RELEASE);
    }
    CloseHandle(hFile);
}

void on_initialize(void*, GDExtensionInitializationLevel) {}

void on_deinitialize(void*, GDExtensionInitializationLevel level) {
    // Always disable bypass IMMEDIATELY at start of deinitialization regardless of level.
    __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);
    attr::revoke();
    __atomic_add_fetch(&g_deinit_seen, 1, __ATOMIC_RELEASE);
    if (level == GDEXTENSION_INITIALIZATION_SCENE) {
        write_deinit_sidecar_if_configured(level);
    }
}

inline GDExtensionMethodBindPtr get_mb(GDExtensionPtrDestructor sn_dtor, const StringNameStorage* sn_rs, const char* method_name, GDExtensionInt hash) {
    StringNameStorage sn_m = {};
    g_proc_sn_latin1(&sn_m, method_name, 0);
    GDExtensionMethodBindPtr mb = g_proc_get_method_bind(sn_rs, &sn_m, hash);
    sn_dtor(&sn_m);
    return mb;
}

inline GDExtensionPtrBuiltInMethod get_builtin(
    GDExtensionPtrDestructor sn_dtor,
    GDExtensionVariantType vtype,
    const char* method_name,
    GDExtensionInt hash) {
    StringNameStorage sn_m = {};
    g_proc_sn_latin1(&sn_m, method_name, 0);
    GDExtensionPtrBuiltInMethod fn = g_proc_get_builtin(vtype, &sn_m, hash);
    sn_dtor(&sn_m);
    return fn;
}

inline bool resolve_rs_and_builtins() {
    if (!g_proc_get_method_bind || !g_proc_sn_latin1 || !g_proc_get_destructor || !g_fn_get_singleton) return false;
    GDExtensionPtrDestructor sn_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_STRING_NAME);
    if (!sn_dtor) return false;

    StringNameStorage sn_rs = {};
    g_proc_sn_latin1(&sn_rs, "RenderingServer", 0);
    GDExtensionObjectPtr rs_obj = g_fn_get_singleton(&sn_rs);

    GDExtensionMethodBindPtr mb_add = get_mb(sn_dtor, &sn_rs, "mesh_add_surface_from_arrays", kHashMeshAddSurfaceFromArrays);
    GDExtensionMethodBindPtr mb_get = get_mb(sn_dtor, &sn_rs, "mesh_get_surface", kHashMeshGetSurface);
    GDExtensionMethodBindPtr mb_create = get_mb(sn_dtor, &sn_rs, "mesh_create", kHashMeshCreate);
    GDExtensionMethodBindPtr mb_free = get_mb(sn_dtor, &sn_rs, "free_rid", kHashFreeRid);
    GDExtensionMethodBindPtr mb_sc = get_mb(sn_dtor, &sn_rs, "mesh_get_surface_count", kHashMeshGetSurfaceCount);
    GDExtensionMethodBindPtr mb_off = get_mb(sn_dtor, &sn_rs, "mesh_surface_get_format_offset", kHashMeshGetFormatOffset);
    GDExtensionMethodBindPtr mb_vs = get_mb(sn_dtor, &sn_rs, "mesh_surface_get_format_vertex_stride", kHashMeshGetFormatStride);
    GDExtensionMethodBindPtr mb_as = get_mb(sn_dtor, &sn_rs, "mesh_surface_get_format_attribute_stride", kHashMeshGetFormatStride);
    attr::update = get_mb(sn_dtor,&sn_rs,"mesh_surface_update_attribute_region",2900195149LL);
    attr::raw_add = get_mb(sn_dtor,&sn_rs,"mesh_add_surface",1217542888LL);
    attr::remove_surface = get_mb(sn_dtor,&sn_rs,"mesh_surface_remove",3411492887LL);
    attr::clear_mesh = get_mb(sn_dtor,&sn_rs,"mesh_clear",2722037293LL);
    sn_dtor(&sn_rs);

    __atomic_store_n(&g_rs_singleton, rs_obj, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_add, mb_add, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_get, mb_get, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_mesh_create, mb_create, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_free_rid, mb_free, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_surface_count, mb_sc, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_fmt_offset, mb_off, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_fmt_vstride, mb_vs, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_fmt_astride, mb_as, __ATOMIC_RELEASE);

    __atomic_store_n(&g_mb_add_ok, mb_add ? 1 : 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_get_ok, mb_get ? 1 : 0, __ATOMIC_RELEASE);
    const bool extras_ok = rs_obj && mb_create && mb_free && mb_sc && mb_off && mb_vs && mb_as;
    __atomic_store_n(&g_mb_extras_ok, extras_ok ? 1 : 0, __ATOMIC_RELEASE);

    if (__atomic_load_n(&g_bypass_procs_ok, __ATOMIC_ACQUIRE) != 0) {
        g_dict_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_DICTIONARY, 0);
        g_dict_ctor_copy = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_DICTIONARY, 1);
        g_dict_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_DICTIONARY);
        g_dict_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_DICTIONARY, "size", kHashBuiltinSize);
        g_dict_is_empty = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_DICTIONARY, "is_empty", kHashBuiltinIsEmpty);
        g_dict_has = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_DICTIONARY, "has", kHashDictHas);
        g_dict_set = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_DICTIONARY, "set", kHashDictSet);
        g_dict_make_read_only = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_DICTIONARY, "make_read_only", kHashDictMakeReadOnly);

        g_arr_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_ARRAY, 0);
        g_arr_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_ARRAY);
        g_arr_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_ARRAY, "size", kHashBuiltinSize);
        g_arr_is_empty = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_ARRAY, "is_empty", kHashBuiltinIsEmpty);
        g_arr_resize = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_ARRAY, "resize", kHashBuiltinResize);
        g_arr_set = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_ARRAY, "set", kHashArraySet);

        g_pba_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY, 0);
        g_pba_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY);
        g_pba_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY, "size", kHashBuiltinSize);
        g_pba_resize = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY, "resize", kHashBuiltinResize);

        g_pint32_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY, 0);
        g_pint32_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY);
        g_pint32_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY, "size", kHashBuiltinSize);
        g_pint32_resize = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY, "resize", kHashBuiltinResize);

        g_pvec2_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY, 0);
        g_pvec2_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY);
        g_pvec2_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY, "size", kHashBuiltinSize);
        g_pvec2_resize = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY, "resize", kHashBuiltinResize);

        g_pcol_ctor_0 = g_proc_get_ctor(GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY, 0);
        g_pcol_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY);
        g_pcol_size = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY, "size", kHashBuiltinSize);
        g_pcol_resize = get_builtin(sn_dtor, GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY, "resize", kHashBuiltinResize);

        g_str_dtor = g_proc_get_destructor(GDEXTENSION_VARIANT_TYPE_STRING);

        g_var_from_int = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_INT);
        g_var_to_int = g_proc_get_to_var(GDEXTENSION_VARIANT_TYPE_INT);
        g_var_from_str = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_STRING);
        g_var_from_pba = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY);
        g_var_to_pba = g_proc_get_to_var(GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY);
        g_var_from_pint32 = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY);
        g_var_to_pint32 = g_proc_get_to_var(GDEXTENSION_VARIANT_TYPE_PACKED_INT32_ARRAY);
        g_var_from_pvec2 = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY);
        g_var_to_pvec2 = g_proc_get_to_var(GDEXTENSION_VARIANT_TYPE_PACKED_VECTOR2_ARRAY);
        g_var_from_pcol = g_proc_get_from_var(GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY);
        g_var_to_pcol = g_proc_get_to_var(GDEXTENSION_VARIANT_TYPE_PACKED_COLOR_ARRAY);
    }

    return (mb_add != nullptr) && (mb_get != nullptr);
}

inline bool are_bypass_bindings_complete() {
    if (__atomic_load_n(&g_bypass_procs_ok, __ATOMIC_ACQUIRE) == 0) return false;
    if (__atomic_load_n(&g_mb_extras_ok, __ATOMIC_ACQUIRE) == 0) return false;
    return g_dict_ctor_0 && g_dict_ctor_copy && g_dict_dtor && g_dict_size &&
           g_dict_is_empty && g_dict_has && g_dict_set && g_dict_make_read_only &&
           g_arr_ctor_0 && g_arr_dtor && g_arr_size && g_arr_is_empty && g_arr_resize && g_arr_set &&
           g_pba_ctor_0 && g_pba_dtor && g_pba_size && g_pba_resize &&
           g_pint32_ctor_0 && g_pint32_dtor && g_pint32_size && g_pint32_resize &&
           g_pvec2_ctor_0 && g_pvec2_dtor && g_pvec2_size && g_pvec2_resize &&
           g_pcol_ctor_0 && g_pcol_dtor && g_pcol_size && g_pcol_resize &&
           g_str_dtor &&
           g_var_from_int && g_var_to_int && g_var_from_str &&
           g_var_from_pba && g_var_to_pba &&
           g_var_from_pint32 && g_var_to_pint32 &&
           g_var_from_pvec2 && g_var_to_pvec2 &&
           g_var_from_pcol && g_var_to_pcol;
}

inline void make_string_variant(VariantStorage* out_var, const char* ascii) {
    StringStorage s = {};
    g_proc_str_latin1(&s, ascii);
    g_var_from_str(out_var, &s);
    g_str_dtor(&s);
}

inline void ensure_static_keys_initialized() {
    if (g_keys_initialized) return;
    make_string_variant(&g_key_format, "format");
    make_string_variant(&g_key_vertex_data, "vertex_data");
    make_string_variant(&g_key_attribute_data, "attribute_data");
    g_keys_initialized = true;
}

inline bool read_dict_i64(const void* dict_ptr, const VariantStorage* key, int64_t* out_val) {
    if (!call_dict_has(dict_ptr, key)) return false;
    GDExtensionVariantPtr vp = g_proc_dict_idx_const(dict_ptr, key);
    if (!vp || g_proc_var_type(vp) != GDEXTENSION_VARIANT_TYPE_INT) return false;
    GDExtensionInt v = 0;
    g_var_to_int(&v, vp);
    *out_val = v;
    return true;
}

inline bool read_dict_pba_size(const void* dict_ptr, const VariantStorage* key, int64_t* out_size) {
    if (!call_dict_has(dict_ptr, key)) return false;
    GDExtensionVariantPtr vp = g_proc_dict_idx_const(dict_ptr, key);
    if (!vp || g_proc_var_type(vp) != GDEXTENSION_VARIANT_TYPE_PACKED_BYTE_ARRAY) return false;
    PackedStorage tmp = {};
    g_var_to_pba(&tmp, vp);
    *out_size = call_packed_size(g_pba_size, &tmp);
    g_pba_dtor(&tmp);
    return true;
}

bool create_and_add_probe_mesh(
    GDExtensionInterfaceObjectMethodBindPtrcall orig_fn,
    int64_t vcount,
    int64_t icount,
    uint64_t* out_rid) {

    *out_rid = 0ULL;
    PackedStorage pos = {};
    PackedStorage uvs = {};
    PackedStorage col = {};
    PackedStorage idx = {};
    ArrayStorage arrays = {};
    ArrayStorage blend_shapes = {};
    DictionaryStorage lods = {};
    VariantStorage v_pos = {};
    VariantStorage v_col = {};
    VariantStorage v_uv = {};
    VariantStorage v_idx = {};

    bool has_v_pos = false, has_v_col = false, has_v_uv = false, has_v_idx = false;
    bool ok = false;
    uint64_t rid = 0ULL;

    g_pvec2_ctor_0(&pos, nullptr);
    g_pvec2_ctor_0(&uvs, nullptr);
    g_pcol_ctor_0(&col, nullptr);
    g_pint32_ctor_0(&idx, nullptr);
    g_arr_ctor_0(&arrays, nullptr);
    g_arr_ctor_0(&blend_shapes, nullptr);
    g_dict_ctor_0(&lods, nullptr);

    if (call_packed_resize(g_pvec2_resize, &pos, vcount) != 0 || call_packed_size(g_pvec2_size, &pos) != vcount) goto cleanup;
    if (call_packed_resize(g_pvec2_resize, &uvs, vcount) != 0 || call_packed_size(g_pvec2_size, &uvs) != vcount) goto cleanup;
    if (call_packed_resize(g_pcol_resize, &col, vcount) != 0 || call_packed_size(g_pcol_size, &col) != vcount) goto cleanup;
    if (call_packed_resize(g_pint32_resize, &idx, icount) != 0 || call_packed_size(g_pint32_size, &idx) != icount) goto cleanup;

    for (int64_t i = 0; i < vcount; ++i) {
        float* pv = reinterpret_cast<float*>(g_proc_pvec2_idx(&pos, i));
        float* uv = reinterpret_cast<float*>(g_proc_pvec2_idx(&uvs, i));
        float* cv = reinterpret_cast<float*>(g_proc_pcol_idx(&col, i));
        if (!pv || !uv || !cv) goto cleanup;
        pv[0] = static_cast<float>(i % 3);
        pv[1] = static_cast<float>((i + 1) % 2);
        uv[0] = 0.5f;
        uv[1] = 0.5f;
        cv[0] = 1.0f;
        cv[1] = 1.0f;
        cv[2] = 1.0f;
        cv[3] = 1.0f;
    }
    for (int64_t i = 0; i < icount; ++i) {
        int32_t* ip = g_proc_pint32_idx(&idx, i);
        if (!ip) goto cleanup;
        *ip = static_cast<int32_t>(i % vcount);
    }

    {
        int64_t err = -1;
        int64_t new_len = kArrayMax;
        const void* resize_args[1] = { &new_len };
        g_arr_resize(&arrays, resize_args, &err, 1);
        if (err != 0 || call_array_size(&arrays) != kArrayMax) goto cleanup;
    }

    g_var_from_pvec2(&v_pos, &pos); has_v_pos = true;
    g_var_from_pcol(&v_col, &col); has_v_col = true;
    g_var_from_pvec2(&v_uv, &uvs); has_v_uv = true;
    g_var_from_pint32(&v_idx, &idx); has_v_idx = true;

    {
        int64_t slot0 = kArrayVertex, slot3 = kArrayColor, slot4 = kArrayTexUv, slot12 = kArrayIndex;
        const void* a0[2] = { &slot0, &v_pos }; g_arr_set(&arrays, a0, nullptr, 2);
        const void* a3[2] = { &slot3, &v_col }; g_arr_set(&arrays, a3, nullptr, 2);
        const void* a4[2] = { &slot4, &v_uv }; g_arr_set(&arrays, a4, nullptr, 2);
        const void* a12[2] = { &slot12, &v_idx }; g_arr_set(&arrays, a12, nullptr, 2);
    }

    orig_fn(g_mb_mesh_create, g_rs_singleton, nullptr, &rid);
    if (rid == 0ULL) goto cleanup;

    {
        int64_t prim = kPrimitiveTriangles;
        uint64_t compress = kArrayFlagUseDynamicUpdate;
        const void* add_args[6] = { &rid, &prim, &arrays, &blend_shapes, &lods, &compress };
        orig_fn(g_mb_add, g_rs_singleton, add_args, nullptr);
    }

    {
        int64_t sc = 0;
        const void* sc_args[1] = { &rid };
        orig_fn(g_mb_surface_count, g_rs_singleton, sc_args, &sc);
        if (sc != 1LL) goto cleanup;
    }

    *out_rid = rid;
    rid = 0ULL; // ownership transferred to caller
    ok = true;

cleanup:
    if (rid != 0ULL && g_mb_free_rid) {
        const void* free_args[1] = { &rid };
        orig_fn(g_mb_free_rid, g_rs_singleton, free_args, nullptr);
    }
    if (has_v_idx) g_proc_var_destroy(&v_idx);
    if (has_v_uv) g_proc_var_destroy(&v_uv);
    if (has_v_col) g_proc_var_destroy(&v_col);
    if (has_v_pos) g_proc_var_destroy(&v_pos);
    g_dict_dtor(&lods);
    g_arr_dtor(&blend_shapes);
    g_arr_dtor(&arrays);
    g_pint32_dtor(&idx);
    g_pcol_dtor(&col);
    g_pvec2_dtor(&uvs);
    g_pvec2_dtor(&pos);
    return ok;
}

int32_t run_bypass_startup_selftest(GDExtensionInterfaceObjectMethodBindPtrcall orig_fn, bool run_fault_inject) {
    if (!orig_fn || !g_rs_singleton || !are_bypass_bindings_complete()) return -40;
    ensure_static_keys_initialized();

    static const int64_t kProbeVerts[3] = { 3LL, 64LL, 65537LL };
    static const int64_t kProbeIdx[3] = { 3LL, 96LL, 3LL };
    uint64_t resolved_fmt = 0ULL;

    for (size_t s = 0; s < 3; ++s) {
        const int64_t v = kProbeVerts[s];
        const int64_t ic = kProbeIdx[s];
        uint64_t rid = 0ULL;
        if (!create_and_add_probe_mesh(orig_fn, v, ic, &rid)) {
            return -41;
        }

        DictionaryStorage surf = {};
        g_dict_ctor_0(&surf, nullptr);
        int64_t surf_idx = 0;
        const void* get_args[2] = { &rid, &surf_idx };
        orig_fn(g_mb_get, g_rs_singleton, get_args, &surf);

        const void* free_args[1] = { &rid };
        orig_fn(g_mb_free_rid, g_rs_singleton, free_args, nullptr);

        int64_t fmt_i64 = 0;
        int64_t vd_size = -1;
        int64_t ad_size = -1;
        bool read_ok = read_dict_i64(&surf, &g_key_format, &fmt_i64) &&
                       read_dict_pba_size(&surf, &g_key_vertex_data, &vd_size) &&
                       read_dict_pba_size(&surf, &g_key_attribute_data, &ad_size);
        g_dict_dtor(&surf);
        if (!read_ok) return -42;

        uint64_t fmt = static_cast<uint64_t>(fmt_i64);
        if ((fmt & ~kArrayFlagFormatVersionMask) != kExpectedBaseFormat) {
            return -43;
        }
        if (s == 0) {
            resolved_fmt = fmt;
        } else if (fmt != resolved_fmt) {
            return -44;
        }

        int64_t vstride = -1, astride = -1, off_v = -1, off_c = -1, off_uv = -1;
        int64_t fmt_arg = static_cast<int64_t>(fmt);
        int64_t vc_arg = v;
        int64_t av = kArrayVertex, ac = kArrayColor, auv = kArrayTexUv;

        const void* vs_args[2] = { &fmt_arg, &vc_arg };
        orig_fn(g_mb_fmt_vstride, g_rs_singleton, vs_args, &vstride);
        orig_fn(g_mb_fmt_astride, g_rs_singleton, vs_args, &astride);
        const void* ov_args[3] = { &fmt_arg, &vc_arg, &av };
        orig_fn(g_mb_fmt_offset, g_rs_singleton, ov_args, &off_v);
        const void* oc_args[3] = { &fmt_arg, &vc_arg, &ac };
        orig_fn(g_mb_fmt_offset, g_rs_singleton, oc_args, &off_c);
        const void* ou_args[3] = { &fmt_arg, &vc_arg, &auv };
        orig_fn(g_mb_fmt_offset, g_rs_singleton, ou_args, &off_uv);

        if (vstride != static_cast<int64_t>(kVertexStrideBytes) ||
            astride != static_cast<int64_t>(kAttributeStrideBytes) ||
            off_v != 0LL || off_c != 0LL || off_uv != 4LL ||
            vd_size != v * static_cast<int64_t>(kVertexStrideBytes) ||
            ad_size != v * static_cast<int64_t>(kAttributeStrideBytes)) {
            return -45;
        }
    }

    // Verify clean local Dictionary synthesis round-trip on real Godot Variant/Dictionary objects
    {
        DictionaryStorage clean_dict = {};
        g_dict_ctor_0(&clean_dict, nullptr);
        bool syn_ok = synthesize_surface_dict_into(&clean_dict, resolved_fmt, 64LL * 8LL, 64LL * 12LL, 0);
        int64_t fmt_check = 0, vd_check = -1, ad_check = -1;
        int64_t dsz = call_dict_size(&clean_dict);
        bool ver_ok = syn_ok && dsz == 3LL &&
                      read_dict_i64(&clean_dict, &g_key_format, &fmt_check) &&
                      fmt_check == static_cast<int64_t>(resolved_fmt) &&
                      read_dict_pba_size(&clean_dict, &g_key_vertex_data, &vd_check) &&
                      vd_check == 64LL * 8LL &&
                      read_dict_pba_size(&clean_dict, &g_key_attribute_data, &ad_check) &&
                      ad_check == 64LL * 12LL;
        g_dict_dtor(&clean_dict);
        if (!ver_ok) return -46;
    }

    if (run_fault_inject) {
        __atomic_store_n(&g_selftest_fault_inject_tested, 1, __ATOMIC_RELEASE);
        __atomic_store_n(&g_selftest_fault_inject_passed, 0, __ATOMIC_RELEASE);

        uint64_t probe_rid = 0ULL;
        if (!create_and_add_probe_mesh(orig_fn, 3LL, 3LL, &probe_rid)) {
            return -47;
        }

        VariantStorage key_sent = {};
        VariantStorage val_sent = {};
        make_string_variant(&key_sent, "__sts2_sentinel");
        GDExtensionInt sent_num = 12345LL;
        g_var_from_int(&val_sent, &sent_num);

        bool inject_ok = true;
        for (int mode_id = 1; mode_id <= 2; ++mode_id) {
            DictionaryStorage test_ret = {};
            g_dict_ctor_0(&test_ret, nullptr);
            if (!call_dict_set(&test_ret, &key_sent, &val_sent)) {
                g_dict_dtor(&test_ret);
                inject_ok = false;
                break;
            }

            // Fault inject: 1=resize(-1) failure, 2=make_read_only partial Dictionary::set failure
            bool syn_res = synthesize_surface_dict_into(&test_ret, resolved_fmt, 24LL, 36LL, mode_id);
            int64_t sent_after = 0;
            bool slot_intact = (!syn_res) &&
                               (call_dict_size(&test_ret) == 1LL) &&
                               read_dict_i64(&test_ret, &key_sent, &sent_after) &&
                               (sent_after == 12345LL) &&
                               (!call_dict_has(&test_ret, &g_key_format));
            if (!slot_intact) {
                g_dict_dtor(&test_ret);
                inject_ok = false;
                break;
            }

            // Now invoke real orig_fn ONCE and verify test_ret receives valid Godot surface dictionary.
            int64_t sidx = 0;
            const void* get_args[2] = { &probe_rid, &sidx };
            orig_fn(g_mb_get, g_rs_singleton, get_args, &test_ret);

            int64_t fb_fmt = 0, fb_vd = -1, fb_ad = -1;
            bool fb_ok = (call_dict_size(&test_ret) >= 3LL) &&
                         (!call_dict_has(&test_ret, &key_sent)) &&
                         read_dict_i64(&test_ret, &g_key_format, &fb_fmt) &&
                         (fb_fmt == static_cast<int64_t>(resolved_fmt)) &&
                         read_dict_pba_size(&test_ret, &g_key_vertex_data, &fb_vd) &&
                         (fb_vd == 24LL) &&
                         read_dict_pba_size(&test_ret, &g_key_attribute_data, &fb_ad) &&
                         (fb_ad == 36LL);
            g_dict_dtor(&test_ret);
            if (!fb_ok) {
                inject_ok = false;
                break;
            }
        }

        const void* free_args[1] = { &probe_rid };
        orig_fn(g_mb_free_rid, g_rs_singleton, free_args, nullptr);
        g_proc_var_destroy(&val_sent);
        g_proc_var_destroy(&key_sent);

        if (!inject_ok) {
            return -48;
        }
        __atomic_store_n(&g_selftest_fault_inject_passed, 1, __ATOMIC_RELEASE);
    }

    __atomic_store_n(&g_resolved_format, resolved_fmt, __ATOMIC_RELEASE);
    __atomic_store_n(&g_selftest_passed, 1, __ATOMIC_RELEASE);
    return 0;
}

uint32_t g_selftest_orig_calls = 0;
uint32_t g_selftest_reentrant_mb_add_calls = 0;
uint32_t g_selftest_reentrant_mb_get_calls = 0;
uint32_t g_selftest_reentrant_saw_taint = 0;
void synthetic_orig_ptrcall(
    GDExtensionMethodBindPtr p_method_bind,
    GDExtensionObjectPtr p_instance,
    const GDExtensionConstTypePtr* p_args,
    GDExtensionTypePtr r_ret) {
    (void)p_method_bind;
    (void)p_instance;
    __atomic_add_fetch(&g_selftest_orig_calls, 1U, __ATOMIC_RELAXED);
    if (r_ret && p_args && p_args[0]) {
        uint64_t v = 0;
        std::memcpy(&v, p_args[0], sizeof(v));
        uint64_t echo = v ^ 0xA55A5AA500000001ULL;
        std::memcpy(r_ret, &echo, sizeof(echo));
    }
}

void synthetic_reentrant_orig_ptrcall(
    GDExtensionMethodBindPtr p_method_bind,
    GDExtensionObjectPtr p_instance,
    const GDExtensionConstTypePtr* p_args,
    GDExtensionTypePtr r_ret) {
    synthetic_orig_ptrcall(p_method_bind, p_instance, p_args, r_ret);
    if (p_method_bind == __atomic_load_n(&g_mb_add, __ATOMIC_ACQUIRE)) {
        __atomic_add_fetch(&g_selftest_reentrant_mb_add_calls, 1U, __ATOMIC_RELAXED);
        GDExtensionMethodBindPtr mb_other = reinterpret_cast<GDExtensionMethodBindPtr>(0x3099ULL);
        ptrcall_dispatch(mb_other, p_instance, nullptr, nullptr);
        TlsThreadState* tls = get_tls_state();
        if (tls && tls->reentered_in_scope != 0 && tls->in_dispatch != 0) {
            __atomic_store_n(&g_selftest_reentrant_saw_taint, 1U, __ATOMIC_RELAXED);
        }
    } else if (p_method_bind == __atomic_load_n(&g_mb_get, __ATOMIC_ACQUIRE)) {
        __atomic_add_fetch(&g_selftest_reentrant_mb_get_calls, 1U, __ATOMIC_RELAXED);
    }
}

void reset_poc_runtime_state() {
    __atomic_store_n(&g_orig_ptrcall, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&g_rs_singleton, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_add, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_get, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_surface_count, nullptr, __ATOMIC_RELEASE);
    __atomic_store_n(&g_module_base, 0ULL, __ATOMIC_RELEASE);
    __atomic_store_n(&g_module_size, 0ULL, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mode, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_selftest_passed, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_selftest_fault_inject_tested, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_selftest_fault_inject_passed, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_resolved_format, 0ULL, __ATOMIC_RELEASE);
    __atomic_store_n(&g_total_ptrcalls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mesh_add_calls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mesh_get_calls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_paired_mesh_get_calls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_bypass_hits, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_bypass_fallback_calls, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_surface_count_rejects, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_callsite_rejects, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_arg_shape_rejects, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_reentrancy_skips, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_nested_mesh_get, 0U, __ATOMIC_RELAXED);
    attr::owner = nullptr;
    attr::revoke();
    attr::seen = attr::eligible = attr::avoided = 0;
    __atomic_store_n(&g_mesh_add_ret_rva, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mesh_add_caller_rva, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mesh_get_ret_rva, 0ULL, __ATOMIC_RELAXED);
    __atomic_store_n(&g_mesh_get_caller_rva, 0ULL, __ATOMIC_RELAXED);
    reset_hist(&g_sc_hist);
    reset_hist(&g_sw_hist);

    TlsThreadState* tls = get_tls_state();
    if (tls) {
        clear_tls_pair(tls);
        tls->in_dispatch = 0;
        tls->reentered_in_scope = 0;
    }
}

STS2_NOINLINE int selftest_stack_middle(
    const void* expected_ret0,
    uint64_t mod_base,
    uint64_t mod_size,
    uint64_t expected_ret0_rva,
    uint64_t expected_caller_rva,
    uint64_t* out_ret0,
    uint64_t* out_caller) {
    bool ok = verify_exact_callsite_with_walk(
        expected_ret0, expected_ret0_rva, expected_caller_rva, mod_base, mod_size, out_ret0, out_caller);
    volatile int keep_frame = ok ? 1 : 0;
    return keep_frame;
}

STS2_NOINLINE int selftest_stack_inner(
    uint64_t mod_base,
    uint64_t mod_size,
    uint64_t* out_ret0,
    uint64_t* out_caller) {
    const void* ret0 = __builtin_return_address(0);
    void* frames[8] = {};
    USHORT n = CaptureStackBackTrace(0, 8, frames, nullptr);
    uint64_t exp_ret0 = addr_to_module_rva(ret0, mod_base, mod_size);
    uint64_t exp_caller = 0;
    for (USHORT i = 0; i < n; ++i) {
        if (frames[i] == ret0 && static_cast<USHORT>(i + 1U) < n) {
            exp_caller = addr_to_module_rva(frames[i + 1U], mod_base, mod_size);
            break;
        }
    }
    if (exp_ret0 == 0 || exp_caller == 0) return 0;
    int match = selftest_stack_middle(ret0, mod_base, mod_size, exp_ret0, exp_caller, out_ret0, out_caller);
    int mismatch = selftest_stack_middle(ret0, mod_base, mod_size, exp_ret0, exp_caller ^ 0x1ULL, out_ret0, out_caller);
    volatile int keep_frame = (match == 1 && mismatch == 0) ? 1 : 0;
    return keep_frame;
}

STS2_NOINLINE int selftest_stack_outer(uint64_t mod_base, uint64_t mod_size, uint64_t* out_ret0, uint64_t* out_caller) {
    int r = selftest_stack_inner(mod_base, mod_size, out_ret0, out_caller);
    volatile int keep_frame = r;
    return keep_frame;
}

STS2_NOINLINE int selftest_stack_top(uint64_t mod_base, uint64_t mod_size, uint64_t* out_ret0, uint64_t* out_caller) {
    int r = selftest_stack_outer(mod_base, mod_size, out_ret0, out_caller);
    volatile int keep_frame = r;
    return keep_frame;
}

} // namespace

extern "C" {

typedef struct {
    int32_t entry_called;
    int32_t get_proc_ok;
    int32_t bypass_procs_ok;
    int32_t mb_add_ok;
    int32_t mb_get_ok;
    int32_t mb_extras_ok;
    int32_t installed;
    int32_t pinned_until_exit;
    int32_t mode;
    int32_t bypass_active;
    int32_t selftest_passed;
    int32_t selftest_fault_inject_tested;
    int32_t selftest_fault_inject_passed;
    int32_t deinit_seen;
    int32_t deinit_sidecar_written;
    int32_t status_code;
    uint32_t match_count;
    uint32_t reserved_pad;
    uint64_t slot_rva;
    uint64_t module_base;
    uint64_t module_size;
    uint64_t qpc_freq;
    uint64_t resolved_format;
    uint64_t total_ptrcalls;
    uint64_t mesh_add_calls;
    uint64_t mesh_get_calls;
    uint64_t paired_mesh_get_calls;
    uint64_t bypass_hits;
    uint64_t bypass_fallback_calls;
    uint64_t surface_count_rejects;
    uint64_t callsite_rejects;
    uint64_t arg_shape_rejects;
    uint64_t reentrancy_skips;
    uint64_t mesh_add_ret_rva;
    uint64_t mesh_add_caller_rva;
    uint64_t mesh_get_ret_rva;
    uint64_t mesh_get_caller_rva;
    uint64_t surface_count_calls;
    uint64_t surface_count_total_ticks;
    uint64_t surface_count_max_us;
    uint64_t surface_count_p95_us;
    uint64_t surface_count_p99_us;
    uint64_t stack_walk_calls;
    uint64_t stack_walk_total_ticks;
    uint64_t stack_walk_max_us;
    uint64_t stack_walk_p95_us;
    uint64_t stack_walk_p99_us;
} Sts2SpinePocSnapshot;

static_assert(sizeof(Sts2SpinePocSnapshot) == 304, "Sts2SpinePocSnapshot ABI size mismatch");

__declspec(dllexport) GDExtensionBool sts2_spine_poc_entry(
    GDExtensionInterfaceGetProcAddress p_get_proc_address,
    GDExtensionClassLibraryPtr p_library,
    GDExtensionInitialization* r_initialization) {
    (void)p_library;
    __atomic_store_n(&g_entry_called, 1, __ATOMIC_RELEASE);
    query_qpc_freq();
    if (!p_get_proc_address || !r_initialization) {
        __atomic_store_n(&g_status_code, -20, __ATOMIC_RELEASE);
        return 0;
    }

    g_proc_call = ptr_from_fn(p_get_proc_address("object_method_bind_call"));
    g_proc_ptrcall = ptr_from_fn(p_get_proc_address("object_method_bind_ptrcall"));
    g_proc_destroy = ptr_from_fn(p_get_proc_address("object_destroy"));
    g_proc_get_singleton = ptr_from_fn(p_get_proc_address("global_get_singleton"));
    g_fn_get_singleton = fn_from_proc<GDExtensionInterfaceGlobalGetSingleton>(p_get_proc_address, "global_get_singleton");
    g_proc_get_method_bind = fn_from_proc<GDExtensionInterfaceClassdbGetMethodBind>(p_get_proc_address, "classdb_get_method_bind");
    g_proc_sn_latin1 = fn_from_proc<GDExtensionInterfaceStringNameNewWithLatin1Chars>(p_get_proc_address, "string_name_new_with_latin1_chars");
    g_proc_get_destructor = fn_from_proc<GDExtensionInterfaceVariantGetPtrDestructor>(p_get_proc_address, "variant_get_ptr_destructor");

    g_proc_str_latin1 = fn_from_proc<GDExtensionInterfaceStringNewWithLatin1Chars>(p_get_proc_address, "string_new_with_latin1_chars");
    g_proc_get_ctor = fn_from_proc<GDExtensionInterfaceVariantGetPtrConstructor>(p_get_proc_address, "variant_get_ptr_constructor");
    g_proc_get_builtin = fn_from_proc<GDExtensionInterfaceVariantGetPtrBuiltinMethod>(p_get_proc_address, "variant_get_ptr_builtin_method");
    g_proc_get_from_var = fn_from_proc<GDExtensionInterfaceGetVariantFromTypeConstructor>(p_get_proc_address, "get_variant_from_type_constructor");
    g_proc_get_to_var = fn_from_proc<GDExtensionInterfaceGetVariantToTypeConstructor>(p_get_proc_address, "get_variant_to_type_constructor");
    g_proc_var_copy = fn_from_proc<GDExtensionInterfaceVariantNewCopy>(p_get_proc_address, "variant_new_copy");
    g_proc_var_destroy = fn_from_proc<GDExtensionInterfaceVariantDestroy>(p_get_proc_address, "variant_destroy");
    g_proc_var_type = fn_from_proc<GDExtensionInterfaceVariantGetType>(p_get_proc_address, "variant_get_type");
    g_proc_arr_idx_const = fn_from_proc<GDExtensionInterfaceArrayOperatorIndexConst>(p_get_proc_address, "array_operator_index_const");
    g_proc_dict_idx_const = fn_from_proc<GDExtensionInterfaceDictionaryOperatorIndexConst>(p_get_proc_address, "dictionary_operator_index_const");
    attr::read_bytes = fn_from_proc<attr::ReadBytes>(p_get_proc_address,"packed_byte_array_operator_index_const");
    g_proc_pvec2_idx = fn_from_proc<GDExtensionInterfacePackedVector2ArrayOperatorIndex>(p_get_proc_address, "packed_vector2_array_operator_index");
    g_proc_pcol_idx = fn_from_proc<GDExtensionInterfacePackedColorArrayOperatorIndex>(p_get_proc_address, "packed_color_array_operator_index");
    g_proc_pint32_idx = fn_from_proc<GDExtensionInterfacePackedInt32ArrayOperatorIndex>(p_get_proc_address, "packed_int32_array_operator_index");

    const bool ok = g_proc_call && g_proc_ptrcall && g_proc_destroy && g_proc_get_singleton &&
                    g_fn_get_singleton && g_proc_get_method_bind && g_proc_sn_latin1 && g_proc_get_destructor;
    const bool bypass_ok = ok && g_proc_str_latin1 && g_proc_get_ctor && g_proc_get_builtin &&
                           g_proc_get_from_var && g_proc_get_to_var && g_proc_var_copy &&
                           g_proc_var_destroy && g_proc_var_type &&
                           g_proc_arr_idx_const && g_proc_dict_idx_const &&
                           g_proc_pvec2_idx && g_proc_pcol_idx && g_proc_pint32_idx;

    __atomic_store_n(&g_get_proc_ok, ok ? 1 : 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_bypass_procs_ok, bypass_ok ? 1 : 0, __ATOMIC_RELEASE);
    __atomic_store_n(&g_status_code, ok ? 0 : -21, __ATOMIC_RELEASE);

    r_initialization->minimum_initialization_level = GDEXTENSION_INITIALIZATION_SCENE;
    r_initialization->userdata = nullptr;
    r_initialization->initialize = &on_initialize;
    r_initialization->deinitialize = &on_deinitialize;
    return ok ? 1 : 0;
}

__declspec(dllexport) void sts2_spine_poc_set_deinit_report_path(const wchar_t* path) {
    if (!path || path[0] == L'\0') {
        g_deinit_report_path[0] = L'\0';
        return;
    }
    size_t i = 0;
    for (; i + 1 < sizeof(g_deinit_report_path) / sizeof(g_deinit_report_path[0]) && path[i] != L'\0'; ++i) {
        g_deinit_report_path[i] = path[i];
    }
    g_deinit_report_path[i] = L'\0';
}

__declspec(dllexport) int32_t sts2_spine_poc_scan_buffer(
    void* base,
    size_t byte_len,
    void* p_call,
    void* p_ptrcall,
    void* p_destroy,
    void* p_get_singleton,
    void** out_slot_addr,
    uint32_t* out_match_count) {
    if (out_slot_addr) *out_slot_addr = nullptr;
    if (out_match_count) *out_match_count = 0;
    if (!base || !p_call || !p_ptrcall || !p_destroy || !p_get_singleton || byte_len < 4 * sizeof(void*)) {
        return -1;
    }

    uintptr_t raw_start = reinterpret_cast<uintptr_t>(base);
    uintptr_t raw_end = raw_start + byte_len;
    if (raw_end < raw_start) return -1;
    uintptr_t aligned = (raw_start + (sizeof(void*) - 1)) & ~(sizeof(void*) - 1);
    if (aligned >= raw_end || (raw_end - aligned) < 4 * sizeof(void*)) {
        return -1;
    }

    void* const* ptrs = reinterpret_cast<void* const*>(aligned);
    size_t ptr_count = (raw_end - aligned) / sizeof(void*);
    uint32_t matches = 0;
    void** candidate_slot = nullptr;

    for (size_t i = 0; i + 3 < ptr_count; ++i) {
        if (ptrs[i] == p_call && ptrs[i + 1] == p_ptrcall && ptrs[i + 2] == p_destroy && ptrs[i + 3] == p_get_singleton) {
            ++matches;
            if (matches == 1) {
                candidate_slot = const_cast<void**>(&ptrs[i + 1]);
            } else {
                candidate_slot = nullptr;
            }
        }
    }

    if (out_match_count) *out_match_count = matches;
    if (matches == 0) return -1;
    if (matches > 1) return -2;
    if (out_slot_addr) *out_slot_addr = reinterpret_cast<void*>(candidate_slot);
    return 0;
}

__declspec(dllexport) int32_t sts2_spine_poc_install_at_slot(void** slot_addr, void* expected_orig_ptrcall) {
    if (!slot_addr || !expected_orig_ptrcall) return -30;
    uintptr_t u = reinterpret_cast<uintptr_t>(slot_addr);
    if ((u % sizeof(void*)) != 0) return -31;

    MEMORY_BASIC_INFORMATION mbi = {};
    if (VirtualQuery(slot_addr, &mbi, sizeof(mbi)) != sizeof(mbi)) return -32;
    if (mbi.State != MEM_COMMIT) return -33;
    uintptr_t region_start = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
    uintptr_t region_end = region_start + mbi.RegionSize;
    if (u < region_start || (u + sizeof(void*)) > region_end) return -34;
    if ((mbi.Protect & PAGE_GUARD) || (mbi.Protect & PAGE_NOACCESS)) return -35;
    DWORD base_prot = mbi.Protect & 0xFFU;
    if (base_prot != PAGE_READWRITE && base_prot != PAGE_WRITECOPY) return -36;

    GDExtensionInterfaceObjectMethodBindPtrcall orig_fn = nullptr;
    static_assert(sizeof(orig_fn) == sizeof(expected_orig_ptrcall), "Function pointer size mismatch");
    std::memcpy(&orig_fn, &expected_orig_ptrcall, sizeof(orig_fn));
    __atomic_store_n(&g_orig_ptrcall, orig_fn, __ATOMIC_RELEASE);

    void* dispatch_ptr = ptr_from_fn(&ptrcall_dispatch);
    PVOID prev = InterlockedCompareExchangePointer(
        reinterpret_cast<PVOID volatile*>(slot_addr),
        dispatch_ptr,
        expected_orig_ptrcall);
    if (prev != expected_orig_ptrcall) {
        return -3;
    }
    return 0;
}

__declspec(dllexport) int32_t sts2_spine_poc_activate_live(
    const wchar_t* target_module_name,
    int32_t enable_bypass,
    int32_t run_fault_inject_selftest) {

    if (__atomic_load_n(&g_installed, __ATOMIC_ACQUIRE) != 0) return 0;
    query_qpc_freq();

    const int32_t req_mode = (enable_bypass != 0) ? 1 : 0;
    __atomic_store_n(&g_mode, req_mode, __ATOMIC_RELEASE);
    __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);

    if (__atomic_load_n(&g_entry_called, __ATOMIC_ACQUIRE) == 0 ||
        __atomic_load_n(&g_get_proc_ok, __ATOMIC_ACQUIRE) == 0) {
        __atomic_store_n(&g_status_code, -21, __ATOMIC_RELEASE);
        return -21;
    }

    if (!resolve_rs_and_builtins()) {
        __atomic_store_n(&g_status_code, -10, __ATOMIC_RELEASE);
        return -10;
    }

    HMODULE hMod = target_module_name ? GetModuleHandleW(target_module_name) : nullptr;
    if (!hMod) {
        __atomic_store_n(&g_status_code, -11, __ATOMIC_RELEASE);
        return -11;
    }

    const uint8_t* mod_bytes = reinterpret_cast<const uint8_t*>(hMod);
    const IMAGE_DOS_HEADER* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(mod_bytes);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0) {
        __atomic_store_n(&g_status_code, -12, __ATOMIC_RELEASE);
        return -12;
    }
    const IMAGE_NT_HEADERS64* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(mod_bytes + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        __atomic_store_n(&g_status_code, -13, __ATOMIC_RELEASE);
        return -13;
    }

    const size_t image_size = static_cast<size_t>(nt->OptionalHeader.SizeOfImage);
    const uintptr_t mod_base_addr = reinterpret_cast<uintptr_t>(mod_bytes);
    __atomic_store_n(&g_module_base, static_cast<uint64_t>(mod_base_addr), __ATOMIC_RELEASE);
    __atomic_store_n(&g_module_size, static_cast<uint64_t>(image_size), __ATOMIC_RELEASE);

    const IMAGE_SECTION_HEADER* sections = IMAGE_FIRST_SECTION(nt);
    const WORD num_sec = nt->FileHeader.NumberOfSections;

    uint32_t total_matches = 0;
    void* unique_slot = nullptr;

    for (WORD i = 0; i < num_sec; ++i) {
        DWORD chars = sections[i].Characteristics;
        const bool is_writable_data =
            ((chars & IMAGE_SCN_MEM_READ) != 0) &&
            ((chars & IMAGE_SCN_MEM_WRITE) != 0) &&
            ((chars & IMAGE_SCN_MEM_EXECUTE) == 0);
        if (!is_writable_data) continue;

        size_t va = static_cast<size_t>(sections[i].VirtualAddress);
        size_t span = sections[i].Misc.VirtualSize != 0
            ? static_cast<size_t>(sections[i].Misc.VirtualSize)
            : static_cast<size_t>(sections[i].SizeOfRawData);
        if (va >= image_size || span == 0) continue;
        if (span > image_size - va) span = image_size - va;

        void* sec_slot = nullptr;
        uint32_t sec_matches = 0;
        sts2_spine_poc_scan_buffer(
            const_cast<uint8_t*>(mod_bytes + va),
            span,
            g_proc_call,
            g_proc_ptrcall,
            g_proc_destroy,
            g_proc_get_singleton,
            &sec_slot,
            &sec_matches);
        if (sec_matches > 0) {
            total_matches += sec_matches;
            if (total_matches == 1 && sec_matches == 1) {
                unique_slot = sec_slot;
            } else {
                unique_slot = nullptr;
            }
        }
    }

    __atomic_store_n(&g_match_count, total_matches, __ATOMIC_RELEASE);
    if (total_matches == 0) {
        __atomic_store_n(&g_status_code, -1, __ATOMIC_RELEASE);
        return -1;
    }
    if (total_matches > 1 || !unique_slot) {
        __atomic_store_n(&g_status_code, -2, __ATOMIC_RELEASE);
        return -2;
    }

    uintptr_t slot_ptr_val = reinterpret_cast<uintptr_t>(unique_slot);
    __atomic_store_n(&g_slot_rva, static_cast<uint64_t>(slot_ptr_val - mod_base_addr), __ATOMIC_RELEASE);

    // Run multi-scale startup layout self-test + optional real-engine fault injection BEFORE CAS when bypass requested.
    if (req_mode == 1) {
        GDExtensionInterfaceObjectMethodBindPtrcall orig_fn = nullptr;
        std::memcpy(&orig_fn, &g_proc_ptrcall, sizeof(orig_fn));
        int32_t st_rc = run_bypass_startup_selftest(orig_fn, run_fault_inject_selftest != 0);
        if (st_rc != 0) {
            __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);
            __atomic_store_n(&g_status_code, st_rc, __ATOMIC_RELEASE);
            return st_rc;
        }
    }

    HMODULE pinned_self = nullptr;
    if (!GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(ptr_from_fn(&ptrcall_dispatch)),
            &pinned_self) || !pinned_self) {
        __atomic_store_n(&g_pinned_until_exit, 0, __ATOMIC_RELEASE);
        __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);
        __atomic_store_n(&g_status_code, -37, __ATOMIC_RELEASE);
        return -37;
    }
    __atomic_store_n(&g_pinned_until_exit, 1, __ATOMIC_RELEASE);

    if (req_mode == 1 && __atomic_load_n(&g_selftest_passed, __ATOMIC_ACQUIRE) != 0) {
        __atomic_store_n(&g_bypass_active, 1, __ATOMIC_RELEASE);
        if (attr::requested()) attr::activate();
    }

    int32_t rc = sts2_spine_poc_install_at_slot(reinterpret_cast<void**>(unique_slot), g_proc_ptrcall);
    if (rc != 0) {
        __atomic_store_n(&g_bypass_active, 0, __ATOMIC_RELEASE);
        __atomic_store_n(&g_status_code, rc, __ATOMIC_RELEASE);
        return rc;
    }

    __atomic_store_n(&g_installed, 1, __ATOMIC_RELEASE);
    __atomic_store_n(&g_status_code, 0, __ATOMIC_RELEASE);
    return 0;
}

__declspec(dllexport) int sts2_spine_poc_attribute_counts(uint64_t* seen, uint64_t* eligible, uint64_t* avoided) {
    DWORD idx = __atomic_load_n(&g_tls_index, __ATOMIC_ACQUIRE);
    if (!seen || !eligible || !avoided || !attr::owner ||
        idx == TLS_OUT_OF_INDEXES || TlsGetValue(idx) != attr::owner) return 0;
    *seen=attr::seen;
    *eligible=attr::eligible;
    *avoided=attr::avoided;
    return 1;
}

__declspec(dllexport) void sts2_spine_poc_read_timing_totals(
    uint64_t* out_sc_ticks,
    uint64_t* out_sw_ticks,
    uint64_t* out_qpc_freq) {
    if (out_sc_ticks) *out_sc_ticks = __atomic_load_n(&g_sc_hist.total_ticks, __ATOMIC_RELAXED);
    if (out_sw_ticks) *out_sw_ticks = __atomic_load_n(&g_sw_hist.total_ticks, __ATOMIC_RELAXED);
    if (out_qpc_freq) *out_qpc_freq = query_qpc_freq();
}

__declspec(dllexport) void sts2_spine_poc_get_snapshot(Sts2SpinePocSnapshot* out_snap) {
    if (!out_snap) return;
    out_snap->entry_called = __atomic_load_n(&g_entry_called, __ATOMIC_ACQUIRE);
    out_snap->get_proc_ok = __atomic_load_n(&g_get_proc_ok, __ATOMIC_ACQUIRE);
    out_snap->bypass_procs_ok = __atomic_load_n(&g_bypass_procs_ok, __ATOMIC_ACQUIRE);
    out_snap->mb_add_ok = __atomic_load_n(&g_mb_add_ok, __ATOMIC_ACQUIRE);
    out_snap->mb_get_ok = __atomic_load_n(&g_mb_get_ok, __ATOMIC_ACQUIRE);
    out_snap->mb_extras_ok = __atomic_load_n(&g_mb_extras_ok, __ATOMIC_ACQUIRE);
    out_snap->installed = __atomic_load_n(&g_installed, __ATOMIC_ACQUIRE);
    out_snap->pinned_until_exit = __atomic_load_n(&g_pinned_until_exit, __ATOMIC_ACQUIRE);
    out_snap->mode = __atomic_load_n(&g_mode, __ATOMIC_ACQUIRE);
    out_snap->bypass_active = __atomic_load_n(&g_bypass_active, __ATOMIC_ACQUIRE);
    out_snap->selftest_passed = __atomic_load_n(&g_selftest_passed, __ATOMIC_ACQUIRE);
    out_snap->selftest_fault_inject_tested = __atomic_load_n(&g_selftest_fault_inject_tested, __ATOMIC_ACQUIRE);
    out_snap->selftest_fault_inject_passed = __atomic_load_n(&g_selftest_fault_inject_passed, __ATOMIC_ACQUIRE);
    out_snap->deinit_seen = __atomic_load_n(&g_deinit_seen, __ATOMIC_ACQUIRE);
    out_snap->deinit_sidecar_written = __atomic_load_n(&g_deinit_sidecar_written, __ATOMIC_ACQUIRE);
    out_snap->status_code = __atomic_load_n(&g_status_code, __ATOMIC_ACQUIRE);
    out_snap->match_count = __atomic_load_n(&g_match_count, __ATOMIC_ACQUIRE);
    out_snap->reserved_pad = __atomic_load_n(&g_nested_mesh_get, __ATOMIC_RELAXED);
    out_snap->slot_rva = __atomic_load_n(&g_slot_rva, __ATOMIC_ACQUIRE);
    out_snap->module_base = __atomic_load_n(&g_module_base, __ATOMIC_ACQUIRE);
    out_snap->module_size = __atomic_load_n(&g_module_size, __ATOMIC_ACQUIRE);
    out_snap->qpc_freq = query_qpc_freq();
    out_snap->resolved_format = __atomic_load_n(&g_resolved_format, __ATOMIC_ACQUIRE);
    out_snap->total_ptrcalls = __atomic_load_n(&g_total_ptrcalls, __ATOMIC_RELAXED);
    out_snap->mesh_add_calls = __atomic_load_n(&g_mesh_add_calls, __ATOMIC_RELAXED);
    out_snap->mesh_get_calls = __atomic_load_n(&g_mesh_get_calls, __ATOMIC_RELAXED);
    out_snap->paired_mesh_get_calls = __atomic_load_n(&g_paired_mesh_get_calls, __ATOMIC_RELAXED);
    out_snap->bypass_hits = __atomic_load_n(&g_bypass_hits, __ATOMIC_RELAXED);
    out_snap->bypass_fallback_calls = __atomic_load_n(&g_bypass_fallback_calls, __ATOMIC_RELAXED);
    out_snap->surface_count_rejects = __atomic_load_n(&g_surface_count_rejects, __ATOMIC_RELAXED);
    out_snap->callsite_rejects = __atomic_load_n(&g_callsite_rejects, __ATOMIC_RELAXED);
    out_snap->arg_shape_rejects = __atomic_load_n(&g_arg_shape_rejects, __ATOMIC_RELAXED);
    out_snap->reentrancy_skips = __atomic_load_n(&g_reentrancy_skips, __ATOMIC_RELAXED);
    out_snap->mesh_add_ret_rva = __atomic_load_n(&g_mesh_add_ret_rva, __ATOMIC_RELAXED);
    out_snap->mesh_add_caller_rva = __atomic_load_n(&g_mesh_add_caller_rva, __ATOMIC_RELAXED);
    out_snap->mesh_get_ret_rva = __atomic_load_n(&g_mesh_get_ret_rva, __ATOMIC_RELAXED);
    out_snap->mesh_get_caller_rva = __atomic_load_n(&g_mesh_get_caller_rva, __ATOMIC_RELAXED);

    snapshot_hist(
        &g_sc_hist,
        &out_snap->surface_count_calls,
        &out_snap->surface_count_total_ticks,
        &out_snap->surface_count_max_us,
        &out_snap->surface_count_p95_us,
        &out_snap->surface_count_p99_us);
    snapshot_hist(
        &g_sw_hist,
        &out_snap->stack_walk_calls,
        &out_snap->stack_walk_total_ticks,
        &out_snap->stack_walk_max_us,
        &out_snap->stack_walk_p95_us,
        &out_snap->stack_walk_p99_us);
}

__declspec(dllexport) int32_t sts2_spine_poc_selftest_passthrough(
    uint64_t* out_total,
    uint64_t* out_add,
    uint64_t* out_get,
    uint64_t* out_paired,
    uint32_t* out_orig_calls,
    uint64_t* out_ret_echo) {
    if (__atomic_load_n(&g_installed, __ATOMIC_ACQUIRE) != 0) return -99;

    void* dummy_call = reinterpret_cast<void*>(0x1001ULL);
    void* dummy_ptrcall = ptr_from_fn(&synthetic_orig_ptrcall);
    void* dummy_destroy = reinterpret_cast<void*>(0x1003ULL);
    void* dummy_singleton = reinterpret_cast<void*>(0x1004ULL);

    void* buf[16] = {};
    void* found_slot = nullptr;
    uint32_t matches = 0;

    if (sts2_spine_poc_scan_buffer(buf, sizeof(buf), dummy_call, dummy_ptrcall, dummy_destroy, dummy_singleton, &found_slot, &matches) != -1 || matches != 0) {
        return -101;
    }

    buf[1] = dummy_call; buf[2] = dummy_ptrcall; buf[3] = dummy_destroy; buf[4] = dummy_singleton;
    buf[9] = dummy_call; buf[10] = dummy_ptrcall; buf[11] = dummy_destroy; buf[12] = dummy_singleton;
    if (sts2_spine_poc_scan_buffer(buf, sizeof(buf), dummy_call, dummy_ptrcall, dummy_destroy, dummy_singleton, &found_slot, &matches) != -2 || matches != 2 || found_slot != nullptr) {
        return -102;
    }

    buf[9] = nullptr;
    if (sts2_spine_poc_scan_buffer(buf, sizeof(buf), dummy_call, dummy_ptrcall, dummy_destroy, dummy_singleton, &found_slot, &matches) != 0 || matches != 1 || found_slot != reinterpret_cast<void*>(&buf[2])) {
        return -103;
    }

    void* occupant = reinterpret_cast<void*>(0xDEADBEEFULL);
    buf[2] = occupant;
    if (sts2_spine_poc_install_at_slot(&buf[2], dummy_ptrcall) != -3 || buf[2] != occupant) {
        reset_poc_runtime_state();
        return -104;
    }

    buf[2] = dummy_ptrcall;
    reset_poc_runtime_state();
    __atomic_store_n(&g_selftest_orig_calls, 0U, __ATOMIC_RELAXED);

    GDExtensionMethodBindPtr mb_other = reinterpret_cast<GDExtensionMethodBindPtr>(0x2000ULL);
    GDExtensionMethodBindPtr mb_add = reinterpret_cast<GDExtensionMethodBindPtr>(0x2001ULL);
    GDExtensionMethodBindPtr mb_get = reinterpret_cast<GDExtensionMethodBindPtr>(0x2002ULL);
    __atomic_store_n(&g_mb_add, mb_add, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_get, mb_get, __ATOMIC_RELEASE);

    if (sts2_spine_poc_install_at_slot(&buf[2], dummy_ptrcall) != 0) {
        reset_poc_runtime_state();
        return -105;
    }

    GDExtensionInterfaceObjectMethodBindPtrcall slot_fn = nullptr;
    std::memcpy(&slot_fn, &buf[2], sizeof(slot_fn));

    uint64_t rid = 0x123456789ABCDEF0ULL;
    int64_t surf = 0;
    uint64_t ret_echo = 0;
    const void* args_add[1] = { &rid };
    const void* args_get[2] = { &rid, &surf };

    slot_fn(mb_other, nullptr, args_add, &ret_echo);
    slot_fn(mb_add, nullptr, args_add, nullptr);
    ret_echo = 0;
    slot_fn(mb_get, nullptr, args_get, &ret_echo);

    // Note: Phase 2 requires verified singleton + fixed callsite RVAs for paired_mesh_get_calls;
    // in this Phase 1 synthetic smoke test (null singleton/unregistered module), paired stays 0 while pass-through counters increment 3/1/1.
    if (out_total) *out_total = __atomic_load_n(&g_total_ptrcalls, __ATOMIC_RELAXED);
    if (out_add) *out_add = __atomic_load_n(&g_mesh_add_calls, __ATOMIC_RELAXED);
    if (out_get) *out_get = __atomic_load_n(&g_mesh_get_calls, __ATOMIC_RELAXED);
    if (out_paired) *out_paired = __atomic_load_n(&g_paired_mesh_get_calls, __ATOMIC_RELAXED);
    if (out_orig_calls) *out_orig_calls = __atomic_load_n(&g_selftest_orig_calls, __ATOMIC_RELAXED);
    if (out_ret_echo) *out_ret_echo = ret_echo;

    reset_poc_runtime_state();
    __atomic_store_n(&g_selftest_orig_calls, 0U, __ATOMIC_RELAXED);
    return 0;
}

__declspec(dllexport) int32_t sts2_spine_poc_selftest_phase2(
    uint64_t* out_callsite_rejects,
    uint64_t* out_reentrancy_skips,
    uint64_t* out_p95_us,
    uint64_t* out_p99_us,
    uint64_t* out_max_us) {

    if (__atomic_load_n(&g_installed, __ATOMIC_ACQUIRE) != 0) return -199;
    reset_poc_runtime_state();
    query_qpc_freq();

    // 1. Test CaptureStackBackTrace frame adjacency on this exact MinGW -O2 DLL!
    HMODULE hSelf = nullptr;
    if (!GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(ptr_from_fn(&selftest_stack_top)),
            &hSelf) || !hSelf) {
        return -201;
    }
    const uint8_t* self_bytes = reinterpret_cast<const uint8_t*>(hSelf);
    const IMAGE_DOS_HEADER* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(self_bytes);
    const IMAGE_NT_HEADERS64* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(self_bytes + dos->e_lfanew);
    const uint64_t self_base = reinterpret_cast<uint64_t>(reinterpret_cast<uintptr_t>(self_bytes));
    const uint64_t self_size = static_cast<uint64_t>(nt->OptionalHeader.SizeOfImage);

    uint64_t stack_ret0 = 0, stack_caller = 0;
    if (selftest_stack_top(self_base, self_size, &stack_ret0, &stack_caller) != 1) {
        reset_poc_runtime_state();
        return -202;
    }

    // 2. Test negative gating (unverified callsite & bypass disabled -> never bypasses, increments callsite_rejects, calls orig once)
    void* slot_fn_ptr = ptr_from_fn(&synthetic_orig_ptrcall);
    __atomic_store_n(&g_selftest_orig_calls, 0U, __ATOMIC_RELAXED);
    __atomic_store_n(&g_module_base, self_base, __ATOMIC_RELEASE);
    __atomic_store_n(&g_module_size, self_size, __ATOMIC_RELEASE);
    GDExtensionObjectPtr fake_rs = reinterpret_cast<GDExtensionObjectPtr>(0x12345678ULL);
    GDExtensionMethodBindPtr mb_add = reinterpret_cast<GDExtensionMethodBindPtr>(0x3001ULL);
    GDExtensionMethodBindPtr mb_get = reinterpret_cast<GDExtensionMethodBindPtr>(0x3002ULL);
    __atomic_store_n(&g_rs_singleton, fake_rs, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_add, mb_add, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mb_get, mb_get, __ATOMIC_RELEASE);
    __atomic_store_n(&g_mode, 1, __ATOMIC_RELEASE);
    __atomic_store_n(&g_bypass_active, 1, __ATOMIC_RELEASE);

    if (sts2_spine_poc_install_at_slot(&slot_fn_ptr, ptr_from_fn(&synthetic_orig_ptrcall)) != 0) {
        reset_poc_runtime_state();
        return -203;
    }

    GDExtensionInterfaceObjectMethodBindPtrcall disp = nullptr;
    std::memcpy(&disp, &slot_fn_ptr, sizeof(disp));

    uint64_t rid = 0x55AAULL;
    int64_t surf = 0;
    uint64_t echo = 0;
    const void* a_add[1] = { &rid };
    const void* a_get[2] = { &rid, &surf };
    disp(mb_add, fake_rs, a_add, nullptr);
    disp(mb_get, fake_rs, a_get, &echo);

    const uint64_t rej = __atomic_load_n(&g_callsite_rejects, __ATOMIC_RELAXED);
    const uint64_t hits = __atomic_load_n(&g_bypass_hits, __ATOMIC_RELAXED);
    const uint32_t origs = __atomic_load_n(&g_selftest_orig_calls, __ATOMIC_RELAXED);
    if (rej != 2ULL || hits != 0ULL || origs != 2U || echo != (rid ^ 0xA55A5AA500000001ULL)) {
        reset_poc_runtime_state();
        return -204;
    }

    // 3. Test true reentrancy inside orig(mb_add): must taint enclosing dispatch, keep pairing invalidated,
    //    and ensure subsequent mb_get reports reentrancy_skips == 1, paired == 0, bypass_hits == 0, and calls orig once.
    TlsThreadState* tls = get_tls_state();
    if (!tls) {
        reset_poc_runtime_state();
        return -205;
    }
    __atomic_store_n(&g_selftest_reentrant_mb_add_calls, 0U, __ATOMIC_RELAXED);
    __atomic_store_n(&g_selftest_reentrant_mb_get_calls, 0U, __ATOMIC_RELAXED);
    __atomic_store_n(&g_selftest_reentrant_saw_taint, 0U, __ATOMIC_RELAXED);
    __atomic_store_n(&g_orig_ptrcall, &synthetic_reentrant_orig_ptrcall, __ATOMIC_RELEASE);

    disp(mb_add, fake_rs, a_add, nullptr);
    echo = 0ULL;
    disp(mb_get, fake_rs, a_get, &echo);

    __atomic_store_n(&g_orig_ptrcall, &synthetic_orig_ptrcall, __ATOMIC_RELEASE);

    const uint64_t reent = __atomic_load_n(&g_reentrancy_skips, __ATOMIC_RELAXED);
    const uint64_t paired_after_reent = __atomic_load_n(&g_paired_mesh_get_calls, __ATOMIC_RELAXED);
    const uint64_t bypass_after_reent = __atomic_load_n(&g_bypass_hits, __ATOMIC_RELAXED);
    const uint32_t orig_add_calls = __atomic_load_n(&g_selftest_reentrant_mb_add_calls, __ATOMIC_RELAXED);
    const uint32_t orig_get_calls = __atomic_load_n(&g_selftest_reentrant_mb_get_calls, __ATOMIC_RELAXED);
    const uint32_t saw_taint = __atomic_load_n(&g_selftest_reentrant_saw_taint, __ATOMIC_RELAXED);
    if (reent != 1ULL ||
        paired_after_reent != 0ULL ||
        bypass_after_reent != 0ULL ||
        orig_add_calls != 1U ||
        orig_get_calls != 1U ||
        saw_taint != 1U ||
        tls->in_dispatch != 0 ||
        tls->reentered_in_scope != 0 ||
        tls->last_was_add != 0 ||
        tls->last_mesh_rid != 0ULL ||
        __atomic_load_n(&g_selftest_orig_calls, __ATOMIC_RELAXED) != 5U ||
        echo != (rid ^ 0xA55A5AA500000001ULL)) {
        reset_poc_runtime_state();
        return -206;
    }

    // 4. Test microsecond histogram quantiles (100 samples: 95 at 10us, 4 at 50us, 1 at 200us)
    reset_hist(&g_sc_hist);
    const uint64_t freq = query_qpc_freq();
    if (freq == 0ULL) {
        reset_poc_runtime_state();
        return -207;
    }
    const uint64_t ticks_10us = (freq * 10ULL + 999999ULL) / 1000000ULL;
    const uint64_t ticks_50us = (freq * 50ULL + 999999ULL) / 1000000ULL;
    const uint64_t ticks_200us = (freq * 200ULL + 999999ULL) / 1000000ULL;
    for (int i = 0; i < 95; ++i) record_hist_sample(&g_sc_hist, ticks_10us);
    for (int i = 0; i < 4; ++i) record_hist_sample(&g_sc_hist, ticks_50us);
    record_hist_sample(&g_sc_hist, ticks_200us);

    uint64_t c = 0, tt = 0, mx = 0, p95 = 0, p99 = 0;
    snapshot_hist(&g_sc_hist, &c, &tt, &mx, &p95, &p99);
    if (c != 100ULL || !(p95 <= p99 && p99 <= mx) || mx < 200ULL || p95 >= 50ULL || p99 < 48ULL) {
        reset_poc_runtime_state();
        return -208;
    }

    // 5. Verify on_deinitialize clears bypass_active immediately
    __atomic_store_n(&g_bypass_active, 1, __ATOMIC_RELEASE);
    on_deinitialize(nullptr, GDEXTENSION_INITIALIZATION_CORE);
    if (__atomic_load_n(&g_bypass_active, __ATOMIC_ACQUIRE) != 0) {
        reset_poc_runtime_state();
        return -209;
    }
    __atomic_store_n(&g_deinit_seen, 0, __ATOMIC_RELEASE);

    if (out_callsite_rejects) *out_callsite_rejects = rej;
    if (out_reentrancy_skips) *out_reentrancy_skips = reent;
    if (out_p95_us) *out_p95_us = p95;
    if (out_p99_us) *out_p99_us = p99;
    if (out_max_us) *out_max_us = mx;

    reset_poc_runtime_state();
    __atomic_store_n(&g_selftest_orig_calls, 0U, __ATOMIC_RELAXED);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD fdwReason, LPVOID lpvReserved) {
    (void)lpvReserved;
    if (fdwReason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hinstDLL);
        query_qpc_freq();
        DWORD idx = TlsAlloc();
        __atomic_store_n(&g_tls_index, idx, __ATOMIC_RELEASE);
    }
    return TRUE;
}

} // extern "C"
