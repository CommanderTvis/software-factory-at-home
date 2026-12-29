//! Сверка определения скалярных инструкций SSE с настоящим процессором: одна инструкция на случайном состоянии.
//! Здесь же проверяется то, что float.rs принимает об арифметике на веру.
#![cfg(all(target_arch = "x86_64", target_os = "linux"))]

mod float;

use float::Random;
use std::collections::BTreeMap;
use std::ffi::c_void;
use verified_translation::float::*;
use verified_translation::run::CpuX;
use verified_translation::x64::{Addr, Flags, Opnd, Word};
use verified_translation::x64_float::*;

unsafe extern "C" {
    fn mmap(at: *mut c_void, len: usize, prot: i32, flags: i32, fd: i32, offset: i64) -> *mut c_void;
}

// Раскладка исполняемой памяти. BEFORE и AFTER: 16 целых регистров, флаги, пусто, 16 регистров xmm по 16 байтов.
const BEFORE: usize = 0;
const AFTER: usize = 0x200;
const FLAGS: usize = 16 * 8;
const VECTORS: usize = 18 * 8;
const HOST: usize = 0x400;
const DATUM: usize = 0x410;
const ENTRY: usize = 0x500;
const CODE: usize = 0x800;
const EXIT: usize = 0x900;
const STACK_WORDS: usize = 48;
const FRAME: usize = 24;

struct Machine { base: *mut u8, stack: Vec<u64> }

/// Команда с операндом [rip + ...] по месту to: приставка REX, код, ModRM.
fn rip(code: &mut Vec<u8>, start: usize, op: &[u8], rex: u8, reg: usize, to: usize) {
    code.push(rex | (reg as u8 >> 3) << 2);
    code.extend(op);
    code.push((reg as u8 & 7) << 3 | 5);
    let end = start + code.len() + 4;
    code.extend((to as i32 - end as i32).to_le_bytes());
}

fn jump(code: &mut Vec<u8>, start: usize, to: usize) {
    code.push(0xe9);
    let end = start + code.len() + 4;
    code.extend((to as i32 - end as i32).to_le_bytes());
}

impl Machine {
    fn new() -> Machine {
        let base = unsafe { mmap(std::ptr::null_mut(), 0x2000, 7, 0x22, -1, 0) };
        assert!(base as usize != usize::MAX, "нет исполняемой памяти");
        let mut m = Machine { base: base.cast(), stack: vec![0; STACK_WORDS + 1] };
        let mut c = vec![0x53, 0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57]; // push rbx, rbp, r12-r15
        rip(&mut c, ENTRY, &[0x89], 0x48, 4, HOST);
        for r in 0..16 { rip(&mut c, ENTRY, &[0x0f, 0x10], 0x40, r, BEFORE + VECTORS + r * 16); }
        rip(&mut c, ENTRY, &[0x8b], 0x48, 0, BEFORE + FLAGS);
        c.extend([0x50, 0x9d]); // push rax; popfq
        for r in (0..16).filter(|r| *r != 4).chain([4]) { rip(&mut c, ENTRY, &[0x8b], 0x48, r, BEFORE + r * 8); }
        jump(&mut c, ENTRY, CODE);
        m.put(ENTRY, &c);
        let mut c = vec![];
        for r in 0..16 { rip(&mut c, EXIT, &[0x89], 0x48, r, AFTER + r * 8); }
        rip(&mut c, EXIT, &[0x8b], 0x48, 4, HOST);
        c.extend([0x9c, 0x58, 0xfc]); // pushfq; pop rax; cld
        rip(&mut c, EXIT, &[0x89], 0x48, 0, AFTER + FLAGS);
        for r in 0..16 { rip(&mut c, EXIT, &[0x0f, 0x11], 0x40, r, AFTER + VECTORS + r * 16); }
        c.extend([0x41, 0x5f, 0x41, 0x5e, 0x41, 0x5d, 0x41, 0x5c, 0x5d, 0x5b, 0xc3]);
        m.put(EXIT, &c);
        m
    }

    fn put(&mut self, at: usize, bytes: &[u8]) { unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), self.base.add(at), bytes.len()) } }
    fn word(&mut self, at: usize) -> &mut u64 { unsafe { &mut *self.base.add(at).cast::<u64>() } }

    fn run(&mut self, code: &[u8]) {
        let mut c = code.to_vec();
        jump(&mut c, CODE, EXIT);
        self.put(CODE, &c);
        unsafe {
            let entry: extern "C" fn() = std::mem::transmute(self.base.add(ENTRY));
            // Инструкция может испортить любой xmm: по соглашению System V их бережёт вызывающий.
            entry();
        }
    }
}

