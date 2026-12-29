// Определение IL для дробных чисел: инструкции, которых нет в il.rs, и что общие инструкции (add, ceq, conv.i4...) делают
// с float и double. Где ECMA-335 оставляет выбор, взято то, что делает .NET 9 и новее: операция над двумя float даёт float,
// перевод в целое насыщается, NaN переводится в 0. Сверено со средой в tests/float_runtime.cs.
use crate::float::*;
use crate::il::{BinOp, Exn, Num, Rel, Val, word32};
use crate::word::*;
use crate::x64::{byte, le32, le64};
use vstd::prelude::*;

verus! {

/// Дробное значение на стеке вычислений. Загрузка, хранение, передача и neg сохраняют биты, и у NaN тоже.
/// NaN, который дало вычисление, имеет какие угодно биты: стандарт их не называет, а ответ процессора зависит от того,
/// какой операнд компилятор поставил первым. Такое значение — N4 или N8.
#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum FloatVal { F4(u32), F8(u64), N4, N8 }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
#[allow(inconsistent_fields)]
pub enum FloatIl {
    Const(FloatVal),
    /// conv.r4 и conv.r8: целое читается со знаком.
    ConvR { size: u8 },
    /// conv.r.un: целое читается без знака. Вместе с conv.r4 сразу за ней — один перевод с одним округлением.
    ConvRUn { size: u8 },
    CkFinite,
}

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub struct FloatIlDecoded { pub ins: FloatIl, pub next: u64 }

} // verus!

