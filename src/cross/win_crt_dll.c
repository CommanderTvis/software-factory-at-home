/* Точка входа _DllMainCRTStartup для динамических библиотек Windows (NativeLib=Shared).
 * Лежит отдельно от wmainCRTStartup, чтобы не требовать DllMain при компоновке .exe. */

#include <stdint.h>

typedef void (*pvfv)(void);
typedef int (*pifv)(void);

extern pifv __xi_a[], __xi_z[];
extern pvfv __xc_a[], __xc_z[];
extern void __sfah_init_security_cookie(void);
extern int _initterm_e(pifv *first, pifv *last);
extern void _initterm(pvfv *first, pvfv *last);
extern int __stdcall DllMain(void *hinst, uint32_t reason, void *reserved);

int __stdcall _DllMainCRTStartup(void *hinst, uint32_t reason, void *reserved) {
    if (reason == 1) {
        __sfah_init_security_cookie();
        if (_initterm_e(__xi_a, __xi_z) != 0) {
            return 0;
        }
        _initterm(__xc_a, __xc_z);
    }
    return DllMain(hinst, reason, reserved);
}
