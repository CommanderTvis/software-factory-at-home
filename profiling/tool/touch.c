// Отмечает страницы управляемой кучи, к которым обращались после заданного момента.
// Куча закрывается от доступа, первое обращение к странице попадает в обработчик SIGSEGV: он запоминает страницу и открывает её.
// Сборка мусора после этого момента обошла бы всю кучу, поэтому замер идёт с очень большим нулевым поколением.
// Библиотека подключается через LD_PRELOAD: ядро возвращает EFAULT вместо сигнала, и буферы системных вызовов открываются заранее.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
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

static void on_fault(int signal, siginfo_t *info, void *context) {
    if (info->si_code == SEGV_ACCERR && open_page((uintptr_t)info->si_addr)) return;
    if (previous.sa_flags & SA_SIGINFO) previous.sa_sigaction(signal, info, context);
    else if (previous.sa_handler != SIG_DFL && previous.sa_handler != SIG_IGN) previous.sa_handler(signal);
    else _exit(139);
}

// Диапазон кучи — непрерывная цепочка анонимных отображений вокруг известного объекта. Закрываются только доступные на запись.
int touch_start(uintptr_t object) {
    static struct { uintptr_t from, to; int writable; } maps[65536];
    int count = 0, home = -1;
    char line[512], mode[8], name[256];
    FILE *file = fopen("/proc/self/maps", "r");
    if (!file) return -1;
    while (fgets(line, sizeof line, file) && count < 65536) {
        unsigned long from, to;
        name[0] = 0;
        sscanf(line, "%lx-%lx %7s %*s %*s %*s %255s", &from, &to, mode, name);
        if (name[0] && !strstr(name, "GC")) { maps[count].from = maps[count].to = 0; count++; continue; }
        maps[count].from = from; maps[count].to = to; maps[count].writable = mode[1] == 'w';
        if (object >= from && object < to) home = count;
        count++;
    }
    fclose(file);
    if (home < 0) return -2;
    int first = home, last = home;
    while (first > 0 && maps[first - 1].to == maps[first].from) first--;
    while (last + 1 < count && maps[last + 1].from == maps[last].to) last++;
    low = maps[first].from; high = maps[last].to;
    touched = mmap(0, (high - low) / PAGE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (touched == MAP_FAILED) return -3;
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_sigaction = on_fault;
    action.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigaction(SIGSEGV, &action, &previous);
    int protected = 0;
    for (int i = first; i <= last; i++)
        if (maps[i].writable && mprotect((void *)maps[i].from, maps[i].to - maps[i].from, PROT_NONE) == 0) protected++;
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
