// Запускает программу для macOS (Mach-O, arm64) на Linux: qemu-aarch64-static -L /usr/aarch64-linux-gnu loader программа [параметры].
// Делает то, что делает dyld: отображает сегменты со сдвигом, проходит цепочки указателей, готовит переменные потоков, зовёт инициализаторы и main.
// Функции libSystem берутся из glibc, а те, у которых на macOS другие числа и структуры, переведены здесь. Чего нет — печатает имя и останавливается.
// Это не macOS: подпись, права страниц и сами библиотеки Apple так не проверить. Зато исполняется настоящий код программы и среды: сборка мусора,
// исключения по нашим таблицам раскрутки, потоки, сокеты.
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <malloc.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pthread.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/epoll.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/random.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/un.h>
#include <sys/utsname.h>
#include <syslog.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>
#include <wchar.h>

typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64;
#define PAGE 16384UL

static char *image;          // начало программы в памяти
static u64 preferred;        // адрес, с которым её связали
static char *program;
static int verbose;

static void die(const char *format, ...)
{
    va_list list;
    va_start(list, format);
    fprintf(stderr, "loader: ");
    vfprintf(stderr, format, list);
    fprintf(stderr, "\n");
    fflush(stderr);
    _exit(125);
}

// Числа ошибок.

static const u8 errors[][2] = { {EDEADLK, 11}, {EAGAIN, 35}, {EINPROGRESS, 36}, {EALREADY, 37}, {ENOTSOCK, 38}, {EDESTADDRREQ, 39}, {EMSGSIZE, 40}, {EPROTOTYPE, 41},
    {ENOPROTOOPT, 42}, {EPROTONOSUPPORT, 43}, {EOPNOTSUPP, 45}, {EAFNOSUPPORT, 47}, {EADDRINUSE, 48}, {EADDRNOTAVAIL, 49}, {ENETDOWN, 50}, {ENETUNREACH, 51}, {ECONNABORTED, 53},
    {ECONNRESET, 54}, {ENOBUFS, 55}, {EISCONN, 56}, {ENOTCONN, 57}, {ETIMEDOUT, 60}, {ECONNREFUSED, 61}, {ELOOP, 62}, {ENAMETOOLONG, 63}, {EHOSTUNREACH, 65}, {ENOTEMPTY, 66},
    {ENOSYS, 78}, {EOVERFLOW, 84}, {ECANCELED, 89} };
static int mac_errno(int value)
{
    for (int i = 0; i < sizeof errors / sizeof *errors; i++)
        if (errors[i][0] == value) return errors[i][1];
    return value;
}
static __thread int told_errno;
static int *m_error(void)
{
    // Программа и сама пишет сюда значение, поэтому errno из glibc забирается: ненулевым его сделает только новая ошибка.
    if (errno) { told_errno = mac_errno(errno); errno = 0; }
    return &told_errno;
}

// Сигналы.

static const u8 signals[32] = { 0, 1, 2, 3, 4, 5, 6, 0, 8, 9, SIGBUS, SIGSEGV, SIGSYS, SIGPIPE, SIGALRM, SIGTERM, SIGURG, SIGSTOP, SIGTSTP, SIGCONT, SIGCHLD, SIGTTIN, SIGTTOU, SIGIO,
    SIGXCPU, SIGXFSZ, SIGVTALRM, SIGPROF, SIGWINCH, SIGPWR, SIGUSR1, SIGUSR2 };
static int mac_signal(int value)
{
    for (int i = 1; i < 32; i++)
        if (signals[i] == value) return i;
    return 0;
}
struct mac_sigaction { void *handler; u32 mask; int flags; };
static struct mac_sigaction handlers[65];
static void set_from(sigset_t *set, u32 mask)
{
    sigemptyset(set);
    for (int i = 1; i < 32; i++)
        if (mask >> (i - 1) & 1 && signals[i]) sigaddset(set, signals[i]);
}
static u32 set_to(const sigset_t *set)
{
    u32 mask = 0;
    for (int i = 1; i < 32; i++)
        if (signals[i] && sigismember(set, signals[i])) mask |= 1u << (i - 1);
    return mask;
}
struct mac_siginfo { int signo, error, code, pid; u32 uid; int status; void *address; u64 rest[9]; };
struct mac_mcontext { u64 far; u32 esr, exception; u64 x[29], fp, lr, sp, pc; u32 cpsr, pad; __uint128_t v[32]; u32 fpsr, fpcr; } __attribute__((aligned(16)));
struct mac_ucontext { int onstack; u32 mask; u64 stack[3]; void *link; u64 size; struct mac_mcontext *context; };
static void on_signal(int number, siginfo_t *info, void *raw)
{
    ucontext_t *linux_context = raw;
    mcontext_t *m = &linux_context->uc_mcontext;
    int saved = errno;
    if (verbose || !handlers[number].handler)
    {
        Dl_info where = { 0 };
        dladdr((void *)m->pc, &where);
        fprintf(stderr, "loader: signal %d at %llx %s, address %llx, from %llx\n", number, m->pc - (u64)image + preferred, where.dli_sname ? where.dli_sname : "", m->fault_address, m->regs[30] - (u64)image + preferred);
    }
    if (!handlers[number].handler) _exit(124);
    struct mac_siginfo mac_info = { mac_signal(number), 0, info->si_code, info->si_pid, info->si_uid, 0, info->si_addr };
    struct mac_mcontext context = { .far = m->fault_address };
    memcpy(context.x, m->regs, 31 * 8);
    context.sp = m->sp; context.pc = m->pc; context.cpsr = m->pstate;
    struct mac_ucontext mac_context = { 0, set_to(&linux_context->uc_sigmask), {0}, 0, sizeof context, &context };
    struct mac_sigaction *handler = &handlers[number];
    if (handler->flags & 0x40)
        ((void (*)(int, void *, void *))handler->handler)(mac_info.signo, &mac_info, &mac_context);
    else
        ((void (*)(int))handler->handler)(mac_info.signo);
    memcpy(m->regs, context.x, 31 * 8);
    m->sp = context.sp; m->pc = context.pc; m->pstate = context.cpsr;
    errno = saved;
}
static int m_sigaction(int mac_number, const struct mac_sigaction *new, struct mac_sigaction *old)
{
    int number = signals[mac_number & 31];
    if (!number) { errno = EINVAL; return -1; }
    struct mac_sigaction before = handlers[number];
    if (new)
    {
        struct sigaction action = { 0 };
        set_from(&action.sa_mask, new->mask);
        int f = new->flags;
        action.sa_flags = SA_SIGINFO | (f & 1 ? SA_ONSTACK : 0) | (f & 2 ? SA_RESTART : 0) | (f & 4 ? SA_RESETHAND : 0) | (f & 8 ? SA_NOCLDSTOP : 0) | (f & 0x10 ? SA_NODEFER : 0);
        if ((u64)new->handler <= 1) { action.sa_handler = new->handler; action.sa_flags &= ~SA_SIGINFO; }
        else action.sa_sigaction = on_signal;
        handlers[number] = *new;
        if (sigaction(number, &action, 0)) return -1;
    }
    if (old) *old = before;
    return 0;
}
static void *m_signal(int number, void *handler)
{
    struct mac_sigaction action = { handler, 0, 2 }, old;
    return m_sigaction(number, &action, &old) ? (void *)-1 : old.handler;
}
static int m_pthread_sigmask(int how, const u32 *set, u32 *old)
{
    sigset_t new, before;
    if (set) set_from(&new, *set);
    int code = pthread_sigmask(how - 1, set ? &new : 0, &before);
    if (old) *old = set_to(&before);
    return code;
}
static int m_kill(int pid, int number) { return kill(pid, signals[number & 31]); }
static int m_pthread_kill(pthread_t thread, int number) { return mac_errno(pthread_kill(thread, signals[number & 31])); }

