//! Сверка определения x64 с настоящим процессором: одна инструкция на случайном состоянии, байты выполняются из памяти.
#![cfg(all(target_arch = "x86_64", target_os = "linux"))]

use std::collections::BTreeMap;
use std::ffi::c_void;
use verified_translation::il::Exn;
use verified_translation::run::{CpuX, StepX, step_x};
use verified_translation::x64::{Addr, Code, Flags, Ins, Opnd, Word, decode};

unsafe extern "C" {
    fn mmap(at: *mut c_void, len: usize, prot: i32, flags: i32, fd: i32, offset: i64) -> *mut c_void;
    fn sigaction(signal: i32, new: *const Action, old: *mut Action) -> i32;
    fn sigaltstack(new: *const AltStack, old: *mut AltStack) -> i32;
}

#[repr(C)]
struct Action { handler: usize, mask: [u64; 16], flags: i32, restorer: usize }

#[repr(C)]
struct AltStack { at: *mut c_void, flags: i32, size: usize }

/// Простой генератор: повторяемый по начальному числу.
struct Random(u64);

impl Random {
    fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut z = self.0;
        z = (z ^ z >> 30).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        z = (z ^ z >> 27).wrapping_mul(0x94d0_49bb_1331_11eb);
        z ^ z >> 31
    }
    fn below(&mut self, n: u64) -> u64 { self.next() % n }
    fn pick<T: Copy>(&mut self, from: &[T]) -> T { from[self.below(from.len() as u64) as usize] }

    /// Чаще всего ошибаются на границах, поэтому половина чисел с них.
    fn word(&mut self) -> u64 {
        const EDGES: [u64; 24] = [
            0, 1, 2, 3, 7, 8, 31, 32, 33, 63, 64, 0x7f, 0x80, 0xff, 0x7fff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x1_0000_0000,
            0x7fff_ffff_ffff_ffff, 0x8000_0000_0000_0000, 0xffff_ffff_ffff_ffff,
        ];
        match self.below(8) {
            0..=2 => self.pick(&EDGES),
            3 => self.pick(&EDGES).wrapping_add(self.below(5)).wrapping_sub(2),
            4 => self.pick(&EDGES) & 0xffff_ffff | self.next() << 32,
            5 => (self.next() as i32 as i64 >> self.below(32)) as u64,
            6 => self.next() >> self.below(64),
            _ => self.next(),
        }
    }
}

// Раскладка исполняемой памяти: область данных, вход, инструкция, выходы.
const DATA: usize = 0;          // 16 регистров до, флаги до, rsp хозяина, 16 регистров после, флаги после, отметка
const HOST: usize = 17 * 8;
const AFTER: usize = 18 * 8;
const FLAGS_AFTER: usize = 34 * 8;
const MARK: usize = 35 * 8;
const ENTRY: usize = 0x400;
const CODE: usize = 0x800;
const TAKEN: usize = CODE + 0x40;
const RETURNED: usize = CODE + 0x60;
const FAULT: usize = CODE + 0x80;
const EXIT: usize = CODE + 0xa0;
const STACK_WORDS: usize = 64;
const FRAME: usize = 24;

static mut BASE: usize = 0;
static mut SIGNAL: i32 = 0;

extern "C" fn on_signal(signal: i32, _: *const c_void, context: *mut c_void) {
    unsafe {
        SIGNAL = signal;
        // gregs[REG_RIP] в ucontext_t для x86-64 Linux.
        let rip = context.cast::<u8>().add(168).cast::<u64>();
        *rip = (BASE + FAULT) as u64;
    }
}

struct Machine { base: *mut u8, stack: Vec<u64> }

/// Что показал процессор.
struct Seen { regs: [u64; 16], flags: u64, mark: u64, signal: i32 }

impl Machine {
    fn new() -> Machine {
        unsafe {
            let base = mmap(std::ptr::null_mut(), 0x2000, 7, 0x22, -1, 0) as usize;
            assert!(base != usize::MAX, "нет исполняемой памяти");
            BASE = base;
            let spare = Box::leak(vec![0u8; 0x10000].into_boxed_slice());
            assert_eq!(sigaltstack(&AltStack { at: spare.as_mut_ptr().cast(), flags: 0, size: spare.len() }, std::ptr::null_mut()), 0);
            for signal in [4, 5, 7, 8, 11] {
                // SA_SIGINFO | SA_ONSTACK
                let action = Action { handler: on_signal as *const () as usize, mask: [0; 16], flags: 0x0800_0004, restorer: 0 };
                assert_eq!(sigaction(signal, &action, std::ptr::null_mut()), 0);
            }
            let mut m = Machine { base: base as *mut u8, stack: vec![0; STACK_WORDS + 1] };
            m.stubs();
            m
        }
    }

