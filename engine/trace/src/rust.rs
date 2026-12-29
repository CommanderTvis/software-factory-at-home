//! Сборки Rust. cargo запускает build.rs сам, и подставить туда SFAH_TRACE_DIR некому. Поэтому библиотека подключена ко всей сборке,
//! но молчит, пока не окажется в build.rs: его выдают переменные, которые cargo ставит вместе только ему.
use std::ffi::{CStr, c_char};

use crate::{Text, enter, leave, log, record};

/// Есть, когда слежку за build.rs просили.
const WANTED: &CStr = c"SFAH_TRACE_SCRIPTS";

/// Папка записей рядом с out и run этого запуска. Дочерние программы узнают её из SFAH_TRACE_DIR, даже если build.rs дал им другой
/// OUT_DIR. Пустой указатель — это не build.rs.
pub fn build_script() -> *const c_char {
    let get = |name: &CStr| unsafe { libc::getenv(name.as_ptr()) };
    let out = get(c"OUT_DIR");
    if [WANTED, c"HOST", c"TARGET", c"NUM_JOBS", c"RUSTC", c"CARGO_MANIFEST_DIR"]
        .iter()
        .any(|name| get(name).is_null())
        || out.is_null()
    {
        return std::ptr::null();
    }
    let out = unsafe { CStr::from_ptr(out) }.to_bytes();
    let Some(end) = out.iter().rposition(|byte| *byte == b'/') else {
        return std::ptr::null();
    };
    let mut folder = Text::new();
    folder.add(&out[..end]).add(b"/sfah.trace");
    unsafe {
        libc::syscall(libc::SYS_mkdirat, libc::AT_FDCWD, folder.pointer(), 0o700);
        libc::setenv(c"SFAH_TRACE_DIR".as_ptr(), folder.pointer(), 1);
    }
    get(c"SFAH_TRACE_DIR")
}

/// До main: первым обращением мог бы оказаться запуск другой программы, а её окружение к тому времени уже собрано.
extern "C" fn start() {
    if enter() {
        log();
        leave();
    }
}

#[used]
#[unsafe(link_section = ".init_array")]
static START: extern "C" fn() = start;

unsafe extern "C" {
    static environ: *const *const c_char;
}

/// Ищет сама: следующий getenv понадобился бы и до того, как готов dlsym.
fn find(name: *const c_char) -> *mut c_char {
    if name.is_null() {
        return std::ptr::null_mut();
    }
    let wanted = unsafe { CStr::from_ptr(name) }.to_bytes();
    let mut next = unsafe { environ };
    while !next.is_null() && !unsafe { *next }.is_null() {
        let line = unsafe { CStr::from_ptr(*next) }.to_bytes();
        if line.len() > wanted.len() && line[wanted.len()] == b'=' && line.starts_with(wanted) {
            return unsafe { (*next).add(wanted.len() + 1) }.cast_mut();
        }
        next = unsafe { next.add(1) };
    }
    std::ptr::null_mut()
}

fn note(name: *const c_char) {
    if name.is_null() || !enter() {
        return;
    }
    if log() >= 0 {
        record(b'e', unsafe { CStr::from_ptr(name) }.to_bytes());
    }
    leave();
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn getenv(name: *const c_char) -> *mut c_char {
    note(name);
    find(name)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn secure_getenv(name: *const c_char) -> *mut c_char {
    note(name);
    // Программам с повышенными правами загрузчик эту библиотеку не подключает.
    find(name)
}