// Потоки. Размеры структур macOS не меньше, чем у glibc, а начальные значения другие.

static void *ready_mutex(void *p) { if (*(u64 *)p == 0x32AAABA7) memset(p, 0, sizeof(pthread_mutex_t)); return p; }
static void *ready_cond(void *p) { if (*(u64 *)p == 0x3CB0B1BB) memset(p, 0, sizeof(pthread_cond_t)); return p; }
static void *ready_rwlock(void *p) { if (*(u64 *)p == 0x2DA8B3B4) memset(p, 0, sizeof(pthread_rwlock_t)); return p; }
static int m_mutex_lock(void *m) { return mac_errno(pthread_mutex_lock(ready_mutex(m))); }
static int m_mutex_unlock(void *m) { return mac_errno(pthread_mutex_unlock(ready_mutex(m))); }
static int m_cond_signal(void *c) { return pthread_cond_signal(ready_cond(c)); }
static int m_cond_broadcast(void *c) { return pthread_cond_broadcast(ready_cond(c)); }
static int m_cond_wait(void *c, void *m) { return mac_errno(pthread_cond_wait(ready_cond(c), ready_mutex(m))); }
static int m_cond_timedwait(void *c, void *m, const struct timespec *wait)
{
    struct timespec until;
    clock_gettime(CLOCK_MONOTONIC, &until);
    until.tv_sec += wait->tv_sec; until.tv_nsec += wait->tv_nsec;
    if (until.tv_nsec >= 1000000000) { until.tv_nsec -= 1000000000; until.tv_sec++; }
    return mac_errno(pthread_cond_clockwait(ready_cond(c), ready_mutex(m), CLOCK_MONOTONIC, &until));
}
static int m_rdlock(void *l) { return pthread_rwlock_rdlock(ready_rwlock(l)); }
static int m_wrlock(void *l) { return pthread_rwlock_wrlock(ready_rwlock(l)); }
static int m_rwunlock(void *l) { return pthread_rwlock_unlock(ready_rwlock(l)); }
static int m_mutexattr_settype(void *a, int type) { return pthread_mutexattr_settype(a, type == 2 ? PTHREAD_MUTEX_RECURSIVE : type == 1 ? PTHREAD_MUTEX_ERRORCHECK : PTHREAD_MUTEX_NORMAL); }
static int m_attr_setdetachstate(void *a, int state) { return pthread_attr_setdetachstate(a, state == 2 ? PTHREAD_CREATE_DETACHED : PTHREAD_CREATE_JOINABLE); }
static void stack_of(pthread_t thread, void **low, size_t *size)
{
    pthread_attr_t attributes;
    if (pthread_getattr_np(thread, &attributes)) die("pthread_getattr_np");
    pthread_attr_getstack(&attributes, low, size);
    pthread_attr_destroy(&attributes);
}
static void *m_get_stackaddr(pthread_t thread) { void *low; size_t size; stack_of(thread, &low, &size); return (char *)low + size; }
static size_t m_get_stacksize(pthread_t thread) { void *low; size_t size; stack_of(thread, &low, &size); return size; }
static int m_setname(const char *name) { char text[16]; snprintf(text, sizeof text, "%s", name); return pthread_setname_np(pthread_self(), text); }
static int m_threadid(pthread_t thread, u64 *id) { *id = syscall(SYS_gettid); return 0; }

// Переменные потоков: у каждой описание из трёх слов, первое — функция, которая по нему возвращает адрес и не портит других регистров.

static pthread_key_t tlv_key;
static char *tlv_data; static size_t tlv_size, tlv_initialized;
struct tlv { void *thunk; u64 key, offset; };
__attribute__((used)) static void *tlv_block(void)
{
    char *block = pthread_getspecific(tlv_key);
    if (!block)
    {
        block = aligned_alloc(64, (tlv_size + 63) & ~63UL);
        memcpy(block, tlv_data, tlv_initialized);
        memset(block + tlv_initialized, 0, tlv_size - tlv_initialized);
        pthread_setspecific(tlv_key, block);
    }
    return block;
}
__asm__(".text\n.p2align 2\ntlv_get:\n"
    " stp x29, x30, [sp, #-304]!\n mov x29, sp\n str x0, [sp, #16]\n stp x1, x2, [sp, #24]\n stp x3, x4, [sp, #40]\n stp x5, x6, [sp, #56]\n stp x7, x8, [sp, #72]\n"
    " stp x9, x10, [sp, #88]\n stp x11, x12, [sp, #104]\n stp x13, x14, [sp, #120]\n str x15, [sp, #136]\n stp q0, q1, [sp, #144]\n stp q2, q3, [sp, #176]\n stp q4, q5, [sp, #208]\n stp q6, q7, [sp, #240]\n"
    " bl tlv_block\n ldr x16, [sp, #16]\n ldr x16, [x16, #16]\n add x0, x0, x16\n"
    " ldp x1, x2, [sp, #24]\n ldp x3, x4, [sp, #40]\n ldp x5, x6, [sp, #56]\n ldp x7, x8, [sp, #72]\n ldp x9, x10, [sp, #88]\n ldp x11, x12, [sp, #104]\n ldp x13, x14, [sp, #120]\n ldr x15, [sp, #136]\n"
    " ldp q0, q1, [sp, #144]\n ldp q2, q3, [sp, #176]\n ldp q4, q5, [sp, #208]\n ldp q6, q7, [sp, #240]\n ldp x29, x30, [sp], #304\n ret\n");
