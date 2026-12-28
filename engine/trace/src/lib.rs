//! Записывает, какие файлы процесс и его потомки читали, искали, перечисляли и писали. Движок сборки по этой записи узнаёт входы и
//! выходы любой задачи и команды, в том числе незнакомой. Подключается через LD_PRELOAD, папку для записей задаёт SFAH_TRACE_DIR.
//!
//! У каждого процесса свой файл. Запись: буква и путь, в конце нулевой байт. Буквы: `r` прочитан, `w` записан, `s` спросили, есть ли он,
//! `d` перечислен, `u` удалён, `x` запущен, `n` сеть, `g` программе нужны только коммиты и метки, `!` программа, за которой проследить нельзя.
//! Одно и то же событие процесс пишет один раз: для вопроса «от чего зависит сборка» порядок и число чтений не важны.
#![cfg(target_os = "linux")]
#![allow(
    clippy::missing_safety_doc,
    invalid_runtime_symbol_definitions,
    suspicious_runtime_symbol_definitions
)]

use std::cell::Cell;
use std::ffi::{CStr, c_char, c_int, c_long, c_uint, c_void};
use std::sync::atomic::{AtomicI32, AtomicU64, AtomicUsize, Ordering};

const SLOTS: usize = 1 << 18;
static SEEN: [AtomicU64; SLOTS] = [const { AtomicU64::new(0) }; SLOTS];
/// -1: ещё не открыт, -2: слежка выключена.
static LOG: AtomicI32 = AtomicI32::new(-1);

thread_local! {
    // Собственные обращения к файлам записывать нельзя: получилась бы рекурсия.
    static INSIDE: Cell<bool> = const { Cell::new(false) };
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
        let found = unsafe { libc::dlsym(libc::RTLD_NEXT, self.0.as_ptr()) } as usize;
        self.1.store(found, Ordering::Relaxed);
        found
    }
}

fn errno() -> *mut c_int {
    unsafe { libc::__errno_location() }
}

fn raw_open(path: *const c_char, flags: c_int, mode: c_uint) -> c_int {
    unsafe { libc::syscall(libc::SYS_openat, libc::AT_FDCWD, path, flags, mode) as c_int }
}

/// Новый файл записей этого процесса, -2 при неудаче.
fn create(directory: *const c_char) -> c_int {
    let mut clock = libc::timespec {
        tv_sec: 0,
        tv_nsec: 0,
    };
    unsafe { libc::clock_gettime(libc::CLOCK_REALTIME, &mut clock) };
    let mut name = unsafe { CStr::from_ptr(directory) }.to_bytes().to_vec();
    let pid = unsafe { libc::getpid() };
    name.extend_from_slice(
        format!("/{pid}-{}{:09}.trace\0", clock.tv_sec, clock.tv_nsec).as_bytes(),
    );
    let fd = raw_open(
        name.as_ptr().cast(),
        libc::O_WRONLY | libc::O_CREAT | libc::O_APPEND | libc::O_CLOEXEC,
        0o600,
    );
    if fd < 0 {
        return -2;
    }
    // Программа вправе закрыть все младшие дескрипторы, поэтому свой лежит высоко.
    let high = unsafe { libc::fcntl(fd, libc::F_DUPFD_CLOEXEC, 700) };
    if high < 0 {
        return fd;
    }
    unsafe { libc::syscall(libc::SYS_close, fd) };
    high
}

/// Команда git, чей ответ зависит только от коммитов и меток. Имя ветки, папка git и правки в исходниках отвечают иначе в каждом worktree.
fn is_history_only(line: &[u8]) -> bool {
    const OTHER: [&[u8]; 16] = [
        b"abbrev-ref",
        b"symbolic",
        b"dirty",
        b"broken",
        b"branch",
        b"remote",
        b"--all",
        b"%d",
        b"%D",
        b"%S",
        b"decorate",
        b"@{",
        b"reflog",
        b"-dir",
        b"--show-",
        b"--is-",
    ];
    let mut words = line.split(|b| *b == 0);
    let is_git = words
        .next()
        .is_some_and(|name| name == b"git" || name.ends_with(b"/git"));
    let command = words.next().unwrap_or_default();
    is_git
        && [b"log".as_slice(), b"rev-parse", b"rev-list", b"describe"].contains(&command)
        && !OTHER
            .iter()
            .any(|other| line.windows(other.len()).any(|part| part == *other))
        && !line.windows(9).any(|part| part == b"--git-pat")
}

