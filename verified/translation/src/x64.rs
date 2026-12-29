// Определение x64: какие байты какую инструкцию значат и что она делает с регистрами, флагами и кадром стека.
// Описаны только инструкции из списка Ins. Всё остальное — «нет ответа» (None, Stuck), и проверка это отвергает.
use crate::il::Exn;
use crate::word::*;
use vstd::prelude::*;

verus! {

pub const RAX: u8 = 0;
pub const RCX: u8 = 1;
pub const RDX: u8 = 2;
pub const RSP: u8 = 4;

/// Слов по 8 байтов под адресом возврата, о которых говорит модель. Кадр от 4096 байтов требует пробы стека и не описан.
pub const FRAME_WORDS: usize = 512;

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum AluOp { Add, Or, And, Sub, Xor, Cmp }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum ShiftOp { Shl, Shr, Sar }

/// base + index * scale + disp по модулю 2^64.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct Addr { pub base: Option<u8>, pub index: Option<u8>, pub scale: u64, pub disp: u64 }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Opnd { Reg(u8), Mem(Addr), Imm(u64) }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Count { Imm(u64), Cl }

/// Условие: номер из кода инструкции. 0 O, 1 NO, 2 B, 3 AE, 4 E, 5 NE, 6 BE, 7 A, 8 S, 9 NS, 10 P, 11 NP, 12 L, 13 GE, 14 LE, 15 G.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
#[allow(inconsistent_fields)]
pub enum Ins {
    Nop,
    Ret,
    /// Относительный вызов; rel — место четырёх байтов смещения.
    Call { rel: u64 },
    Jmp { to: u64 },
    Jcc { cc: u8, to: u64 },
    Push { reg: u8 },
    Pop { reg: u8 },
    Mov { size: u8, dst: Opnd, src: Opnd },
    /// Чтение from байтов с расширением до size.
    Extend { signed: bool, from: u8, size: u8, dst: u8, src: Opnd },
    Lea { size: u8, dst: u8, addr: Addr },
    Alu { op: AluOp, size: u8, dst: Opnd, src: Opnd },
    Test { size: u8, a: Opnd, b: Opnd },
    Imul { size: u8, dst: u8, a: Opnd, b: Opnd },
    Not { size: u8, dst: Opnd },
    Neg { size: u8, dst: Opnd },
    Inc { size: u8, dst: Opnd },
    Dec { size: u8, dst: Opnd },
    /// rdx:rax = rax * src.
    MulWide { signed: bool, size: u8, src: Opnd },
    /// rax, rdx = rdx:rax / src, остаток.
    Div { signed: bool, size: u8, src: Opnd },
    Shift { op: ShiftOp, size: u8, dst: Opnd, count: Count },
    Set { cc: u8, dst: u8 },
    Cmov { cc: u8, size: u8, dst: u8, src: Opnd },
    /// Знак rax во все биты rdx.
    SignRdx { size: u8 },
    /// Младшая половина rax, расширенная знаком до size.
    SignRax { size: u8 },
    Xchg { size: u8, a: u8, b: u8 },
}

/// Инструкция и место следующей.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct Decoded { pub ins: Ins, pub next: u64 }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct ModRm { pub reg: u8, pub rm: Opnd, pub next: u64 }

/// None — флаг не определён: процессор может оставить любое значение, и читать его нельзя.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct Flags { pub cf: Option<bool>, pub pf: Option<bool>, pub zf: Option<bool>, pub sf: Option<bool>, pub of: Option<bool> }

} // verus!

// ---------- Байты ----------

