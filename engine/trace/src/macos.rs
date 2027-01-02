//! macOS: библиотеку подключает DYLD_INSERT_LIBRARIES, а раздел __interpose говорит загрузчику, какую функцию чем заменить. На вызовы из
//! самой этой библиотеки замена не действует. Внутри своих функций можно звать только то, что само файлы не открывает: функции системных
//! библиотек заменены и друг для друга.
//!
//! Программы самой системы (/bin/sh, /usr/bin/git) и подписанные без особого разрешения библиотеку не подключают и потомкам её не
//! передают. Поэтому каждый запуск записывается (`p` новый процесс, `e` тот же процесс стал другой программой, `q` не стал), а каждая
//! подключённая библиотека отзывается записью `l`. Запуск без отзыва значит, что о той программе ничего не известно.

use std::ffi::{CStr, c_char, c_int, c_long, c_uint, c_void};
use std::sync::atomic::{AtomicBool, AtomicI32, Ordering};

use crate::{
    HERE, LOG, Path, Text, log, note, note_connect, note_copy, note_environment, note_exchange,
    note_exec, note_fd, note_found, note_glob, note_move, note_open, note_sendmsg, note_stream,
    thread_directory, write,
};

pub const PRELOAD: &[u8] = b"DYLD_INSERT_LIBRARIES=";
pub const IGNORED: [&[u8]; 1] = [b"/dev/"];
/// За вопросами о времени здесь не следят, поэтому считается, что его спрашивает каждая программа.
pub const IS_CLOCK_UNSEEN: bool = true;

type Any = *mut c_void;

/// До этого у процесса ещё нет ни окружения, ни команды.
static READY: AtomicBool = AtomicBool::new(false);

pub fn is_ready() -> bool {
    READY.load(Ordering::Acquire)
}

pub fn enter() -> bool {
    true
}

pub fn leave() {}

#[used]
#[unsafe(link_section = "__DATA,__mod_init_func,mod_init_funcs")]
static START: extern "C" fn() = start;

extern "C" fn start() {
    READY.store(true, Ordering::Release);
    let log = log();
    if log >= 0 {
        write_number(log, b'l', unsafe { libc::getpid() }, b"");
    }
}

fn write_number(log: c_int, kind: u8, process: c_int, program: &[u8]) {
    let mut text = Text::new();
    text.number(process as u64, 1).add(b" ").add(program);
    write(log, kind, &text.0[..text.1]);
}

pub fn errno() -> *mut c_int {
    unsafe { libc::__error() }
}

pub fn open_file(path: *const c_char, flags: c_int, mode: c_uint) -> c_int {
    unsafe { libc::open(path, flags, mode) }
}

pub fn read_file(fd: c_int, into: &mut [u8]) -> usize {
    let got = unsafe { libc::read(fd, into.as_mut_ptr().cast(), into.len()) };
    usize::try_from(got).unwrap_or(0)
}

pub fn write_file(fd: c_int, bytes: &[u8]) {
    unsafe { libc::write(fd, bytes.as_ptr().cast(), bytes.len()) };
}

pub fn close_file(fd: c_int) {
    unsafe { libc::close(fd) };
}

pub fn replace_file(next: c_int, known: c_int) -> bool {
    unsafe {
        libc::dup2(next, known) >= 0 && libc::fcntl(known, libc::F_SETFD, libc::FD_CLOEXEC) >= 0
    }
}

pub fn is_executable(path: *const c_char) -> bool {
    unsafe { libc::access(path, libc::X_OK) == 0 }
}

/// Команда этого процесса: слова через нулевой байт, сколько вместилось.
pub fn arguments(into: &mut [u8]) -> usize {
    let (count, words) = unsafe { (*libc::_NSGetArgc(), *libc::_NSGetArgv()) };
    if words.is_null() {
        return 0;
    }
    let mut length = 0;
    for index in 0..usize::try_from(count).unwrap_or(0) {
        let word = unsafe { *words.add(index) };
        if word.is_null() {
            break;
        }
        let word = unsafe { CStr::from_ptr(word) }.to_bytes_with_nul();
        let size = word.len().min(into.len() - length);
        into[length..length + size].copy_from_slice(&word[..size]);
        length += size;
    }
    length
}

/// Файл программы.
pub fn program(into: &mut [u8]) -> usize {
    let got = unsafe {
        libc::proc_pidpath(
            libc::getpid(),
            into.as_mut_ptr().cast(),
            into.len().min(4 * libc::PATH_MAX as usize) as u32,
        )
    };
    usize::try_from(got).unwrap_or(0)
}

