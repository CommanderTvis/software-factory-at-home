/* Обработчики SEH для кадров MSVC с канарейкой /GS и блоками __try/__except/__finally (x64 и ARM64).
 * Лежат в отдельном объектном файле sfah_crt.lib, чтобы не тянуть __C_specific_handler без нужды.
 * Формат данных обработчика: таблица областей C_SCOPE_TABLE (uint32 Count + Count записей по 16 байт),
 * за которой сразу следует слово GSHandlerData (смещение канарейки и флаги EHANDLER/UHANDLER/HasAlignment). */

#include <stddef.h>
#include <stdint.h>

#define SFAH_EXCEPTION_UNWIND 0x66u /* UNWINDING (0x2) | EXIT_UNWIND (0x4) | TARGET_UNWIND (0x20) | COLLIDED_UNWIND (0x40) */
#define SFAH_GS_EHANDLER      0x01u
#define SFAH_GS_UHANDLER      0x02u
#define SFAH_CXX_EXCEPTION    0xE06D7363u

typedef struct {
    uint32_t ExceptionCode;
    uint32_t ExceptionFlags;
} SFAH_EXCEPTION_RECORD;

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

typedef struct {
    uint32_t Count;
    struct {
        uint32_t BeginAddress;
        uint32_t EndAddress;
        uint32_t HandlerAddress;
        uint32_t JumpTarget;
    } ScopeRecord[1];
} SFAH_SCOPE_TABLE;

extern void __sfah_gs_check_common(void *establisher_frame, const void *dispatcher_ctx, const uint32_t *gs_data_ptr);
extern int __C_specific_handler(void *exc, void *frame, void *ctx, void *disp);

static __attribute__((noreturn)) void sfah_fastfail_fatal_app_exit(void) {
#if defined(__x86_64__)
    __asm__ volatile("movl $7, %%ecx\n\tint $0x29" ::: "memory");
#elif defined(__aarch64__)
    __asm__ volatile("mov x0, #7\n\tbrk #0xf003" ::: "memory");
#endif
    __builtin_unreachable();
}

static const uint32_t *sfah_seh_gs_data(const SFAH_DISPATCHER_CONTEXT *dc) {
    const SFAH_SCOPE_TABLE *scope = (const SFAH_SCOPE_TABLE *)dc->HandlerData;
    size_t offset = sizeof(uint32_t) + (size_t)scope->Count * 16u;
    return (const uint32_t *)((const uint8_t *)scope + offset);
}

int __GSHandlerCheck_SEH(void *exc, void *frame, void *ctx, void *disp) {
    const SFAH_EXCEPTION_RECORD *er = (const SFAH_EXCEPTION_RECORD *)exc;
    const SFAH_DISPATCHER_CONTEXT *dc = (const SFAH_DISPATCHER_CONTEXT *)disp;
    const uint32_t *gs_data_ptr = sfah_seh_gs_data(dc);

    /* Сначала проверяем канарейку /GS до вызова любого фильтра или обработчика. */
    __sfah_gs_check_common(frame, dc, gs_data_ptr);

    uint32_t needed = (er->ExceptionFlags & SFAH_EXCEPTION_UNWIND) ? SFAH_GS_UHANDLER : SFAH_GS_EHANDLER;
    if ((gs_data_ptr[0] & needed) != 0) {
        return __C_specific_handler(exc, frame, ctx, disp);
    }
    return 1; /* ExceptionContinueSearch */
}

int __GSHandlerCheck_SEH_noexcept(void *exc, void *frame, void *ctx, void *disp) {
    const SFAH_EXCEPTION_RECORD *er = (const SFAH_EXCEPTION_RECORD *)exc;
    int disposition = __GSHandlerCheck_SEH(exc, frame, ctx, disp);
    /* Необработанное исключение C++ (0xE06D7363), выходящее из noexcept-функции при поиске обработчика, завершает процесс. */
    if (disposition == 1
        && (er->ExceptionFlags & SFAH_EXCEPTION_UNWIND) == 0
        && er->ExceptionCode == SFAH_CXX_EXCEPTION) {
        sfah_fastfail_fatal_app_exit();
    }
    return disposition;
}