/// Работает ли MinVer или git, который он запустил. Состояние исходников он спрашивает, только чтобы узнать, есть ли здесь git,
/// а версию выводит из коммитов и меток. Потомкам об этом говорит переменная окружения.
fn is_version_from_git() -> bool {
    const MARK: &CStr = c"SFAH_TRACE_MINVER";
    if !unsafe { libc::getenv(MARK.as_ptr()) }.is_null() {
        return true;
    }
    let file = raw_open(
        c"/proc/self/cmdline".as_ptr(),
        libc::O_RDONLY | libc::O_CLOEXEC,
        0,
    );
    if file < 0 {
        return false;
    }
    let mut line = [0u8; 4096];
    let length = unsafe { libc::syscall(libc::SYS_read, file, line.as_mut_ptr(), line.len()) };
    unsafe { libc::syscall(libc::SYS_close, file) };
    let line = &line[..length.clamp(0, 4096) as usize];
    if length < 4096 && is_history_only(line) {
        return true;
    }
    // dotnet <папка пакетов>/minver/<версия>/build/bin/<framework>/MinVer.dll …
    let is_minver = line.split(|b| *b == 0).nth(1).is_some_and(|program| {
        program.ends_with(b"/MinVer.dll") && program.windows(8).any(|part| part == b"/minver/")
    });
    if is_minver {
        unsafe { libc::setenv(MARK.as_ptr(), c"1".as_ptr(), 1) };
    }
    is_minver
}

/// Процесс, в котором MSBuild выполняет отдельные задачи. Спрашивать о нём позже нельзя: он мог уже завершиться.
fn is_node() -> bool {
    let file = raw_open(
        c"/proc/self/cmdline".as_ptr(),
        libc::O_RDONLY | libc::O_CLOEXEC,
        0,
    );
    if file < 0 {
        return false;
    }
    let mut line = [0u8; 4096];
    let length = unsafe { libc::syscall(libc::SYS_read, file, line.as_mut_ptr(), line.len()) };
    unsafe { libc::syscall(libc::SYS_close, file) };
    line[..length.clamp(0, 4096) as usize]
        .split(|b| *b == 0)
        .any(|word| word.len() > 10 && word[..10].eq_ignore_ascii_case(b"/nodemode:"))
}

/// Первая запись — сама программа.
fn introduce(log: c_int) {
    if log < 0 {
        return;
    }
    let mut exe = [0u8; 4096];
    let length = unsafe {
        libc::syscall(
            libc::SYS_readlinkat,
            libc::AT_FDCWD,
            c"/proc/self/exe".as_ptr(),
            exe.as_mut_ptr(),
            exe.len(),
        )
    };
    if length > 0 {
        write(log, b'x', &exe[..length as usize]);
    }
    if is_node() {
        write(log, b't', b"node");
    }
    if is_version_from_git() {
        write(log, b'g', b"minver");
    }
}

/// Долгоживущий процесс начинает новую сборку: дальше записи идут в файл в этой папке, и повторы снова пишутся.
/// Вызывать, пока другой работы в процессе нет. 0: получилось.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn sfah_trace_rotate(directory: *const c_char) -> c_int {
    let known = log();
    let next = create(directory);
    if known < 0 || next < 0 {
        return -1;
    }
    // Номер дескриптора остаётся прежним: поток, который его уже прочитал, не попадёт в чужой файл.
    let moved = unsafe { libc::syscall(libc::SYS_dup3, next, known, libc::O_CLOEXEC) };
    unsafe { libc::syscall(libc::SYS_close, next) };
    if moved < 0 {
        return -1;
    }
    introduce(known);
    for slot in &SEEN {
        slot.store(0, Ordering::Relaxed);
    }
    0
}