extern char tlv_get[];
struct tlv_exit { void (*call)(void *); void *argument; struct tlv_exit *next; };
static pthread_key_t exit_key;
static void run_exits(void *list) { for (struct tlv_exit *e = list; e; e = e->next) e->call(e->argument); }
static void m_tlv_atexit(void (*call)(void *), void *argument)
{
    struct tlv_exit *e = malloc(sizeof *e);
    *e = (struct tlv_exit){ call, argument, pthread_getspecific(exit_key) };
    pthread_setspecific(exit_key, e);
}

// Переменное число параметров: на macOS все они на стеке подряд, и va_list — просто указатель. Для glibc это «регистры кончились».

static va_list *on_stack(void *arguments, va_list *list)
{
    struct { void *stack, *gr, *vr; int gr_offset, vr_offset; } value = { arguments, 0, 0, 0, 0 };
    memcpy(list, &value, sizeof value);
    return list;
}
#define VARIADIC(name, register) __asm__(".text\n.p2align 2\nv_" #name ":\n mov " register ", sp\n b s_" #name "\n"); extern char v_##name[];
#define USED __attribute__((used)) static
USED int s_snprintf(char *b, size_t n, const char *f, void *a) { va_list l; on_stack(a, &l); return vsnprintf(b, n, f, l); }
VARIADIC(snprintf, "x3")
USED int s_snprintf_chk(char *b, size_t n, int flag, size_t size, const char *f, void *a) { va_list l; on_stack(a, &l); return vsnprintf(b, n, f, l); }
VARIADIC(snprintf_chk, "x5")
USED int s_fprintf(FILE *o, const char *f, void *a) { va_list l; on_stack(a, &l); return vfprintf(o, f, l); }
VARIADIC(fprintf, "x2")
USED int s_sscanf(const char *t, const char *f, void *a) { va_list l; on_stack(a, &l); return vsscanf(t, f, l); }
VARIADIC(sscanf, "x2")
USED void s_syslog(int p, const char *f, void *a) { va_list l; on_stack(a, &l); vfprintf(stderr, f, l); }
VARIADIC(syslog, "x2")

static const int open_flags[][2] = { {4, O_NONBLOCK}, {8, O_APPEND}, {0x80, O_SYNC}, {0x100, O_NOFOLLOW}, {0x200, O_CREAT}, {0x400, O_TRUNC}, {0x800, O_EXCL}, {0x100000, O_DIRECTORY}, {0x1000000, O_CLOEXEC} };
static int from_flags(int mac) { int v = mac & 3; for (int i = 0; i < 9; i++) if (mac & open_flags[i][0]) v |= open_flags[i][1]; return v; }
static int to_flags(int value) { int v = value & 3; for (int i = 0; i < 9; i++) if ((value & open_flags[i][1]) == open_flags[i][1]) v |= open_flags[i][0]; return v; }
USED int s_open(const char *path, int flags, int *mode) { return open(path, from_flags(flags), flags & 0x200 ? *mode : 0); }
VARIADIC(open, "x2")
USED int s_openat(int at, const char *path, int flags, int *mode) { return openat(at == -2 ? AT_FDCWD : at, path, from_flags(flags), flags & 0x200 ? *mode : 0); }
VARIADIC(openat, "x3")
USED int s_fcntl(int file, int command, int *argument)
{
    int value;
    switch (command)
    {
        case 0: case 1: case 2: return fcntl(file, command, *argument);
        case 3: value = fcntl(file, F_GETFL); return value < 0 ? value : to_flags(value);
        case 4: return fcntl(file, F_SETFL, from_flags(*argument));
        case 67: return fcntl(file, F_DUPFD_CLOEXEC, *argument);
        case 45: case 48: case 73: return 0;                 // F_RDAHEAD, F_NOCACHE, F_SETNOSIGPIPE
        default: errno = EINVAL; return -1;
    }
}
VARIADIC(fcntl, "x2")
USED int s_ioctl(int file, u64 request, void **argument)
{
    switch ((u32)request)
    {
        case 0x4004667f: return ioctl(file, FIONREAD, *argument);
        case 0x8004667e: return ioctl(file, FIONBIO, *argument);
        case 0x40087468: return ioctl(file, TIOCGWINSZ, *argument);
        default: errno = ENOTTY; return -1;
    }
}
VARIADIC(ioctl, "x2")
static int m_vsnprintf(char *b, size_t n, const char *f, void *a) { return s_snprintf(b, n, f, a); }

// Память.

