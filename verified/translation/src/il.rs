// Определение IL (ECMA-335, раздел III): какие байты какую инструкцию значат и что она делает.
// Описаны только инструкции из списка Il с целыми int32 и int64. Всё остальное — None и Stuck.
// Там, где стандарт не говорит, каким будет ответ, его даёт Unspecified: годится любой.
use crate::word::*;
use crate::x64::{byte, le32, le64};
use vstd::prelude::*;

verus! {

/// Исключение, которым кончается метод.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Exn { DivideByZero, Overflow }

/// Тип аргумента, переменной или ответа. bool — это U1, char — U2. N — слово размера адреса: native int, указатель, ссылка
/// на объект, byref. Объекты в этой модели не двигаются, поэтому ссылка — просто число.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Ty { I1, U1, I2, U2, I4, I8, N }

/// Во что переводит conv.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Num { I1, U1, I2, U2, I4, U4, I8, U8 }

/// Значение на стеке вычислений: короткие типы на нём становятся int32, а слово размера адреса лежит как int64.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Val { I4(u32), I8(u64) }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum BinOp { Add, Sub, Mul, And, Or, Xor, DivS, DivU, RemS, RemU, AddOvS, AddOvU, SubOvS, SubOvU, MulOvS, MulOvU }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Shift { Left, RightS, RightU }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Rel { Eq, Ne, LtS, LtU, GtS, GtU, LeS, LeU, GeS, GeU }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
#[allow(inconsistent_fields)]
pub enum Il {
    Nop,
    LdArg(u64),
    StArg(u64),
    LdLoc(u64),
    StLoc(u64),
    Const(Val),
    Dup,
    Pop,
    Ret,
    Br { to: u64 },
    /// brtrue, если on, иначе brfalse.
    BrIf { on: bool, to: u64 },
    BrCmp { rel: Rel, to: u64 },
    Bin(BinOp),
    Shift(Shift),
    Neg,
    Not,
    Conv(Num),
    /// conv.ovf; unsigned — исходное число читается без знака.
    ConvOv { to: Num, unsigned: bool },
    Cmp(Rel),
}

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct IlDecoded { pub ins: Il, pub next: u64 }

/// Метод: типы и байты IL. zeroed — переменные обнулены при входе (.locals init). ret: None — void.
pub struct Method { pub args: Vec<Ty>, pub locals: Vec<Ty>, pub zeroed: bool, pub ret: Option<Ty>, pub code: Vec<u8> }

} // verus!

