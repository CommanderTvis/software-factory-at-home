/* Ассемблерные помощники CRT под ABI Windows x64: проба стека, проверка канарейки /GS и заглушки CFG. */

.text

/* Проба страниц стека без сдвига %rsp (размер в %rax, все регистры сохраняются). */
.globl __chkstk
.seh_proc __chkstk
__chkstk:
    pushq %rcx
    .seh_pushreg %rcx
    pushq %rax
    .seh_pushreg %rax
    .seh_endprologue
    cmpq  $0x1000, %rax
    leaq  24(%rsp), %rcx
    jb    1f
2:
    subq  $0x1000, %rcx
    testq %rcx, (%rcx)
    subq  $0x1000, %rax
    cmpq  $0x1000, %rax
    ja    2b
1:
    subq  %rax, %rcx
    testq %rcx, (%rcx)
    popq  %rax
    popq  %rcx
    retq
.seh_endproc

/* Проверка канарейки /GS (значение в %rcx). При несовпадении — __fastfail(FAST_FAIL_STACK_COOKIE_CHECK_FAILURE = 2). */
.globl __security_check_cookie
__security_check_cookie:
    cmpq  __security_cookie(%rip), %rcx
    jne   .Lgs_fail
    rolq  $16, %rcx
    testw %cx, %cx
    jne   .Lgs_fail_restore
    retq
.Lgs_fail_restore:
    rorq  $16, %rcx
.Lgs_fail:
    movl  $2, %ecx
    int   $0x29

/* Заглушки Control Flow Guard: проверка возвращает управление, диспетчер переходит на адрес в %rax. */
_guard_check_icall_nop:
    retq

_guard_dispatch_icall_nop:
    jmpq  *%rax

.section .rdata,"dr"
.p2align 3
.globl __guard_check_icall_fptr
__guard_check_icall_fptr:
    .quad _guard_check_icall_nop

.globl __guard_dispatch_icall_fptr
__guard_dispatch_icall_fptr:
    .quad _guard_dispatch_icall_nop