static void *m_mmap(void *address, size_t size, int protection, int flags, int file, off_t offset)
{
    int value = flags & 0x13 | (flags & 0x1000 ? MAP_ANONYMOUS : 0) | (flags & 0x40 ? MAP_NORESERVE : 0);
    if (flags & 0x10 || !(flags & 0x1000)) return mmap(address, size, protection, value, flags & 0x1000 ? -1 : file, offset);
    // Страницы на arm64 у macOS по 16 КБ, и среда ждёт такого выравнивания.
    size = (size + PAGE - 1) & -PAGE;
    char *start = mmap(address, size + PAGE, protection, value, -1, 0);
    if (start == MAP_FAILED) return start;
    char *aligned = (char *)(((u64)start + PAGE - 1) & -PAGE);
    if (aligned != start) munmap(start, aligned - start);
    munmap(aligned + size, start + PAGE - aligned);
    return aligned;
}
static int m_madvise(void *address, size_t size, int advice) { return advice <= 4 ? madvise(address, size, advice) : 0; }
static size_t m_malloc_size(void *p) { return malloc_usable_size(p); }
static void m_pattern16(char *to, const char *pattern, size_t size) { for (size_t i = 0; i < size; i++) to[i] = pattern[i & 15]; }
static int m_vm_allocate(int task, u64 *address, size_t size, int flags)
{
    void *p = m_mmap(flags & 1 ? 0 : (void *)*address, size, PROT_READ | PROT_WRITE, 0x1002 | (flags & 1 ? 0 : 0x10), -1, 0);
    if (p == MAP_FAILED) return 3;
    *address = (u64)p;
    return 0;
}
static int m_vm_deallocate(int task, void *address, size_t size) { return size && munmap(address, size) ? 1 : 0; }
// Копирует страницы кода для переходов из делегатов: исходные страницы только читаются, поэтому копия от общей страницы не отличается.
static int m_vm_remap(int task, u64 *address, size_t size, u64 mask, int flags, int from, char *source, int copy, int *now, int *most, int inherit)
{
    void *p = m_mmap(flags & 1 ? 0 : (void *)*address, size, PROT_READ | PROT_WRITE, 0x1002 | (flags & 1 ? 0 : 0x10), -1, 0);
    if (p == MAP_FAILED) return 3;
    memcpy(p, source, size);
    mprotect(p, size, PROT_READ | PROT_EXEC);
    __builtin___clear_cache(p, (char *)p + size);
    *address = (u64)p; *now = *most = 5;
    return 0;
}
static int mach_task = 0x103;
static int m_zero(void) { return 0; }
static int m_no(void) { errno = ENOSYS; return -1; }

// Часы и сведения о машине.

static int clock_of(int id) { return id == 0 ? CLOCK_REALTIME : id == 12 ? CLOCK_PROCESS_CPUTIME_ID : id == 16 ? CLOCK_THREAD_CPUTIME_ID : CLOCK_MONOTONIC; }
static int m_clock_gettime(int id, struct timespec *t) { return clock_gettime(clock_of(id), t); }
static u64 m_clock_nsec(int id) { struct timespec t; clock_gettime(clock_of(id), &t); return t.tv_sec * 1000000000UL + t.tv_nsec; }
static long m_sysconf(int name)
{
    switch (name)
    {
        case 29: return PAGE;
        case 57: case 58: return sysconf(_SC_NPROCESSORS_ONLN);
        case 200: return sysconf(_SC_PHYS_PAGES) * (long)sysconf(_SC_PAGESIZE) / PAGE;
        case 3: return 100;
        case 5: return 1024;
        case 70: case 71: return 4096;
        case 56: return 1024;
        default: errno = EINVAL; return -1;
    }
}
static int give(const void *value, size_t size, void *to, size_t *length)
{
    if (to) { if (*length < size) { errno = ENOMEM; return -1; } memcpy(to, value, size); }
    if (length) *length = size;
    return 0;
}
static int m_sysctlbyname(const char *name, void *to, size_t *length, void *new, size_t size)
{
    static const char *ones[] = { "hw.optional.arm.FEAT_LSE", "hw.optional.arm.FEAT_RDM", "hw.optional.arm.FEAT_AES", "hw.optional.arm.FEAT_PMULL", "hw.optional.arm.FEAT_SHA1", "hw.optional.arm.FEAT_SHA256",
        "hw.optional.arm.FEAT_DotProd", "hw.optional.arm.FEAT_LRCPC", "hw.optional.armv8_crc32", "hw.optional.neon", "hw.optional.AdvSIMD", "hw.optional.arm.AdvSIMD", "hw.optional.arm.FEAT_FP16", "hw.optional.arm.FEAT_LRCPC2", "hw.optional.arm.FEAT_SHA3", "hw.optional.arm.FEAT_CRC32" };
    int one = 1, cores = sysconf(_SC_NPROCESSORS_ONLN);
    u64 memory = 4UL << 30, page = PAGE, line = 128, cache = 4 << 20;
    if (verbose) fprintf(stderr, "loader: sysctl %s\n", name);
    for (int i = 0; i < sizeof ones / sizeof *ones; i++)
        if (!strcmp(name, ones[i])) return give(&one, 4, to, length);
    if (!strcmp(name, "hw.memsize")) return give(&memory, 8, to, length);
    if (!strcmp(name, "hw.pagesize")) return give(&page, 8, to, length);
    if (!strcmp(name, "hw.cachelinesize")) return give(&line, 8, to, length);
    if (strstr(name, "cachesize")) return give(&cache, 8, to, length);
    if (!strncmp(name, "hw.logicalcpu", 13) || !strncmp(name, "hw.physicalcpu", 14) || !strcmp(name, "hw.ncpu")) return give(&cores, 4, to, length);
    if (!strcmp(name, "kern.osproductversion")) return give("14.0", 5, to, length);
    if (!strcmp(name, "kern.osrelease")) return give("23.0.0", 7, to, length);
    errno = ENOENT;
    return -1;
}
static const char *mib_names[64];
static int m_nametomib(const char *name, int *mib, size_t *count)
{
    static int used;
    // Без места под номера спрашивают только их число.
    if (!mib) { *count = 2; return 0; }
    if (used == 64) die("too many sysctl names");
    mib_names[used] = strdup(name);
    mib[0] = 0x7777; mib[1] = used++; *count = 2;
    return 0;
}
static int m_sysctl(int *mib, u32 count, void *to, size_t *length, void *new, size_t size)
{
    if (mib[0] == 0x7777) return m_sysctlbyname(mib_names[mib[1]], to, length, new, size);
    if (mib[0] == 6) return m_sysctlbyname(mib[1] == 24 ? "hw.memsize" : mib[1] == 7 ? "hw.pagesize" : "hw.ncpu", to, length, new, size);
    if (to) memset(to, 0, *length);     // сведения о процессе: отладчика нет
    return 0;
}
static int m_uname(char *name)
{
    static const char *values[] = { "Darwin", "loader", "23.0.0", "Darwin Kernel Version 23.0.0", "arm64" };
    for (int i = 0; i < 5; i++) strcpy(name + i * 256, values[i]);
    return 0;
}
static int limit_of(int mac) { static const int map[] = { RLIMIT_CPU, RLIMIT_FSIZE, RLIMIT_DATA, RLIMIT_STACK, RLIMIT_CORE, RLIMIT_AS, RLIMIT_MEMLOCK, RLIMIT_NPROC, RLIMIT_NOFILE }; return map[mac]; }
static int m_getrlimit(int mac, struct rlimit *l) { return getrlimit(limit_of(mac), l); }
static int m_setrlimit(int mac, const struct rlimit *l) { return setrlimit(limit_of(mac), l); }
static int m_executable(char *to, u32 *size) { if (*size <= strlen(program)) { *size = strlen(program) + 1; return -1; } strcpy(to, program); return 0; }
static size_t m_strlcpy(char *to, const char *from, size_t size) { size_t n = strlen(from); if (size) { size_t k = n < size ? n : size - 1; memcpy(to, from, k); to[k] = 0; } return n; }
static int m_strerror_r(int value, char *to, size_t size)
{
    for (int i = 0; i < sizeof errors / sizeof *errors; i++) if (errors[i][1] == value) value = errors[i][0];
    snprintf(to, size, "%s", strerror(value));
    return 0;
}