twin! {
    fn il / s_il(code: &Vec<u8>, ins: Il, next: u64) -> Option<IlDecoded> {
        if next <= code.len() as u64 { Some(IlDecoded { ins, next }) } else { None }
    }

    fn rel_op / s_rel_op(n: u8) -> Rel {
        match n {
            0 => Rel::Eq, 1 => Rel::GeS, 2 => Rel::GtS, 3 => Rel::LeS, 4 => Rel::LtS,
            5 => Rel::Ne, 6 => Rel::GeU, 7 => Rel::GtU, 8 => Rel::LeU, _ => Rel::LtU,
        }
    }

    fn num / s_num(n: u8) -> Num {
        match n { 0 => Num::I1, 1 => Num::I2, 2 => Num::I4, 3 => Num::I8, 4 => Num::U1, 5 => Num::U2, 6 => Num::U4, _ => Num::U8 }
    }

    /// Инструкция IL, которая начинается в месте pc.
    fn il_decode / s_il_decode(code: &Vec<u8>, pc: u64) -> Option<IlDecoded> {
        let op = byte(code, pc);
        let n1 = pc.wrapping_add(1);
        let n2 = pc.wrapping_add(2);
        let n5 = pc.wrapping_add(5);
        let short = byte(code, n1) as u64;
        if pc >= code.len() as u64 { None }
        else if op == 0x00 { il(code, Il::Nop, n1) }
        else if 0x02 <= op && op <= 0x05 { il(code, Il::LdArg(op.wrapping_sub(0x02) as u64), n1) }
        else if 0x06 <= op && op <= 0x09 { il(code, Il::LdLoc(op.wrapping_sub(0x06) as u64), n1) }
        else if 0x0a <= op && op <= 0x0d { il(code, Il::StLoc(op.wrapping_sub(0x0a) as u64), n1) }
        else if op == 0x0e { il(code, Il::LdArg(short), n2) }
        else if op == 0x10 { il(code, Il::StArg(short), n2) }
        else if op == 0x11 { il(code, Il::LdLoc(short), n2) }
        else if op == 0x13 { il(code, Il::StLoc(short), n2) }
        else if op == 0x14 { il(code, Il::Const(Val::I8(0)), n1) }
        else if op == 0x15 { il(code, Il::Const(Val::I4(0xffff_ffff)), n1) }
        else if 0x16 <= op && op <= 0x1e { il(code, Il::Const(Val::I4(op.wrapping_sub(0x16) as u32)), n1) }
        else if op == 0x1f { il(code, Il::Const(Val::I4(word32(sext(1, short)))), n2) }
        else if op == 0x20 { il(code, Il::Const(Val::I4(word32(le32(code, n1)))), n5) }
        else if op == 0x21 { il(code, Il::Const(Val::I8(le64(code, n1))), pc.wrapping_add(9)) }
        else if op == 0x25 { il(code, Il::Dup, n1) }
        else if op == 0x26 { il(code, Il::Pop, n1) }
        else if op == 0x2a { il(code, Il::Ret, n1) }
        else if op == 0x2b { il(code, Il::Br { to: n2.wrapping_add(sext(1, short)) }, n2) }
        else if op == 0x2c || op == 0x2d { il(code, Il::BrIf { on: op == 0x2d, to: n2.wrapping_add(sext(1, short)) }, n2) }
        else if 0x2e <= op && op <= 0x37 { il(code, Il::BrCmp { rel: rel_op(op.wrapping_sub(0x2e)), to: n2.wrapping_add(sext(1, short)) }, n2) }
        else if op == 0x38 { il(code, Il::Br { to: n5.wrapping_add(sext(4, le32(code, n1))) }, n5) }
        else if op == 0x39 || op == 0x3a { il(code, Il::BrIf { on: op == 0x3a, to: n5.wrapping_add(sext(4, le32(code, n1))) }, n5) }
        else if 0x3b <= op && op <= 0x44 { il(code, Il::BrCmp { rel: rel_op(op.wrapping_sub(0x3b)), to: n5.wrapping_add(sext(4, le32(code, n1))) }, n5) }
        else if op == 0x58 { il(code, Il::Bin(BinOp::Add), n1) }
        else if op == 0x59 { il(code, Il::Bin(BinOp::Sub), n1) }
        else if op == 0x5a { il(code, Il::Bin(BinOp::Mul), n1) }
        else if op == 0x5b { il(code, Il::Bin(BinOp::DivS), n1) }
        else if op == 0x5c { il(code, Il::Bin(BinOp::DivU), n1) }
        else if op == 0x5d { il(code, Il::Bin(BinOp::RemS), n1) }
        else if op == 0x5e { il(code, Il::Bin(BinOp::RemU), n1) }
        else if op == 0x5f { il(code, Il::Bin(BinOp::And), n1) }
        else if op == 0x60 { il(code, Il::Bin(BinOp::Or), n1) }
        else if op == 0x61 { il(code, Il::Bin(BinOp::Xor), n1) }
        else if op == 0x62 { il(code, Il::Shift(Shift::Left), n1) }
        else if op == 0x63 { il(code, Il::Shift(Shift::RightS), n1) }
        else if op == 0x64 { il(code, Il::Shift(Shift::RightU), n1) }
        else if op == 0x65 { il(code, Il::Neg, n1) }
        else if op == 0x66 { il(code, Il::Not, n1) }
        else if 0x67 <= op && op <= 0x6a { il(code, Il::Conv(num(op.wrapping_sub(0x67))), n1) }
        else if op == 0x6d { il(code, Il::Conv(Num::U4), n1) }
        else if op == 0x6e { il(code, Il::Conv(Num::U8), n1) }
        else if op == 0xd1 { il(code, Il::Conv(Num::U2), n1) }
        else if op == 0xd2 { il(code, Il::Conv(Num::U1), n1) }
        else if 0x82 <= op && op <= 0x89 { il(code, Il::ConvOv { to: num(op.wrapping_sub(0x82)), unsigned: true }, n1) }
        else if 0xb3 <= op && op <= 0xba {
            // Здесь, в отличие от conv.ovf.*.un, знаковые и беззнаковые типы чередуются.
            let k = op.wrapping_sub(0xb3);
            il(code, Il::ConvOv { to: num(k >> 1 | (k & 1) << 2), unsigned: false }, n1)
        }
        // conv.i, conv.u, conv.ovf.i, conv.ovf.u и их .un: native int в 64-битном процессе — то же, что int64.
        else if op == 0xd3 { il(code, Il::Conv(Num::I8), n1) }
        else if op == 0xe0 { il(code, Il::Conv(Num::U8), n1) }
        else if op == 0xd4 || op == 0xd5 { il(code, Il::ConvOv { to: if op == 0xd4 { Num::I8 } else { Num::U8 }, unsigned: false }, n1) }
        else if op == 0x8a || op == 0x8b { il(code, Il::ConvOv { to: if op == 0x8a { Num::I8 } else { Num::U8 }, unsigned: true }, n1) }
        else if op == 0xd6 { il(code, Il::Bin(BinOp::AddOvS), n1) }
        else if op == 0xd7 { il(code, Il::Bin(BinOp::AddOvU), n1) }
        else if op == 0xd8 { il(code, Il::Bin(BinOp::MulOvS), n1) }
        else if op == 0xd9 { il(code, Il::Bin(BinOp::MulOvU), n1) }
        else if op == 0xda { il(code, Il::Bin(BinOp::SubOvS), n1) }
        else if op == 0xdb { il(code, Il::Bin(BinOp::SubOvU), n1) }
        else if op == 0xfe {
            let long = (byte(code, n2) as u64) | (byte(code, pc.wrapping_add(3)) as u64) << 8;
            let n4 = pc.wrapping_add(4);
            match byte(code, n1) {
                1 => il(code, Il::Cmp(Rel::Eq), n2),
                2 => il(code, Il::Cmp(Rel::GtS), n2),
                3 => il(code, Il::Cmp(Rel::GtU), n2),
                4 => il(code, Il::Cmp(Rel::LtS), n2),
                5 => il(code, Il::Cmp(Rel::LtU), n2),
                9 => il(code, Il::LdArg(long), n4),
                0x0b => il(code, Il::StArg(long), n4),
                0x0c => il(code, Il::LdLoc(long), n4),
                0x0e => il(code, Il::StLoc(long), n4),
                _ => None,
            }
        }
        else { None }
    }

    /// Можно ли сложить native int с int32 (III.1.5): int32 расширяется знаком. Для беззнаковых операций и сравнений без знака
    /// стандарт расширения не называет, а среда для разных инструкций делает разное: такой IL не описан.
    fn mixes / s_mixes(op: BinOp) -> bool {
        match op { BinOp::DivU | BinOp::RemU | BinOp::AddOvU | BinOp::SubOvU | BinOp::MulOvU => false, _ => true }
    }

    fn mixes_rel / s_mixes_rel(rel: Rel) -> bool {
        match rel { Rel::Eq | Rel::LtS | Rel::GtS | Rel::LeS | Rel::GeS => true, _ => false }
    }
}