pub fn directory(into: &mut [u8]) -> usize {
    let fd = open_file(c".".as_ptr(), libc::O_RDONLY | libc::O_CLOEXEC, 0);
    if fd < 0 {
        return 0;
    }
    let length = path_of(fd, into);
    close_file(fd);
    length
}

/// Путь открытого файла или папки.
pub fn path_of(fd: c_int, into: &mut [u8]) -> usize {
    if into.len() < libc::PATH_MAX as usize
        || unsafe { libc::fcntl(fd, libc::F_GETPATH, into.as_mut_ptr()) } < 0
    {
        return 0;
    }
    into.iter().position(|byte| *byte == 0).unwrap_or(0)
}

/// Программа системы, сценарий для неё или программа с повышенными правами: библиотеку она не подключит.
pub fn escapes(fd: c_int, head: &[u8]) -> bool {
    let mut stat: libc::stat = unsafe { std::mem::zeroed() };
    if unsafe { libc::fstat(fd, &mut stat) } == 0
        && stat.st_mode & (libc::S_ISUID | libc::S_ISGID) != 0
    {
        return true;
    }
    if let Some(line) = head.strip_prefix(b"#!") {
        return is_protected(line.trim_ascii_start());
    }
    let mut path = [0u8; 4096];
    let length = path_of(fd, &mut path);
    is_protected(&path[..length])
}

fn is_protected(path: &[u8]) -> bool {
    [&b"/bin/"[..], b"/sbin/", b"/usr/", b"/System/"]
        .iter()
        .any(|folder| path.starts_with(folder))
        && !path.starts_with(b"/usr/local/")
}

/// Процесс, который прямо сейчас становится другой программой: execvp внутри вызывает execve, а запуск здесь один.
static LEAVING: AtomicI32 = AtomicI32::new(0);

fn become_other(program: Path, call: impl FnOnce() -> c_int) -> c_int {
    let process = unsafe { libc::getpid() };
    if LOG.load(Ordering::Relaxed) < 0
        || program.is_null()
        || LEAVING.swap(process, Ordering::AcqRel) == process
    {
        return call();
    }
    let name = unsafe { CStr::from_ptr(program) }.to_bytes();
    write_number(log(), b'e', process, name);
    let answer = call();
    // Сюда приходят, только если программа не запустилась.
    let saved = unsafe { *errno() };
    LEAVING.store(0, Ordering::Release);
    write_number(log(), b'q', process, name);
    unsafe { *errno() = saved };
    answer
}

/// Программам системы библиотеку не передают: macOS с защитой (SIP) убрала бы её из окружения сама, а без защиты они arm64e, обычную
/// arm64 не принимают и не запускаются вовсе. Память выделять нельзя: так запускает программы и потомок после fork.
struct Spared([*const c_char; 4096]);

impl Spared {
    fn new() -> Self {
        Self([std::ptr::null(); 4096])
    }

    /// Окружение для программы. Слишком большое остаётся прежним.
    fn choose(&mut self, is_lost: bool, environment: *const Path) -> *const Path {
        if !is_lost || environment.is_null() {
            return environment;
        }
        let mut next = environment;
        let mut count = 0;
        while !unsafe { *next }.is_null() {
            let value = unsafe { *next };
            if !unsafe { CStr::from_ptr(value) }
                .to_bytes()
                .starts_with(PRELOAD)
            {
                // Последнее место занимает нулевой указатель.
                if count + 1 == self.0.len() {
                    return environment;
                }
                self.0[count] = value;
                count += 1;
            }
            next = unsafe { next.add(1) };
        }
        self.0[count] = std::ptr::null();
        self.0.as_ptr()
    }
}

/// То же для вызовов, которые берут окружение самого процесса. Вернуться они могут, только если программа не запустилась.
fn become_spared(is_lost: bool, program: Path, call: impl FnOnce() -> c_int) -> c_int {
    let place = unsafe { libc::_NSGetEnviron() };
    let kept = unsafe { *place };
    let mut spared = Spared::new();
    unsafe { *place = spared.choose(is_lost, kept as *const Path) as *mut *mut c_char };
    let answer = become_other(program, call);
    unsafe { *place = kept };
    answer
}

type Spawn = unsafe extern "C" fn(
    *mut libc::pid_t,
    Path,
    *const libc::posix_spawn_file_actions_t,
    *const libc::posix_spawnattr_t,
    *const *mut c_char,
    *const *mut c_char,
) -> c_int;

