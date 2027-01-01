//! Linux: библиотеку подключает LD_PRELOAD, и функции с теми же именами встают перед системными. Свои обращения к файлам идут прямыми
//! системными вызовами: обёртка вызвала бы саму себя.

use std::cell::Cell;
use std::ffi::{CStr, c_char, c_int, c_long, c_uint, c_void};
use std::sync::atomic::{AtomicUsize, Ordering};

use crate::{
    HERE, LOG, Path, Text, note, note_clock, note_connect, note_copy, note_environment,
    note_exchange, note_exec, note_fd, note_found, note_glob, note_move, note_open, note_sendmsg,
    note_stream, thread_directory,
};

pub const PRELOAD: &[u8] = b"LD_PRELOAD=";
/// Здесь нет файлов, от которых зависит сборка.
pub const IGNORED: [&[u8]; 3] = [b"/proc/", b"/sys/", b"/dev/"];
/// Вопросы о времени видны ниже.
pub const IS_CLOCK_UNSEEN: bool = false;

thread_local! {
    // Собственные обращения к файлам записывать нельзя: получилась бы рекурсия.
    static INSIDE: Cell<bool> = const { Cell::new(false) };
}

pub fn is_ready() -> bool {
    true
}

/// false: это обращение сделала сама слежка.
pub fn enter() -> bool {
    !INSIDE
        .try_with(|inside| inside.replace(true))
        .unwrap_or(true)
}

pub fn leave() {
    let _ = INSIDE.try_with(|inside| inside.set(false));
}

struct Next(&'static CStr, AtomicUsize);

impl Next {
    const fn new(name: &'static CStr) -> Self {
        Self(name, AtomicUsize::new(0))
    }

    fn get(&self) -> usize {
        let known = self.1.load(Ordering::Relaxed);
        if known != 0 {
            return known;
        }
        let mut found = 0;
        if let Some(version) = version(self.0.to_bytes()) {
            found = unsafe { libc::dlvsym(libc::RTLD_NEXT, self.0.as_ptr(), version.as_ptr()) }
                as usize;
        }
        if found == 0 {
            found = unsafe { libc::dlsym(libc::RTLD_NEXT, self.0.as_ptr()) } as usize;
        }
        self.1.store(found, Ordering::Relaxed);
        found
    }
}

/// Функции, которых в glibc две, и нынешняя версия каждой. Без версии `dlsym` с `RTLD_NEXT` до glibc 2.36 находит старую (ошибка 14932),
/// а та ведёт себя иначе: `realpath` без своего буфера отказывает, и .NET 10 падает при запуске. На arm64 версия у каждой одна.
fn version(name: &[u8]) -> Option<&'static CStr> {
    if !cfg!(target_arch = "x86_64") {
        return None;
    }
    match name {
        b"realpath" => Some(c"GLIBC_2.3"),
        b"posix_spawn" | b"posix_spawnp" => Some(c"GLIBC_2.15"),
        b"clock_gettime" => Some(c"GLIBC_2.17"),
        _ => None,
    }
}

pub fn errno() -> *mut c_int {
    unsafe { libc::__errno_location() }
}

pub fn open_file(path: *const c_char, flags: c_int, mode: c_uint) -> c_int {
    unsafe { libc::syscall(libc::SYS_openat, libc::AT_FDCWD, path, flags, mode) as c_int }
}

pub fn read_file(fd: c_int, into: &mut [u8]) -> usize {
    let got = unsafe { libc::syscall(libc::SYS_read, fd, into.as_mut_ptr(), into.len()) };
    usize::try_from(got).unwrap_or(0)
}

pub fn write_file(fd: c_int, bytes: &[u8]) {
    unsafe { libc::syscall(libc::SYS_write, fd, bytes.as_ptr(), bytes.len()) };
}

pub fn close_file(fd: c_int) {
    unsafe { libc::syscall(libc::SYS_close, fd) };
}

/// Номер `known` теперь значит файл `next`.
pub fn replace_file(next: c_int, known: c_int) -> bool {
    unsafe { libc::syscall(libc::SYS_dup3, next, known, libc::O_CLOEXEC) >= 0 }
}