    fn put(&mut self, at: usize, bytes: &[u8]) { unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), self.base.add(at), bytes.len()) } }
    fn data(&mut self, at: usize) -> &mut u64 { unsafe { &mut *self.base.add(at).cast::<u64>() } }

    fn stubs(&mut self) {
        // op reg, [rip + ...] для слова в области данных.
        fn data(code: &mut Vec<u8>, start: usize, op: u8, reg: usize, to: usize) {
            code.extend([0x48 | (reg as u8 >> 3) << 2, op, (reg as u8 & 7) << 3 | 5]);
            let end = start + code.len() + 4;
            code.extend((to as i32 - end as i32).to_le_bytes());
        }
        fn jump(code: &mut Vec<u8>, start: usize, to: usize) {
            code.push(0xe9);
            let end = start + code.len() + 4;
            code.extend((to as i32 - end as i32).to_le_bytes());
        }
        let mut c = vec![0x53, 0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57]; // push rbx, rbp, r12-r15
        data(&mut c, ENTRY, 0x89, 4, HOST);
        data(&mut c, ENTRY, 0x8b, 0, 16 * 8);
        c.extend([0x50, 0x9d]); // push rax; popfq
        for r in (0..16).filter(|r| *r != 4).chain([4]) { data(&mut c, ENTRY, 0x8b, r, DATA + r * 8); }
        jump(&mut c, ENTRY, CODE);
        self.put(ENTRY, &c);

        for (at, mark) in [(TAKEN, 1u32), (RETURNED, 2), (FAULT, 3)] {
            let mut c = vec![0x48, 0xc7, 0x05]; // mov qword [rip + MARK], mark
            c.extend((MARK as i32 - (at + 11) as i32).to_le_bytes());
            c.extend(mark.to_le_bytes());
            jump(&mut c, at, EXIT);
            self.put(at, &c);
        }
        let mut c = vec![];
        for r in 0..16 { data(&mut c, EXIT, 0x89, r, AFTER + r * 8); }
        data(&mut c, EXIT, 0x8b, 4, HOST);
        c.extend([0x9c, 0x58, 0xfc]); // pushfq; pop rax; cld
        data(&mut c, EXIT, 0x89, 0, FLAGS_AFTER);
        c.extend([0x41, 0x5f, 0x41, 0x5e, 0x41, 0x5d, 0x41, 0x5c, 0x5d, 0x5b, 0xc3]);
        self.put(EXIT, &c);
    }

    fn run(&mut self, code: &[u8], regs: &[u64; 16], flags: u64) -> Seen {
        self.put(CODE, &[0xcc; 0x40]);
        self.put(CODE, code);
        let after = CODE + code.len();
        let mut leave = vec![0xe9];
        leave.extend((EXIT as i32 - (after + 5) as i32).to_le_bytes());
        self.put(after, &leave);
        for r in 0..16 { *self.data(DATA + r * 8) = regs[r]; }
        *self.data(16 * 8) = flags;
        *self.data(MARK) = 0;
        unsafe {
            SIGNAL = 0;
            let entry: extern "C" fn() = std::mem::transmute(self.base.add(ENTRY));
            entry();
        }
        let mut out = [0; 16];
        for r in 0..16 { out[r] = *self.data(AFTER + r * 8); }
        Seen { regs: out, flags: *self.data(FLAGS_AFTER), mark: *self.data(MARK), signal: unsafe { SIGNAL } }
    }
}

/// Байты одной инструкции: приставки и код из списка, остальное случайно. Что не читается, отсеет decode.
fn bytes(r: &mut Random) -> Vec<u8> {
    const ONE: [u8; 56] = [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x08, 0x09, 0x0b, 0x20, 0x21, 0x23, 0x25, 0x28, 0x29, 0x2b, 0x2d, 0x30, 0x31, 0x33, 0x38, 0x39, 0x3a, 0x3b, 0x3c, 0x3d,
        0x63, 0x69, 0x6b, 0x80, 0x81, 0x83, 0x84, 0x85, 0x87, 0x88, 0x89, 0x8a, 0x8b, 0x8d, 0x98, 0x99, 0xa8, 0xa9, 0xc1, 0xc3, 0xc6, 0xc7, 0xd1, 0xd3, 0xf6, 0xf7, 0xf7, 0xf7, 0xff, 0x90,
    ];
    let mut c = vec![];
    if r.below(8) == 0 { c.push(0x66); }
    if r.below(4) != 0 { c.push(0x40 | r.below(16) as u8); }
    match r.below(10) {
        0 => c.push(0x50 | r.below(16) as u8),
        1 => c.push(0xb8 | r.below(8) as u8),
        2 => c.extend([0x0f, r.pick(&[0x40, 0x90]) | r.below(16) as u8]),
        3 => c.extend([0x0f, r.pick(&[0xaf, 0xb6, 0xb7, 0xbe, 0xbf, 0x1f])]),
        4 => {
            // Переход: цель — отметка TAKEN.
            let distance = |len: usize| (TAKEN - CODE - len) as i32;
            return match r.below(4) {
                0 => vec![0x70 | r.below(16) as u8, distance(2) as u8],
                1 => [vec![0x0f, 0x80 | r.below(16) as u8], distance(6).to_le_bytes().to_vec()].concat(),
                2 => vec![0xeb, distance(2) as u8],
                _ => [vec![0xe9], distance(5).to_le_bytes().to_vec()].concat(),
            };
        }
        _ => c.push(r.pick(&ONE)),
    }
    let tail = r.next();
    // Регистровая форма чаще: с памятью справляется меньше инструкций.
    c.push(if r.below(3) != 0 { tail as u8 | 0xc0 } else { tail as u8 });
    for k in 1..12 { c.push(if r.below(3) == 0 { r.pick(&[0, 1, 0x7f, 0x80, 0xff]) } else { (tail.rotate_left(k * 5)) as u8 }); }
    c
}

