/* Минимальная открытая прослойка CRT под ABI MSVC для кросс-компоновки NativeAOT на Windows (x64 и arm64).
 * Связывается только с системными ucrtbase.dll и kernel32.dll, без Windows SDK и без Visual C++ Redistributable. */

#include <stddef.h>
#include <stdint.h>

typedef void (*pvfv)(void);
typedef int (*pifv)(void);
typedef void (__stdcall *ptls_cb)(void *, uint32_t, void *);

/* Функции UCRT из системной ucrtbase.dll. */
extern void *malloc(size_t size);
extern void free(void *ptr);
extern int _crt_atexit(void (*func)(void));
extern void _initterm(pvfv *first, pvfv *last);
extern int _initterm_e(pifv *first, pifv *last);

/* Функции ядра Windows из kernel32.dll. */
extern void __stdcall GetSystemTimeAsFileTime(uint64_t *ft);
extern uint32_t __stdcall GetCurrentProcessId(void);
extern uint32_t __stdcall GetCurrentThreadId(void);
extern int __stdcall QueryPerformanceCounter(uint64_t *counter);

/* Метка использования чисел с плавающей точкой в объектных файлах MSVC. */
int _fltused = 1;

#if defined(__x86_64__)
/* Базовый уровень инструкций x86-64 (SSE2); используется статическими библиотеками runtime (brotli, zstd, vxsort). */
int __isa_available = 1;
#endif

/* Глобальная канарейка стека /GS, перемешивается при старте процесса. */
uintptr_t __security_cookie = (uintptr_t)0x00002B992DDFA232ULL;

void __sfah_init_security_cookie(void) {
    uint64_t ft = 0;
    uint64_t perf = 0;
    GetSystemTimeAsFileTime(&ft);
    QueryPerformanceCounter(&perf);
    uintptr_t cookie = (uintptr_t)ft;
    cookie ^= (uintptr_t)GetCurrentProcessId();
    cookie ^= (uintptr_t)GetCurrentThreadId();
    cookie ^= (uintptr_t)perf;
    cookie ^= (uintptr_t)&cookie;
#if defined(__x86_64__)
    /* Старшие 16 бит на x64 всегда нулевые: это проверяет __security_check_cookie. */
    cookie &= 0x0000FFFFFFFFFFFFULL;
#endif
    if (cookie == 0 || cookie == (uintptr_t)0x00002B992DDFA232ULL) {
        cookie = (uintptr_t)0x00002B992DDFA233ULL;
    }
    __security_cookie = cookie;
}

/* Таблицы инициализаторов C/C++ и обратных вызовов TLS в алфавитном порядке секций COFF. */
#pragma section(".CRT$XIA", long, read)
#pragma section(".CRT$XIZ", long, read)
#pragma section(".CRT$XCA", long, read)
#pragma section(".CRT$XCZ", long, read)
#pragma section(".CRT$XDA", long, read)
#pragma section(".CRT$XDZ", long, read)
#pragma section(".CRT$XLA", long, read)
#pragma section(".CRT$XLC", long, read)
#pragma section(".CRT$XLZ", long, read)
#pragma section(".tls", long, read, write)
#pragma section(".tls$ZZZ", long, read, write)
#pragma section(".rdata$T", long, read)

__declspec(allocate(".CRT$XIA")) pifv __xi_a[] = { 0 };
__declspec(allocate(".CRT$XIZ")) pifv __xi_z[] = { 0 };
__declspec(allocate(".CRT$XCA")) pvfv __xc_a[] = { 0 };
__declspec(allocate(".CRT$XCZ")) pvfv __xc_z[] = { 0 };
__declspec(allocate(".CRT$XDA")) pvfv __xd_a[] = { 0 };
__declspec(allocate(".CRT$XDZ")) pvfv __xd_z[] = { 0 };

/* Каталог TLS образа PE и отложенная инициализация потоковых переменных (.CRT$XDU). */
__attribute__((used)) uint32_t _tls_index = 0;
__declspec(allocate(".tls")) char *_tls_start = 0;
__declspec(allocate(".tls$ZZZ")) char *_tls_end = 0;

__declspec(thread) unsigned int __tls_guard = 0;

void __dyn_tls_on_demand_init(void) {
    if (!__tls_guard) {
        __tls_guard = 1;
        _initterm(__xd_a, __xd_z);
    }
}