/// Байты одной инструкции. Что не читается, отсеет float_decode.
fn bytes(r: &mut Random) -> Vec<u8> {
    let (prefix, op) = match r.below(3) {
        0 => (r.pick(&[0, 0x66, 0xf2, 0xf3]), r.pick(&[0x10, 0x11, 0x28, 0x2a, 0x2c, 0x2e, 0x54, 0x57, 0x58, 0x59, 0x5a, 0x5c, 0x5e, 0x6e, 0x7e, 0xba, 0xd6, 0x51, 0x2d, 0x2f, 0x5d, 0x5f])),
        1 => r.pick(&[(0xf2, 0x10), (0xf3, 0x11), (0, 0x28), (0xf2, 0x2a), (0xf3, 0x2a), (0, 0x2e), (0x66, 0x2e), (0, 0x54), (0, 0x57), (0x66, 0x6e), (0x66, 0x7e), (0, 0xba), (0x66, 0xd6)]),
        _ => (r.pick(&[0xf2, 0xf3]), r.pick(&[0x58, 0x59, 0x5a, 0x5c, 0x5e, 0x2a, 0x2c])),
    };
    let mut c = vec![];
    if prefix != 0 { c.push(prefix); }
    if r.below(3) != 0 { c.push(0x40 | r.below(16) as u8); }
    c.extend([0x0f, op]);
    let tail = r.next();
    c.push(match r.below(6) { 0 | 1 => tail as u8, 2 => tail as u8 & 0x38 | 5, _ => tail as u8 | 0xc0 });
    if op == 0xba { *c.last_mut().unwrap() |= 0x38; }
    for k in 1..8 { c.push(if r.below(3) == 0 { r.pick(&[0, 1, 0x7f, 0x80, 0xff]) } else { tail.rotate_left(k * 5) as u8 }); }
    c
}

fn name(ins: &FloatIns) -> String {
    let word = format!("{ins:?}").split(' ').next().unwrap().to_string();
    match ins {
        FloatIns::Arith { op, size, .. } => format!("{op:?}{size}"),
        FloatIns::Logic { op, .. } => format!("{op:?}"),
        FloatIns::Load { size, .. } | FloatIns::Store { size, .. } | FloatIns::FromInt { size, .. } | FloatIns::ToInt { size, .. } | FloatIns::Compare { size, .. } | FloatIns::FlipBit { size, .. } => format!("{word}{size}"),
        FloatIns::Round { from, size, .. } => format!("{word}{from}{size}"),
        FloatIns::Truncate { size, to, .. } => format!("{word}{size}{to}"),
        FloatIns::Resize { from, .. } => format!("{word}{from}"),
        FloatIns::Copy { .. } => word,
    }
}

/// Операнд в памяти, константа и размер дробного операнда.
fn source(ins: &FloatIns) -> (Option<Addr>, Option<u64>, u8) {
    let of = |o: &Opnd| if let Opnd::Mem(a) = o { Some(*a) } else { None };
    let split = |s: &FloatSrc, size: u8| match s { FloatSrc::Mem(a) => (Some(*a), None, size), FloatSrc::Data(rel) => (None, Some(*rel), size), FloatSrc::Xmm(_) => (None, None, size) };
    match ins {
        FloatIns::Load { size, src, .. } | FloatIns::Arith { size, src, .. } | FloatIns::Compare { size, b: src, .. } | FloatIns::Truncate { size, src, .. } | FloatIns::Resize { from: size, src, .. } => split(src, *size),
        FloatIns::Logic { src, .. } => split(src, 8),
        FloatIns::Store { size, dst, .. } => (Some(*dst), None, *size),
        FloatIns::FromInt { size, src, .. } => (of(src), None, *size),
        FloatIns::ToInt { size, dst, .. } => (of(dst), None, *size),
        FloatIns::Round { size, src, .. } => (of(src), None, *size),
        FloatIns::Copy { .. } | FloatIns::FlipBit { .. } => (None, None, 8),
    }
}

/// Слово с дробным числом нужного размера; у float остаток слова случаен.
fn value(r: &mut Random, size: u8) -> u64 { if size == 4 { r.single() | r.next() << 32 } else { r.double() } }

fn number(name: &str, usual: u64) -> u64 { std::env::var(name).ok().and_then(|n| n.parse().ok()).unwrap_or(usual) }

