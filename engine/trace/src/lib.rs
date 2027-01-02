//! Записывает, какие файлы процесс и его потомки читали, искали, перечисляли и писали. Движок сборки по этой записи узнаёт входы и
//! выходы любой задачи и команды, в том числе незнакомой. Папку для записей задаёт SFAH_TRACE_DIR, а чем каждая система подключает библиотеку,
//! сказано в её файле.
//!
//! У каждого процесса свой файл. Запись: буква и путь, в конце нулевой байт. Буквы: `r` прочитан, `w` записан, `s` спросили, есть ли он,
//! `d` перечислен, `u` удалён, `x` запущен, `e` спросили переменную окружения (только с feature rust), `n` сеть, `g` программе нужны только коммиты и метки, `!` программа, за которой проследить нельзя,
//! `t` сведения о самом процессе: `node` — узел MSBuild, `as имя, с которым запущен`, `parent номер`, `script текст` — команда задачи Exec, `clock` — спрашивал время.
//! Памяти из кучи здесь просить нельзя: malloc бывает у программы свой, и jemalloc ещё до готовности сам вызывает readlink. Такой вызов вошёл
//! бы в него второй раз и ждал бы вечно. Поэтому строки собираются на стеке.
//! Одно и то же событие процесс пишет один раз: для вопроса «от чего зависит сборка» порядок и число чтений не важны.
#![cfg(any(target_os = "linux", target_os = "macos"))]
#![allow(
    clippy::missing_safety_doc,
    invalid_runtime_symbol_definitions,
    suspicious_runtime_symbol_definitions
)]

use std::ffi::{CStr, c_char, c_int};
#[cfg(target_os = "linux")]
use std::sync::atomic::AtomicBool;
use std::sync::atomic::{AtomicI32, AtomicU64, AtomicUsize, Ordering};

#[cfg(all(feature = "rust", target_os = "linux"))]
mod rust;
#[cfg_attr(target_os = "linux", path = "linux.rs")]
#[cfg_attr(target_os = "macos", path = "macos.rs")]
mod system;

use system::{
    arguments, close_file, directory, enter, errno, escapes, is_executable, is_ready, leave,
    open_file, path_of, program, read_file, replace_file, write_file,
};

const SLOTS: usize = 1 << 18;
static SEEN: [AtomicU64; SLOTS] = [const { AtomicU64::new(0) }; SLOTS];
/// -1: ещё не открыт, -2: слежка выключена.
static LOG: AtomicI32 = AtomicI32::new(-1);

type Path = *const c_char;
const HERE: c_int = libc::AT_FDCWD;

/// Строка на стеке. Чего не вместилось, того нет: такого длинного пути нет и у системы.
struct Text([u8; 4200], usize);

impl Text {
    const fn new() -> Self {
        Self([0; 4200], 0)
    }

    fn add(&mut self, part: &[u8]) -> &mut Self {
        // Последний байт всегда нулевой: строку отдают системе.
        let count = part.len().min(self.0.len() - 1 - self.1);
        self.0[self.1..self.1 + count].copy_from_slice(&part[..count]);
        self.1 += count;
        self
    }

    fn number(&mut self, value: u64, width: usize) -> &mut Self {
        let mut digits = [b'0'; 20];
        let (mut rest, mut at) = (value, digits.len());
        while rest > 0 || at > digits.len() - width.max(1) {
            at -= 1;
            digits[at] = b'0' + (rest % 10) as u8;
            rest /= 10;
        }
        self.add(&digits[at..])
    }

    fn pointer(&self) -> *const c_char {
        self.0.as_ptr().cast()
    }
}

/// Новый файл записей этого процесса, -2 при неудаче.
fn create(directory: *const c_char) -> c_int {
    let mut clock = libc::timespec {
        tv_sec: 0,
        tv_nsec: 0,
    };
    unsafe { libc::clock_gettime(libc::CLOCK_REALTIME, &mut clock) };
    let mut name = Text::new();
    name.add(unsafe { CStr::from_ptr(directory) }.to_bytes())
        .add(b"/")
        .number(unsafe { libc::getpid() } as u64, 1)
        .add(b"-")
        .number(clock.tv_sec as u64, 1)
        .number(clock.tv_nsec as u64, 9)
        .add(b".trace");
    let fd = open_file(
        name.pointer(),
        libc::O_WRONLY | libc::O_CREAT | libc::O_APPEND | libc::O_CLOEXEC,
        0o600,
    );
    if fd < 0 {
        return -2;
    }
    // Программа вправе закрыть все младшие дескрипторы, поэтому свой лежит высоко.
    let mut limit = libc::rlimit {
        rlim_cur: 0,
        rlim_max: 0,
    };
    unsafe { libc::getrlimit(libc::RLIMIT_NOFILE, &mut limit) };
    let from = limit.rlim_cur.saturating_sub(8).min(700) as c_int;
    let high = unsafe { libc::fcntl(fd, libc::F_DUPFD_CLOEXEC, from) };
    if high < 0 {
        return fd;
    }
    close_file(fd);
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
    let mut line = [0u8; 4096];
    let length = arguments(&mut line);
    let line = &line[..length];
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
    let mut line = [0u8; 4096];
    let length = arguments(&mut line);
    line[..length]
        .split(|b| *b == 0)
        .any(|word| word.len() > 10 && word[..10].eq_ignore_ascii_case(b"/nodemode:"))
}