void __stdcall __dyn_tls_init(void *dll, uint32_t reason, void *reserved) {
    (void)dll;
    (void)reserved;
    if (reason == 1 || reason == 2) {
        __dyn_tls_on_demand_init();
    }
}

__declspec(allocate(".CRT$XLA")) ptls_cb __xl_a = 0;
__declspec(allocate(".CRT$XLC")) ptls_cb __xl_c = __dyn_tls_init;
__declspec(allocate(".CRT$XLZ")) ptls_cb __xl_z = 0;

typedef struct {
    uint64_t StartAddressOfRawData;
    uint64_t EndAddressOfRawData;
    uint64_t AddressOfIndex;
    uint64_t AddressOfCallBacks;
    uint32_t SizeOfZeroFill;
    uint32_t Characteristics;
} IMAGE_TLS_DIRECTORY64;

__attribute__((used))
__declspec(allocate(".rdata$T"))
const IMAGE_TLS_DIRECTORY64 _tls_used = {
    (uint64_t)(uintptr_t)&_tls_start,
    (uint64_t)(uintptr_t)&_tls_end,
    (uint64_t)(uintptr_t)&_tls_index,
    (uint64_t)(uintptr_t)(&__xl_a + 1),
    0,
    0,
};

int atexit(void (*func)(void)) {
    return _crt_atexit(func);
}

/* Проверка канарейки /GS из win_crt_x64.S / win_crt_arm64.S (аварийный выход FAST_FAIL_STACK_COOKIE_CHECK_FAILURE = 2). */
extern void __security_check_cookie(uintptr_t cookie);

/* Поля таблицы раскрутки GS (документированный формат xdata x64 и ARM64). */
#define SFAH_GS_HAS_ALIGNMENT 0x04u
#define SFAH_GS_OFFSET_MASK   (~0x07u)

typedef struct {
    uintptr_t ControlPc;
    uintptr_t ImageBase;
    const void *FunctionEntry;
    uintptr_t EstablisherFrame;
    uintptr_t TargetPc;
    void *ContextRecord;
    void *LanguageHandler;
    const void *HandlerData;
} SFAH_DISPATCHER_CONTEXT;

#if defined(__x86_64__)
typedef struct {
    uint32_t BeginAddress;
    uint32_t EndAddress;
    uint32_t UnwindData;
} SFAH_RUNTIME_FUNCTION_X64;

/* Вычисляет базу XOR канарейки /GS на x64: EstablisherFrame плюс FrameOffset*16 при наличии FrameRegister в UNWIND_INFO. */
static uintptr_t sfah_x64_cookie_xor_base(uintptr_t frame, const SFAH_DISPATCHER_CONTEXT *dc) {
    if (dc == NULL || dc->FunctionEntry == NULL || dc->ImageBase == 0) {
        return frame;
    }
    const SFAH_RUNTIME_FUNCTION_X64 *fn = (const SFAH_RUNTIME_FUNCTION_X64 *)dc->FunctionEntry;
    const uint8_t *unwind_info = (const uint8_t *)(dc->ImageBase + (uintptr_t)fn->UnwindData);
    uint8_t frame_byte = unwind_info[3];
    if ((frame_byte & 0x0Fu) != 0) {
        return frame + (uintptr_t)(frame_byte >> 4) * 16u;
    }
    return frame;
}
#endif

/* Общая проверка канарейки /GS для __GSHandlerCheck и __GSHandlerCheck_SEH* (x64 и ARM64).
 * Формат gs_data: биты 0..1 — EHANDLER/UHANDLER, бит 2 — признак выравненной базы (далее два int32:
 * AlignedBaseOffset и Alignment), биты 3..31 — знаковое смещение CookieOffset, кратное 8. */