twin! {
    fn byte / s_byte(code: &Vec<u8>, at: u64) -> u8 { if at < code.len() as u64 { byte_in(code, at) } else { 0 } }

    fn le32 / s_le32(code: &Vec<u8>, at: u64) -> u64 {
        (byte(code, at) as u64) | (byte(code, at.wrapping_add(1)) as u64) << 8
            | (byte(code, at.wrapping_add(2)) as u64) << 16 | (byte(code, at.wrapping_add(3)) as u64) << 24
    }

    fn le64 / s_le64(code: &Vec<u8>, at: u64) -> u64 { le32(code, at) | le32(code, at.wrapping_add(4)) << 32 }

    /// Непосредственный операнд: до четырёх байтов, расширяется знаком.
    fn imm / s_imm(code: &Vec<u8>, at: u64, len: u8) -> u64 { sext(len, le32(code, at)) }

    /// Следующая инструкция не может начинаться за концом кода.
    fn done / s_done(code: &Vec<u8>, ins: Ins, next: u64) -> Option<Decoded> {
        if next <= code.len() as u64 { Some(Decoded { ins, next }) } else { None }
    }

    /// Байт ModRM, SIB и смещение. Адреса относительно rip не описаны.
    fn modrm / s_modrm(code: &Vec<u8>, at: u64, rex: u8) -> Option<ModRm> {
        let m = byte(code, at);
        let mode = m >> 6;
        let reg = (m >> 3) & 7 | (rex & 4) << 1;
        let low = m & 7;
        if mode == 3 {
            Some(ModRm { reg, rm: Opnd::Reg(low | (rex & 1) << 3), next: at.wrapping_add(1) })
        } else {
            let sib = byte(code, at.wrapping_add(1));
            let has_sib = low == 4;
            let after = if has_sib { at.wrapping_add(2) } else { at.wrapping_add(1) };
            let base = (if has_sib { sib & 7 } else { low }) | (rex & 1) << 3;
            let number = (sib >> 3) & 7 | (rex & 2) << 2;
            let index = if has_sib && number != 4 { Some(number) } else { None };
            let scale = if has_sib { lsl(1, (sib >> 6) as u64) } else { 1 };
            if mode == 0 && base & 7 == 5 {
                if has_sib {
                    Some(ModRm { reg, rm: Opnd::Mem(Addr { base: None, index, scale, disp: imm(code, after, 4) }), next: after.wrapping_add(4) })
                } else {
                    None
                }
            } else if mode == 0 {
                Some(ModRm { reg, rm: Opnd::Mem(Addr { base: Some(base), index, scale, disp: 0 }), next: after })
            } else if mode == 1 {
                Some(ModRm { reg, rm: Opnd::Mem(Addr { base: Some(base), index, scale, disp: imm(code, after, 1) }), next: after.wrapping_add(1) })
            } else {
                Some(ModRm { reg, rm: Opnd::Mem(Addr { base: Some(base), index, scale, disp: imm(code, after, 4) }), next: after.wrapping_add(4) })
            }
        }
    }

    /// Без REX номера 4-7 в байтовой инструкции значат ah, ch, dh, bh. Они не описаны.
    fn byte_reg_ok / s_byte_reg_ok(size: u8, has_rex: bool, o: Opnd) -> bool {
        match o { Opnd::Reg(r) => size != 1 || has_rex || r < 4, _ => true }
    }

    fn alu_op / s_alu_op(n: u8) -> Option<AluOp> {
        match n {
            0 => Some(AluOp::Add), 1 => Some(AluOp::Or), 4 => Some(AluOp::And), 5 => Some(AluOp::Sub),
            6 => Some(AluOp::Xor), 7 => Some(AluOp::Cmp), _ => None,
        }
    }

    fn shift_op / s_shift_op(n: u8) -> Option<ShiftOp> {
        match n { 4 => Some(ShiftOp::Shl), 5 => Some(ShiftOp::Shr), 7 => Some(ShiftOp::Sar), _ => None }
    }

    /// Коды без ModRM.
    fn decode_plain / s_decode_plain(code: &Vec<u8>, at: u64, op: u8, rex: u8, size: u8) -> Option<Decoded> {
        let low = (op & 7) | (rex & 1) << 3;
        let next = at.wrapping_add(1);
        if op == 0xc3 && size == 4 {
            done(code, Ins::Ret, next)
        } else if op == 0x90 && low == 0 {
            done(code, Ins::Nop, next)
        } else if op == 0xe8 && size == 4 {
            done(code, Ins::Call { rel: next }, next.wrapping_add(4))
        } else if op == 0xe9 && size == 4 {
            let end = next.wrapping_add(4);
            done(code, Ins::Jmp { to: end.wrapping_add(imm(code, next, 4)) }, end)
        } else if op == 0xeb && size == 4 {
            let end = next.wrapping_add(1);
            done(code, Ins::Jmp { to: end.wrapping_add(imm(code, next, 1)) }, end)
        } else if op & 0xf0 == 0x70 && size == 4 {
            let end = next.wrapping_add(1);
            done(code, Ins::Jcc { cc: op & 15, to: end.wrapping_add(imm(code, next, 1)) }, end)
        } else if op & 0xf8 == 0x50 && size != 2 {
            done(code, Ins::Push { reg: low }, next)
        } else if op & 0xf8 == 0x58 && size != 2 {
            done(code, Ins::Pop { reg: low }, next)
        } else if op & 0xf8 == 0xb8 && size == 8 {
            done(code, Ins::Mov { size: 8, dst: Opnd::Reg(low), src: Opnd::Imm(le64(code, next)) }, next.wrapping_add(8))
        } else if op & 0xf8 == 0xb8 && size == 4 {
            done(code, Ins::Mov { size: 4, dst: Opnd::Reg(low), src: Opnd::Imm(le32(code, next)) }, next.wrapping_add(4))
        } else if op == 0x98 && size != 2 {
            done(code, Ins::SignRax { size }, next)
        } else if op == 0x99 && size != 2 {
            done(code, Ins::SignRdx { size }, next)
        } else if op < 0x40 && op & 7 == 4 {
            match alu_op(op >> 3) {
                Some(op) => done(code, Ins::Alu { op, size: 1, dst: Opnd::Reg(RAX), src: Opnd::Imm(imm(code, next, 1)) }, next.wrapping_add(1)),
                None => None,
            }
        } else if op < 0x40 && op & 7 == 5 && size != 2 {
            match alu_op(op >> 3) {
                Some(op) => done(code, Ins::Alu { op, size, dst: Opnd::Reg(RAX), src: Opnd::Imm(imm(code, next, 4)) }, next.wrapping_add(4)),
                None => None,
            }
        } else if op == 0xa8 {
            done(code, Ins::Test { size: 1, a: Opnd::Reg(RAX), b: Opnd::Imm(imm(code, next, 1)) }, next.wrapping_add(1))
        } else if op == 0xa9 && size != 2 {
            done(code, Ins::Test { size, a: Opnd::Reg(RAX), b: Opnd::Imm(imm(code, next, 4)) }, next.wrapping_add(4))
        } else {
            None
        }
    }

    /// Однобайтовые коды с ModRM. У чётных кодов операнды по одному байту. Операнды по 2 байта с константой не описаны.
    fn decode_rm / s_decode_rm(code: &Vec<u8>, at: u64, op: u8, rex: u8, has_rex: bool, size: u8) -> Option<Decoded> {
        match modrm(code, at.wrapping_add(1), rex) {
            None => None,
            Some(m) => {
                let sz = if op & 1 == 0 { 1 } else { size };
                let reg = Opnd::Reg(m.reg);
                let ok = byte_reg_ok(sz, has_rex, m.rm);
                let both = ok && byte_reg_ok(sz, has_rex, reg);
                let group = m.reg & 7;
                let imm_len = if sz == 1 { 1u8 } else { 4 };
                let after_imm = m.next.wrapping_add(imm_len as u64);
                if op < 0x40 && op & 7 < 2 && both {
                    match alu_op(op >> 3) { Some(op) => done(code, Ins::Alu { op, size: sz, dst: m.rm, src: reg }, m.next), None => None }
                } else if op < 0x40 && op & 7 < 4 && both {
                    match alu_op(op >> 3) { Some(op) => done(code, Ins::Alu { op, size: sz, dst: reg, src: m.rm }, m.next), None => None }
                } else if op == 0x63 && size == 8 {
                    done(code, Ins::Extend { signed: true, from: 4, size: 8, dst: m.reg, src: m.rm }, m.next)
                } else if (op == 0x69 || op == 0x6b) && size != 2 {
                    let len = if op == 0x6b { 1u8 } else { 4 };
                    done(code, Ins::Imul { size, dst: m.reg, a: m.rm, b: Opnd::Imm(imm(code, m.next, len)) }, m.next.wrapping_add(len as u64))
                } else if (op == 0x80 || op == 0x81 || op == 0x83) && ok && sz != 2 {
                    let len = if op == 0x81 { 4u8 } else { 1 };
                    match alu_op(group) {
                        Some(op) => done(code, Ins::Alu { op, size: sz, dst: m.rm, src: Opnd::Imm(imm(code, m.next, len)) }, m.next.wrapping_add(len as u64)),
                        None => None,
                    }
                } else if (op == 0x84 || op == 0x85) && both {
                    done(code, Ins::Test { size: sz, a: m.rm, b: reg }, m.next)
                } else if op == 0x87 && size != 2 {
                    match m.rm { Opnd::Reg(b) => done(code, Ins::Xchg { size, a: b, b: m.reg }, m.next), _ => None }
                } else if (op == 0x88 || op == 0x89) && both {
                    done(code, Ins::Mov { size: sz, dst: m.rm, src: reg }, m.next)
                } else if (op == 0x8a || op == 0x8b) && both {
                    done(code, Ins::Mov { size: sz, dst: reg, src: m.rm }, m.next)
                } else if op == 0x8d && size != 2 {
                    match m.rm { Opnd::Mem(addr) => done(code, Ins::Lea { size, dst: m.reg, addr }, m.next), _ => None }
                } else if (op == 0xc6 || op == 0xc7) && group == 0 && ok && sz != 2 {
                    done(code, Ins::Mov { size: sz, dst: m.rm, src: Opnd::Imm(imm(code, m.next, imm_len)) }, after_imm)
                } else if op == 0xc1 && size != 2 {
                    match shift_op(group) {
                        Some(op) => done(code, Ins::Shift { op, size, dst: m.rm, count: Count::Imm(byte(code, m.next) as u64) }, m.next.wrapping_add(1)),
                        None => None,
                    }
                } else if (op == 0xd1 || op == 0xd3) && size != 2 {
                    match shift_op(group) {
                        Some(shift) => done(code, Ins::Shift { op: shift, size, dst: m.rm, count: if op == 0xd1 { Count::Imm(1) } else { Count::Cl } }, m.next),
                        None => None,
                    }
                } else if (op == 0xf6 || op == 0xf7) && group == 0 && ok && sz != 2 {
                    done(code, Ins::Test { size: sz, a: m.rm, b: Opnd::Imm(imm(code, m.next, imm_len)) }, after_imm)
                } else if op == 0xf7 && size != 2 {
                    match group {
                        2 => done(code, Ins::Not { size, dst: m.rm }, m.next),
                        3 => done(code, Ins::Neg { size, dst: m.rm }, m.next),
                        4 => done(code, Ins::MulWide { signed: false, size, src: m.rm }, m.next),
                        5 => done(code, Ins::MulWide { signed: true, size, src: m.rm }, m.next),
                        6 => done(code, Ins::Div { signed: false, size, src: m.rm }, m.next),
                        7 => done(code, Ins::Div { signed: true, size, src: m.rm }, m.next),
                        _ => None,
                    }
                } else if op == 0xff && size != 2 && group == 0 {
                    done(code, Ins::Inc { size, dst: m.rm }, m.next)
                } else if op == 0xff && size != 2 && group == 1 {
                    done(code, Ins::Dec { size, dst: m.rm }, m.next)
                } else {
                    None
                }
            }
        }
    }

    /// Коды 0F xx.
    fn decode_0f / s_decode_0f(code: &Vec<u8>, at: u64, rex: u8, has_rex: bool, size: u8) -> Option<Decoded> {
        let op = byte(code, at);
        let next = at.wrapping_add(1);
        if op & 0xf0 == 0x80 && size == 4 {
            let end = next.wrapping_add(4);
            done(code, Ins::Jcc { cc: op & 15, to: end.wrapping_add(imm(code, next, 4)) }, end)
        } else {
            match modrm(code, next, rex) {
                None => None,
                Some(m) => {
                    let from = if op & 1 == 0 { 1u8 } else { 2 };
                    if op == 0x1f {
                        done(code, Ins::Nop, m.next)
                    } else if op & 0xf0 == 0x90 && byte_reg_ok(1, has_rex, m.rm) {
                        match m.rm { Opnd::Reg(dst) => done(code, Ins::Set { cc: op & 15, dst }, m.next), _ => None }
                    } else if op & 0xf0 == 0x40 && size != 2 {
                        done(code, Ins::Cmov { cc: op & 15, size, dst: m.reg, src: m.rm }, m.next)
                    } else if op == 0xaf && size != 2 {
                        done(code, Ins::Imul { size, dst: m.reg, a: Opnd::Reg(m.reg), b: m.rm }, m.next)
                    } else if (op == 0xb6 || op == 0xb7) && size != 2 && byte_reg_ok(from, has_rex, m.rm) {
                        done(code, Ins::Extend { signed: false, from, size, dst: m.reg, src: m.rm }, m.next)
                    } else if (op == 0xbe || op == 0xbf) && size != 2 && byte_reg_ok(from, has_rex, m.rm) {
                        done(code, Ins::Extend { signed: true, from, size, dst: m.reg, src: m.rm }, m.next)
                    } else {
                        None
                    }
                }
            }
        }
    }

    /// Инструкция, которая начинается в месте pc.
    fn decode / s_decode(code: &Vec<u8>, pc: u64) -> Option<Decoded> {
        let wide16 = byte(code, pc) == 0x66;
        let at = if wide16 { pc.wrapping_add(1) } else { pc };
        let first = byte(code, at);
        let has_rex = first & 0xf0 == 0x40;
        let rex = if has_rex { first } else { 0 };
        let start = if has_rex { at.wrapping_add(1) } else { at };
        let size = if rex & 8 != 0 { 8u8 } else if wide16 { 2 } else { 4 };
        let op = byte(code, start);
        if start >= code.len() as u64 {
            None
        } else if op == 0x0f {
            decode_0f(code, start.wrapping_add(1), rex, has_rex, size)
        } else {
            match decode_plain(code, start, op, rex, size) {
                Some(d) => Some(d),
                None => decode_rm(code, start, op, rex, has_rex, size),
            }
        }
    }
}