fn start_other(
    next: Spawn,
    pid: *mut libc::pid_t,
    program: Path,
    actions: *const libc::posix_spawn_file_actions_t,
    attributes: *const libc::posix_spawnattr_t,
    arguments: *const *mut c_char,
    environment: *const *mut c_char,
) -> c_int {
    const SET_EXEC: i16 = 0x40;
    let mut flags = 0;
    if !attributes.is_null() {
        unsafe { libc::posix_spawnattr_getflags(attributes, &mut flags) };
    }
    if flags & SET_EXEC != 0 {
        return become_other(program, || unsafe {
            next(pid, program, actions, attributes, arguments, environment)
        });
    }
    let mut started = 0;
    let answer = unsafe {
        next(
            &mut started,
            program,
            actions,
            attributes,
            arguments,
            environment,
        )
    };
    if answer == 0 {
        if !pid.is_null() {
            unsafe { *pid = started };
        }
        if LOG.load(Ordering::Relaxed) >= 0 && !program.is_null() {
            let saved = unsafe { *errno() };
            write_number(
                log(),
                b'p',
                started,
                unsafe { CStr::from_ptr(program) }.to_bytes(),
            );
            unsafe { *errno() = saved };
        }
    }
    answer
}

#[repr(C)]
struct Replacement(*const c_void, *const c_void);

unsafe impl Sync for Replacement {}

macro_rules! replace {
    ($($original:path => $name:ident;)*) => {$(
        const _: () = {
            #[used]
            #[unsafe(link_section = "__DATA,__interpose")]
            static PAIR: Replacement = Replacement($name as *const c_void, $original as *const c_void);
        };
    )*};
}

macro_rules! follow {
    ($(fn $name:ident = $original:path, ($($arg:ident: $type:ty),*) -> $result:ty $note:block)*) => {$(
        unsafe extern "C" fn $name($($arg: $type),*) -> $result {
            $note
            unsafe { $original($($arg),*) }
        }
        replace! { $original => $name; }
    )*};
}

/// Чего нет в крейте libc.
mod other {
    use super::{Any, Path, c_char, c_int, c_uint, c_void};

    unsafe extern "C" {
        // .NET собирает System.Native и среду выполнения с __DARWIN_NON_CANCELABLE=1, поэтому открытия файлов
        // и сетевые соединения на macOS идут через варианты $NOCANCEL и $DARWIN_EXTSN.
        #[link_name = "open$NOCANCEL"]
        pub fn open_nocancel(path: Path, flags: c_int, ...) -> c_int;
        #[link_name = "openat$NOCANCEL"]
        pub fn openat_nocancel(directory: c_int, path: Path, flags: c_int, ...) -> c_int;
        #[link_name = "creat$NOCANCEL"]
        pub fn creat_nocancel(path: Path, mode: libc::mode_t) -> c_int;
        #[link_name = "fopen$DARWIN_EXTSN"]
        pub fn fopen_extsn(path: Path, mode: Path) -> *mut libc::FILE;
        #[link_name = "connect$NOCANCEL"]
        pub fn connect_nocancel(
            socket: c_int,
            address: *const libc::sockaddr,
            length: libc::socklen_t,
        ) -> c_int;
        #[link_name = "sendto$NOCANCEL"]
        pub fn sendto_nocancel(
            socket: c_int,
            buffer: *const c_void,
            length: usize,
            flags: c_int,
            address: *const libc::sockaddr,
            address_length: libc::socklen_t,
        ) -> isize;
        #[link_name = "sendmsg$NOCANCEL"]
        pub fn sendmsg_nocancel(socket: c_int, message: *const libc::msghdr, flags: c_int)
        -> isize;
        #[link_name = "system$NOCANCEL"]
        pub fn system_nocancel(command: Path) -> c_int;
        #[link_name = "popen$DARWIN_EXTSN"]
        pub fn popen_extsn(command: Path, mode: Path) -> *mut libc::FILE;
        #[link_name = "realpath"]
        pub fn realpath_old(path: Path, into: *mut c_char) -> *mut c_char;
        pub fn mkostemp(template: *mut c_char, oflags: c_int) -> c_int;
        pub fn mkostemps(template: *mut c_char, suffixlen: c_int, oflags: c_int) -> c_int;
        pub fn getattrlist(path: Path, list: Any, into: Any, size: usize, options: c_uint)
        -> c_int;
        pub fn getattrlistat(
            directory: c_int,
            path: Path,
            list: Any,
            into: Any,
            size: usize,
            options: u64,
        ) -> c_int;
        pub fn setattrlist(path: Path, list: Any, from: Any, size: usize, options: c_uint)
        -> c_int;
        pub fn execvP(file: Path, search: Path, arguments: *const *const c_char) -> c_int;
        #[cfg_attr(target_arch = "x86_64", link_name = "scandir$INODE64")]
        pub fn scandir(path: Path, list: Any, filter: Any, order: Any) -> c_int;
        #[cfg_attr(target_arch = "x86_64", link_name = "fts_open$INODE64")]
        pub fn fts_open(paths: *const Path, options: c_int, compare: Any) -> Any;
        pub fn copyfile(from: Path, to: Path, state: Any, flags: c_uint) -> c_int;
        pub fn exchangedata(from: Path, to: Path, options: c_uint) -> c_int;
        pub fn removefile(path: Path, state: Any, flags: u32) -> c_int;
        pub fn stat64(path: Path, into: Any) -> c_int;
        pub fn lstat64(path: Path, into: Any) -> c_int;
        pub fn fstatat64(directory: c_int, path: Path, into: Any, flags: c_int) -> c_int;
        pub fn statfs64(path: Path, into: Any) -> c_int;

        // На x86_64 рядом с $INODE64 остаются старые имена без суффикса: их могут звать старые программы и P/Invoke.
        #[cfg(target_arch = "x86_64")]
        #[link_name = "stat"]
        pub fn stat_old(path: Path, into: Any) -> c_int;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "lstat"]
        pub fn lstat_old(path: Path, into: Any) -> c_int;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "fstatat"]
        pub fn fstatat_old(directory: c_int, path: Path, into: Any, flags: c_int) -> c_int;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "statfs"]
        pub fn statfs_old(path: Path, into: Any) -> c_int;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "opendir"]
        pub fn opendir_old(path: Path) -> *mut libc::DIR;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "fdopendir"]
        pub fn fdopendir_old(fd: c_int) -> *mut libc::DIR;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "scandir"]
        pub fn scandir_old(path: Path, list: Any, filter: Any, order: Any) -> c_int;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "fts_open"]
        pub fn fts_open_old(paths: *const Path, options: c_int, compare: Any) -> Any;
        #[cfg(target_arch = "x86_64")]
        #[link_name = "glob"]
        pub fn glob_old(pattern: Path, flags: c_int, errfunc: Any, pglob: Any) -> c_int;
    }
}