#[test]
fn one_float_instruction_at_a_time() {
    let count = number("CASES", 400_000);
    let mut r = Random(number("SEED", 1));
    let mut m = Machine::new();
    let mut ran: BTreeMap<String, u64> = BTreeMap::new();
    let (mut total, mut silent, mut with_memory, mut with_data) = (0u64, 0u64, 0u64, 0u64);
    while total < count {
        let mut code = bytes(&mut r);
        let Some(d) = float_decode(&code, 0) else { continue };
        code.truncate(d.next as usize);
        let (address, datum, size) = source(&d.ins);
        let mut regs = [0u64; 16];
        for v in &mut regs { *v = r.word(); }
        let mut x = vec![0u64; 16];
        for v in &mut x { *v = value(&mut r, size); }
        // Равные числа и числа, что различаются знаком, случайно не встретятся.
        if r.below(4) == 0 { let v = x[0]; for w in &mut x { *w = v ^ if r.below(4) == 0 { 1 << (size * 8 - 1) } else { 0 }; } }
        let end = m.stack.as_ptr() as u64 + STACK_WORDS as u64 * 8;
        let top = (end - 9 * 8) & !15 | 8;
        let depth = r.below(FRAME as u64);
        regs[4] = top - 8 * depth;
        if let Some(a) = address {
            // Направляем адрес в кадр.
            let target = regs[4].wrapping_add(8 * r.below(depth + 2));
            if let (Some(b), index) = (a.base, a.index) {
                if index != Some(b) && b != 4 {
                    regs[b as usize] = target.wrapping_sub(index.map_or(0, |i| regs[i as usize].wrapping_mul(a.scale)).wrapping_add(a.disp));
                }
            }
        }
        let mut data = vec![];
        if let Some(rel) = datum {
            code[rel as usize..rel as usize + 4].copy_from_slice(&(DATUM as i32 - (CODE as i32 + d.next as i32)).to_le_bytes());
            let low = value(&mut r, size);
            data = vec![Datum { rel: 77, low: 1, len: 16 }, Datum { rel, low, len: r.pick(&[size, 16, 16]) }];
            *m.word(DATUM) = low;
            *m.word(DATUM + 8) = r.next();
        }
        let bits = r.next();
        let flag = |n: u32| Some(bits >> n & 1 == 1);
        let flags = Flags { cf: flag(0), pf: flag(2), zf: flag(6), sf: flag(7), of: flag(11) };
        let mut frame = vec![];
        for v in &mut m.stack { *v = r.next(); }
        let first = ((top - m.stack.as_ptr() as u64) / 8) as usize;
        for i in 0..FRAME {
            let real = if r.below(3) == 0 { r.word() } else { value(&mut r, size) };
            m.stack[first - 1 - i] = real;
            frame.push(if i as u64 >= depth { Word::Empty } else { match r.below(6) { 0 => Word::Empty, 1 => Word::Low(real & 0xffff_ffff), _ => Word::Full(real) } });
        }
        let above = m.stack[first..].to_vec();
        for k in 0..16 {
            *m.word(BEFORE + k * 8) = regs[k];
            *m.word(BEFORE + VECTORS + k * 16) = x[k];
            *m.word(BEFORE + VECTORS + k * 16 + 8) = r.next();
        }
        *m.word(BEFORE + FLAGS) = 0x202 | bits & 0x8c5;
        let at = format!("{:?} байты {code:02x?}\nдо: {regs:x?} xmm {x:x?} top {top:x} {flags:?} {data:x?}", d.ins);
        let start = CpuX { pc: d.next, regs, flags, top, frame };
        let Some((s, y)) = float_execute_x(&data, start, x, d.ins) else { silent += 1; continue };
        m.run(&code);
        for k in 0..16 {
            assert_eq!(*m.word(AFTER + k * 8), s.regs[k], "регистр {k}: {at}");
            assert_eq!(*m.word(AFTER + VECTORS + k * 16), y[k], "xmm{k}: {at}");
        }
        let seen = *m.word(AFTER + FLAGS);
        for (n, f) in [(0, s.flags.cf), (2, s.flags.pf), (6, s.flags.zf), (7, s.flags.sf), (11, s.flags.of)] {
            if let Some(f) = f { assert_eq!(seen >> n & 1 == 1, f, "бит флагов {n}: {at}"); }
        }
        for (i, w) in s.frame.iter().enumerate() {
            let real = m.stack[first - 1 - i];
            match w { Word::Full(w) => assert_eq!(real, *w, "кадр {i}: {at}"), Word::Low(w) => assert_eq!(real & 0xffff_ffff, *w, "кадр {i}: {at}"), Word::Empty => {} }
        }
        assert_eq!(&m.stack[first..], &above[..], "запись за кадром: {at}");
        total += 1;
        with_memory += address.is_some() as u64;
        with_data += datum.is_some() as u64;
        *ran.entry(name(&d.ins)).or_default() += 1;
    }
    println!("процессор согласен: {total} инструкций, с памятью {with_memory}, с константой {with_data}, модель промолчала {silent}");
    println!("{ran:?}");
    for op in ["Copy", "Load4", "Load8", "Store4", "Store8", "FromInt4", "FromInt8", "ToInt4", "ToInt8", "And", "Xor", "Add4", "Add8", "Sub4", "Sub8", "Mul4", "Mul8", "Div4", "Div8", "Compare4", "Compare8",
        "Round44", "Round48", "Round84", "Round88", "Truncate44", "Truncate48", "Truncate84", "Truncate88", "Resize4", "Resize8", "FlipBit4", "FlipBit8"] {
        assert!(ran.get(op).copied().unwrap_or(0) >= 100.min(count / 4000), "мало случаев: {op}");
    }
}

