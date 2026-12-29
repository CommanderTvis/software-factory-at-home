// Определение скалярных инструкций SSE, которые выпускает прямой компилятор: чтение байтов и действие на регистры xmm,
// целые регистры, флаги и кадр. Дополняет x64.rs: decode пробует эти коды, когда своих не нашёл.
// Из регистра xmm описаны младшие 8 байтов: ни одна из инструкций не переносит вниз старшие, поэтому говорить о них незачем.
// Кодировка только старая, без VEX: прямой компилятор её и держится (UseVex = false).
// MXCSR — как при запуске потока: округление к ближайшему, денормализованные числа как есть, исключения замаскированы.
use crate::float::*;
use crate::il::{Num, Rel, Val, word32};
use crate::il_float::*;
use crate::run::CpuX;
use crate::word::*;
use crate::x64::*;
use vstd::prelude::*;

verus! {

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum FloatSrc {
    Xmm(u8),
    Mem(Addr),
    /// Константа метода, адресованная от rip; число — место четырёх байтов смещения.
    Data(u64),
}

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum LogicOp { And, Xor }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
#[allow(inconsistent_fields)]
pub enum FloatIns {
    /// movaps между регистрами.
    Copy { dst: u8, src: u8 },
    /// movss и movsd из памяти: старшие биты обнуляются.
    Load { size: u8, dst: u8, src: FloatSrc },
    /// movss, movsd и movq в память.
    Store { size: u8, dst: Addr, src: u8 },
    /// movd и movq между видами регистров.
    FromInt { size: u8, dst: u8, src: Opnd },
    ToInt { size: u8, dst: Opnd, src: u8 },
    /// xorps и andps: все 16 байтов, поэтому константа обязана быть такой длины.
    Logic { op: LogicOp, dst: u8, src: FloatSrc },
    /// addss, addsd и другие.
    Arith { op: FloatOp, size: u8, dst: u8, src: FloatSrc },
    /// ucomiss, ucomisd.
    Compare { size: u8, a: u8, b: FloatSrc },
    /// cvtsi2ss, cvtsi2sd; from — размер целого.
    Round { from: u8, size: u8, dst: u8, src: Opnd },
    /// cvttss2si, cvttsd2si; to — размер целого.
    Truncate { size: u8, to: u8, dst: u8, src: FloatSrc },
    /// cvtss2sd, cvtsd2ss.
    Resize { from: u8, dst: u8, src: FloatSrc },
    /// btc с номером бита: целая, но встречается только при переводе в ulong.
    FlipBit { size: u8, dst: u8, bit: u64 },
}

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct FloatDecoded { pub ins: FloatIns, pub next: u64 }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct FloatRm { pub reg: u8, pub rm: FloatSrc, pub next: u64 }

/// Константа метода: место смещения в коде, первые 8 байтов и длина. Константы длиной 16 выровнены на 16.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct Datum { pub rel: u64, pub low: u64, pub len: u8 }

} // verus!

// ---------- Чтение ----------