verus! {

pub open spec fn s_word32(v: u64) -> u32 { trunc(4, v) as u32 }

/// Младшие 4 байта слова.
#[verifier::when_used_as_spec(s_word32)]
pub fn word32(v: u64) -> (r: u32)
    ensures r == s_word32(v), r as u64 == trunc(4, v),
{
    assert(v & 0xffff_ffff <= 0xffff_ffff) by (bit_vector);
    trunc(4, v) as u32
}

// ---------- Значения ----------

/// Ответы, которых стандарт не называет: сдвиг на ширину числа и больше (III.3.58-60), начальные значения
/// переменных без .locals init, исключение при остатке от деления наименьшего числа на -1 (III.3.55).
pub ghost struct Unspecified {
    pub shift: spec_fn(Shift, u8, u64, u64) -> u64,
    pub local: spec_fn(int) -> u64,
    pub rem_throws: bool,
}

pub open spec fn size_of(v: Val) -> u8 { match v { Val::I4(_) => 4, Val::I8(_) => 8 } }
pub open spec fn word_of(v: Val) -> u64 { match v { Val::I4(x) => x as u64, Val::I8(x) => x } }

/// Слово как значение int32 или int64.
pub open spec fn val(size: u8, w: u64) -> Val { if size == 8 { Val::I8(w) } else { Val::I4(word32(w)) } }

/// Хранение в аргументе, переменной или ответе типа ty: короткий тип отрезает лишнее и расширяет обратно до int32.
pub open spec fn narrow(ty: Ty, v: Val) -> Option<Val> {
    match (ty, v) {
        (Ty::I8, Val::I8(_)) | (Ty::N, Val::I8(_)) | (Ty::I4, Val::I4(_)) => Some(v),
        (Ty::N, Val::I4(x)) => Some(Val::I8(sext(4, x as u64))),
        (Ty::I1, Val::I4(x)) => Some(val(4, sext(1, x as u64))),
        (Ty::U1, Val::I4(x)) => Some(val(4, trunc(1, x as u64))),
        (Ty::I2, Val::I4(x)) => Some(val(4, sext(2, x as u64))),
        (Ty::U2, Val::I4(x)) => Some(val(4, trunc(2, x as u64))),
        _ => None,
    }
}

pub open spec fn rel_holds(rel: Rel, size: u8, a: u64, b: u64) -> bool {
    match rel {
        Rel::Eq => eq_w(size, a, b),
        Rel::Ne => !eq_w(size, a, b),
        Rel::LtS => lt_s(size, a, b),
        Rel::LtU => lt_u(size, a, b),
        Rel::GtS => lt_s(size, b, a),
        Rel::GtU => lt_u(size, b, a),
        Rel::LeS => !lt_s(size, b, a),
        Rel::LeU => !lt_u(size, b, a),
        Rel::GeS => !lt_s(size, a, b),
        Rel::GeU => !lt_u(size, a, b),
    }
}

pub open spec fn checked(overflow: bool, r: u64) -> Result<u64, Exn> { if overflow { Err(Exn::Overflow) } else { Ok(r) } }

pub open spec fn binary(u: Unspecified, op: BinOp, size: u8, a: u64, b: u64) -> Result<u64, Exn> {
    let zero = trunc(size, b) == 0;
    match op {
        BinOp::Add => Ok(add_w(size, a, b)),
        BinOp::Sub => Ok(sub_w(size, a, b)),
        BinOp::Mul => Ok(mul_w(size, a, b)),
        BinOp::And => Ok(trunc(size, a & b)),
        BinOp::Or => Ok(trunc(size, a | b)),
        BinOp::Xor => Ok(trunc(size, a ^ b)),
        BinOp::DivS => if zero { Err(Exn::DivideByZero) } else { checked(div_ovf(size, a, b), div_s(size, a, b)) },
        BinOp::RemS => if zero { Err(Exn::DivideByZero) } else { checked(div_ovf(size, a, b) && u.rem_throws, rem_s(size, a, b)) },
        BinOp::DivU => if zero { Err(Exn::DivideByZero) } else { Ok(div_u(size, a, b)) },
        BinOp::RemU => if zero { Err(Exn::DivideByZero) } else { Ok(rem_u(size, a, b)) },
        BinOp::AddOvS => checked(add_ovf_s(size, a, b), add_w(size, a, b)),
        BinOp::AddOvU => checked(add_ovf_u(size, a, b), add_w(size, a, b)),
        BinOp::SubOvS => checked(sub_ovf_s(size, a, b), sub_w(size, a, b)),
        BinOp::SubOvU => checked(lt_u(size, a, b), sub_w(size, a, b)),
        BinOp::MulOvS => checked(mul_ovf_s(size, a, b), mul_w(size, a, b)),
        BinOp::MulOvU => checked(mul_ovf_u(size, a, b), mul_w(size, a, b)),
    }
}

/// Счётчик сдвига — int32. От ширины числа и дальше ответ не определён.
pub open spec fn shifted(u: Unspecified, op: Shift, size: u8, a: u64, n: u32) -> u64 {
    if n >= 8 * size { trunc(size, (u.shift)(op, size, a, n as u64)) } else {
        match op { Shift::Left => shl(size, a, n as u64), Shift::RightS => sar(size, a, n as u64), Shift::RightU => shr(size, a, n as u64) }
    }
}

/// conv: взять младшие биты и расширить. from — размер исходного числа.
pub open spec fn converted(to: Num, from: u8, w: u64) -> Val {
    match to {
        Num::I1 => val(4, sext(1, w)),
        Num::U1 => val(4, trunc(1, w)),
        Num::I2 => val(4, sext(2, w)),
        Num::U2 => val(4, trunc(2, w)),
        Num::I4 | Num::U4 => val(4, w),
        Num::I8 => Val::I8(sext(from, w)),
        Num::U8 => Val::I8(trunc(from, w)),
    }
}

/// Помещается ли число в тип.
pub open spec fn in_range(to: Num, x: int) -> bool {
    match to {
        Num::I1 => fits_s(1, x), Num::U1 => fits_u(1, x), Num::I2 => fits_s(2, x), Num::U2 => fits_u(2, x),
        Num::I4 => fits_s(4, x), Num::U4 => fits_u(4, x), Num::I8 => fits_s(8, x), Num::U8 => fits_u(8, x),
    }
}

// ---------- Состояние ----------

pub ghost struct IlState { pub pc: u64, pub args: Seq<Val>, pub locals: Seq<Val>, pub stack: Seq<Val> }

/// Чем кончается метод.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum Outcome { Return(Option<Val>), Throw(Exn) }

/// Stuck — неверный IL или то, чего нет в описании.
pub ghost enum IlStep { Next(IlState), Done(Outcome), Stuck }

impl IlState {
    pub open spec fn at(self, pc: u64) -> IlState { IlState { pc, ..self } }
    /// k-е значение с вершины стека.
    pub open spec fn top(self, k: int) -> Option<Val> { if 0 <= k < self.stack.len() { Some(self.stack[self.stack.len() - 1 - k]) } else { None } }
    pub open spec fn drop(self, k: int) -> IlState { IlState { stack: self.stack.take(self.stack.len() - k), ..self } }
    pub open spec fn push(self, v: Val) -> IlState { IlState { stack: self.stack.push(v), ..self } }
}

/// Два верхних значения одного типа: размер, первое, второе. С mix int32 рядом со словом размера адреса расширяется знаком.
pub open spec fn pair(s: IlState, mix: bool) -> Option<(u8, u64, u64)> {
    match (s.top(1), s.top(0)) {
        (Some(a), Some(b)) => if size_of(a) == size_of(b) { Some((size_of(a), word_of(a), word_of(b))) }
            else if mix { Some((8, sext(size_of(a), word_of(a)), sext(size_of(b), word_of(b)))) } else { None },
        _ => None,
    }
}

/// Что делает одна инструкция. s.pc уже указывает на следующую.
pub open spec fn il_execute(m: Method, u: Unspecified, s: IlState, ins: Il) -> IlStep {
    match ins {
        Il::Nop => IlStep::Next(s),
        Il::LdArg(n) => if n < s.args.len() { IlStep::Next(s.push(s.args[n as int])) } else { IlStep::Stuck },
        Il::LdLoc(n) => if n < s.locals.len() { IlStep::Next(s.push(s.locals[n as int])) } else { IlStep::Stuck },
        Il::StArg(n) => match s.top(0) {
            Some(v) => if n < s.args.len() && n < m.args.len() {
                match narrow(m.args@[n as int], v) {
                    Some(v) => IlStep::Next(IlState { args: s.args.update(n as int, v), ..s.drop(1) }),
                    None => IlStep::Stuck,
                }
            } else { IlStep::Stuck },
            None => IlStep::Stuck,
        },
        Il::StLoc(n) => match s.top(0) {
            Some(v) => if n < s.locals.len() && n < m.locals.len() {
                match narrow(m.locals@[n as int], v) {
                    Some(v) => IlStep::Next(IlState { locals: s.locals.update(n as int, v), ..s.drop(1) }),
                    None => IlStep::Stuck,
                }
            } else { IlStep::Stuck },
            None => IlStep::Stuck,
        },
        Il::Const(v) => IlStep::Next(s.push(v)),
        Il::Dup => match s.top(0) { Some(v) => IlStep::Next(s.push(v)), None => IlStep::Stuck },
        Il::Pop => match s.top(0) { Some(_) => IlStep::Next(s.drop(1)), None => IlStep::Stuck },
        Il::Ret => match (m.ret, s.top(0)) {
            (None, None) => IlStep::Done(Outcome::Return(None)),
            (Some(ty), Some(v)) => match narrow(ty, v) {
                Some(v) => if s.stack.len() == 1 { IlStep::Done(Outcome::Return(Some(v))) } else { IlStep::Stuck },
                None => IlStep::Stuck,
            },
            _ => IlStep::Stuck,
        },
        Il::Br { to } => IlStep::Next(s.at(to)),
        Il::BrIf { on, to } => match s.top(0) {
            Some(v) => IlStep::Next(if (word_of(v) != 0) == on { s.drop(1).at(to) } else { s.drop(1) }),
            None => IlStep::Stuck,
        },
        Il::BrCmp { rel, to } => match pair(s, mixes_rel(rel)) {
            Some((size, a, b)) => IlStep::Next(if rel_holds(rel, size, a, b) { s.drop(2).at(to) } else { s.drop(2) }),
            None => IlStep::Stuck,
        },
        Il::Cmp(rel) => match pair(s, mixes_rel(rel)) {
            Some((size, a, b)) => IlStep::Next(s.drop(2).push(Val::I4(if rel_holds(rel, size, a, b) { 1 } else { 0 }))),
            None => IlStep::Stuck,
        },
        Il::Bin(op) => match pair(s, mixes(op)) {
            Some((size, a, b)) => match binary(u, op, size, a, b) {
                Ok(r) => IlStep::Next(s.drop(2).push(val(size, r))),
                Err(e) => IlStep::Done(Outcome::Throw(e)),
            },
            None => IlStep::Stuck,
        },
        Il::Shift(op) => match (s.top(1), s.top(0)) {
            (Some(a), Some(Val::I4(n))) => IlStep::Next(s.drop(2).push(val(size_of(a), shifted(u, op, size_of(a), word_of(a), n)))),
            _ => IlStep::Stuck,
        },
        Il::Neg => match s.top(0) {
            Some(a) => IlStep::Next(s.drop(1).push(val(size_of(a), sub_w(size_of(a), 0, word_of(a))))),
            None => IlStep::Stuck,
        },
        Il::Not => match s.top(0) {
            Some(a) => IlStep::Next(s.drop(1).push(val(size_of(a), !word_of(a)))),
            None => IlStep::Stuck,
        },
        Il::Conv(to) => match s.top(0) {
            Some(a) => IlStep::Next(s.drop(1).push(converted(to, size_of(a), word_of(a)))),
            None => IlStep::Stuck,
        },
        Il::ConvOv { to, unsigned } => match s.top(0) {
            Some(a) => {
                let x = if unsigned { uval(size_of(a), word_of(a)) } else { sval(size_of(a), word_of(a)) };
                if in_range(to, x) {
                    // Число помещается: его слово — то же число в новом размере.
                    IlStep::Next(s.drop(1).push(if to == Num::I8 || to == Num::U8 { Val::I8(wrap(8, x)) } else { val(4, wrap(4, x)) }))
                } else {
                    IlStep::Done(Outcome::Throw(Exn::Overflow))
                }
            },
            None => IlStep::Stuck,
        },
    }
}

pub open spec fn il_step(m: Method, u: Unspecified, s: IlState) -> IlStep {
    match il_decode(&m.code, s.pc) {
        Some(d) => il_execute(m, u, s.at(d.next), d.ins),
        None => IlStep::Stuck,
    }
}

} // verus!