/// Текст команды, которую задача Exec записала во временный файл `*.exec.cmd`.
fn script(into: &mut [u8]) -> usize {
    const END: &[u8] = b".exec.cmd";
    let mut line = [0u8; 4096];
    let length = arguments(&mut line);
    let line = &line[..length];
    let Some(end) = line.windows(END.len()).position(|part| part == END) else {
        return 0;
    };
    // Слово команды: `. /папка/tmp….exec.cmd`.
    let start = line[..end].iter().rposition(|byte| *byte == 0);
    let word = &line[start.map_or(0, |at| at + 1)..end + END.len()];
    let word = word.strip_prefix(b". ").unwrap_or(word);
    let mut path = Text::new();
    path.add(word.strip_prefix(b"\"").unwrap_or(word));
    let file = open_file(path.pointer(), libc::O_RDONLY | libc::O_CLOEXEC, 0);
    if file < 0 {
        return 0;
    }
    let length = read_file(file, into);
    close_file(file);
    length
}

/// Процесс спросил, который час. Почти каждый делает это много раз, а записать нужно один.
#[cfg(target_os = "linux")]
fn note_clock() {
    static IS_NOTED: AtomicBool = AtomicBool::new(false);
    if IS_NOTED.load(Ordering::Relaxed) || !enter() {
        return;
    }
    // Записи этого процесса ещё не начаты: начинать их отсюда рано, а программа, которой важно время, спросит о нём позже открытия файлов.
    let saved = unsafe { *errno() };
    let log = log();
    if log >= 0 {
        IS_NOTED.store(true, Ordering::Relaxed);
        write(log, b't', b"clock");
    }
    unsafe { *errno() = saved };
    leave();
}