fn log() -> c_int {
    let known = LOG.load(Ordering::Acquire);
    if known != -1 {
        return known;
    }
    let directory = unsafe { libc::getenv(c"SFAH_TRACE_DIR".as_ptr()) };
    let opened = if directory.is_null() {
        -2
    } else {
        create(directory)
    };
    match LOG.compare_exchange(-1, opened, Ordering::AcqRel, Ordering::Acquire) {
        Ok(_) => {
            introduce(opened);
            opened
        }
        Err(other) => {
            if opened >= 0 {
                unsafe { libc::syscall(libc::SYS_close, opened) };
            }
            other
        }
    }
}

fn write(fd: c_int, kind: u8, path: &[u8]) {
    let mut record = [0u8; 4200];
    let length = path.len().min(record.len() - 2);
    record[0] = kind;
    record[1..=length].copy_from_slice(&path[..length]);
    // Дописывание одной записью неделимо: потоки и потомки не перемешают строки.
    unsafe { libc::syscall(libc::SYS_write, fd, record.as_ptr(), length + 2) };
}

fn absolute(directory: c_int, path: &[u8], into: &mut [u8; 4200]) -> usize {
    let mut length = 0;
    if path.first() != Some(&b'/') {
        if directory == libc::AT_FDCWD {
            let got = unsafe { libc::syscall(libc::SYS_getcwd, into.as_mut_ptr(), 4096) };
            length = usize::try_from(got - 1).unwrap_or(0);
        } else {
            let link = format!("/proc/self/fd/{directory}\0");
            let got = unsafe {
                libc::syscall(
                    libc::SYS_readlinkat,
                    libc::AT_FDCWD,
                    link.as_ptr(),
                    into.as_mut_ptr(),
                    4096,
                )
            };
            length = usize::try_from(got).unwrap_or(0);
        }
        into[length] = b'/';
        length += 1;
    }
    let rest = path.len().min(into.len() - length);
    into[length..length + rest].copy_from_slice(&path[..rest]);
    length + rest
}

fn note(kind: u8, directory: c_int, path: *const c_char) {
    if path.is_null()
        || log() < 0
        || INSIDE
            .try_with(|inside| inside.replace(true))
            .unwrap_or(true)
    {
        return;
    }
    let saved = unsafe { *errno() };
    let bytes = unsafe { CStr::from_ptr(path) }.to_bytes();
    if !bytes.is_empty() {
        let mut full = [0u8; 4200];
        let length = absolute(directory, bytes, &mut full);
        record(kind, &full[..length]);
    }
    unsafe { *errno() = saved };
    let _ = INSIDE.try_with(|inside| inside.set(false));
}

fn record(kind: u8, path: &[u8]) {
    if [&b"/proc/"[..], b"/sys/", b"/dev/"]
        .iter()
        .any(|system| path.starts_with(system))
    {
        return;
    }
    let mut hash = 0xcbf2_9ce4_8422_2325u64 ^ u64::from(kind);
    for byte in path {
        hash = (hash ^ u64::from(*byte)).wrapping_mul(0x0100_0000_01b3);
    }
    hash |= 1;
    let mut slot = (hash >> 20) as usize % SLOTS;
    // Переполненная таблица значит лишь повторные записи.
    for _ in 0..16 {
        match SEEN[slot].compare_exchange(0, hash, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => break,
            Err(known) if known == hash => return,
            Err(_) => slot = (slot + 1) % SLOTS,
        }
    }
    write(LOG.load(Ordering::Relaxed), kind, path);
}

fn note_open(directory: c_int, path: *const c_char, flags: c_int) {
    let writes =
        flags & libc::O_ACCMODE != libc::O_RDONLY || flags & (libc::O_CREAT | libc::O_TRUNC) != 0;
    if writes {
        note(b'w', directory, path);
    }
    if flags & libc::O_ACCMODE != libc::O_WRONLY {
        note(
            if flags & libc::O_DIRECTORY != 0 {
                b'd'
            } else {
                b'r'
            },
            directory,
            path,
        );
    }
}