// Файлы.

struct mac_stat { int dev; u16 mode, nlink; u64 ino; u32 uid, gid; int rdev, pad; struct timespec atim, mtim, ctim, birth; u64 size, blocks; int blksize; u32 flags, gen; int spare; u64 more[2]; };
static int put_stat(int code, const struct stat *s, struct mac_stat *m)
{
    if (code) return code;
    *m = (struct mac_stat){ s->st_dev, s->st_mode, s->st_nlink, s->st_ino, s->st_uid, s->st_gid, s->st_rdev, 0, s->st_atim, s->st_mtim, s->st_ctim, s->st_ctim, s->st_size, s->st_blocks, s->st_blksize };
    return 0;
}
static int m_stat(const char *p, void *m) { struct stat s; return put_stat(stat(p, &s), &s, m); }
static int m_lstat(const char *p, void *m) { struct stat s; return put_stat(lstat(p, &s), &s, m); }
static int m_fstat(int f, void *m) { struct stat s; return put_stat(fstat(f, &s), &s, m); }
struct mac_dirent { u64 ino, offset; u16 reclen, namlen; u8 type; char name[1024]; };
static void *m_readdir(DIR *directory)
{
    static __thread struct mac_dirent entry;
    struct dirent *d = readdir(directory);
    if (!d) return 0;
    entry = (struct mac_dirent){ d->d_ino, 0, sizeof entry, strlen(d->d_name), d->d_type };
    strcpy(entry.name, d->d_name);
    return &entry;
}

// Сокеты: семейство и размер адреса в одном байте, свои номера параметров, kqueue вместо epoll.

static int family(int mac) { return mac == 30 ? AF_INET6 : mac; }
static socklen_t address_from(struct sockaddr_storage *to, const u8 *mac, u32 length) { memcpy(to, mac, length); to->ss_family = family(mac[1]); return length; }
static void address_to(u8 *mac, u32 *room, const struct sockaddr_storage *from, socklen_t length)
{
    if (!mac) return;
    memcpy(mac, from, length < *room ? length : *room);
    mac[0] = length; mac[1] = from->ss_family == AF_INET6 ? 30 : from->ss_family;
    *room = length;
}
static int m_socket(int f, int type, int protocol) { return socket(family(f), type, protocol); }
static int m_bind(int s, const u8 *a, u32 n) { struct sockaddr_storage x; return bind(s, (void *)&x, address_from(&x, a, n)); }
static int m_connect(int s, const u8 *a, u32 n) { struct sockaddr_storage x; return connect(s, (void *)&x, address_from(&x, a, n)); }
static int m_accept(int s, u8 *a, u32 *n) { struct sockaddr_storage x; socklen_t k = sizeof x; int r = accept(s, (void *)&x, &k); if (r >= 0) address_to(a, n, &x, k); return r; }
static int m_getsockname(int s, u8 *a, u32 *n) { struct sockaddr_storage x; socklen_t k = sizeof x; int r = getsockname(s, (void *)&x, &k); if (!r) address_to(a, n, &x, k); return r; }
static int m_getpeername(int s, u8 *a, u32 *n) { struct sockaddr_storage x; socklen_t k = sizeof x; int r = getpeername(s, (void *)&x, &k); if (!r) address_to(a, n, &x, k); return r; }
static int option_of(int *level, int name)
{
    if (*level == 41) return name == 27 ? IPV6_V6ONLY : -1;
    if (*level != 0xffff) return *level == IPPROTO_TCP && name == 1 ? TCP_NODELAY : -1;
    *level = SOL_SOCKET;
    switch (name)
    {
        case 4: return SO_REUSEADDR; case 8: return SO_KEEPALIVE; case 0x20: return SO_BROADCAST; case 0x80: return SO_LINGER; case 0x1001: return SO_SNDBUF; case 0x1002: return SO_RCVBUF;
        case 0x1007: return SO_ERROR; case 0x1008: return SO_TYPE; case 2: return SO_ACCEPTCONN;
        default: return -1;
    }
}
static int m_setsockopt(int s, int level, int name, const void *value, u32 size) { int o = option_of(&level, name); return o < 0 ? 0 : setsockopt(s, level, o, value, size); }
static int m_getsockopt(int s, int level, int name, void *value, u32 *size)
{
    int asked = name, o = option_of(&level, name);
    if (o < 0) { errno = ENOPROTOOPT; return -1; }
    int r = getsockopt(s, level, o, value, size);
    if (!r && asked == 0x1007) *(int *)value = mac_errno(*(int *)value);
    return r;
}
static int message_flags(int mac) { return mac & 7 | (mac & 0x80 ? MSG_DONTWAIT : 0) | (mac & 0x80000 ? MSG_NOSIGNAL : 0); }
struct mac_message { u8 *name; u32 namelen; struct iovec *iov; int iovlen; void *control; u32 controllen; int flags; };
static ssize_t m_sendmsg(int s, const struct mac_message *m, int flags)
{
    struct sockaddr_storage x;
    struct msghdr h = { m->name ? &x : 0, m->name ? address_from(&x, m->name, m->namelen) : 0, m->iov, m->iovlen };
    return sendmsg(s, &h, message_flags(flags) | MSG_NOSIGNAL);
}
static ssize_t m_recvmsg(int s, struct mac_message *m, int flags)
{
    struct sockaddr_storage x;
    struct msghdr h = { &x, sizeof x, m->iov, m->iovlen };
    ssize_t r = recvmsg(s, &h, message_flags(flags));
    if (r >= 0) { if (m->name && h.msg_namelen) address_to(m->name, &m->namelen, &x, h.msg_namelen); m->controllen = 0; m->flags = 0; }
    return r;
}
static ssize_t m_recv(int s, void *b, size_t n, int flags) { return recv(s, b, n, message_flags(flags)); }
static ssize_t m_send(int s, const void *b, size_t n, int flags) { return send(s, b, n, message_flags(flags) | MSG_NOSIGNAL); }
struct mac_kevent { u64 ident; int16_t filter; u16 flags; u32 fflags; int64_t data; void *udata; };
static struct { u32 mask; void *udata; } watched[4096];
static int m_kqueue(void) { return epoll_create1(0); }
static int m_kevent(int queue, const struct mac_kevent *changes, int count, struct mac_kevent *events, int room, const struct timespec *wait)
{
    for (int i = 0; i < count; i++)
    {
        const struct mac_kevent *c = &changes[i];
        if (c->ident >= 4096 || c->filter < -2) die("kevent %d %d", (int)c->ident, c->filter);
        u32 bit = c->filter == -1 ? EPOLLIN | EPOLLRDHUP : EPOLLOUT, before = watched[c->ident].mask, mask = c->flags & 2 ? before & ~bit : before | bit;
        struct epoll_event e = { mask | (c->flags & 0x20 ? EPOLLET : 0), { .u64 = c->ident } };
        watched[c->ident].mask = mask;
        watched[c->ident].udata = c->udata;
        int r = epoll_ctl(queue, !mask ? EPOLL_CTL_DEL : before ? EPOLL_CTL_MOD : EPOLL_CTL_ADD, c->ident, &e);
        // Закрытый файл из epoll пропадает сам, а его номер достаётся следующему.
        if (r && errno == ENOENT && mask) r = epoll_ctl(queue, EPOLL_CTL_ADD, c->ident, &e);
        if (r && mask) return -1;
    }
    if (!room) return 0;
    struct epoll_event ready[64];
    int most = room / 2 < 64 ? room / 2 : 64, n = epoll_wait(queue, ready, most ? most : 1, wait ? wait->tv_sec * 1000 + wait->tv_nsec / 1000000 : -1), k = 0;
    if (n < 0) return n;
    for (int i = 0; i < n; i++)
    {
        u32 e = ready[i].events, end = e & (EPOLLHUP | EPOLLERR | EPOLLRDHUP);
        int file = ready[i].data.u64;
        if ((e & EPOLLIN || end) && k < room) events[k++] = (struct mac_kevent){ file, -1, end ? 0x8000 : 0, 0, 1, watched[file].udata };
        if (e & (EPOLLOUT | EPOLLHUP | EPOLLERR) && k < room) events[k++] = (struct mac_kevent){ file, -2, e & (EPOLLHUP | EPOLLERR) ? 0x8000 : 0, 0, 1, watched[file].udata };
    }
    return k;
}