twin! {
    fn float_il / s_float_il(code: &Vec<u8>, ins: FloatIl, next: u64) -> Option<FloatIlDecoded> {
        if next <= code.len() as u64 { Some(FloatIlDecoded { ins, next }) } else { None }
    }

    /// Инструкции, которые есть только у дробных чисел. Остальные читает il_decode.
    fn float_il_decode / s_float_il_decode(code: &Vec<u8>, pc: u64) -> Option<FloatIlDecoded> {
        let n1 = pc.wrapping_add(1);
        if pc >= code.len() as u64 {
            None
        } else {
            match byte(code, pc) {
                // Среда держит константу float как double, и сигнальный NaN становится тихим: биты такой константы не определены.
                0x22 => float_il(code, FloatIl::Const(float_made(4, le32(code, n1))), pc.wrapping_add(5)),
                0x23 => float_il(code, FloatIl::Const(FloatVal::F8(le64(code, n1))), pc.wrapping_add(9)),
                0x6b => float_il(code, FloatIl::ConvR { size: 4 }, n1),
                0x6c => float_il(code, FloatIl::ConvR { size: 8 }, n1),
                0x76 => if byte(code, n1) == 0x6b { float_il(code, FloatIl::ConvRUn { size: 4 }, pc.wrapping_add(2)) } else { float_il(code, FloatIl::ConvRUn { size: 8 }, n1) },
                0xc3 => float_il(code, FloatIl::CkFinite, n1),
                _ => None,
            }
        }
    }

    // ---------- Значения ----------

    fn float_size / s_float_size(v: FloatVal) -> u8 { match v { FloatVal::F4(_) => 4, FloatVal::N4 => 4, _ => 8 } }

    /// Биты значения; у N4 и N8 — какой-нибудь NaN.
    fn float_bits / s_float_bits(v: FloatVal) -> u64 {
        match v { FloatVal::F4(x) => x as u64, FloatVal::F8(x) => x, FloatVal::N4 => 0x7fc0_0000, FloatVal::N8 => 0x7ff8_0000_0000_0000 }
    }

    /// Точные биты.
    fn float_exact / s_float_exact(size: u8, w: u64) -> FloatVal { if size == 4 { FloatVal::F4(word32(w)) } else { FloatVal::F8(w) } }

    /// Вычисленное значение: у NaN биты не определены.
    fn float_made / s_float_made(size: u8, w: u64) -> FloatVal {
        if !is_nan(size, w) { float_exact(size, w) } else if size == 4 { FloatVal::N4 } else { FloatVal::N8 }
    }

    /// Перевод к размеру size: conv.r4, conv.r8, запись в переменную, аргумент или ответ другого размера.
    fn float_to / s_float_to(size: u8, v: FloatVal) -> FloatVal {
        if float_size(v) == size { v } else { float_made(size, resized(float_size(v), float_bits(v))) }
    }

    /// Размер операции над двумя значениями: double, если хоть одно из них double.
    fn float_wider / s_float_wider(a: FloatVal, b: FloatVal) -> u8 { if float_size(a) == 4 && float_size(b) == 4 { 4 } else { 8 } }

    /// Слово машины — значение v: те же биты, а у вычисленного NaN — любой NaN.
    fn float_agrees / s_float_agrees(v: FloatVal, w: u64) -> bool {
        match v {
            FloatVal::F4(x) => trunc(4, w) == x as u64,
            FloatVal::F8(x) => w == x,
            FloatVal::N4 => is_nan(4, w),
            FloatVal::N8 => is_nan(8, w),
        }
    }

    // ---------- Общие инструкции на дробных значениях ----------

    fn float_op / s_float_op(op: BinOp) -> Option<FloatOp> {
        match op {
            BinOp::Add => Some(FloatOp::Add), BinOp::Sub => Some(FloatOp::Sub), BinOp::Mul => Some(FloatOp::Mul),
            BinOp::DivS => Some(FloatOp::Div), BinOp::RemS => Some(FloatOp::Rem), _ => None,
        }
    }

    fn float_binary / s_float_binary(op: FloatOp, a: FloatVal, b: FloatVal) -> FloatVal {
        let size = float_wider(a, b);
        float_made(size, arithmetic(op, size, float_bits(float_to(size, a)), float_bits(float_to(size, b))))
    }

    fn float_neg / s_float_neg(a: FloatVal) -> FloatVal {
        match a {
            FloatVal::F4(x) => FloatVal::F4(x ^ 0x8000_0000),
            FloatVal::F8(x) => FloatVal::F8(x ^ 0x8000_0000_0000_0000),
            _ => a,
        }
    }

    /// Сравнение слов одного размера. У знаковых условий NaN даёт «нет», у беззнаковых (.un) — «да»; ceq и beq — «нет», bne.un — «да».
    fn float_holds / s_float_holds(rel: Rel, size: u8, a: u64, b: u64) -> bool {
        match rel {
            Rel::Eq => same(size, a, b),
            Rel::Ne => !same(size, a, b),
            Rel::LtS => less(size, a, b),
            Rel::GtS => less(size, b, a),
            Rel::LeS => less(size, a, b) || same(size, a, b),
            Rel::GeS => less(size, b, a) || same(size, a, b),
            Rel::LtU => less(size, a, b) || unordered(size, a, b),
            Rel::GtU => less(size, b, a) || unordered(size, a, b),
            Rel::LeU => !less(size, b, a),
            Rel::GeU => !less(size, a, b),
        }
    }

    fn float_rel / s_float_rel(rel: Rel, a: FloatVal, b: FloatVal) -> bool {
        let size = float_wider(a, b);
        float_holds(rel, size, float_bits(float_to(size, a)), float_bits(float_to(size, b)))
    }

    // ---------- Целые и дробные ----------

    /// Наибольшая величина положительного и отрицательного числа типа.
    fn num_max / s_num_max(to: Num) -> u64 {
        match to {
            Num::I1 => 0x7f, Num::U1 => 0xff, Num::I2 => 0x7fff, Num::U2 => 0xffff,
            Num::I4 => 0x7fff_ffff, Num::U4 => 0xffff_ffff, Num::I8 => 0x7fff_ffff_ffff_ffff, Num::U8 => 0xffff_ffff_ffff_ffff,
        }
    }
    fn num_min / s_num_min(to: Num) -> u64 {
        match to { Num::I1 => 0x80, Num::I2 => 0x8000, Num::I4 => 0x8000_0000, Num::I8 => 0x8000_0000_0000_0000, _ => 0 }
    }

    fn num_val / s_num_val(to: Num, w: u64) -> Val {
        match to { Num::I8 => Val::I8(w), Num::U8 => Val::I8(w), _ => Val::I4(word32(w)) }
    }

    /// Дробное в целое с отбрасыванием дробной части; за границами типа — ближайшая граница, у NaN — 0.
    fn saturated / s_saturated(to: Num, size: u8, v: u64) -> u64 {
        let limit = if minus(size, v) { num_min(to) } else { num_max(to) };
        let m = if huge(size, v) || whole(size, v) > limit { limit } else { whole(size, v) };
        if is_nan(size, v) { 0 } else if minus(size, v) { 0u64.wrapping_sub(m) } else { m }
    }

    fn float_to_int / s_float_to_int(to: Num, v: FloatVal) -> Val { num_val(to, saturated(to, float_size(v), float_bits(v))) }

    /// conv.ovf из дробного, с .un и без: исключение, если целая часть не помещается в тип.
    fn float_to_int_checked / s_float_to_int_checked(to: Num, v: FloatVal) -> Result<Val, Exn> {
        let size = float_size(v);
        let w = float_bits(v);
        let limit = if minus(size, w) { num_min(to) } else { num_max(to) };
        if huge(size, w) || whole(size, w) > limit { Err(Exn::Overflow) } else { Ok(float_to_int(to, v)) }
    }

    /// conv.r4, conv.r8, conv.r.un из целого.
    fn int_to_float / s_int_to_float(size: u8, unsigned: bool, v: Val) -> FloatVal {
        match v {
            Val::I4(x) => float_exact(size, if unsigned { of_unsigned(size, 4, x as u64) } else { of_signed(size, 4, x as u64) }),
            Val::I8(x) => float_exact(size, if unsigned { of_unsigned(size, 8, x) } else { of_signed(size, 8, x) }),
        }
    }

    /// ckfinite: .NET бросает OverflowException.
    fn float_checked / s_float_checked(v: FloatVal) -> Result<FloatVal, Exn> {
        if field(float_size(v), float_bits(v)) == top_field(float_size(v)) { Err(Exn::Overflow) } else { Ok(v) }
    }
}
