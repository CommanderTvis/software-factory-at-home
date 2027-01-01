/* Ассемблерные помощники CRT под ABI Windows ARM64: проба стека, канарейка /GS и заглушки CFG. */

.text

/* Проба страниц стека: число 16-байтных блоков в x15, sp и x0..x15 сохраняются. */
.globl __chkstk
__chkstk:
    cbz   x15, 2f
    lsl   x16, x15, #4
    mov   x17, sp
1:
    sub   x17, x17, #4096
    subs  x16, x16, #4096
    ldr   xzr, [x17]
    b.gt  1b
2:
    ret

/* Канарейка /GS на ARM64: выделяет 16 байт на стеке (локальная переменная вызывающего в [sp],
 * сама канарейка в [sp, #8] — подтверждено по .xdata в Runtime.WorkstationGC.lib). Портятся только x16, x17. */
.globl __security_push_cookie
__security_push_cookie:
    adrp  x16, __security_cookie
    ldr   x16, [x16, :lo12:__security_cookie]
    mov   x17, sp
    eor   x16, x16, x17
    sub   sp, sp, #16
    str   x16, [sp, #8]
    ret

.globl __security_pop_cookie
__security_pop_cookie:
    ldr   x17, [sp, #8]
    add   sp, sp, #16
    adrp  x16, __security_cookie
    ldr   x16, [x16, :lo12:__security_cookie]
    eor   x17, x17, x16
    mov   x16, sp
    cmp   x17, x16
    b.ne  .Lgs_fail
    ret
.globl __security_check_cookie
__security_check_cookie:
    adrp  x16, __security_cookie
    ldr   x16, [x16, :lo12:__security_cookie]
    cmp   x0, x16
    b.ne  .Lgs_fail
    ret

.Lgs_fail:
    mov   x0, #2
    brk   #0xf003

/* Заглушки Control Flow Guard на ARM64: проверка (цель в x15) просто возвращается,
 * диспетчер (цель в x9, подтверждено по Runtime.WorkstationGC.lib) переходит по x9. */
_guard_check_icall_nop:
    ret

_guard_dispatch_icall_nop:
    br    x9

.section .rdata,"dr"
.p2align 3
.globl __guard_check_icall_fptr
__guard_check_icall_fptr:
    .quad _guard_check_icall_nop

.globl __guard_dispatch_icall_fptr
__guard_dispatch_icall_fptr:
    .quad _guard_dispatch_icall_nop