fn name(ins: &Ins) -> String {
    let text = format!("{ins:?}");
    let word = text.split(['(', ' ']).next().unwrap().to_string();
    match ins {
        Ins::Alu { op, size, .. } => format!("{op:?}{size}"),
        Ins::Shift { op, size, .. } => format!("{op:?}{size}"),
        Ins::Mov { size, .. } | Ins::Extend { size, .. } | Ins::Lea { size, .. } | Ins::Test { size, .. } | Ins::Imul { size, .. } | Ins::Not { size, .. } | Ins::Neg { size, .. }
        | Ins::Inc { size, .. } | Ins::Dec { size, .. } | Ins::MulWide { size, .. } | Ins::Div { size, .. } | Ins::Cmov { size, .. } | Ins::SignRdx { size } | Ins::SignRax { size } | Ins::Xchg { size, .. } => format!("{word}{size}"),
        _ => word,
    }
}

fn memory(ins: &Ins) -> Option<Addr> {
    let of = |o: &Opnd| if let Opnd::Mem(a) = o { Some(*a) } else { None };
    match ins {
        Ins::Mov { dst, src, .. } | Ins::Alu { dst, src, .. } => of(dst).or(of(src)),
        Ins::Test { a, b, .. } | Ins::Imul { a, b, .. } => of(a).or(of(b)),
        Ins::Extend { src, .. } | Ins::MulWide { src, .. } | Ins::Div { src, .. } | Ins::Cmov { src, .. } => of(src),
        Ins::Not { dst, .. } | Ins::Neg { dst, .. } | Ins::Inc { dst, .. } | Ins::Dec { dst, .. } | Ins::Shift { dst, .. } => of(dst),
        _ => None,
    }
}

fn eflags(f: &Flags) -> u64 {
    let bit = |f: Option<bool>, n: u32| (f.unwrap() as u64) << n;
    0x202 | bit(f.cf, 0) | bit(f.pf, 2) | bit(f.zf, 6) | bit(f.sf, 7) | bit(f.of, 11)
}