// Сама программа.

struct section { char name[16], segment[16]; u64 address, size; u32 offset, align, reloc, relocs, flags, reserved[3]; };
struct segment { u32 command, length; char name[16]; u64 address, size, offset, file; int most, now; u32 sections, flags; struct section section[]; };
static struct segment *next_segment(int *left, char **place)
{
    while ((*left)-- > 0)
    {
        struct segment *s = (void *)*place;
        *place += s->length;
        if (s->command == 0x19) return s;
    }
    return 0;
}
static struct section *find(const char *segment, const char *name)
{
    int left = *(int *)(image + 16);
    char *place = image + 32;
    for (struct segment *s; (s = next_segment(&left, &place));)
        for (u32 i = 0; i < s->sections; i++)
            if (!strncmp(s->section[i].segment, segment, 16) && !strncmp(s->section[i].name, name, 16)) return &s->section[i];
    return 0;
}
static char *at(u64 address) { return image + (address - preferred); }
static void *m_getsectiondata(const void *header, const char *segment, const char *name, u64 *size)
{
    struct section *s = header == image ? find(segment, name) : 0;
    if (!s) { if (size) *size = 0; return 0; }
    *size = s->size;
    return at(s->address);
}
// libunwind среды узнаёт отсюда, где таблицы раскрутки.
static int m_find_unwind(void *address, struct { void *header, *dwarf; u64 dwarf_size; void *compact; u64 compact_size; } *info)
{
    struct section *text = find("__TEXT", "__text"), *linkedit = find("__TEXT", "__unwind_info"), *frames = find("__TEXT", "__eh_frame");
    if ((char *)address < image || !text || (char *)address >= image + 0x40000000) return 0;
    info->header = image;
    info->dwarf = frames ? at(frames->address) : 0; info->dwarf_size = frames ? frames->size : 0;
    info->compact = linkedit ? at(linkedit->address) : 0; info->compact_size = linkedit ? linkedit->size : 0;
    return 1;
}
static int m_dladdr(const void *address, Dl_info *info)
{
    if ((const char *)address < image || (const char *)address >= image + 0x40000000) return 0;
    *info = (Dl_info){ program, image, 0, 0 };
    return 1;
}
static void *lookup(const char *name);
static void *m_dlopen(const char *name, int mode) { return !name || strstr(name, "libc") || strstr(name, "libSystem") ? (void *)-2 : 0; }
static void *m_dlsym(void *handle, const char *name) { return lookup(name); }
static const char *m_dlerror(void) { return "not in the loader"; }
static int m_atexit(void (*call)(void)) { return atexit(call); }
static void m_chkstk(void) { }
static void m_arc4random(void *to, size_t size) { for (size_t k = 0; k < size; k += 256) if (getentropy((char *)to + k, size - k < 256 ? size - k : 256)) die("getentropy"); }
static int m_random(void *to, size_t size) { m_arc4random(to, size); return 0; }