// ---------- Флаги ----------

twin! {
    /// Чётно ли число единиц в младшем байте.
    fn parity / s_parity(v: u64) -> bool {
        let a = v ^ (v >> 4);
        let b = a ^ (a >> 2);
        (b ^ (b >> 1)) & 1 == 0
    }

    /// Флаги знака, нуля и чётности по ответу.
    fn result_flags / s_result_flags(size: u8, r: u64, cf: Option<bool>, of: Option<bool>) -> Flags {
        Flags { cf, pf: Some(parity(r)), zf: Some(trunc(size, r) == 0), sf: Some(negative(size, r)), of }
    }

    /// Флаги умножения: знак, ноль и чётность не определены.
    fn mul_flags / s_mul_flags(overflow: bool) -> Flags {
        Flags { cf: Some(overflow), pf: None, zf: None, sf: None, of: Some(overflow) }
    }

    fn no_flags / s_no_flags() -> Flags { Flags { cf: None, pf: None, zf: None, sf: None, of: None } }

    /// Флаги сдвига на n. Сдвиг на ноль флагов не меняет; переполнение определено только для сдвига на 1.
    fn shift_flags / s_shift_flags(op: ShiftOp, size: u8, a: u64, n: u64, old: Flags) -> Flags {
        if n == 0 {
            old
        } else {
            let r = match op { ShiftOp::Shl => shl(size, a, n), ShiftOp::Shr => shr(size, a, n), ShiftOp::Sar => sar(size, a, n) };
            let top = if size == 8 { 63u64 } else { 31 };
            let out = match op {
                ShiftOp::Shl => lsr(a, top.wrapping_sub(n.wrapping_sub(1))) & 1 == 1,
                ShiftOp::Shr => lsr(trunc(size, a), n.wrapping_sub(1)) & 1 == 1,
                ShiftOp::Sar => lsr(sext(size, a), n.wrapping_sub(1)) & 1 == 1,
            };
            let of = if n != 1 {
                None
            } else {
                match op { ShiftOp::Shl => Some(negative(size, r) != out), ShiftOp::Shr => Some(negative(size, a)), ShiftOp::Sar => Some(false) }
            };
            result_flags(size, r, Some(out), of)
        }
    }

    fn flag_not / s_flag_not(a: Option<bool>) -> Option<bool> { match a { Some(x) => Some(!x), None => None } }
    fn flag_or / s_flag_or(a: Option<bool>, b: Option<bool>) -> Option<bool> {
        match a { Some(x) => match b { Some(y) => Some(x || y), None => None }, None => None }
    }
    fn flag_xor / s_flag_xor(a: Option<bool>, b: Option<bool>) -> Option<bool> {
        match a { Some(x) => match b { Some(y) => Some(x != y), None => None }, None => None }
    }

    /// Выполнено ли условие. None — оно зависит от неопределённого флага.
    fn holds / s_holds(cc: u8, f: Flags) -> Option<bool> {
        let yes = match cc >> 1 {
            0 => f.of,
            1 => f.cf,
            2 => f.zf,
            3 => flag_or(f.cf, f.zf),
            4 => f.sf,
            5 => f.pf,
            6 => flag_xor(f.sf, f.of),
            _ => flag_or(f.zf, flag_xor(f.sf, f.of)),
        };
        if cc & 1 == 0 { yes } else { flag_not(yes) }
    }
}

