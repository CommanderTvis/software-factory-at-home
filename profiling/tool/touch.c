// Отмечает страницы управляемой кучи, к которым обращались после заданного момента.
// Куча закрывается от доступа, первое обращение к странице попадает в обработчик SIGSEGV: он запоминает страницу и открывает её.
// Сборка мусора после этого момента обошла бы всю кучу, поэтому замер идёт с очень большим нулевым поколением.
// Библиотека подключается через LD_PRELOAD: ядро возвращает EFAULT вместо сигнала, и буферы системных вызовов открываются заранее.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <sys/uio.h>
#include <unistd.h>

#define PAGE 4096ul
static uintptr_t low, high;
static unsigned char *touched;
static struct sigaction previous;

static int open_page(uintptr_t address) {
    if (address < low || address >= high) return 0;
    uintptr_t page = address & ~(PAGE - 1);
    __atomic_store_n(&touched[(page - low) / PAGE], 1, __ATOMIC_RELAXED);
    return mprotect((void *)page, PAGE, PROT_READ | PROT_WRITE) == 0;
}

// Сбой вне нулевой страницы, который не удалось снять, — ошибка замера, а не NullReferenceException.
static void report(const siginfo_t *info) {
    char text[256];
    int error = errno;
    if ((uintptr_t)info->si_addr < 65536) return;
    int size = snprintf(text, sizeof text, "touch: адрес %p, код %d, errno %d, куча %lx-%lx\n", info->si_addr, info->si_code, error, low, high);
    if (syscall(SYS_write, 2, text, size) < 0) _exit(139);
}

static void on_fault(int signal, siginfo_t *info, void *context) {
    if (info->si_code == SEGV_ACCERR && open_page((uintptr_t)info->si_addr)) return;
    report(info);
    if (previous.sa_flags & SA_SIGINFO) previous.sa_sigaction(signal, info, context);
    else if (previous.sa_handler != SIG_DFL && previous.sa_handler != SIG_IGN) previous.sa_handler(signal);
    else _exit(139);
}

// Границы кучи — самый большой резерв адресов в процессе, его делает GC. Соседние отображения закрывать нельзя:
// среди них бывают стеки потоков, и без стека ядро не может доставить сигнал и убивает процесс.
static uintptr_t reserve, reserve_end;

#define WRAP_MMAP(name, offset_type) \
    void *name(void *address, size_t size, int protection, int flags, int fd, offset_type offset) { \
        static void *(*real)(void *, size_t, int, int, int, offset_type); \
        if (!real) real = dlsym(RTLD_NEXT, #name); \
        void *result = real(address, size, protection, flags, fd, offset); \
        if (result != MAP_FAILED && protection == PROT_NONE && size > reserve_end - reserve) { \
            reserve = (uintptr_t)result; \
            reserve_end = reserve + size; \
        } \
        return result; \
    }
WRAP_MMAP(mmap, off_t)
WRAP_MMAP(mmap64, off64_t)

// GC резервирует с запасом на выравнивание и возвращает лишнее с краёв.
int munmap(void *address, size_t size) {
    static int (*real)(void *, size_t);
    if (!real) real = dlsym(RTLD_NEXT, "munmap");
    uintptr_t from = (uintptr_t)address, to = from + size;
    if (from <= reserve && to > reserve && to < reserve_end) reserve = to;
    if (to >= reserve_end && from < reserve_end && from > reserve) reserve_end = from;
    return real(address, size);
}

// Закрываются только доступные на запись отображения кучи.
int touch_start(uintptr_t object) {
    static struct { uintptr_t from, to; } maps[65536];
    if (object < reserve || object >= reserve_end) return -2;
    int count = 0;
    char line[512], mode[8];
    FILE *file = fopen("/proc/self/maps", "r");
    if (!file) return -1;
    while (fgets(line, sizeof line, file)) {
        unsigned long from, to;
        if (sscanf(line, "%lx-%lx %7s", &from, &to, mode) != 3 || mode[1] != 'w' || from >= reserve_end || to <= reserve) continue;
        if (count == 65536) return -4;
        maps[count].from = from < reserve ? reserve : from;
        maps[count++].to = to > reserve_end ? reserve_end : to;
    }
    fclose(file);
    touched = mmap(0, (reserve_end - reserve) / PAGE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (touched == MAP_FAILED) return -3;
    low = reserve; high = reserve_end;
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_sigaction = on_fault;
    action.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigaction(SIGSEGV, &action, &previous);
    int protected = 0;
    for (int i = 0; i < count; i++)
        if (mprotect((void *)maps[i].from, maps[i].to - maps[i].from, PROT_NONE) == 0) protected++;
    return protected;
}

int touch_stop(const char *path) {
    // Имя файла может лежать в закрытой куче, поэтому оно читается до вызова ядра.
    char name[1024];
    strncpy(name, path, sizeof name - 1);
    name[sizeof name - 1] = 0;
    FILE *file = fopen(name, "wb");
    if (!file) return -1;
    int count = 0;
    for (uintptr_t i = 0; i < (high - low) / PAGE; i += PAGE) {
        unsigned char resident;
        if (mincore(touched + i, PAGE, &resident) == 0 && !resident) continue;
        for (uintptr_t j = i; j < i + PAGE && j < (high - low) / PAGE; j++)
            if (touched[j]) { uint64_t page = low + j * PAGE; fwrite(&page, 8, 1, file); count++; }
    }
    fclose(file);
    return count;
}

static void open_buffer(const void *buffer, size_t size) {
    if (!low) return;
    for (uintptr_t page = (uintptr_t)buffer & ~(PAGE - 1); page < (uintptr_t)buffer + size; page += PAGE)
        if (page >= low && page < high && !touched[(page - low) / PAGE]) open_page(page);
}

#define WRAP(result, name, arguments, call, buffer, size) \
    result name arguments { \
        static result(*real) arguments; \
        if (!real) real = dlsym(RTLD_NEXT, #name); \
        open_buffer(buffer, size); \
        return real call; \
    }
WRAP(ssize_t, read, (int fd, void *b, size_t n), (fd, b, n), b, n)
WRAP(ssize_t, write, (int fd, const void *b, size_t n), (fd, b, n), b, n)
WRAP(ssize_t, pread, (int fd, void *b, size_t n, off_t o), (fd, b, n, o), b, n)
WRAP(ssize_t, pread64, (int fd, void *b, size_t n, off64_t o), (fd, b, n, o), b, n)
WRAP(ssize_t, pwrite, (int fd, const void *b, size_t n, off_t o), (fd, b, n, o), b, n)
WRAP(ssize_t, pwrite64, (int fd, const void *b, size_t n, off64_t o), (fd, b, n, o), b, n)