// Переменные среды на macOS берут у Foundation. Вместо её объектов здесь сами строки C, вместо словаря — environ.
extern char **environ;
static void *m_msgSend(void *object, const char *selector)
{
    if (!strcmp(selector, "processInfo") || !strcmp(selector, "environment")) return environ;
    if (!strcmp(selector, "UTF8String")) return object;
    die("objc_msgSend %s", selector);
    return 0;
}
static long m_environ_count(void *dictionary) { long count = 0; while (environ[count]) count++; return count; }
static void m_environ_apply(void *dictionary, void (*call)(const char *, const char *, void *), void *context)
{
    for (char **e = environ; *e; e++)
    {
        char *name = strdup(*e), *value = strchr(name, '=');
        if (!value) continue;
        *value = 0;
        call(name, value + 1, context);
        free(name);
    }
}
static const char *m_string(const char *text, u32 encoding) { return text; }

// Барьер памяти для всех потоков: среда приостанавливает каждый и читает его регистры, а у Linux для этого есть вызов.
static int m_task_threads(int task, void **threads, u32 *count) { syscall(SYS_membarrier, 1, 0, 0); *threads = 0; *count = 0; return 0; }

static u64 guard = 0x595e9fbd94fda766;

static const struct { const char *name; void *address; } own[] =
{
    {"__error", m_error}, {"sigaction", m_sigaction}, {"signal", m_signal}, {"pthread_sigmask", m_pthread_sigmask}, {"kill", m_kill}, {"pthread_kill", m_pthread_kill},
    {"pthread_mutex_lock", m_mutex_lock}, {"pthread_mutex_unlock", m_mutex_unlock}, {"pthread_cond_signal", m_cond_signal}, {"pthread_cond_broadcast", m_cond_broadcast}, {"pthread_cond_wait", m_cond_wait},
    {"pthread_cond_timedwait_relative_np", m_cond_timedwait}, {"pthread_rwlock_rdlock", m_rdlock}, {"pthread_rwlock_wrlock", m_wrlock}, {"pthread_rwlock_unlock", m_rwunlock},
    {"pthread_mutexattr_settype", m_mutexattr_settype}, {"pthread_attr_setdetachstate", m_attr_setdetachstate}, {"pthread_get_stackaddr_np", m_get_stackaddr}, {"pthread_get_stacksize_np", m_get_stacksize},
    {"pthread_setname_np", m_setname}, {"pthread_threadid_np", m_threadid}, {"_tlv_atexit", m_tlv_atexit}, {"_tlv_bootstrap", tlv_get},
    {"snprintf", v_snprintf}, {"__snprintf_chk", v_snprintf_chk}, {"fprintf", v_fprintf}, {"sscanf", v_sscanf}, {"syslog", v_syslog}, {"vsnprintf", m_vsnprintf},
    {"open", v_open}, {"openat", v_openat}, {"fcntl", v_fcntl}, {"ioctl", v_ioctl},
    {"mmap", m_mmap}, {"madvise", m_madvise}, {"malloc_size", m_malloc_size}, {"memset_pattern16", m_pattern16}, {"vm_allocate", m_vm_allocate}, {"vm_deallocate", m_vm_deallocate}, {"vm_remap", m_vm_remap},
    {"mach_task_self_", &mach_task}, {"task_set_exception_ports", m_zero}, {"mach_port_deallocate", m_zero}, {"_dyld_register_func_for_remove_image", m_zero},
    {"clock_gettime", m_clock_gettime}, {"clock_gettime_nsec_np", m_clock_nsec}, {"sysconf", m_sysconf}, {"sysctlbyname", m_sysctlbyname}, {"sysctl", m_sysctl}, {"sysctlnametomib", m_nametomib}, {"uname", m_uname},
    {"getrlimit", m_getrlimit}, {"setrlimit", m_setrlimit}, {"_NSGetExecutablePath", m_executable}, {"strlcpy", m_strlcpy}, {"strerror_r", m_strerror_r},
    {"stat", m_stat}, {"lstat", m_lstat}, {"fstat", m_fstat}, {"readdir", m_readdir}, {"fstatfs", m_no}, {"statfs", m_no}, {"flock", m_zero}, {"tcgetattr", m_no}, {"tcsetattr", m_no},
    {"socket", m_socket}, {"bind", m_bind}, {"connect", m_connect}, {"accept", m_accept}, {"getsockname", m_getsockname}, {"getpeername", m_getpeername}, {"setsockopt", m_setsockopt}, {"getsockopt", m_getsockopt},
    {"sendmsg", m_sendmsg}, {"recvmsg", m_recvmsg}, {"recv", m_recv}, {"send", m_send}, {"kqueue", m_kqueue}, {"kevent", m_kevent},
    {"getsectiondata", m_getsectiondata}, {"_dyld_find_unwind_sections", m_find_unwind}, {"dladdr", m_dladdr}, {"dlopen", m_dlopen}, {"dlsym", m_dlsym}, {"dlerror", m_dlerror}, {"atexit", m_atexit},
    {"objc_msgSend", m_msgSend}, {"CFDictionaryGetCount", m_environ_count}, {"CFDictionaryApplyFunction", m_environ_apply}, {"CFStringGetCStringPtr", m_string}, {"task_threads", m_task_threads}, {"__chkstk_darwin", m_chkstk},
    {"arc4random_buf", m_arc4random}, {"CCRandomGenerateBytes", m_random}, {"__stderrp", &stderr}, {"__stdoutp", &stdout}, {"__stack_chk_guard", &guard},
};

__attribute__((noreturn, used)) static void missing(const char *name, void *from) { die("%s is not implemented, called from %lx", name, (char *)from - image + preferred); __builtin_unreachable(); }
static void *trap(const char *name)
{
    static u32 *page; static int left;
    if (left < 1) { page = mmap(0, 65536, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0); left = 65536 / 32; }
    u32 *code = page;
    page += 8; left--;
    code[0] = 0x58000080;           // ldr x0, #16
    code[1] = 0xaa1e03e1;           // mov x1, x30
    code[2] = 0x58000090;           // ldr x16, #16
    code[3] = 0xd61f0200;           // br x16
    *(const char **)(code + 4) = name;
    *(void **)(code + 6) = missing;
    __builtin___clear_cache((char *)code, (char *)(code + 8));
    return code;
}
static void *lookup(const char *name)
{
    char text[512];
    snprintf(text, sizeof text, "%s", name);
    if (strncmp(name, "$s", 2) && strchr(text, '$')) *strchr(text, '$') = 0;
    for (int i = 0; i < sizeof own / sizeof *own; i++)
        if (!strcmp(own[i].name, text)) return own[i].address;
    return dlsym(RTLD_DEFAULT, text);
}
static void *resolve(const char *name)
{
    if (*name == '_') name++;
    void *found = lookup(name);
    return found ? found : trap(strdup(name));
}