/// Первая запись — сама программа.
fn introduce(log: c_int) {
    if log < 0 {
        return;
    }
    let mut exe = [0u8; 4096];
    let length = program(&mut exe);
    if length > 0 {
        write(log, b'x', &exe[..length]);
    }
    if is_node() {
        write(log, b't', b"node");
    }
    // Подмена компилятора — ссылка на sfah, и файл программы у неё тот же, что у подмены dotnet.
    let mut line = [0u8; 4096];
    let length = arguments(&mut line);
    let mut name = Text::new();
    name.add(b"as ").add(
        line[..length]
            .split(|byte| *byte == 0)
            .next()
            .unwrap_or_default(),
    );
    write(log, b't', &name.0[..name.1]);
    let mut parent = Text::new();
    parent
        .add(b"parent ")
        .number(unsafe { libc::getppid() } as u64, 1);
    write(log, b't', &parent.0[..parent.1]);
    let mut text = [0u8; 4096];
    text[..7].copy_from_slice(b"script ");
    let length = script(&mut text[7..]);
    if length > 0 {
        write(log, b't', &text[..7 + length]);
    }
    if system::IS_CLOCK_UNSEEN {
        write(log, b't', b"clock");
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
    let is_moved = replace_file(next, known);
    close_file(next);
    if !is_moved {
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
    if !is_ready() {
        return -2;
    }
    let directory = unsafe { libc::getenv(c"SFAH_TRACE_DIR".as_ptr()) };
    #[cfg(all(feature = "rust", target_os = "linux"))]
    let directory = if directory.is_null() {
        rust::build_script()
    } else {
        directory
    };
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
                close_file(opened);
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
    write_file(fd, &record[..length + 2]);
}

fn absolute(from: c_int, path: &[u8], into: &mut [u8; 4200]) -> usize {
    let mut length = 0;
    if path.first() != Some(&b'/') {
        length = if from == HERE {
            directory(&mut into[..4096])
        } else {
            path_of(from, &mut into[..4096])
        };
        into[length] = b'/';
        length += 1;
    }
    let rest = path.len().min(into.len() - length);
    into[length..length + rest].copy_from_slice(&path[..rest]);
    length + rest
}

fn note(kind: u8, directory: c_int, path: *const c_char) {
    if path.is_null() || !enter() {
        return;
    }
    let saved = unsafe { *errno() };
    if log() < 0 {
        unsafe { *errno() = saved };
        leave();
        return;
    }
    let bytes = unsafe { CStr::from_ptr(path) }.to_bytes();
    if !bytes.is_empty() {
        let mut full = [0u8; 4200];
        let length = absolute(directory, bytes, &mut full);
        record(kind, &full[..length]);
    }
    unsafe { *errno() = saved };
    leave();
}

fn record(kind: u8, path: &[u8]) {
    if system::IGNORED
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

/// Кроме самого запуска, важно, подключится ли там эта библиотека.
/// Отвечает, останется ли программа без слежки.
fn note_exec(path: *const c_char) -> bool {
    note(b'x', HERE, path);
    if log() < 0 || path.is_null() {
        return false;
    }
    let fd = open_file(path, libc::O_RDONLY | libc::O_CLOEXEC, 0);
    if fd < 0 {
        return false;
    }
    let mut head = [0u8; 4096];
    let length = read_file(fd, &mut head);
    let is_lost = escapes(fd, &head[..length]);
    close_file(fd);
    if is_lost {
        note(b'!', HERE, path);
    }
    is_lost
}

/// Кто знает текущую папку потока. MSBuild собирает проекты в потоках одного процесса, а папка у процесса одна.
static DIRECTORY: AtomicUsize = AtomicUsize::new(0);

/// Функция пишет папку вызвавшего потока и возвращает её длину, 0: своей папки у потока нет.
#[unsafe(no_mangle)]
pub extern "C" fn sfah_trace_directory(source: extern "C" fn(*mut c_char, usize) -> c_int) {
    DIRECTORY.store(source as usize, Ordering::Release);
}

/// Записал ли поток свою папку.
fn thread_directory(into: *mut c_char, size: usize) -> bool {
    let source = DIRECTORY.load(Ordering::Acquire);
    if source == 0 || into.is_null() {
        return false;
    }
    let source: extern "C" fn(*mut c_char, usize) -> c_int = unsafe { std::mem::transmute(source) };
    source(into, size) > 0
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

fn note_copy(at: c_int, from: Path, into: c_int, to: Path) {
    note(b'r', at, from);
    note(b'w', into, to);
}

/// Файлы могли и поменяться местами.
fn note_exchange(at: c_int, from: Path, into: c_int, to: Path) {
    note(b'w', at, from);
    note(b'w', into, to);
}

/// Событие для уже открытого дескриптора: путь спрашивается у системы.
fn note_fd(kind: u8, fd: c_int) {
    if fd < 0 || !enter() {
        return;
    }
    let saved = unsafe { *errno() };
    if log() >= 0 {
        let mut full = [0u8; 4200];
        let length = path_of(fd, &mut full);
        if length > 0 {
            record(kind, &full[..length]);
        }
    }
    unsafe { *errno() = saved };
    leave();
}

/// Папка до первой подстановки в шаблоне glob: её и будет перечислять вызов.
fn note_glob(pattern: Path) {
    if pattern.is_null() {
        return;
    }
    let bytes = unsafe { CStr::from_ptr(pattern) }.to_bytes();
    let Some(wild) = bytes.iter().position(|b| matches!(*b, b'*' | b'?' | b'[')) else {
        note(b's', HERE, pattern);
        return;
    };
    let prefix = &bytes[..wild];
    match prefix.iter().rposition(|b| *b == b'/') {
        Some(0) => note(b'd', HERE, c"/".as_ptr()),
        Some(pos) => {
            let mut folder = Text::new();
            folder.add(&prefix[..pos]);
            note(b'd', HERE, folder.pointer());
        }
        None => note(b'd', HERE, c".".as_ptr()),
    }
}

/// Потомок с очищенным окружением останется без слежки.
fn note_environment(path: Path, environment: *const Path) {
    let mut kept = 0;
    let mut next = environment;
    while !next.is_null() && !unsafe { *next }.is_null() {
        let value = unsafe { CStr::from_ptr(*next) }.to_bytes();
        kept |= u8::from(value.starts_with(system::PRELOAD))
            | u8::from(value.starts_with(b"SFAH_TRACE_DIR=")) << 1;
        next = unsafe { next.add(1) };
    }
    if kept != 3 {
        note(b'!', HERE, path);
    }
}

/// Программу по имени система ищет в PATH сама.
fn note_found(file: Path) -> bool {
    if file.is_null() {
        return false;
    }
    let name = unsafe { CStr::from_ptr(file) }.to_bytes();
    if name.contains(&b'/') {
        return note_exec(file);
    }
    let list = unsafe { libc::getenv(c"PATH".as_ptr()) };
    if list.is_null() {
        return false;
    }
    for folder in unsafe { CStr::from_ptr(list) }
        .to_bytes()
        .split(|byte| *byte == b':')
    {
        let mut candidate = Text::new();
        candidate.add(folder).add(b"/").add(name);
        let found = is_executable(candidate.pointer());
        note(b's', HERE, candidate.pointer());
        if found {
            return note_exec(candidate.pointer());
        }
    }
    false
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

fn note_sendmsg(message: *const libc::msghdr) {
    if !message.is_null() && unsafe { (*message).msg_namelen } > 0 {
        note_connect(unsafe { (*message).msg_name }.cast());
    }
}