twin! {
    fn float_done / s_float_done(code: &Vec<u8>, ins: FloatIns, next: u64) -> Option<FloatDecoded> {
        if next <= code.len() as u64 { Some(FloatDecoded { ins, next }) } else { None }
    }

    fn as_xmm / s_as_xmm(o: Opnd) -> Option<FloatSrc> {
        match o { Opnd::Reg(r) => Some(FloatSrc::Xmm(r)), Opnd::Mem(a) => Some(FloatSrc::Mem(a)), Opnd::Imm(_) => None }
    }

    /// Байт ModRM, у которого rm — xmm, память или константа метода.
    fn float_modrm / s_float_modrm(code: &Vec<u8>, at: u64, rex: u8) -> Option<FloatRm> {
        let m = byte(code, at);
        if m & 0xc7 == 0x05 {
            Some(FloatRm { reg: (m >> 3) & 7 | (rex & 4) << 1, rm: FloatSrc::Data(at.wrapping_add(1)), next: at.wrapping_add(5) })
        } else {
            match modrm(code, at, rex) {
                Some(m) => match as_xmm(m.rm) { Some(rm) => Some(FloatRm { reg: m.reg, rm, next: m.next }), None => None },
                None => None,
            }
        }
    }

    fn arith_op / s_arith_op(op: u8) -> Option<FloatOp> {
        match op { 0x58 => Some(FloatOp::Add), 0x59 => Some(FloatOp::Mul), 0x5c => Some(FloatOp::Sub), 0x5e => Some(FloatOp::Div), _ => None }
    }

    /// Коды 0F xx, у которых второй операнд — xmm, память или константа. prefix — 0, 66, F2 или F3.
    fn decode_xmm / s_decode_xmm(code: &Vec<u8>, at: u64, prefix: u8, rex: u8) -> Option<FloatDecoded> {
        let op = byte(code, at);
        // F3 — float, F2 — double.
        let size = if prefix == 0xf3 { 4u8 } else { 8 };
        let scalar = prefix == 0xf3 || prefix == 0xf2;
        let wide = if rex & 8 != 0 { 8u8 } else { 4 };
        match float_modrm(code, at.wrapping_add(1), rex) {
            None => None,
            Some(m) => {
                if op == 0x10 && scalar {
                    match m.rm { FloatSrc::Xmm(_) => None, src => float_done(code, FloatIns::Load { size, dst: m.reg, src }, m.next) }
                } else if op == 0x11 && scalar {
                    match m.rm { FloatSrc::Mem(dst) => float_done(code, FloatIns::Store { size, dst, src: m.reg }, m.next), _ => None }
                } else if op == 0xd6 && prefix == 0x66 {
                    match m.rm { FloatSrc::Mem(dst) => float_done(code, FloatIns::Store { size: 8, dst, src: m.reg }, m.next), _ => None }
                } else if op == 0x28 && prefix == 0 {
                    match m.rm { FloatSrc::Xmm(src) => float_done(code, FloatIns::Copy { dst: m.reg, src }, m.next), _ => None }
                } else if (op == 0x54 || op == 0x57) && prefix == 0 {
                    let logic = if op == 0x54 { LogicOp::And } else { LogicOp::Xor };
                    match m.rm { FloatSrc::Mem(_) => None, src => float_done(code, FloatIns::Logic { op: logic, dst: m.reg, src }, m.next) }
                } else if op == 0x2e && (prefix == 0 || prefix == 0x66) {
                    float_done(code, FloatIns::Compare { size: if prefix == 0 { 4 } else { 8 }, a: m.reg, b: m.rm }, m.next)
                } else if op == 0x2c && scalar {
                    float_done(code, FloatIns::Truncate { size, to: wide, dst: m.reg, src: m.rm }, m.next)
                } else if op == 0x5a && scalar {
                    float_done(code, FloatIns::Resize { from: size, dst: m.reg, src: m.rm }, m.next)
                } else if scalar {
                    match arith_op(op) { Some(op) => float_done(code, FloatIns::Arith { op, size, dst: m.reg, src: m.rm }, m.next), None => None }
                } else {
                    None
                }
            }
        }
    }

    /// Инструкция SSE, которая начинается в месте pc.
    fn float_decode / s_float_decode(code: &Vec<u8>, pc: u64) -> Option<FloatDecoded> {
        let first = byte(code, pc);
        let prefix = if first == 0x66 || first == 0xf2 || first == 0xf3 { first } else { 0 };
        let at = if prefix != 0 { pc.wrapping_add(1) } else { pc };
        let second = byte(code, at);
        let has_rex = second & 0xf0 == 0x40;
        let rex = if has_rex { second } else { 0 };
        let start = if has_rex { at.wrapping_add(1) } else { at };
        let op = byte(code, start.wrapping_add(1));
        let wide = if rex & 8 != 0 { 8u8 } else { 4 };
        if pc >= code.len() as u64 || byte(code, start) != 0x0f {
            None
        } else if (op == 0x6e || op == 0x7e) && prefix == 0x66 || op == 0x2a && (prefix == 0xf2 || prefix == 0xf3) || op == 0xba && prefix == 0 {
            // Второй операнд — обычный регистр или память.
            match modrm(code, start.wrapping_add(2), rex) {
                None => None,
                Some(m) => {
                    if op == 0x6e {
                        float_done(code, FloatIns::FromInt { size: wide, dst: m.reg, src: m.rm }, m.next)
                    } else if op == 0x7e {
                        float_done(code, FloatIns::ToInt { size: wide, dst: m.rm, src: m.reg }, m.next)
                    } else if op == 0x2a {
                        float_done(code, FloatIns::Round { from: wide, size: if prefix == 0xf3 { 4 } else { 8 }, dst: m.reg, src: m.rm }, m.next)
                    } else if m.reg & 7 == 7 {
                        match m.rm {
                            Opnd::Reg(dst) => float_done(code, FloatIns::FlipBit { size: wide, dst, bit: byte(code, m.next) as u64 & count_mask(wide) }, m.next.wrapping_add(1)),
                            _ => None,
                        }
                    } else {
                        None
                    }
                }
            }
        } else {
            decode_xmm(code, start.wrapping_add(1), prefix, rex)
        }
    }

    // ---------- Ответы ----------

    /// ucomisd: «несравнимы» — все три флага, «больше» — ни одного.
    fn compare_flags / s_compare_flags(size: u8, a: u64, b: u64) -> Flags {
        let no = unordered(size, a, b);
        Flags { cf: Some(no || less(size, a, b)), pf: Some(no), zf: Some(no || same(size, a, b)), sf: Some(false), of: Some(false) }
    }

    /// cvttsd2si: отбрасывает дробную часть, а если ответ не помещается или это NaN, даёт наименьшее число.
    fn truncated / s_truncated(size: u8, to: u8, v: u64) -> u64 {
        let least = sign_bit(to);
        if huge(size, v) {
            least
        } else {
            let m = whole(size, v);
            if minus(size, v) {
                if m <= least { trunc(to, 0u64.wrapping_sub(m)) } else { least }
            } else {
                if m < least { m } else { least }
            }
        }
    }

    /// btc меняет только перенос, прочие флаги, кроме нуля, не определены.
    fn flip_flags / s_flip_flags(old: Flags, bit: bool) -> Flags { Flags { cf: Some(bit), pf: None, zf: old.zf, sf: None, of: None } }

    fn logic / s_logic(op: LogicOp, a: u64, b: u64) -> u64 { match op { LogicOp::And => a & b, LogicOp::Xor => a ^ b } }
}