static void fix(char *data)
{
    u32 *header = (u32 *)data;
    u32 *imports = (u32 *)(data + header[2]);
    if (header[5] != 1 || header[6] != 0) die("import format %d", header[5]);
    void **addresses = calloc(header[4] + 1, 8);
    for (u32 i = 0; i < header[4]; i++) addresses[i] = resolve(data + header[3] + (imports[i] >> 9));
    u32 *starts = (u32 *)(data + header[1]);
    long total = 0;
    for (u32 i = 0; i < starts[0]; i++)
    {
        if (!starts[i + 1]) continue;
        struct { u32 size; u16 page, format; u64 offset; u32 most; u16 count, start[]; } __attribute__((packed)) *segment = (void *)((char *)starts + starts[i + 1]);
        if (segment->format != 2 && segment->format != 6) die("pointer format %d", segment->format);
        for (int p = 0; p < segment->count; p++)
        {
            if (segment->start[p] == 0xffff) continue;
            for (char *place = image + segment->offset + (u64)p * segment->page + segment->start[p]; ; total++)
            {
                u64 value = *(u64 *)place, next = value >> 51 & 0xfff;
                if (value >> 63) *(u64 *)place = (u64)addresses[value & 0xffffff] + (value >> 24 & 0xff);
                else
                {
                    u64 target = (value & 0xfffffffffUL) - (segment->format == 2 ? preferred : 0);
                    *(u64 *)place = (u64)image + target | (value >> 36 & 0xff) << 56;
                }
                if (!next) break;
                place += next * 4;
            }
        }
    }
    if (verbose) fprintf(stderr, "loader: %ld fixups, slide %lx\n", total + 1, (u64)image - preferred);
}

// QEMU 8.2 читает LDAPUR и STLUR с отрицательным смещением не по тому адресу. Обычные LDUR и STUR отличаются от них только порядком обращений к памяти,
// а на x64 он и так такой, какой нужен этим командам.
static void avoid_emulator_bug(struct section *s)
{
    if (!(s->flags & 0x80000400)) return;
    u32 *code = (u32 *)at(s->address);
    for (u64 i = 0; i < s->size / 4; i++)
        if ((code[i] & 0x3f200c00) == 0x19000000 && code[i] >> 20 & 1) code[i] ^= 0x21000000;
}

int main(int argc, char **argv, char **environment)
{
    if (argc < 2) die("usage: loader program [arguments]");
    verbose = getenv("LOADER_VERBOSE") != 0;
    program = realpath(argv[1], 0);
    int file = open(argv[1], O_RDONLY);
    struct stat info;
    if (file < 0 || fstat(file, &info)) die("no file %s", argv[1]);
    char *bytes = mmap(0, info.st_size, PROT_READ, MAP_PRIVATE, file, 0);
    if (*(u32 *)bytes != 0xfeedfacf) die("not Mach-O");
    u64 low = ~0UL, high = 0;
    char *place = bytes + 32;
    int left = *(int *)(bytes + 16);
    for (struct segment *s; (s = next_segment(&left, &place));)
        if (s->file || s->now) { if (s->address < low) low = s->address; if (s->address + s->size > high) high = s->address + s->size; }
    preferred = low;
    image = m_mmap(0, high - low, PROT_NONE, 0x1042, -1, 0);
    place = bytes + 32; left = *(int *)(bytes + 16);
    for (struct segment *s; (s = next_segment(&left, &place));)
    {
        if (!s->now) continue;
        if (mmap(at(s->address), s->size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_FIXED | MAP_ANONYMOUS, -1, 0) == MAP_FAILED) die("no memory");
        if (s->file && mmap(at(s->address), s->file, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_FIXED, file, s->offset) == MAP_FAILED) die("no memory");
    }
    u64 entry = 0;
    char *command = bytes + 32;
    for (int i = *(int *)(bytes + 16); i > 0; i--, command += ((u32 *)command)[1])
    {
        if (*(u32 *)command == 0x80000034) fix(bytes + ((u32 *)command)[2]);
        if (*(u32 *)command == 0x80000028) entry = *(u64 *)(command + 8);
    }

    place = bytes + 32; left = *(int *)(bytes + 16);
    u64 first = 0;
    for (struct segment *s; (s = next_segment(&left, &place));)
        for (u32 i = 0; i < s->sections; i++)
        {
            avoid_emulator_bug(&s->section[i]);
            u32 type = s->section[i].flags & 0xff;
            if (type != 0x11 && type != 0x12) continue;      // обычные и нулевые переменные потоков лежат подряд
            if (!first) { first = s->section[i].address; tlv_data = at(first); }
            tlv_size = s->section[i].address + s->section[i].size - first;
            if (type == 0x11) tlv_initialized = tlv_size;
        }
    pthread_key_create(&tlv_key, 0);
    pthread_key_create(&exit_key, run_exits);

    place = bytes + 32; left = *(int *)(bytes + 16);
    for (struct segment *s; (s = next_segment(&left, &place));)
        if (s->now && mprotect(at(s->address), s->size, s->now)) die("mprotect");
    __builtin___clear_cache(image, image + (high - low));
    struct sigaction crash = { .sa_sigaction = on_signal, .sa_flags = SA_SIGINFO };
    sigaction(SIGSEGV, &crash, 0);
    sigaction(SIGBUS, &crash, 0);
    sigaction(SIGILL, &crash, 0);
    sigaction(SIGTRAP, &crash, 0);
    char *apple[] = { program, 0 };
    struct section *initializers = find("__TEXT", "__init_offsets");
    for (u64 i = 0; initializers && i < initializers->size / 4; i++)
        ((void (*)(int, char **, char **, char **))(image + ((u32 *)at(initializers->address))[i]))(argc - 1, argv + 1, environment, apple);
    exit(((int (*)(int, char **, char **, char **))(image + entry))(argc - 1, argv + 1, environment, apple));
}