follow! {
    fn sfah_creat = libc::creat, (path: Path, mode: libc::mode_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_creat_nocancel = other::creat_nocancel, (path: Path, mode: libc::mode_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_fopen = libc::fopen, (path: Path, mode: Path) -> *mut libc::FILE { note_stream(path, mode); }
    fn sfah_fopen_extsn = other::fopen_extsn, (path: Path, mode: Path) -> *mut libc::FILE { note_stream(path, mode); }
    fn sfah_freopen = libc::freopen, (path: Path, mode: Path, stream: *mut libc::FILE) -> *mut libc::FILE { note_stream(path, mode); }
    fn sfah_stat = libc::stat, (path: Path, into: *mut libc::stat) -> c_int { note(b's', HERE, path); }
    fn sfah_stat64 = other::stat64, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_lstat = libc::lstat, (path: Path, into: *mut libc::stat) -> c_int { note(b's', HERE, path); }
    fn sfah_lstat64 = other::lstat64, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_fstatat = libc::fstatat, (directory: c_int, path: Path, into: *mut libc::stat, flags: c_int) -> c_int { note(b's', directory, path); }
    fn sfah_fstatat64 = other::fstatat64, (directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn sfah_statfs = libc::statfs, (path: Path, into: *mut libc::statfs) -> c_int { note(b's', HERE, path); }
    fn sfah_statfs64 = other::statfs64, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_statvfs = libc::statvfs, (path: Path, into: *mut libc::statvfs) -> c_int { note(b's', HERE, path); }
    fn sfah_pathconf = libc::pathconf, (path: Path, name: c_int) -> c_long { note(b's', HERE, path); }
    fn sfah_getattrlist = other::getattrlist, (path: Path, list: Any, into: Any, size: usize, options: c_uint) -> c_int { note(b's', HERE, path); }
    fn sfah_getattrlistat = other::getattrlistat, (directory: c_int, path: Path, list: Any, into: Any, size: usize, options: u64) -> c_int { note(b's', directory, path); }
    fn sfah_getattrlistbulk = libc::getattrlistbulk, (directory: c_int, list: Any, into: Any, size: usize, options: u64) -> c_int { note_fd(b'd', directory); }
    fn sfah_access = libc::access, (path: Path, mode: c_int) -> c_int { note(b's', HERE, path); }
    fn sfah_faccessat = libc::faccessat, (directory: c_int, path: Path, mode: c_int, flags: c_int) -> c_int { note(b's', directory, path); }
    fn sfah_readlink = libc::readlink, (path: Path, into: *mut c_char, size: usize) -> isize { note(b's', HERE, path); }
    fn sfah_readlinkat = libc::readlinkat, (directory: c_int, path: Path, into: *mut c_char, size: usize) -> isize { note(b's', directory, path); }
    fn sfah_realpath = libc::realpath, (path: Path, into: *mut c_char) -> *mut c_char { note(b's', HERE, path); }
    fn sfah_realpath_old = other::realpath_old, (path: Path, into: *mut c_char) -> *mut c_char { note(b's', HERE, path); }
    fn sfah_getxattr = libc::getxattr, (path: Path, name: Path, value: Any, size: usize, position: u32, options: c_int) -> isize { note(b'r', HERE, path); }
    fn sfah_listxattr = libc::listxattr, (path: Path, list: *mut c_char, size: usize, options: c_int) -> isize { note(b's', HERE, path); }
    fn sfah_opendir = libc::opendir, (path: Path) -> *mut libc::DIR { note(b'd', HERE, path); }
    fn sfah_fdopendir = libc::fdopendir, (fd: c_int) -> *mut libc::DIR { note_fd(b'd', fd); }
    fn sfah_scandir = other::scandir, (path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn sfah_fts_open = other::fts_open, (paths: *const Path, options: c_int, compare: Any) -> Any { note_fts(paths); }
    fn sfah_glob = libc::glob, (pattern: Path, flags: c_int, errfunc: Option<extern "C" fn(Path, c_int) -> c_int>, pglob: *mut libc::glob_t) -> c_int { note_glob(pattern); }
    fn sfah_truncate = libc::truncate, (path: Path, length: libc::off_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_mkdir = libc::mkdir, (path: Path, mode: libc::mode_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_mkdirat = libc::mkdirat, (directory: c_int, path: Path, mode: libc::mode_t) -> c_int { note(b'w', directory, path); }
    fn sfah_mkfifo = libc::mkfifo, (path: Path, mode: libc::mode_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_mknod = libc::mknod, (path: Path, mode: libc::mode_t, dev: libc::dev_t) -> c_int { note(b'w', HERE, path); }
    fn sfah_chmod = libc::chmod, (path: Path, mode: libc::mode_t) -> c_int { note(b'u', HERE, path); }
    fn sfah_lchmod = libc::lchmod, (path: Path, mode: libc::mode_t) -> c_int { note(b'u', HERE, path); }
    fn sfah_fchmodat = libc::fchmodat, (directory: c_int, path: Path, mode: libc::mode_t, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn sfah_chflags = libc::chflags, (path: Path, flags: c_uint) -> c_int { note(b'u', HERE, path); }
    fn sfah_lchflags = libc::lchflags, (path: Path, flags: c_uint) -> c_int { note(b'u', HERE, path); }
    fn sfah_chown = libc::chown, (path: Path, uid: libc::uid_t, gid: libc::gid_t) -> c_int { note(b'u', HERE, path); }
    fn sfah_lchown = libc::lchown, (path: Path, uid: libc::uid_t, gid: libc::gid_t) -> c_int { note(b'u', HERE, path); }
    fn sfah_fchownat = libc::fchownat, (directory: c_int, path: Path, uid: libc::uid_t, gid: libc::gid_t, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn sfah_setattrlist = other::setattrlist, (path: Path, list: Any, from: Any, size: usize, options: c_uint) -> c_int { note(b'w', HERE, path); }
    fn sfah_setattrlistat = libc::setattrlistat, (directory: c_int, path: Path, list: Any, from: Any, size: usize, options: u32) -> c_int { note(b'w', directory, path); }
    fn sfah_setxattr = libc::setxattr, (path: Path, name: Path, value: *const c_void, size: usize, position: u32, options: c_int) -> c_int { note(b'w', HERE, path); }
    fn sfah_removexattr = libc::removexattr, (path: Path, name: Path, options: c_int) -> c_int { note(b'u', HERE, path); }
    fn sfah_utimensat = libc::utimensat, (directory: c_int, path: Path, times: *const libc::timespec, flags: c_int) -> c_int { note(b'w', directory, path); }
    fn sfah_utimes = libc::utimes, (path: Path, times: *const libc::timeval) -> c_int { note(b'w', HERE, path); }
    fn sfah_lutimes = libc::lutimes, (path: Path, times: *const libc::timeval) -> c_int { note(b'w', HERE, path); }
    fn sfah_utime = libc::utime, (path: Path, times: *const libc::utimbuf) -> c_int { note(b'w', HERE, path); }
    fn sfah_unlink = libc::unlink, (path: Path) -> c_int { note(b'u', HERE, path); }
    fn sfah_unlinkat = libc::unlinkat, (directory: c_int, path: Path, flags: c_int) -> c_int { note(b'u', directory, path); }
    fn sfah_rmdir = libc::rmdir, (path: Path) -> c_int { note(b'u', HERE, path); }
    fn sfah_remove = libc::remove, (path: Path) -> c_int { note(b'u', HERE, path); }
    fn sfah_removefile = other::removefile, (path: Path, state: Any, flags: u32) -> c_int { note(b'u', HERE, path); }
    fn sfah_rename = libc::rename, (from: Path, to: Path) -> c_int { note_move(HERE, from, HERE, to); }
    fn sfah_renameat = libc::renameat, (at: c_int, from: Path, into: c_int, to: Path) -> c_int { note_move(at, from, into, to); }
    fn sfah_renamex = libc::renamex_np, (from: Path, to: Path, flags: c_uint) -> c_int {
        if flags & libc::RENAME_SWAP != 0 {
            note_exchange(HERE, from, HERE, to);
        } else {
            note_move(HERE, from, HERE, to);
        }
    }
    fn sfah_renameatx = libc::renameatx_np, (at: c_int, from: Path, into: c_int, to: Path, flags: c_uint) -> c_int {
        if flags & libc::RENAME_SWAP != 0 {
            note_exchange(at, from, into, to);
        } else {
            note_move(at, from, into, to);
        }
    }
    fn sfah_exchangedata = other::exchangedata, (from: Path, to: Path, options: c_uint) -> c_int { note_exchange(HERE, from, HERE, to); }
    fn sfah_link = libc::link, (from: Path, to: Path) -> c_int { note_copy(HERE, from, HERE, to); }
    fn sfah_linkat = libc::linkat, (at: c_int, from: Path, into: c_int, to: Path, flags: c_int) -> c_int { note_copy(at, from, into, to); }
    fn sfah_symlink = libc::symlink, (target: Path, path: Path) -> c_int { note(b'w', HERE, path); }
    fn sfah_symlinkat = libc::symlinkat, (target: Path, directory: c_int, path: Path) -> c_int { note(b'w', directory, path); }
    fn sfah_clonefile = libc::clonefile, (from: Path, to: Path, flags: u32) -> c_int { note_copy(HERE, from, HERE, to); }
    fn sfah_clonefileat = libc::clonefileat, (at: c_int, from: Path, into: c_int, to: Path, flags: u32) -> c_int { note_copy(at, from, into, to); }
    fn sfah_fclonefileat = libc::fclonefileat, (from: c_int, into: c_int, to: Path, flags: u32) -> c_int {
        note_fd(b'r', from);
        note(b'w', into, to);
    }
    fn sfah_copyfile = other::copyfile, (from: Path, to: Path, state: Any, flags: c_uint) -> c_int { note_copy(HERE, from, HERE, to); }
    fn sfah_fcopyfile = libc::fcopyfile, (from: c_int, to: c_int, state: libc::copyfile_state_t, flags: libc::copyfile_flags_t) -> c_int {
        note_fd(b'r', from);
        note_fd(b'w', to);
    }
    fn sfah_dlopen = libc::dlopen, (path: Path, mode: c_int) -> Any { note_library(path, mode); }
    fn sfah_posix_spawn_file_actions_addopen = libc::posix_spawn_file_actions_addopen, (actions: *mut libc::posix_spawn_file_actions_t, fd: c_int, path: Path, oflag: c_int, mode: libc::mode_t) -> c_int {
        note_open(HERE, path, oflag);
    }
    fn sfah_connect = libc::connect, (socket: c_int, address: *const libc::sockaddr, length: libc::socklen_t) -> c_int { note_connect(address); }
    fn sfah_connect_nocancel = other::connect_nocancel, (socket: c_int, address: *const libc::sockaddr, length: libc::socklen_t) -> c_int { note_connect(address); }
    fn sfah_connectx = libc::connectx, (socket: c_int, endpoints: *const libc::sa_endpoints_t, associd: libc::sae_associd_t, flags: c_uint, iov: *const libc::iovec, iovcnt: c_uint, len: *mut libc::size_t, connid: *mut libc::sae_connid_t) -> c_int {
        if !endpoints.is_null() && unsafe { (*endpoints).sae_dstaddrlen } > 0 {
            note_connect(unsafe { (*endpoints).sae_dstaddr });
        }
    }
    fn sfah_sendto = libc::sendto, (socket: c_int, buffer: *const c_void, length: usize, flags: c_int, address: *const libc::sockaddr, address_length: libc::socklen_t) -> isize {
        if address_length > 0 {
            note_connect(address);
        }
    }
    fn sfah_sendto_nocancel = other::sendto_nocancel, (socket: c_int, buffer: *const c_void, length: usize, flags: c_int, address: *const libc::sockaddr, address_length: libc::socklen_t) -> isize {
        if address_length > 0 {
            note_connect(address);
        }
    }
    fn sfah_sendmsg = libc::sendmsg, (socket: c_int, message: *const libc::msghdr, flags: c_int) -> isize { note_sendmsg(message); }
    fn sfah_sendmsg_nocancel = other::sendmsg_nocancel, (socket: c_int, message: *const libc::msghdr, flags: c_int) -> isize { note_sendmsg(message); }
    // Обе команду отдают /bin/sh.
    fn sfah_system = libc::system, (command: Path) -> c_int { note(b'!', HERE, c"/bin/sh".as_ptr()); }
    fn sfah_system_nocancel = other::system_nocancel, (command: Path) -> c_int { note(b'!', HERE, c"/bin/sh".as_ptr()); }
    fn sfah_popen = libc::popen, (command: Path, mode: Path) -> *mut libc::FILE { note(b'!', HERE, c"/bin/sh".as_ptr()); }
    fn sfah_popen_extsn = other::popen_extsn, (command: Path, mode: Path) -> *mut libc::FILE { note(b'!', HERE, c"/bin/sh".as_ptr()); }
}

#[cfg(target_arch = "x86_64")]
follow! {
    fn sfah_stat_old = other::stat_old, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_lstat_old = other::lstat_old, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_fstatat_old = other::fstatat_old, (directory: c_int, path: Path, into: Any, flags: c_int) -> c_int { note(b's', directory, path); }
    fn sfah_statfs_old = other::statfs_old, (path: Path, into: Any) -> c_int { note(b's', HERE, path); }
    fn sfah_opendir_old = other::opendir_old, (path: Path) -> *mut libc::DIR { note(b'd', HERE, path); }
    fn sfah_fdopendir_old = other::fdopendir_old, (fd: c_int) -> *mut libc::DIR { note_fd(b'd', fd); }
    fn sfah_scandir_old = other::scandir_old, (path: Path, list: Any, filter: Any, order: Any) -> c_int { note(b'd', HERE, path); }
    fn sfah_fts_open_old = other::fts_open_old, (paths: *const Path, options: c_int, compare: Any) -> Any { note_fts(paths); }
    fn sfah_glob_old = other::glob_old, (pattern: Path, flags: c_int, errfunc: Any, pglob: Any) -> c_int { note_glob(pattern); }
}

/// На macOS dyld открывает dylib напрямую в обход libc::open. Имена без «/» ищутся в кэше системы, а не в текущей папке.
fn note_library(path: Path, mode: c_int) {
    if path.is_null() || mode & libc::RTLD_NOLOAD != 0 {
        return;
    }
    if unsafe { CStr::from_ptr(path) }.to_bytes().contains(&b'/') {
        note(b'r', HERE, path);
    }
}

fn note_fts(mut paths: *const Path) {
    while !paths.is_null() && !unsafe { *paths }.is_null() {
        note(b'd', HERE, unsafe { *paths });
        paths = unsafe { paths.add(1) };
    }
}

// Шаблон mkdtemp/mkstemp* меняется на месте, поэтому настоящий путь известен только после вызова.
unsafe extern "C" fn sfah_mkdtemp(template: *mut c_char) -> *mut c_char {
    let created = unsafe { libc::mkdtemp(template) };
    if !created.is_null() {
        note(b'w', HERE, created);
    }
    created
}

unsafe extern "C" fn sfah_mkstemp(template: *mut c_char) -> c_int {
    let fd = unsafe { libc::mkstemp(template) };
    if fd >= 0 {
        note(b'w', HERE, template);
    }
    fd
}

unsafe extern "C" fn sfah_mkstemps(template: *mut c_char, suffixlen: c_int) -> c_int {
    let fd = unsafe { libc::mkstemps(template, suffixlen) };
    if fd >= 0 {
        note(b'w', HERE, template);
    }
    fd
}

unsafe extern "C" fn sfah_mkostemp(template: *mut c_char, oflags: c_int) -> c_int {
    let fd = unsafe { other::mkostemp(template, oflags) };
    if fd >= 0 {
        note(b'w', HERE, template);
    }
    fd
}

unsafe extern "C" fn sfah_mkostemps(
    template: *mut c_char,
    suffixlen: c_int,
    oflags: c_int,
) -> c_int {
    let fd = unsafe { other::mkostemps(template, suffixlen, oflags) };
    if fd >= 0 {
        note(b'w', HERE, template);
    }
    fd
}

// Необязательный аргумент на Apple Silicon передаётся через стек, поэтому объявить его обычным нельзя.
unsafe extern "C" fn sfah_open(path: Path, flags: c_int, mut rest: ...) -> c_int {
    let mode = if flags & libc::O_CREAT != 0 {
        unsafe { rest.next_arg::<c_int>() }
    } else {
        0
    };
    note_open(HERE, path, flags);
    unsafe { libc::open(path, flags, mode) }
}

unsafe extern "C" fn sfah_open_nocancel(path: Path, flags: c_int, mut rest: ...) -> c_int {
    let mode = if flags & libc::O_CREAT != 0 {
        unsafe { rest.next_arg::<c_int>() }
    } else {
        0
    };
    note_open(HERE, path, flags);
    unsafe { other::open_nocancel(path, flags, mode) }
}

unsafe extern "C" fn sfah_openat(
    directory: c_int,
    path: Path,
    flags: c_int,
    mut rest: ...
) -> c_int {
    let mode = if flags & libc::O_CREAT != 0 {
        unsafe { rest.next_arg::<c_int>() }
    } else {
        0
    };
    note_open(directory, path, flags);
    unsafe { libc::openat(directory, path, flags, mode) }
}

unsafe extern "C" fn sfah_openat_nocancel(
    directory: c_int,
    path: Path,
    flags: c_int,
    mut rest: ...
) -> c_int {
    let mode = if flags & libc::O_CREAT != 0 {
        unsafe { rest.next_arg::<c_int>() }
    } else {
        0
    };
    note_open(directory, path, flags);
    unsafe { other::openat_nocancel(directory, path, flags, mode) }
}

unsafe extern "C" fn sfah_getcwd(into: *mut c_char, size: usize) -> *mut c_char {
    if thread_directory(into, size) {
        return into;
    }
    unsafe { libc::getcwd(into, size) }
}

unsafe extern "C" fn sfah_execve(
    path: Path,
    arguments: *const Path,
    environment: *const Path,
) -> c_int {
    let is_lost = note_exec(path);
    note_environment(path, environment);
    let mut spared = Spared::new();
    let environment = spared.choose(is_lost, environment);
    become_other(path, || unsafe {
        libc::execve(path, arguments, environment)
    })
}

unsafe extern "C" fn sfah_execv(path: Path, arguments: *const Path) -> c_int {
    let is_lost = note_exec(path);
    become_spared(is_lost, path, || unsafe { libc::execv(path, arguments) })
}

unsafe extern "C" fn sfah_execvp(file: Path, arguments: *const Path) -> c_int {
    let is_lost = note_found(file);
    become_spared(is_lost, file, || unsafe { libc::execvp(file, arguments) })
}

/// Ищет не в PATH, а где сказано. Такие запуски редки, и отзовётся ли программа, покажет запись `l`.
unsafe extern "C" fn sfah_execv_in(file: Path, search: Path, arguments: *const Path) -> c_int {
    become_other(file, || unsafe { other::execvP(file, search, arguments) })
}

unsafe extern "C" fn sfah_posix_spawn(
    pid: *mut libc::pid_t,
    path: Path,
    actions: *const libc::posix_spawn_file_actions_t,
    attributes: *const libc::posix_spawnattr_t,
    arguments: *const *mut c_char,
    environment: *const *mut c_char,
) -> c_int {
    let is_lost = note_exec(path);
    note_environment(path, environment.cast());
    let mut spared = Spared::new();
    let environment = spared.choose(is_lost, environment.cast()).cast();
    start_other(
        libc::posix_spawn,
        pid,
        path,
        actions,
        attributes,
        arguments,
        environment,
    )
}

unsafe extern "C" fn sfah_posix_spawnp(
    pid: *mut libc::pid_t,
    file: Path,
    actions: *const libc::posix_spawn_file_actions_t,
    attributes: *const libc::posix_spawnattr_t,
    arguments: *const *mut c_char,
    environment: *const *mut c_char,
) -> c_int {
    let is_lost = note_found(file);
    note_environment(file, environment.cast());
    let mut spared = Spared::new();
    let environment = spared.choose(is_lost, environment.cast()).cast();
    start_other(
        libc::posix_spawnp,
        pid,
        file,
        actions,
        attributes,
        arguments,
        environment,
    )
}

replace! {
    libc::open => sfah_open;
    other::open_nocancel => sfah_open_nocancel;
    libc::openat => sfah_openat;
    other::openat_nocancel => sfah_openat_nocancel;
    libc::mkdtemp => sfah_mkdtemp;
    libc::mkstemp => sfah_mkstemp;
    libc::mkstemps => sfah_mkstemps;
    other::mkostemp => sfah_mkostemp;
    other::mkostemps => sfah_mkostemps;
    libc::getcwd => sfah_getcwd;
    libc::execve => sfah_execve;
    libc::execv => sfah_execv;
    libc::execvp => sfah_execvp;
    other::execvP => sfah_execv_in;
    libc::posix_spawn => sfah_posix_spawn;
    libc::posix_spawnp => sfah_posix_spawnp;
}