void __sfah_gs_check_common(void *establisher_frame, const void *dispatcher_ctx, const uint32_t *gs_data_ptr) {
    if (gs_data_ptr == NULL) {
        __security_check_cookie(0);
    }
    uint32_t gs_data = gs_data_ptr[0];
    int32_t cookie_offset = (int32_t)(gs_data & SFAH_GS_OFFSET_MASK);
    uintptr_t frame = (uintptr_t)establisher_frame;
    uintptr_t cookie_base = frame;

    if ((gs_data & SFAH_GS_HAS_ALIGNMENT) != 0) {
        int32_t aligned_base_offset = (int32_t)gs_data_ptr[1];
        uint32_t alignment = gs_data_ptr[2];
        if (alignment == 0 || (alignment & (alignment - 1u)) != 0) {
            __security_check_cookie(0);
        }
        cookie_base = (frame + (uintptr_t)(intptr_t)aligned_base_offset) & ~(uintptr_t)(alignment - 1u);
    }

    uintptr_t cookie_addr = cookie_base + (uintptr_t)(intptr_t)cookie_offset;
    uintptr_t stored = *(const volatile uintptr_t *)cookie_addr;
#if defined(__x86_64__)
    const SFAH_DISPATCHER_CONTEXT *dc = (const SFAH_DISPATCHER_CONTEXT *)dispatcher_ctx;
    uintptr_t xor_base = sfah_x64_cookie_xor_base(frame, dc);
    __security_check_cookie(stored ^ xor_base);
#elif defined(__aarch64__)
    /* В win_crt_arm64.S __security_push_cookie кладёт __security_cookie ^ sp_before в [sp_before - 8],
     * поэтому sp_before == cookie_addr + 8. */
    (void)dispatcher_ctx;
    __security_check_cookie(stored ^ (cookie_addr + 8u));
#else
    (void)dispatcher_ctx;
    __security_check_cookie(stored ^ frame);
#endif
}

/* Обработчик SEH для кадров с /GS без таблицы областей: проверяет канарейку и отдаёт раскрутку дальше (ExceptionContinueSearch = 1). */
int __GSHandlerCheck(void *exc, void *frame, void *ctx, void *disp) {
    (void)exc;
    (void)ctx;
    const SFAH_DISPATCHER_CONTEXT *dc = (const SFAH_DISPATCHER_CONTEXT *)disp;
    __sfah_gs_check_common(frame, dc, (const uint32_t *)dc->HandlerData);
    return 1;
}

/* Аварийная остановка при выходе за границы массива (FAST_FAIL_RANGE_CHECK_FAILURE = 8). */
__attribute__((noreturn)) void __report_rangecheckfailure(void) {
#if defined(__x86_64__)
    __asm__ volatile("movl $8, %%ecx\n\tint $0x29" ::: "memory");
#elif defined(__aarch64__)
    __asm__ volatile("mov x0, #8\n\tbrk #0xf003" ::: "memory");
#endif
    __builtin_unreachable();
}

/* Операторы new(nothrow) и delete из runtime NativeAOT без зависимости от libcpmt. */
const unsigned char __sfah_std_nothrow __asm__("?nothrow@std@@3Unothrow_t@1@B") = 0;

void *__sfah_op_new_nothrow(size_t n, const void *nt) __asm__("??2@YAPEAX_KAEBUnothrow_t@std@@@Z");
void *__sfah_op_new_nothrow(size_t n, const void *nt) {
    (void)nt;
    return malloc(n ? n : 1);
}

void *__sfah_op_new_arr_nothrow(size_t n, const void *nt) __asm__("??_U@YAPEAX_KAEBUnothrow_t@std@@@Z");
void *__sfah_op_new_arr_nothrow(size_t n, const void *nt) {
    (void)nt;
    return malloc(n ? n : 1);
}

void __sfah_op_delete_sized(void *p, size_t n) __asm__("??3@YAXPEAX_K@Z");
void __sfah_op_delete_sized(void *p, size_t n) {
    (void)n;
    free(p);
}

void __sfah_op_delete(void *p) __asm__("??3@YAXPEAX@Z");
void __sfah_op_delete(void *p) {
    free(p);
}

void __sfah_op_delete_arr(void *p) __asm__("??_V@YAXPEAX@Z");
void __sfah_op_delete_arr(void *p) {
    free(p);
}