pub fn is_executable(path: *const c_char) -> bool {
    unsafe { libc::syscall(libc::SYS_faccessat, libc::AT_FDCWD, path, libc::X_OK) == 0 }
}

/// Команда этого процесса: слова через нулевой байт, сколько вместилось.
pub fn arguments(into: &mut [u8]) -> usize {
    let file = open_file(
        c"/proc/self/cmdline".as_ptr(),
        libc::O_RDONLY | libc::O_CLOEXEC,
        0,
    );
    if file < 0 {
        return 0;
    }
    let length = read_file(file, into);
    close_file(file);
    length
}

fn read_link(link: *const c_char, into: &mut [u8]) -> usize {
    let got = unsafe {
        libc::syscall(
            libc::SYS_readlinkat,
            libc::AT_FDCWD,
            link,
            into.as_mut_ptr(),
            into.len(),
        )
    };
    usize::try_from(got).unwrap_or(0)
}

/// Файл программы.
pub fn program(into: &mut [u8]) -> usize {
    read_link(c"/proc/self/exe".as_ptr(), into)
}

pub fn directory(into: &mut [u8]) -> usize {
    let got = unsafe { libc::syscall(libc::SYS_getcwd, into.as_mut_ptr(), into.len()) };
    usize::try_from(got - 1).unwrap_or(0)
}

/// Путь открытого файла или папки.
pub fn path_of(fd: c_int, into: &mut [u8]) -> usize {
    let mut link = Text::new();
    link.add(b"/proc/self/fd/").number(fd as u64, 1);
    read_link(link.pointer(), into)
}

/// Программа без динамического загрузчика не подключит эту библиотеку, а программа с повышенными правами её отбросит.
pub fn escapes(fd: c_int, head: &[u8]) -> bool {
    let mut stat: libc::stat = unsafe { std::mem::zeroed() };
    let privileged = unsafe { libc::syscall(libc::SYS_fstat, fd, &mut stat) } == 0
        && stat.st_mode & (libc::S_ISUID | libc::S_ISGID) != 0;
    privileged || head.starts_with(b"\x7fELF") && !has_interpreter(head)
}

fn has_interpreter(head: &[u8]) -> bool {
    let word = |at: usize, size: usize| {
        head.get(at..at + size).map(|bytes| {
            bytes
                .iter()
                .rev()
                .fold(0usize, |value, byte| value << 8 | *byte as usize)
        })
    };
    // Только 64-разрядные файлы: библиотека собрана такой же и в другие не загрузится.
    if head.get(4) != Some(&2) {
        return false;
    }
    let (Some(offset), Some(size), Some(count)) = (word(32, 8), word(54, 2), word(56, 2)) else {
        return false;
    };
    (0..count).any(|index| word(offset + index * size, 4) == Some(3))
}

macro_rules! follow {
    ($(fn $name:ident($($arg:ident: $type:ty),*) -> $result:ty $note:block)*) => {$(
        #[unsafe(no_mangle)]
        pub unsafe extern "C" fn $name($($arg: $type),*) -> $result {
            static NEXT: Next = Next::new(match CStr::from_bytes_with_nul(concat!(stringify!($name), "\0").as_bytes()) {
                Ok(name) => name,
                Err(_) => panic!(),
            });
            $note
            let next: unsafe extern "C" fn($($type),*) -> $result = unsafe { std::mem::transmute(NEXT.get()) };
            unsafe { next($($arg),*) }
        }
    )*};
}

type Any = *mut c_void;