/// Программа без динамического загрузчика не подключит эту библиотеку, а программа с повышенными правами её отбросит.
fn note_exec(path: *const c_char) {
    note(b'x', libc::AT_FDCWD, path);
    if log() < 0 || path.is_null() {
        return;
    }
    let fd = raw_open(path, libc::O_RDONLY | libc::O_CLOEXEC, 0);
    if fd < 0 {
        return;
    }
    let mut head = [0u8; 4096];
    let length = unsafe { libc::syscall(libc::SYS_read, fd, head.as_mut_ptr(), head.len()) };
    let mut stat: libc::stat = unsafe { std::mem::zeroed() };
    let privileged = unsafe { libc::syscall(libc::SYS_fstat, fd, &mut stat) } == 0
        && stat.st_mode & (libc::S_ISUID | libc::S_ISGID) != 0;
    unsafe { libc::syscall(libc::SYS_close, fd) };
    let head = &head[..usize::try_from(length).unwrap_or(0)];
    if privileged || head.starts_with(b"\x7fELF") && !has_interpreter(head) {
        note(b'!', libc::AT_FDCWD, path);
    }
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

type Path = *const c_char;
type Any = *mut c_void;

const HERE: c_int = libc::AT_FDCWD;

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
    fn scandir(path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn scandir64(path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn truncate(path: Path, length: i64) -> c_int { note(b'w', HERE, path); }
    fn truncate64(path: Path, length: i64) -> c_int { note(b'w', HERE, path); }
    fn mkdir(path: Path, mode: c_uint) -> c_int { note(b'w', HERE, path); }
    fn mkdirat(directory: c_int, path: Path, mode: c_uint) -> c_int { note(b'w', directory, path); }
    // Права, как и удаление, содержимого не меняют: от пути оно от этого зависеть не начнёт.
    fn chmod(path: Path, mode: c_uint) -> c_int { note(b'u', HERE, path); }
    fn fchmodat(directory: c_int, path: Path, mode: c_uint, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn utimensat(directory: c_int, path: Path, times: Any, flags: c_int) -> c_int { note(b'w', directory, path); }
    fn utimes(path: Path, times: Any) -> c_int { note(b'w', HERE, path); }
    fn utime(path: Path, times: Any) -> c_int { note(b'w', HERE, path); }
    fn unlink(path: Path) -> c_int { note(b'u', HERE, path); }
    fn unlinkat(directory: c_int, path: Path, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn rmdir(path: Path) -> c_int { note(b'u', HERE, path); }
    fn remove(path: Path) -> c_int { note(b'u', HERE, path); }
    fn rename(from: Path, to: Path) -> c_int { note_move(HERE, from, HERE, to); }
    fn renameat(at: c_int, from: Path, into: c_int, to: Path) -> c_int { note_move(at, from, into, to); }
    fn renameat2(at: c_int, from: Path, into: c_int, to: Path, flags: c_uint) -> c_int { note_move(at, from, into, to); }
    fn link(from: Path, to: Path) -> c_int { note(b'r', HERE, from); note(b'w', HERE, to); }
    fn linkat(at: c_int, from: Path, into: c_int, to: Path, flags: c_int) -> c_int { note(b'r', at, from); note(b'w', into, to); }
    fn symlink(target: Path, path: Path) -> c_int { note(b'w', HERE, path); }
    fn symlinkat(target: Path, directory: c_int, path: Path) -> c_int { note(b'w', directory, path); }
    fn execve(path: Path, arguments: Any, environment: *const Path) -> c_int { note_exec(path); note_environment(path, environment); }
    fn execv(path: Path, arguments: Any) -> c_int { note_exec(path); }
    fn execvp(file: Path, arguments: Any) -> c_int { note_found(file); }
    fn execvpe(file: Path, arguments: Any, environment: *const Path) -> c_int { note_found(file); note_environment(file, environment); }
    fn posix_spawn(pid: Any, path: Path, actions: Any, attributes: Any, arguments: Any, environment: *const Path) -> c_int { note_exec(path); note_environment(path, environment); }
    fn posix_spawnp(pid: Any, file: Path, actions: Any, attributes: Any, arguments: Any, environment: *const Path) -> c_int { note_found(file); note_environment(file, environment); }
    fn connect(socket: c_int, address: *const libc::sockaddr, length: c_uint) -> c_int { note_connect(address); }
}

/// Кто знает текущую папку потока. MSBuild собирает проекты в потоках одного процесса, а папка у процесса одна.
static DIRECTORY: AtomicUsize = AtomicUsize::new(0);

/// Функция пишет папку вызвавшего потока и возвращает её длину, 0: своей папки у потока нет.
#[unsafe(no_mangle)]
pub extern "C" fn sfah_trace_directory(source: extern "C" fn(*mut c_char, usize) -> c_int) {
    DIRECTORY.store(source as usize, Ordering::Release);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn getcwd(into: *mut c_char, size: usize) -> *mut c_char {
    static NEXT: Next = Next::new(c"getcwd");
    let source = DIRECTORY.load(Ordering::Acquire);
    if source != 0 && !into.is_null() {
        let source: extern "C" fn(*mut c_char, usize) -> c_int =
            unsafe { std::mem::transmute(source) };
        if source(into, size) > 0 {
            return into;
        }
    }
    let next: unsafe extern "C" fn(*mut c_char, usize) -> *mut c_char =
        unsafe { std::mem::transmute(NEXT.get()) };
    unsafe { next(into, size) }
}

fn note_stream(path: Path, mode: Path) {
    if mode.is_null() {
        return;
    }
    let mode = unsafe { CStr::from_ptr(mode) }.to_bytes();
    if mode.first() != Some(&b'r') || mode.contains(&b'+') {
        note(b'w', HERE, path);
    }
    if mode.first() == Some(&b'r') || mode.contains(&b'+') {
        note(b'r', HERE, path);
    }
}

fn note_move(at: c_int, from: Path, into: c_int, to: Path) {
    note(b'u', at, from);
    note(b'w', into, to);
}

/// Потомок с очищенным окружением останется без слежки.
fn note_environment(path: Path, environment: *const Path) {
    let mut kept = 0;
    let mut next = environment;
    while !next.is_null() && !unsafe { *next }.is_null() {
        let value = unsafe { CStr::from_ptr(*next) }.to_bytes();
        kept |= u8::from(value.starts_with(b"LD_PRELOAD="))
            | u8::from(value.starts_with(b"SFAH_TRACE_DIR=")) << 1;
        next = unsafe { next.add(1) };
    }
    if kept != 3 {
        note(b'!', HERE, path);
    }
}

/// Программу по имени система ищет в PATH сама.
fn note_found(file: Path) {
    if file.is_null() {
        return;
    }
    let name = unsafe { CStr::from_ptr(file) }.to_bytes();
    if name.contains(&b'/') {
        return note_exec(file);
    }
    let list = unsafe { libc::getenv(c"PATH".as_ptr()) };
    if list.is_null() {
        return;
    }
    for folder in unsafe { CStr::from_ptr(list) }
        .to_bytes()
        .split(|byte| *byte == b':')
    {
        let candidate = [folder, b"/", name, b"\0"].concat();
        let found = unsafe {
            libc::syscall(
                libc::SYS_faccessat,
                libc::AT_FDCWD,
                candidate.as_ptr(),
                libc::X_OK,
            )
        } == 0;
        note(b's', HERE, candidate.as_ptr().cast());
        if found {
            return note_exec(candidate.as_ptr().cast());
        }
    }
}

fn note_connect(address: *const libc::sockaddr) {
    if address.is_null() || log() < 0 {
        return;
    }
    let family = c_int::from(unsafe { (*address).sa_family });
    if family == libc::AF_INET || family == libc::AF_INET6 {
        note(b'n', HERE, c"/network".as_ptr());
    }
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