#if defined(__aarch64__)
/* Внешние символы атомарных операций MSVC ARM64, на которые ссылаются библиотеки runtime .NET 10 и 11. */
long sfah_InterlockedAnd(volatile long *dest, long val) __asm__("_InterlockedAnd");
long sfah_InterlockedAnd(volatile long *dest, long val) {
    return __atomic_fetch_and(dest, val, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedAnd64(volatile long long *dest, long long val) __asm__("_InterlockedAnd64");
long long sfah_InterlockedAnd64(volatile long long *dest, long long val) {
    return __atomic_fetch_and(dest, val, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedOr(volatile long *dest, long val) __asm__("_InterlockedOr");
long sfah_InterlockedOr(volatile long *dest, long val) {
    return __atomic_fetch_or(dest, val, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedOr64(volatile long long *dest, long long val) __asm__("_InterlockedOr64");
long long sfah_InterlockedOr64(volatile long long *dest, long long val) {
    return __atomic_fetch_or(dest, val, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedIncrement(volatile long *dest) __asm__("_InterlockedIncrement");
long sfah_InterlockedIncrement(volatile long *dest) {
    return __atomic_add_fetch(dest, 1, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedDecrement(volatile long *dest) __asm__("_InterlockedDecrement");
long sfah_InterlockedDecrement(volatile long *dest) {
    return __atomic_sub_fetch(dest, 1, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedIncrement64(volatile long long *dest) __asm__("_InterlockedIncrement64");
long long sfah_InterlockedIncrement64(volatile long long *dest) {
    return __atomic_add_fetch(dest, 1, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedDecrement64(volatile long long *dest) __asm__("_InterlockedDecrement64");
long long sfah_InterlockedDecrement64(volatile long long *dest) {
    return __atomic_sub_fetch(dest, 1, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedExchange(volatile long *dest, long val) __asm__("_InterlockedExchange");
long sfah_InterlockedExchange(volatile long *dest, long val) {
    return __atomic_exchange_n(dest, val, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedExchange64(volatile long long *dest, long long val) __asm__("_InterlockedExchange64");
long long sfah_InterlockedExchange64(volatile long long *dest, long long val) {
    return __atomic_exchange_n(dest, val, __ATOMIC_SEQ_CST);
}

void *sfah_InterlockedExchangePointer(void *volatile *dest, void *val) __asm__("_InterlockedExchangePointer");
void *sfah_InterlockedExchangePointer(void *volatile *dest, void *val) {
    return __atomic_exchange_n(dest, val, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedExchangeAdd(volatile long *dest, long val) __asm__("_InterlockedExchangeAdd");
long sfah_InterlockedExchangeAdd(volatile long *dest, long val) {
    return __atomic_fetch_add(dest, val, __ATOMIC_SEQ_CST);
}

long long sfah_InterlockedExchangeAdd64(volatile long long *dest, long long val) __asm__("_InterlockedExchangeAdd64");
long long sfah_InterlockedExchangeAdd64(volatile long long *dest, long long val) {
    return __atomic_fetch_add(dest, val, __ATOMIC_SEQ_CST);
}

long sfah_InterlockedCompareExchange(volatile long *dest, long exch, long comp) __asm__("_InterlockedCompareExchange");
long sfah_InterlockedCompareExchange(volatile long *dest, long exch, long comp) {
    __atomic_compare_exchange_n(dest, &comp, exch, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return comp;
}

long long sfah_InterlockedCompareExchange64(volatile long long *dest, long long exch, long long comp) __asm__("_InterlockedCompareExchange64");
long long sfah_InterlockedCompareExchange64(volatile long long *dest, long long exch, long long comp) {
    __atomic_compare_exchange_n(dest, &comp, exch, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return comp;
}

void *sfah_InterlockedCompareExchangePointer(void *volatile *dest, void *exch, void *comp) __asm__("_InterlockedCompareExchangePointer");
void *sfah_InterlockedCompareExchangePointer(void *volatile *dest, void *exch, void *comp) {
    __atomic_compare_exchange_n(dest, &comp, exch, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return comp;
}

unsigned char sfah_InterlockedCompareExchange128(
    volatile long long *dest,
    long long exch_hi,
    long long exch_lo,
    long long *comp_result
) __asm__("_InterlockedCompareExchange128");
unsigned char sfah_InterlockedCompareExchange128(
    volatile long long *dest,
    long long exch_hi,
    long long exch_lo,
    long long *comp_result
) {
    __int128 expected = ((__int128)(unsigned long long)comp_result[0]) | (((__int128)comp_result[1]) << 64);
    __int128 desired = ((__int128)(unsigned long long)exch_lo) | (((__int128)exch_hi) << 64);
    if (__atomic_compare_exchange_n((volatile __int128 *)dest, &expected, desired, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
        return 1;
    }
    comp_result[0] = (long long)(unsigned long long)expected;
    comp_result[1] = (long long)(expected >> 64);
    return 0;
}
#endif