verus! {

/// Байт кода внутри границ.
pub open spec fn s_byte_in(code: &Vec<u8>, at: u64) -> u8 { code@[at as int] }

#[verifier::when_used_as_spec(s_byte_in)]
pub fn byte_in(code: &Vec<u8>, at: u64) -> (b: u8)
    requires at < code.len(),
    ensures b == s_byte_in(code, at),
{
    code[at as usize]
}

// ---------- Состояние ----------

/// Слово кадра: ничего не известно, записаны только младшие 4 байта, записано всё.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Word { Empty, Low(u64), Full(u64) }

/// Состояние процессора. frame[i] — слово по адресу top - 8 * (i + 1), где top — rsp на входе в метод.
pub ghost struct Cpu {
    pub pc: u64,
    pub regs: Seq<u64>,
    pub flags: Flags,
    pub top: u64,
    pub frame: Seq<Word>,
}

/// Код метода: байты и места вызовов помощников, которые бросают исключение.
pub struct Code { pub bytes: Vec<u8>, pub helpers: Vec<(u64, Exn)> }

/// Чем кончился шаг: дальше, возврат из метода, исключение; Stuck — модель об этом ничего не говорит.
pub ghost enum Step { Next(Cpu), Return(Cpu), Throw(Exn), Stuck }

impl Cpu {
    pub open spec fn reg(self, r: u8) -> u64 { if r < 16 { self.regs[r as int] } else { 0 } }

    /// Запись 4 байтов обнуляет старшую половину регистра, запись 1 и 2 байтов сохраняет остальное.
    pub open spec fn set(self, size: u8, r: u8, v: u64) -> Cpu {
        let word = if size == 4 { trunc(4, v) } else { put_low(size, self.reg(r), v) };
        if r < 16 { Cpu { regs: self.regs.update(r as int, word), ..self } } else { self }
    }

    pub open spec fn address(self, a: Addr) -> u64 {
        let base = match a.base { Some(r) => self.reg(r), None => 0 };
        let index = match a.index { Some(r) => self.reg(r), None => 0 };
        base.wrapping_add(index.wrapping_mul(a.scale)).wrapping_add(a.disp)
    }

    /// Номер слова кадра, если size байтов по адресу at — его выровненная младшая часть и слово лежит между rsp и top.
    pub open spec fn slot(self, size: u8, at: u64) -> Option<int> {
        let i = (self.top - at) / 8 - 1;
        if (size == 4 || size == 8) && at % 8 == self.top % 8 && self.reg(RSP) <= at < self.top && i < self.frame.len() { Some(i) } else { None }
    }

    pub open spec fn load(self, size: u8, at: u64) -> Option<u64> {
        match self.slot(size, at) {
            Some(i) => match self.frame[i] {
                Word::Full(w) => Some(trunc(size, w)),
                Word::Low(w) => if size == 4 { Some(trunc(4, w)) } else { None },
                Word::Empty => None,
            },
            None => None,
        }
    }

    pub open spec fn store(self, size: u8, at: u64, v: u64) -> Option<Cpu> {
        match self.slot(size, at) {
            Some(i) => {
                let word = if size == 8 { Word::Full(v) } else {
                    match self.frame[i] { Word::Full(w) => Word::Full(put_low(4, w, v)), _ => Word::Low(trunc(4, v)) }
                };
                Some(Cpu { frame: self.frame.update(i, word), ..self })
            },
            None => None,
        }
    }

    pub open spec fn read(self, size: u8, o: Opnd) -> Option<u64> {
        match o {
            Opnd::Reg(r) => Some(trunc(size, self.reg(r))),
            Opnd::Mem(a) => self.load(size, self.address(a)),
            Opnd::Imm(v) => Some(trunc(size, v)),
        }
    }

    pub open spec fn write(self, size: u8, o: Opnd, v: u64) -> Option<Cpu> {
        match o {
            Opnd::Reg(r) => Some(self.set(size, r, v)),
            Opnd::Mem(a) => self.store(size, self.address(a), v),
            Opnd::Imm(_) => None,
        }
    }

    pub open spec fn with(self, flags: Flags) -> Cpu { Cpu { flags, ..self } }
    pub open spec fn at(self, pc: u64) -> Cpu { Cpu { pc, ..self } }

    /// Всё, что ниже rsp, забывается: туда в любой момент может писать обработчик сигнала.
    pub open spec fn settle(self) -> Cpu {
        Cpu { frame: Seq::new(self.frame.len(), |i: int| if self.top - 8 * (i + 1) < self.reg(RSP) { Word::Empty } else { self.frame[i] }), ..self }
    }
}

pub open spec fn next(s: Option<Cpu>) -> Step {
    match s { Some(s) => Step::Next(s.settle()), None => Step::Stuck }
}

pub open spec fn alu_result(op: AluOp, size: u8, a: u64, b: u64) -> u64 {
    match op {
        AluOp::Add => add_w(size, a, b),
        AluOp::Sub | AluOp::Cmp => sub_w(size, a, b),
        AluOp::And => trunc(size, a & b),
        AluOp::Or => trunc(size, a | b),
        AluOp::Xor => trunc(size, a ^ b),
    }
}

pub open spec fn alu_flags(op: AluOp, size: u8, a: u64, b: u64) -> Flags {
    let r = alu_result(op, size, a, b);
    match op {
        AluOp::Add => result_flags(size, r, Some(add_ovf_u(size, a, b)), Some(add_ovf_s(size, a, b))),
        AluOp::Sub | AluOp::Cmp => result_flags(size, r, Some(lt_u(size, a, b)), Some(sub_ovf_s(size, a, b))),
        _ => result_flags(size, r, Some(false), Some(false)),
    }
}

/// Помощник, вызов которого стоит в этом месте.
pub open spec fn helper_at(helpers: Seq<(u64, Exn)>, rel: u64) -> Option<Exn>
    decreases helpers.len(),
{
    if helpers.len() == 0 { None } else if helpers[0].0 == rel { Some(helpers[0].1) } else { helper_at(helpers.skip(1), rel) }
}

/// Что делает одна инструкция. s.pc уже указывает на следующую.
pub open spec fn execute(code: Code, s: Cpu, ins: Ins) -> Step {
    match ins {
        Ins::Nop => next(Some(s)),
        Ins::Ret => if s.reg(RSP) == s.top { Step::Return(s.set(8, RSP, s.top.wrapping_add(8))) } else { Step::Stuck },
        Ins::Call { rel } => match helper_at(code.helpers@, rel) {
            // Соглашение о вызовах требует выравнивания стека на 16.
            Some(e) => if s.reg(RSP) % 16 == 0 { Step::Throw(e) } else { Step::Stuck },
            None => Step::Stuck,
        },
        Ins::Jmp { to } => next(Some(s.at(to))),
        Ins::Jcc { cc, to } => match holds(cc, s.flags) {
            Some(yes) => next(Some(if yes { s.at(to) } else { s })),
            None => Step::Stuck,
        },
        Ins::Push { reg } => {
            let sp = s.reg(RSP).wrapping_sub(8);
            next(s.set(8, RSP, sp).store(8, sp, s.reg(reg)))
        },
        Ins::Pop { reg } => match s.load(8, s.reg(RSP)) {
            Some(v) => next(Some(s.set(8, RSP, s.reg(RSP).wrapping_add(8)).set(8, reg, v))),
            None => Step::Stuck,
        },
        Ins::Mov { size, dst, src } => match s.read(size, src) {
            Some(v) => next(s.write(size, dst, v)),
            None => Step::Stuck,
        },
        Ins::Extend { signed, from, size, dst, src } => match s.read(from, src) {
            Some(v) => next(Some(s.set(size, dst, if signed { sext(from, v) } else { v }))),
            None => Step::Stuck,
        },
        Ins::Lea { size, dst, addr } => next(Some(s.set(size, dst, s.address(addr)))),
        Ins::Alu { op, size, dst, src } => match (s.read(size, dst), s.read(size, src)) {
            (Some(a), Some(b)) => {
                let t = s.with(alu_flags(op, size, a, b));
                if op == AluOp::Cmp { next(Some(t)) } else { next(t.write(size, dst, alu_result(op, size, a, b))) }
            },
            _ => Step::Stuck,
        },
        Ins::Test { size, a, b } => match (s.read(size, a), s.read(size, b)) {
            (Some(a), Some(b)) => next(Some(s.with(alu_flags(AluOp::And, size, a, b)))),
            _ => Step::Stuck,
        },
        Ins::Imul { size, dst, a, b } => match (s.read(size, a), s.read(size, b)) {
            (Some(a), Some(b)) => next(Some(s.with(mul_flags(mul_ovf_s(size, a, b))).set(size, dst, mul_w(size, a, b)))),
            _ => Step::Stuck,
        },
        Ins::Not { size, dst } => match s.read(size, dst) {
            Some(a) => next(s.write(size, dst, !a)),
            None => Step::Stuck,
        },
        Ins::Neg { size, dst } => match s.read(size, dst) {
            Some(a) => next(s.with(alu_flags(AluOp::Sub, size, 0, a)).write(size, dst, sub_w(size, 0, a))),
            None => Step::Stuck,
        },
        // inc и dec не меняют флаг переноса.
        Ins::Inc { size, dst } => match s.read(size, dst) {
            Some(a) => next(s.with(Flags { cf: s.flags.cf, ..alu_flags(AluOp::Add, size, a, 1) }).write(size, dst, add_w(size, a, 1))),
            None => Step::Stuck,
        },
        Ins::Dec { size, dst } => match s.read(size, dst) {
            Some(a) => next(s.with(Flags { cf: s.flags.cf, ..alu_flags(AluOp::Sub, size, a, 1) }).write(size, dst, sub_w(size, a, 1))),
            None => Step::Stuck,
        },
        Ins::MulWide { signed, size, src } => match s.read(size, src) {
            Some(b) => {
                let a = s.reg(RAX);
                let high = if signed { mul_hi_s(size, a, b) } else { mul_hi_u(size, a, b) };
                let flags = mul_flags(if signed { mul_ovf_s(size, a, b) } else { mul_ovf_u(size, a, b) });
                next(Some(s.with(flags).set(size, RAX, mul_w(size, a, b)).set(size, RDX, high)))
            },
            None => Step::Stuck,
        },
        // Описано только деление, у которого rdx продолжает rax. Обе ошибки приходят одним прерыванием #DE.
        Ins::Div { signed, size, src } => match s.read(size, src) {
            Some(b) => {
                let a = s.reg(RAX);
                let fill = if signed { sar(size, a, 63) } else { 0 };
                if trunc(size, b) == 0 {
                    Step::Throw(Exn::DivideByZero)
                } else if trunc(size, s.reg(RDX)) != fill {
                    Step::Stuck
                } else if signed && div_ovf(size, a, b) {
                    Step::Throw(Exn::Overflow)
                } else if signed {
                    next(Some(s.with(no_flags()).set(size, RAX, div_s(size, a, b)).set(size, RDX, rem_s(size, a, b))))
                } else {
                    next(Some(s.with(no_flags()).set(size, RAX, div_u(size, a, b)).set(size, RDX, rem_u(size, a, b))))
                }
            },
            None => Step::Stuck,
        },
        Ins::Shift { op, size, dst, count } => match s.read(size, dst) {
            Some(a) => {
                let n = match count { Count::Imm(n) => n, Count::Cl => s.reg(RCX) } & count_mask(size);
                let r = match op { ShiftOp::Shl => shl(size, a, n), ShiftOp::Shr => shr(size, a, n), ShiftOp::Sar => sar(size, a, n) };
                next(s.with(shift_flags(op, size, a, n, s.flags)).write(size, dst, r))
            },
            None => Step::Stuck,
        },
        Ins::Set { cc, dst } => match holds(cc, s.flags) {
            Some(yes) => next(Some(s.set(1, dst, flag(yes)))),
            None => Step::Stuck,
        },
        Ins::Cmov { cc, size, dst, src } => match (holds(cc, s.flags), s.read(size, src)) {
            (Some(yes), Some(v)) => next(Some(s.set(size, dst, if yes { v } else { s.reg(dst) }))),
            _ => Step::Stuck,
        },
        Ins::SignRdx { size } => next(Some(s.set(size, RDX, sar(size, s.reg(RAX), 63)))),
        Ins::SignRax { size } => next(Some(s.set(size, RAX, if size == 8 { sext(4, s.reg(RAX)) } else { sext(2, s.reg(RAX)) }))),
        Ins::Xchg { size, a, b } => next(Some(s.set(size, a, s.reg(b)).set(size, b, s.reg(a)))),
    }
}

pub open spec fn step(code: Code, s: Cpu) -> Step {
    match decode(&code.bytes, s.pc) {
        Some(d) => execute(code, s.at(d.next), d.ins),
        None => Step::Stuck,
    }
}

} // verus!
