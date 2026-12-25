use std::ffi::{CString, c_int, c_void};
use std::mem::{self, MaybeUninit};
use std::ptr::null_mut;
use std::time::Duration;

use super::{Cores, Pressure, Usage};

/// Значение sysctl. Ядро отдаёт 4 или 8 байт, порядок байтов на всех Маках little-endian.
fn number(name: &str) -> Option<u64> {
    let name = CString::new(name).ok()?;
    let mut value = 0_u64;
    let mut size = mem::size_of::<u64>();
    // SAFETY: буфер и его размер описывают живую переменную.
    let status = unsafe {
        libc::sysctlbyname(
            name.as_ptr(),
            (&raw mut value).cast::<c_void>(),
            &raw mut size,
            null_mut(),
            0,
        )
    };
    (status == 0).then_some(value)
}

fn text(name: &str) -> Option<String> {
    let name = CString::new(name).ok()?;
    let mut buffer = [0_u8; 64];
    let mut size = buffer.len();
    // SAFETY: буфер и его размер описывают живой массив.
    let status = unsafe {
        libc::sysctlbyname(
            name.as_ptr(),
            buffer.as_mut_ptr().cast::<c_void>(),
            &raw mut size,
            null_mut(),
            0,
        )
    };
    let bytes = buffer.get(..size).filter(|_| status == 0)?;
    let end = bytes
        .iter()
        .position(|byte| *byte == 0)
        .unwrap_or(bytes.len());
    Some(String::from_utf8_lossy(&bytes[..end]).into_owned())
}

/// Уровни идут от быстрого к медленному. Экономичным считается уровень с таким именем: бывают процессоры,
/// у которых и второй уровень быстрый. Без имени экономичным считается последний.
pub fn cores() -> Cores {
    let levels = number("hw.nperflevels").unwrap_or(1);
    let mut cores = Cores {
        performance: 0,
        efficiency: 0,
    };
    for level in 0..levels {
        let count = number(&format!("hw.perflevel{level}.logicalcpu")).unwrap_or(0);
        let count = usize::try_from(count).unwrap_or(0);
        let slow = match text(&format!("hw.perflevel{level}.name")) {
            Some(name) => name == "Efficiency",
            None => level > 0 && level + 1 == levels,
        };
        if slow {
            cores.efficiency += count;
        } else {
            cores.performance += count;
        }
    }
    if cores.performance == 0 {
        // Intel: вид ядер один.
        cores = Cores {
            performance: std::thread::available_parallelism().map_or(1, std::num::NonZero::get),
            efficiency: 0,
        };
    }
    cores
}

pub fn total_memory() -> u64 {
    number("hw.memsize").unwrap_or(0)
}

/// Свободная память и кэш файлов, то есть вся, кроме «Используемой» в Мониторинге системы. `sysinfo` вычитает отсюда
/// ещё и сжатую память, хотя она уже занята, и на загруженной машине получает почти ноль.
pub fn available_memory() -> u64 {
    let pages: u64 = [
        "vm.page_free_count",
        "vm.page_speculative_count",
        "vm.page_pageable_external_count",
        "vm.page_purgeable_count",
    ]
    .into_iter()
    .filter_map(number)
    .sum();
    (pages * number("hw.pagesize").unwrap_or(16384)).min(total_memory())
}

pub fn pressure() -> Pressure {
    super::level_of(number("kern.memorystatus_vm_pressure_level").unwrap_or(1))
}

/// Начало `struct rusage_info_v6` из `sys/resource.h`. В крейте libc есть только четвёртая версия,
/// а время на быстрых ядрах появилось в шестой. Все поля после `uuid` — 64-битные числа.
#[repr(C)]
struct Info {
    uuid: [u8; 16],
    fields: [u64; 56],
}

/// Номера полей считаются от конца `uuid`.
mod field {
    pub const USER: usize = 0;
    pub const SYSTEM: usize = 1;
    pub const IDLE_WAKEUPS: usize = 2;
    pub const INTERRUPT_WAKEUPS: usize = 3;
    pub const FOOTPRINT: usize = 7;
    pub const CHILD_USER: usize = 10;
    pub const CHILD_SYSTEM: usize = 11;
    pub const PEAK: usize = 28;
    pub const FAST_USER: usize = 36;
    pub const FAST_SYSTEM: usize = 37;
}

unsafe extern "C" {
    fn proc_pid_rusage(pid: c_int, flavor: c_int, buffer: *mut c_void) -> c_int;
}

/// Работает для процессов того же пользователя.
pub fn usage(pid: u32) -> Option<Usage> {
    let pid = c_int::try_from(pid).ok()?;
    // Ядро пишет столько, сколько занимает запрошенная версия: 16 + 56 * 8 байт в шестой, в четвёртой меньше.
    let read = |version: c_int| {
        let mut info = MaybeUninit::<Info>::zeroed();
        // SAFETY: буфер не меньше структуры этой версии, а нули — допустимое значение.
        unsafe {
            (proc_pid_rusage(pid, version, info.as_mut_ptr().cast()) == 0)
                .then(|| info.assume_init())
        }
    };
    let (fields, detailed) = match read(6) {
        Some(info) => (info.fields, true),
        None => (read(4)?.fields, false),
    };
    let time = |first: usize, second: usize| ticks(fields[first] + fields[second]);
    let fast = time(field::FAST_USER, field::FAST_SYSTEM);
    Some(Usage {
        footprint: fields[field::FOOTPRINT],
        peak: Some(fields[field::PEAK]),
        cpu: time(field::USER, field::SYSTEM),
        children: time(field::CHILD_USER, field::CHILD_SYSTEM),
        // На Intel ядра одинаковы, и ядро системы оставляет эти поля пустыми.
        fast: (detailed && !fast.is_zero()).then_some(fast),
        wakeups: fields[field::IDLE_WAKEUPS] + fields[field::INTERRUPT_WAKEUPS],
    })
}

/// Время в `rusage_info` идёт в тактах `mach_absolute_time`: на Apple Silicon такт длится 125/3 нс.
#[repr(C)]
struct Timebase {
    numerator: u32,
    denominator: u32,
}

unsafe extern "C" {
    fn mach_timebase_info(info: *mut Timebase) -> c_int;
}

fn ticks(count: u64) -> Duration {
    let mut base = Timebase {
        numerator: 0,
        denominator: 0,
    };
    // SAFETY: функция получает указатель на живую структуру.
    unsafe { mach_timebase_info(&raw mut base) };
    let nanoseconds =
        u128::from(count) * u128::from(base.numerator.max(1)) / u128::from(base.denominator.max(1));
    Duration::from_nanos(u64::try_from(nanoseconds).unwrap_or(u64::MAX))
}

/// Процесс наследует фоновое состояние того, кто его запустил, и передаёт дальше: демон, поднятый из `taskpolicy -b`,
/// навсегда остался бы на экономичных ядрах вместе с воркерами, а обслуживает он всех.
/// Ограничение `taskpolicy -c` и фоновый тип задачи launchd процесс снять с себя не может.
pub fn leave_background() {
    // SAFETY: обычный системный вызов, меняет только этот процесс.
    unsafe { libc::setpriority(libc::PRIO_DARWIN_PROCESS, 0, 0) };
}