// У open третий аргумент необязателен. На x86-64 и arm64 под Linux он передаётся там же, где обычный, и лишний безвреден.
follow! {
    fn open(path: Path, flags: c_int, mode: c_uint) -> c_int { note_open(HERE, path, flags); }
    fn open64(path: Path, flags: c_int, mode: c_uint) -> c_int { note_open(HERE, path, flags); }
    fn openat(directory: c_int, path: Path, flags: c_int, mode: c_uint) -> c_int { note_open(directory, path, flags); }
    fn openat64(directory: c_int, path: Path, flags: c_int, mode: c_uint) -> c_int { note_open(directory, path, flags); }
    fn __open_2(path: Path, flags: c_int) -> c_int { note_open(HERE, path, flags); }
    fn __open64_2(path: Path, flags: c_int) -> c_int { note_open(HERE, path, flags); }
    fn __openat_2(directory: c_int, path: Path, flags: c_int) -> c_int { note_open(directory, path, flags); }
    fn __openat64_2(directory: c_int, path: Path, flags: c_int) -> c_int { note_open(directory, path, flags); }
    fn creat(path: Path, mode: c_uint) -> c_int { note(b'w', HERE, path); }
    fn creat64(path: Path, mode: c_uint) -> c_int { note(b'w', HERE, path); }
    fn fopen(path: Path, mode: Path) -> Any { note_stream(path, mode); }
    fn fopen64(path: Path, mode: Path) -> Any { note_stream(path, mode); }
    fn freopen(path: Path, mode: Path, stream: Any) -> Any { note_stream(path, mode); }
    fn freopen64(path: Path, mode: Path, stream: Any) -> Any { note_stream(path, mode); }
    fn stat(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn stat64(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn lstat(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn lstat64(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn fstatat(directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn fstatat64(directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn statx(directory: c_int, path: Path, flags: c_int, mask: c_uint, into: Any) -> c_int { note(b's', directory, path); }
    fn __xstat(version: c_int, path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn __xstat64(version: c_int, path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn __lxstat(version: c_int, path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn __lxstat64(version: c_int, path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn __fxstatat(version: c_int, directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn __fxstatat64(version: c_int, directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn access(path: Path, mode: c_int) -> c_int { note(b's', HERE, path); }
    fn eaccess(path: Path, mode: c_int) -> c_int { note(b's', HERE, path); }
    fn faccessat(directory: c_int, path: Path, mode: c_int, flags: c_int) -> c_int { note(b's', directory, path); }
    fn readlink(path: Path, into: *mut c_char, size: usize) -> isize { note(b's', HERE, path); }
    fn readlinkat(directory: c_int, path: Path, into: *mut c_char, size: usize) -> isize { note(b's', directory, path); }
    fn realpath(path: Path, into: *mut c_char) -> *mut c_char { note(b's', HERE, path); }
    fn __realpath_chk(path: Path, into: *mut c_char, size: usize) -> *mut c_char { note(b's', HERE, path); }
    fn canonicalize_file_name(path: Path) -> *mut c_char { note(b's', HERE, path); }
    fn opendir(path: Path) -> Any { note(b'd', HERE, path); }
    fn fdopendir(fd: c_int) -> Any { note_fd(b'd', fd); }
    fn scandir(path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn scandir64(path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn glob(pattern: Path, flags: c_int, errfunc: Any, pglob: Any) -> c_int { note_glob(pattern); }
    fn glob64(pattern: Path, flags: c_int, errfunc: Any, pglob: Any) -> c_int { note_glob(pattern); }
    fn statfs(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn statfs64(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn statvfs(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn statvfs64(path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn pathconf(path: Path, name: c_int) -> c_long { note(b's', HERE, path); }
    fn truncate(path: Path, length: i64) -> c_int { note(b'w', HERE, path); }
    fn truncate64(path: Path, length: i64) -> c_int { note(b'w', HERE, path); }
    fn mkdir(path: Path, mode: c_uint) -> c_int { note(b'w', HERE, path); }
    fn mkdirat(directory: c_int, path: Path, mode: c_uint) -> c_int { note(b'w', directory, path); }
    fn mkfifo(path: Path, mode: c_uint) -> c_int { note(b'w', HERE, path); }
    fn mkfifoat(directory: c_int, path: Path, mode: c_uint) -> c_int { note(b'w', directory, path); }
    fn mknod(path: Path, mode: c_uint, dev: libc::dev_t) -> c_int { note(b'w', HERE, path); }
    fn mknodat(directory: c_int, path: Path, mode: c_uint, dev: libc::dev_t) -> c_int { note(b'w', directory, path); }
    // Права, как и удаление, содержимого не меняют: от пути оно от этого зависеть не начнёт.
    fn chmod(path: Path, mode: c_uint) -> c_int { note(b'u', HERE, path); }
    fn fchmodat(directory: c_int, path: Path, mode: c_uint, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn chown(path: Path, uid: libc::uid_t, gid: libc::gid_t) -> c_int { note(b'u', HERE, path); }
    fn lchown(path: Path, uid: libc::uid_t, gid: libc::gid_t) -> c_int { note(b'u', HERE, path); }
    fn fchownat(directory: c_int, path: Path, uid: libc::uid_t, gid: libc::gid_t, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn utimensat(directory: c_int, path: Path, times: Any, flags: c_int) -> c_int { note(b'w', directory, path); }
    fn utimes(path: Path, times: Any) -> c_int { note(b'w', HERE, path); }
    fn lutimes(path: Path, times: Any) -> c_int { note(b'w', HERE, path); }
    fn utime(path: Path, times: Any) -> c_int { note(b'w', HERE, path); }
    fn unlink(path: Path) -> c_int { note(b'u', HERE, path); }
    fn unlinkat(directory: c_int, path: Path, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn rmdir(path: Path) -> c_int { note(b'u', HERE, path); }
    fn remove(path: Path) -> c_int { note(b'u', HERE, path); }
    fn rename(from: Path, to: Path) -> c_int { note_move(HERE, from, HERE, to); }
    fn renameat(at: c_int, from: Path, into: c_int, to: Path) -> c_int { note_move(at, from, into, to); }
    fn renameat2(at: c_int, from: Path, into: c_int, to: Path, flags: c_uint) -> c_int {
        if flags & libc::RENAME_EXCHANGE != 0 {
            note_exchange(at, from, into, to);
        } else {
            note_move(at, from, into, to);
        }
    }
    fn link(from: Path, to: Path) -> c_int { note_copy(HERE, from, HERE, to); }
    fn linkat(at: c_int, from: Path, into: c_int, to: Path, flags: c_int) -> c_int { note_copy(at, from, into, to); }
    fn symlink(target: Path, path: Path) -> c_int { note(b'w', HERE, path); }
    fn symlinkat(target: Path, directory: c_int, path: Path) -> c_int { note(b'w', directory, path); }
    fn copy_file_range(fd_in: c_int, off_in: Any, fd_out: c_int, off_out: Any, len: usize, flags: c_uint) -> isize {
        note_fd(b'r', fd_in);
        note_fd(b'w', fd_out);
    }
    fn execve(path: Path, arguments: Any, environment: *const Path) -> c_int { note_exec(path); note_environment(path, environment); }
    fn execv(path: Path, arguments: Any) -> c_int { note_exec(path); }
    fn execvp(file: Path, arguments: Any) -> c_int { note_found(file); }
    fn execvpe(file: Path, arguments: Any, environment: *const Path) -> c_int { note_found(file); note_environment(file, environment); }
    fn posix_spawn(pid: Any, path: Path, actions: Any, attributes: Any, arguments: Any, environment: *const Path) -> c_int { note_exec(path); note_environment(path, environment); }
    fn posix_spawnp(pid: Any, file: Path, actions: Any, attributes: Any, arguments: Any, environment: *const Path) -> c_int { note_found(file); note_environment(file, environment); }
    fn posix_spawn_file_actions_addopen(actions: Any, fd: c_int, path: Path, oflag: c_int, mode: c_uint) -> c_int { note_open(HERE, path, oflag); }
    fn clock_gettime(clock: libc::clockid_t, into: Any) -> c_int { if matches!(clock, libc::CLOCK_REALTIME | libc::CLOCK_REALTIME_COARSE) { note_clock(); } }
    fn gettimeofday(into: Any, zone: Any) -> c_int { note_clock(); }
    fn time(into: Any) -> libc::time_t { note_clock(); }
    fn connect(socket: c_int, address: *const libc::sockaddr, length: c_uint) -> c_int { note_connect(address); }
    fn sendto(socket: c_int, buffer: *const c_void, length: usize, flags: c_int, address: *const libc::sockaddr, address_length: c_uint) -> isize {
        if address_length > 0 {
            note_connect(address);
        }
    }
    fn sendmsg(socket: c_int, message: *const libc::msghdr, flags: c_int) -> isize { note_sendmsg(message); }
}

// Шаблон mkdtemp/mkstemp* меняется на месте, поэтому настоящий путь известен только после вызова.
macro_rules! follow_temp_fd {
    ($(fn $name:ident($template:ident: *mut c_char $(, $arg:ident: $type:ty)*) -> c_int;)*) => {$(
        #[unsafe(no_mangle)]
        pub unsafe extern "C" fn $name($template: *mut c_char $(, $arg: $type)*) -> c_int {
            static NEXT: Next = Next::new(match CStr::from_bytes_with_nul(concat!(stringify!($name), "\0").as_bytes()) {
                Ok(name) => name,
                Err(_) => panic!(),
            });
            let next: unsafe extern "C" fn(*mut c_char $(, $type)*) -> c_int =
                unsafe { std::mem::transmute(NEXT.get()) };
            let fd = unsafe { next($template $(, $arg)*) };
            if fd >= 0 {
                note(b'w', HERE, $template);
            }
            fd
        }
    )*};
}

follow_temp_fd! {
    fn mkstemp(template: *mut c_char) -> c_int;
    fn mkstemp64(template: *mut c_char) -> c_int;
    fn mkstemps(template: *mut c_char, suffixlen: c_int) -> c_int;
    fn mkstemps64(template: *mut c_char, suffixlen: c_int) -> c_int;
    fn mkostemp(template: *mut c_char, flags: c_int) -> c_int;
    fn mkostemp64(template: *mut c_char, flags: c_int) -> c_int;
    fn mkostemps(template: *mut c_char, suffixlen: c_int, flags: c_int) -> c_int;
    fn mkostemps64(template: *mut c_char, suffixlen: c_int, flags: c_int) -> c_int;
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn mkdtemp(template: *mut c_char) -> *mut c_char {
    static NEXT: Next = Next::new(c"mkdtemp");
    let next: unsafe extern "C" fn(*mut c_char) -> *mut c_char =
        unsafe { std::mem::transmute(NEXT.get()) };
    let created = unsafe { next(template) };
    if !created.is_null() {
        note(b'w', HERE, created);
    }
    created
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn getcwd(into: *mut c_char, size: usize) -> *mut c_char {
    static NEXT: Next = Next::new(c"getcwd");
    if thread_directory(into, size) {
        return into;
    }
    let next: unsafe extern "C" fn(*mut c_char, usize) -> *mut c_char =
        unsafe { std::mem::transmute(NEXT.get()) };
    unsafe { next(into, size) }
}

/// Прямой системный вызов минует обёртки. Файловые вызовы так делают редкие программы, и о них нужно знать.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn syscall(
    number: c_long,
    a: c_long,
    b: c_long,
    c: c_long,
    d: c_long,
    e: c_long,
    f: c_long,
) -> c_long {
    static NEXT: Next = Next::new(c"syscall");
    if !INSIDE.try_with(Cell::get).unwrap_or(true) && LOG.load(Ordering::Relaxed) >= 0 {
        match number {
            libc::SYS_openat => note_open(a as c_int, b as Path, c as c_int),
            libc::SYS_statx => note(b's', a as c_int, b as Path),
            libc::SYS_renameat2 => note_move(a as c_int, b as Path, c as c_int, d as Path),
            libc::SYS_openat2 => note(b'!', a as c_int, b as Path),
            _ => {}
        }
    }
    let next: unsafe extern "C" fn(
        c_long,
        c_long,
        c_long,
        c_long,
        c_long,
        c_long,
        c_long,
    ) -> c_long = unsafe { std::mem::transmute(NEXT.get()) };
    unsafe { next(number, a, b, c, d, e, f) }
}