/// Положительное число размера size с показателем от low до high.
fn between(r: &mut Random, size: u8, low: u64, high: u64) -> u64 {
    let e = low + r.below(high - low + 1);
    let f = r.next() & fraction_mask(size) & r.pick(&[u64::MAX, u64::MAX, 0, 1, u64::MAX << 20]);
    e << fraction_bits(size) | if r.below(8) == 0 { fraction_mask(size) } else { f }
}

/// Допущения из float.rs, каждое в тех же словах. Операцию выполняет процессор.
#[test]
fn what_is_assumed_about_arithmetic() {
    let count = number("CASES", 400_000) * 5;
    let mut r = Random(number("SEED", 1));
    let (mut commuted, mut nans) = (0u64, 0u64);
    for n in 0..count {
        let size = if n % 2 == 0 { 4 } else { 8 };
        let (a, b) = (value(&mut r, size), value(&mut r, size));
        let (a, b) = if size == 4 { (a & 0xffff_ffff, b & 0xffff_ffff) } else { (a, b) };
        if !is_nan(size, a) && !is_nan(size, b) {
            commuted += 1;
            for op in [FloatOp::Add, FloatOp::Mul] {
                let c = computed(op, size, a, b);
                nans += is_nan(size, c) as u64;
                assert_eq!(c, computed(op, size, b, a), "commutes: {op:?} {size} {a:x} {b:x}");
            }
        }
        let top = top_field(size);
        let a = between(&mut r, size, 1, top - 3);
        assert!(0 < field(size, a) && field(size, a) < top - 2 && a == unsigned_bits(size, a));
        assert_eq!(computed(FloatOp::Add, size, a, a), a + hidden_bit(size), "doubles: {size} {a:x}");

        let a = between(&mut r, size, bias(size) + 63, bias(size) + 63);
        let c = computed(FloatOp::Sub, size, a, two63(size));
        assert!(c == unsigned_bits(size, c) && field(size, c) < bias(size) + 63 && whole(size, c) == whole(size, a) - (1 << 63), "subtracts_exactly: {size} {a:x}");

        let high = r.pick(&[bias(size) + 65, top - 1]);
        let a = if r.below(16) == 0 { infinity(size) } else { between(&mut r, size, bias(size) + 64, high) };
        let c = computed(FloatOp::Sub, size, a, two63(size));
        assert!(two63(size) <= c && c <= infinity(size), "stays_large: {size} {a:x}");
    }
    println!("допущения об арифметике: {count} случаев каждого, из перестановок {commuted}, с ответом NaN {nans}");
    assert!(nans > 0);
}

/// Для float допущения об одном операнде проверяются на всех числах: их меньше 2^31.
#[test]
#[ignore = "минуты; cargo test --release --test float_processor -- --ignored"]
fn every_float() {
    for a in 1u64 << 23..(top_field(4) - 2) << 23 { assert!(computed(FloatOp::Add, 4, a, a) == a + hidden_bit(4), "doubles: {a:x}"); }
    for a in (bias(4) + 63) << 23..(bias(4) + 64) << 23 {
        let c = computed(FloatOp::Sub, 4, a, two63(4));
        assert!(c == unsigned_bits(4, c) && field(4, c) < bias(4) + 63 && whole(4, c) == whole(4, a) - (1 << 63), "subtracts_exactly: {a:x}");
    }
    for a in (bias(4) + 64) << 23..=infinity(4) { let c = computed(FloatOp::Sub, 4, a, two63(4)); assert!(two63(4) <= c && c <= infinity(4), "stays_large: {a:x}"); }
}
