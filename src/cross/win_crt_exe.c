/* Точка входа wmainCRTStartup для исполняемых файлов Windows (Exe и WinExe в NativeAOT).
 * Лежит в отдельном объектном файле библиотеки, чтобы не требовать wmain при компоновке DLL. */

#include <stdint.h>

typedef void (*pvfv)(void);
typedef int (*pifv)(void);

extern pifv __xi_a[], __xi_z[];
extern pvfv __xc_a[], __xc_z[];
extern void __sfah_init_security_cookie(void);
extern int _initterm_e(pifv *first, pifv *last);
extern void _initterm(pvfv *first, pvfv *last);
extern int _configure_wide_argv(int mode);
extern int _initialize_wide_environment(void);
extern int *__p___argc(void);
extern uint16_t ***__p___wargv(void);
extern __attribute__((noreturn)) void exit(int code);
extern __attribute__((noreturn)) void _exit(int code);
extern int wmain(int argc, uint16_t **argv);

int wmainCRTStartup(void) {
    __sfah_init_security_cookie();
    if (_initterm_e(__xi_a, __xi_z) != 0) {
        _exit(255);
    }
    _initterm(__xc_a, __xc_z);
    _configure_wide_argv(1);
    _initialize_wide_environment();
    int rc = wmain(*__p___argc(), *__p___wargv());
    exit(rc);
}