#[test]
fn one_instruction_at_a_time() {
    let count: u64 = std::env::var("CASES").ok().and_then(|n| n.parse().ok()).unwrap_or(300_000);
    let seed: u64 = std::env::var("SEED").ok().and_then(|n| n.parse().ok()).unwrap_or(1);
    let mut r = Random(seed);
    let mut m = Machine::new();
    let mut ran: BTreeMap<String, u64> = BTreeMap::new();
    let (mut total, mut silent, mut with_memory, mut thrown) = (0u64, 0u64, 0u64, 0u64);
    while total < count {
        let mut code = bytes(&mut r);
        let Some(d) = decode(&code, 0) else { continue };
        code.truncate(d.next as usize);
        let mut regs = [0u64; 16];
        for v in &mut regs { *v = r.word(); }
        for v in &mut m.stack { *v = 0; }
        let end = m.stack.as_ptr() as u64 + STACK_WORDS as u64 * 8;
        // Как на входе в метод: адрес возврата лежит по адресу, дающему 8 по модулю 16.
        let top = (end - 9 * 8) & !15 | 8;
        let depth = if let Ins::Ret = d.ins { 0 } else { r.below(FRAME as u64) };
        regs[4] = top - 8 * depth;
        if let Ins::Ret = d.ins { if r.below(4) == 0 { regs[4] -= 8; } }
        if let Some(a) = memory(&d.ins) {
            // Направляем адрес в кадр.
            let target = regs[4].wrapping_add(8 * r.below(depth + 2)).wrapping_add(if r.below(16) == 0 { 4 } else { 0 });
            if let (Some(b), index) = (a.base, a.index) {
                if index != Some(b) {
                    let rest = index.map_or(0, |i| regs[i as usize].wrapping_mul(a.scale)).wrapping_add(a.disp);
                    if b != 4 { regs[b as usize] = target.wrapping_sub(rest); }
                }
            }
        }
        // Делить почти всегда можно только с правильным rdx.
        if let Ins::Div { signed, size, .. } = d.ins {
            if r.below(8) != 0 {
                regs[2] = match (signed, size) { (false, 4) => regs[2] << 32, (false, _) => 0, (true, 4) => (regs[0] as i32 >> 31) as u32 as u64 | regs[2] << 32, _ => (regs[0] as i64 >> 63) as u64 };
            }
        }
        let bits = r.next();
        let flag = |n: u32| Some(bits >> n & 1 == 1);
        let flags = Flags { cf: flag(0), pf: flag(1), zf: flag(2), sf: flag(3), of: flag(4) };
        let mut frame = vec![];
        for i in 0..FRAME as u64 {
            let at = ((top - 8 * (i + 1) - m.stack.as_ptr() as u64) / 8) as usize;
            let real = r.word();
            m.stack[at] = real;
            let below = top - 8 * (i + 1) < regs[4];
            frame.push(if below { Word::Empty } else { match r.below(5) { 0 => Word::Empty, 1 => Word::Low(real & 0xffff_ffff), _ => Word::Full(real) } });
        }
        let first = ((top - m.stack.as_ptr() as u64) / 8) as usize;
        for k in first + 1..STACK_WORDS + 1 { m.stack[k] = r.next(); }
        m.stack[first] = (m.base as usize + RETURNED) as u64;
        let above = m.stack[first..].to_vec();
        let start = CpuX { pc: 0, regs, flags, top, frame };
        let before = format!("{start_regs:x?} top {top:x} {flags:?}", start_regs = regs);
        let whole = Code { bytes: code.clone(), helpers: vec![] };
        let answer = step_x(&whole, start);
        if let StepX::Stuck = answer { silent += 1; continue; }
        let seen = m.run(&code, &regs, eflags(&flags));
        let at = || format!("{:?} байты {code:02x?}\nдо: {before}", d.ins);
        let compare = |s: &CpuX, mark: u64| {
            assert_eq!(seen.signal, 0, "сигнал: {}", at());
            assert_eq!(seen.mark, mark, "переход: {}", at());
            for k in 0..16 { assert_eq!(seen.regs[k], s.regs[k], "регистр {k}: {}", at()); }
            for (n, f) in [(0, s.flags.cf), (2, s.flags.pf), (6, s.flags.zf), (7, s.flags.sf), (11, s.flags.of)] {
                if let Some(f) = f { assert_eq!(seen.flags >> n & 1 == 1, f, "бит флагов {n}: {}", at()); }
            }
            for (i, w) in s.frame.iter().enumerate() {
                let real = m.stack[first - 1 - i];
                match w { Word::Full(w) => assert_eq!(real, *w, "кадр {i}: {}", at()), Word::Low(w) => assert_eq!(real & 0xffff_ffff, *w & 0xffff_ffff, "кадр {i}: {}", at()), Word::Empty => {} }
            }
            assert_eq!(&m.stack[first..], &above[..], "запись за кадром: {}", at());
        };
        match &answer {
            StepX::Next(s) => compare(s, if s.pc == d.next { 0 } else { assert_eq!(s.pc as usize, TAKEN - CODE); 1 }),
            StepX::Return(s) => compare(s, 2),
            StepX::Throw(e) => {
                thrown += 1;
                assert_eq!((seen.signal, seen.mark), (8, 3), "ожидалось #DE: {}", at());
                assert!(matches!(e, Exn::DivideByZero | Exn::Overflow));
            }
            StepX::Stuck => unreachable!(),
        }
        total += 1;
        with_memory += memory(&d.ins).is_some() as u64;
        *ran.entry(name(&d.ins)).or_default() += 1;
    }
    println!("процессор согласен: {total} инструкций, с памятью {with_memory}, #DE {thrown}, модель промолчала {silent}");
    println!("{ran:?}");
    for op in ["Add4", "Add8", "Sub8", "And4", "Or8", "Xor4", "Cmp1", "Cmp4", "Cmp8", "Test8", "Imul4", "Imul8", "MulWide4", "MulWide8", "Div4", "Div8", "Shl4", "Shr8", "Sar4", "Set", "Cmov4", "Cmov8",
        "Extend4", "Extend8", "Lea4", "Lea8", "Mov1", "Mov2", "Mov4", "Mov8", "Push", "Pop", "Ret", "Jcc", "Jmp", "SignRdx4", "SignRdx8", "SignRax8", "Neg4", "Not8", "Inc4", "Dec8", "Xchg8"] {
        assert!(ran.get(op).copied().unwrap_or(0) >= 100.min(count / 3000), "мало случаев: {op}");
    }
}