verus! {

// ---------- Действие ----------

/// Константа, на которую указывает смещение в месте rel.
pub open spec fn datum_at(data: Seq<Datum>, rel: u64) -> Option<Datum>
    decreases data.len(),
{
    if data.len() == 0 { None } else if data[0].rel == rel { Some(data[0]) } else { datum_at(data.skip(1), rel) }
}

pub open spec fn xmm(x: Seq<u64>, r: u8) -> u64 { if r < x.len() { x[r as int] } else { 0 } }

pub open spec fn set_xmm(x: Seq<u64>, r: u8, v: u64) -> Seq<u64> { if r < x.len() { x.update(r as int, v) } else { x } }

/// Чтение size байтов; need — сколько их нужно процессору на самом деле.
pub open spec fn float_read(data: Seq<Datum>, s: Cpu, x: Seq<u64>, size: u8, need: u8, o: FloatSrc) -> Option<u64> {
    match o {
        FloatSrc::Xmm(r) => Some(trunc(size, xmm(x, r))),
        FloatSrc::Mem(a) => s.load(size, s.address(a)),
        FloatSrc::Data(rel) => match datum_at(data, rel) { Some(d) => if d.len >= need { Some(trunc(size, d.low)) } else { None }, None => None },
    }
}

/// Что делает одна инструкция с состоянием s и регистрами xmm. s.pc уже указывает на следующую. None — модель молчит.
pub open spec fn float_execute(data: Seq<Datum>, s: Cpu, x: Seq<u64>, ins: FloatIns) -> Option<(Cpu, Seq<u64>)> {
    match ins {
        FloatIns::Copy { dst, src } => Some((s, set_xmm(x, dst, xmm(x, src)))),
        FloatIns::Load { size, dst, src } => match float_read(data, s, x, size, size, src) { Some(v) => Some((s, set_xmm(x, dst, v))), None => None },
        FloatIns::Store { size, dst, src } => match s.store(size, s.address(dst), xmm(x, src)) { Some(s) => Some((s, x)), None => None },
        FloatIns::FromInt { size, dst, src } => match s.read(size, src) { Some(v) => Some((s, set_xmm(x, dst, v))), None => None },
        FloatIns::ToInt { size, dst, src } => match s.write(size, dst, xmm(x, src)) { Some(s) => Some((s, x)), None => None },
        FloatIns::Logic { op, dst, src } => match float_read(data, s, x, 8, 16, src) {
            Some(v) => Some((s, set_xmm(x, dst, logic(op, xmm(x, dst), v)))),
            None => None,
        },
        FloatIns::Arith { op, size, dst, src } => match float_read(data, s, x, size, size, src) {
            Some(v) => Some((s, set_xmm(x, dst, put_low(size, xmm(x, dst), arithmetic(op, size, xmm(x, dst), v))))),
            None => None,
        },
        FloatIns::Compare { size, a, b } => match float_read(data, s, x, size, size, b) {
            Some(v) => Some((s.with(compare_flags(size, xmm(x, a), v)), x)),
            None => None,
        },
        FloatIns::Round { from, size, dst, src } => match s.read(from, src) {
            Some(v) => Some((s, set_xmm(x, dst, put_low(size, xmm(x, dst), of_signed(size, from, v))))),
            None => None,
        },
        FloatIns::Truncate { size, to, dst, src } => match float_read(data, s, x, size, size, src) {
            Some(v) => Some((s.set(to, dst, truncated(size, to, v)), x)),
            None => None,
        },
        FloatIns::Resize { from, dst, src } => match float_read(data, s, x, from, from, src) {
            Some(v) => Some((s, set_xmm(x, dst, put_low(if from == 4 { 8 } else { 4 }, xmm(x, dst), resized(from, v))))),
            None => None,
        },
        FloatIns::FlipBit { size, dst, bit } => {
            let old = s.reg(dst);
            Some((s.with(flip_flags(s.flags, lsr(old, bit) & 1 == 1)).set(size, dst, old ^ lsl(1, bit)), x))
        },
    }
}

// ---------- То же кодом ----------

pub fn datum_at_x(data: &Vec<Datum>, rel: u64) -> (d: Option<Datum>) ensures d == datum_at(data@, rel) {
    let mut i = 0;
    assert(data@.skip(0) =~= data@);
    while i < data.len()
        invariant i <= data.len(), datum_at(data@, rel) == datum_at(data@.skip(i as int), rel),
        decreases data.len() - i,
    {
        if data[i].rel == rel { return Some(data[i]); }
        assert(data@.skip(i as int).skip(1) =~= data@.skip(i as int + 1));
        i += 1;
    }
    None
}

pub fn xmm_x(x: &Vec<u64>, r: u8) -> (v: u64) ensures v == xmm(x@, r) { if (r as usize) < x.len() { x[r as usize] } else { 0 } }

pub fn set_xmm_x(x: Vec<u64>, r: u8, v: u64) -> (y: Vec<u64>) ensures y@ == set_xmm(x@, r, v) {
    let mut y = x;
    if (r as usize) < y.len() { y.set(r as usize, v); }
    y
}

pub fn float_read_x(data: &Vec<Datum>, s: &CpuX, x: &Vec<u64>, size: u8, need: u8, o: FloatSrc) -> (v: Option<u64>)
    ensures v == float_read(data@, s.spec(), x@, size, need, o),
{
    match o {
        FloatSrc::Xmm(r) => Some(trunc(size, xmm_x(x, r))),
        FloatSrc::Mem(a) => s.load(size, s.address(a)),
        FloatSrc::Data(rel) => match datum_at_x(data, rel) { Some(d) => if d.len >= need { Some(trunc(size, d.low)) } else { None }, None => None },
    }
}

pub open spec fn both(r: Option<(CpuX, Vec<u64>)>) -> Option<(Cpu, Seq<u64>)> {
    match r { Some((s, x)) => Some((s.spec(), x@)), None => None }
}

pub fn float_execute_x(data: &Vec<Datum>, s: CpuX, x: Vec<u64>, ins: FloatIns) -> (r: Option<(CpuX, Vec<u64>)>)
    ensures both(r) == float_execute(data@, s.spec(), x@, ins),
{
    match ins {
        FloatIns::Copy { dst, src } => { let v = xmm_x(&x, src); Some((s, set_xmm_x(x, dst, v))) },
        FloatIns::Load { size, dst, src } => match float_read_x(data, &s, &x, size, size, src) { Some(v) => Some((s, set_xmm_x(x, dst, v))), None => None },
        FloatIns::Store { size, dst, src } => { let at = s.address(dst); match s.store(size, at, xmm_x(&x, src)) { Some(s) => Some((s, x)), None => None } },
        FloatIns::FromInt { size, dst, src } => match s.read(size, src) { Some(v) => Some((s, set_xmm_x(x, dst, v))), None => None },
        FloatIns::ToInt { size, dst, src } => match s.write(size, dst, xmm_x(&x, src)) { Some(s) => Some((s, x)), None => None },
        FloatIns::Logic { op, dst, src } => match float_read_x(data, &s, &x, 8, 16, src) {
            Some(v) => { let r = logic(op, xmm_x(&x, dst), v); Some((s, set_xmm_x(x, dst, r))) },
            None => None,
        },
        FloatIns::Arith { op, size, dst, src } => match float_read_x(data, &s, &x, size, size, src) {
            Some(v) => { let old = xmm_x(&x, dst); Some((s, set_xmm_x(x, dst, put_low(size, old, arithmetic(op, size, old, v))))) },
            None => None,
        },
        FloatIns::Compare { size, a, b } => match float_read_x(data, &s, &x, size, size, b) {
            Some(v) => { let f = compare_flags(size, xmm_x(&x, a), v); Some((s.with(f), x)) },
            None => None,
        },
        FloatIns::Round { from, size, dst, src } => match s.read(from, src) {
            Some(v) => { let old = xmm_x(&x, dst); Some((s, set_xmm_x(x, dst, put_low(size, old, of_signed(size, from, v))))) },
            None => None,
        },
        FloatIns::Truncate { size, to, dst, src } => match float_read_x(data, &s, &x, size, size, src) {
            Some(v) => Some((s.set(to, dst, truncated(size, to, v)), x)),
            None => None,
        },
        FloatIns::Resize { from, dst, src } => match float_read_x(data, &s, &x, from, from, src) {
            Some(v) => { let old = xmm_x(&x, dst); Some((s, set_xmm_x(x, dst, put_low(if from == 4 { 8 } else { 4 }, old, resized(from, v))))) },
            None => None,
        },
        FloatIns::FlipBit { size, dst, bit } => {
            let old = s.reg(dst);
            let f = flip_flags(s.flags, lsr(old, bit) & 1 == 1);
            Some((s.with(f).set(size, dst, old ^ lsl(1, bit)), x))
        },
    }
}

} // verus!
