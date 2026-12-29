// Почему образцы кода, которыми прямой компилятор переводит дробные инструкции IL, верны: ответы инструкций процессора,
// сложенные так, как их складывает Emitter.Ops.cs, — это ответ определения IL. Читать для доверия не нужно.
use crate::float::*;
use crate::il::{Num, Rel};
use crate::il_float::*;
use crate::word::*;
use crate::x64::*;
use crate::x64_float::*;
use vstd::prelude::*;

verus! {

// ---------- Биты ----------

proof fn lemma_trunc4(w: u64)
    ensures
        is_nan(4, trunc(4, w)) == is_nan(4, w), unsigned_bits(4, trunc(4, w)) == unsigned_bits(4, w), minus(4, trunc(4, w)) == minus(4, w),
        field(4, trunc(4, w)) == field(4, w), fraction(4, trunc(4, w)) == fraction(4, w), trunc(4, trunc(4, w)) == trunc(4, w), trunc(4, w) as u32 as u64 == trunc(4, w),
{
    assert((w & 0xffff_ffff) & 0x7fff_ffff == w & 0x7fff_ffff) by (bit_vector);
    assert((w & 0xffff_ffff) & 0x8000_0000 == w & 0x8000_0000) by (bit_vector);
    assert(((w & 0xffff_ffff) >> 23) & 0xff == (w >> 23) & 0xff) by (bit_vector);
    assert((w & 0xffff_ffff) & 0x7f_ffff == w & 0x7f_ffff) by (bit_vector);
    assert((w & 0xffff_ffff) & 0xffff_ffff == w & 0xffff_ffff) by (bit_vector);
    assert(w & 0xffff_ffff <= 0xffff_ffff) by (bit_vector);
}

/// Знак, поле и дробная часть составляют слово; порядок чисел без знака — порядок полей.
proof fn lemma_fields(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures
        unsigned_bits(size, v) == lsl(field(size, v), fraction_bits(size)) + fraction(size, v),
        fraction(size, v) < hidden_bit(size), field(size, v) <= top_field(size),
        is_nan(size, v) ==> field(size, v) == top_field(size),
        is_nan(size, v) || unsigned_bits(size, v) <= infinity(size),
        unsigned_bits(size, unsigned_bits(size, v)) == unsigned_bits(size, v),
        field(size, unsigned_bits(size, v)) == field(size, v), fraction(size, unsigned_bits(size, v)) == fraction(size, v),
        !minus(size, unsigned_bits(size, v)), !minus(size, v) ==> trunc(size, v) == unsigned_bits(size, v),
{
    if size == 4 {
        assert(v & 0x7fff_ffff == add(((v >> 23) & 0xff) << 23, v & 0x7f_ffff) && v & 0x7f_ffff < 0x80_0000 && (v >> 23) & 0xff <= 0xff
            && ((v >> 23) & 0xff) << 23 <= 0x7f80_0000 && (v & 0x7fff_ffff > 0x7f80_0000 ==> (v >> 23) & 0xff == 0xff)) by (bit_vector);
        let u = v & 0x7fff_ffff;
        assert(u & 0x7fff_ffff == u && (u >> 23) & 0xff == (v >> 23) & 0xff && u & 0x7f_ffff == v & 0x7f_ffff && u & 0x8000_0000 == 0
            && (v & 0x8000_0000 == 0 ==> v & 0xffff_ffff == u)) by (bit_vector) requires u == v & 0x7fff_ffff;
    } else {
        assert(v & 0x7fff_ffff_ffff_ffff == add(((v >> 52) & 0x7ff) << 52, v & 0xf_ffff_ffff_ffff) && v & 0xf_ffff_ffff_ffff < 0x10_0000_0000_0000 && (v >> 52) & 0x7ff <= 0x7ff
            && ((v >> 52) & 0x7ff) << 52 <= 0x7ff0_0000_0000_0000 && (v & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000 ==> (v >> 52) & 0x7ff == 0x7ff)) by (bit_vector);
        let u = v & 0x7fff_ffff_ffff_ffff;
        assert(u & 0x7fff_ffff_ffff_ffff == u && (u >> 52) & 0x7ff == (v >> 52) & 0x7ff && u & 0xf_ffff_ffff_ffff == v & 0xf_ffff_ffff_ffff && u & 0x8000_0000_0000_0000 == 0
            && (v & 0x8000_0000_0000_0000 == 0 ==> v == u)) by (bit_vector) requires u == v & 0x7fff_ffff_ffff_ffff;
    }
}

// ---------- Значения и слова ----------

/// Слово, которое изображает значение, ведёт себя как его биты: тот же NaN либо то же число.
proof fn lemma_agrees(v: FloatVal, w: u64)
    requires float_agrees(v, w),
    ensures
        is_nan(float_size(v), w) == is_nan(float_size(v), float_bits(v)),
        !is_nan(float_size(v), w) ==> trunc(float_size(v), w) == float_bits(v),
        trunc(float_size(v), float_bits(v)) == float_bits(v),
{
    lemma_trunc4(w);
    if let FloatVal::F4(x) = v { assert(x as u64 & 0xffff_ffff == x as u64) by (bit_vector); }
    assert(0x7fc0_0000u64 & 0x7fff_ffff > 0x7f80_0000 && 0x7fc0_0000u64 & 0xffff_ffff == 0x7fc0_0000) by (bit_vector);
    assert(0x7ff8_0000_0000_0000u64 & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000) by (bit_vector);
}

proof fn lemma_quiet(size: u8, v: u64)
    requires size == 4 || size == 8, is_nan(size, v),
    ensures is_nan(size, v | quiet_bit(size)),
{
    if size == 4 {
        assert(v & 0x7fff_ffff > 0x7f80_0000 ==> (v | 0x40_0000) & 0x7fff_ffff > 0x7f80_0000) by (bit_vector);
    } else {
        assert(v & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000
            ==> (v | 0x8_0000_0000_0000) & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000) by (bit_vector);
    }
}

/// Ответ с операндом NaN — NaN.
proof fn lemma_nan(op: FloatOp, size: u8, x: u64, y: u64)
    requires size == 4 || size == 8, is_nan(size, x) || is_nan(size, y),
    ensures is_nan(size, arithmetic(op, size, x, y)),
{
    lemma_trunc4(x);
    lemma_trunc4(y);
    if is_nan(size, x) { lemma_quiet(size, trunc(size, x)); } else { lemma_quiet(size, trunc(size, y)); }
}

/// Вычисленное значение изображает само вычисленное слово.
proof fn lemma_made(size: u8, w: u64)
    requires size == 4 || size == 8,
    ensures float_agrees(float_made(size, w), w), float_size(float_made(size, w)) == size,
{
    lemma_trunc4(w);
}

/// addsd и другие на словах операндов дают слово ответа IL.
pub proof fn arithmetic_agrees(op: FloatOp, a: FloatVal, b: FloatVal, x: u64, y: u64)
    requires float_size(a) == float_size(b), float_agrees(a, x), float_agrees(b, y),
    ensures float_agrees(float_binary(op, a, b), arithmetic(op, float_size(a), x, y)),
{
    let size = float_size(a);
    lemma_agrees(a, x);
    lemma_agrees(b, y);
    lemma_trunc4(x);
    lemma_trunc4(y);
    lemma_trunc4(float_bits(a));
    lemma_trunc4(float_bits(b));
    let r = arithmetic(op, size, x, y);
    let t = arithmetic(op, size, float_bits(a), float_bits(b));
    lemma_made(size, r);
    if is_nan(size, x) {
        lemma_quiet(size, trunc(size, x));
        lemma_quiet(size, float_bits(a));
    } else if is_nan(size, y) {
        lemma_quiet(size, trunc(size, y));
        lemma_quiet(size, float_bits(b));
    }
}

/// То же, когда компилятор переставил слагаемые или множители.
pub proof fn commuted_agrees(op: FloatOp, a: FloatVal, b: FloatVal, x: u64, y: u64)
    requires op == FloatOp::Add || op == FloatOp::Mul, float_size(a) == float_size(b), float_agrees(a, x), float_agrees(b, y),
    ensures float_agrees(float_binary(op, a, b), arithmetic(op, float_size(a), y, x)),
{
    let size = float_size(a);
    arithmetic_agrees(op, a, b, x, y);
    lemma_trunc4(x);
    lemma_trunc4(y);
    if is_nan(size, x) || is_nan(size, y) {
        lemma_agrees(a, x);
        lemma_agrees(b, y);
        lemma_nan(op, size, y, x);
        lemma_nan(op, size, float_bits(a), float_bits(b));
    } else {
        commutes(op, size, x, y);
    }
}

/// cvtss2sd и cvtsd2ss.
pub proof fn resized_agrees(v: FloatVal, w: u64)
    requires float_agrees(v, w),
    ensures ({ let to = if float_size(v) == 4 { 8u8 } else { 4 }; float_agrees(float_to(to, v), resized(float_size(v), w)) }),
{
    let from = float_size(v);
    let to = if from == 4 { 8u8 } else { 4 };
    lemma_agrees(v, w);
    lemma_trunc4(w);
    lemma_made(to, resized(from, w));
    if is_nan(from, w) {
        lemma_resized_nan(from, w);
        lemma_resized_nan(from, float_bits(v));
    }
}

proof fn lemma_resized_nan(from: u8, v: u64)
    requires from == 4 || from == 8, is_nan(from, v),
    ensures is_nan(if from == 4 { 8 } else { 4 }, resized(from, v)),
{
    if from == 4 {
        let k = (v & 0x7f_ffff) << 29;
        let r = 0x7ff0_0000_0000_0000u64 | 0x8_0000_0000_0000 | k;
        assert(r & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000 && (r | 0x8000_0000_0000_0000) & 0x7fff_ffff_ffff_ffff > 0x7ff0_0000_0000_0000) by (bit_vector)
            requires r == 0x7ff0_0000_0000_0000u64 | 0x8_0000_0000_0000 | k;
    } else {
        let k = (v & 0xf_ffff_ffff_ffff) >> 29;
        let r = 0x7f80_0000u64 | 0x40_0000 | k;
        assert(r & 0x7fff_ffff > 0x7f80_0000 && (r | 0x8000_0000) & 0x7fff_ffff > 0x7f80_0000) by (bit_vector)
            requires r == 0x7f80_0000u64 | 0x40_0000 | k;
    }
}

/// neg — это xorps с маской из знаковых битов; у float маска повторена в каждой половине слова.
pub proof fn neg_agrees(v: FloatVal, w: u64)
    requires float_agrees(v, w),
    ensures float_agrees(float_neg(v), logic(LogicOp::Xor, w, if float_size(v) == 4 { 0x8000_0000_8000_0000 } else { 0x8000_0000_0000_0000 })),
{
    assert((w ^ 0x8000_0000_8000_0000) & 0xffff_ffff == (w & 0xffff_ffff) ^ 0x8000_0000) by (bit_vector);
    assert((w ^ 0x8000_0000_8000_0000) & 0x7fff_ffff == w & 0x7fff_ffff) by (bit_vector);
    assert((w ^ 0x8000_0000_0000_0000) & 0x7fff_ffff_ffff_ffff == w & 0x7fff_ffff_ffff_ffff) by (bit_vector);
    if let FloatVal::F4(x) = v { assert((x as u64) ^ 0x8000_0000 == (x ^ 0x8000_0000u32) as u64) by (bit_vector); }
}

// ---------- Сравнения ----------

/// Условие перехода, setcc или cmov после ucomisd a, b. У равенства их два: E и NP, у неравенства — NE или P.
pub open spec fn answered(rel: Rel, f: Flags) -> Option<bool> {
    match rel {
        Rel::GtS => holds(7, f),
        Rel::GeS => holds(3, f),
        Rel::LtU => holds(2, f),
        Rel::LeU => holds(6, f),
        Rel::Eq => match (holds(4, f), holds(11, f)) { (Some(e), Some(np)) => Some(e && np), _ => None },
        Rel::Ne => match (holds(5, f), holds(10, f)) { (Some(ne), Some(p)) => Some(ne || p), _ => None },
        _ => None,
    }
}

/// То же условие для переставленных операндов: «меньше» процессор узнаёт только так.
pub open spec fn turned(rel: Rel) -> Rel {
    match rel { Rel::LtS => Rel::GtS, Rel::LeS => Rel::GeS, Rel::GtU => Rel::LtU, Rel::GeU => Rel::LeU, Rel::GtS => Rel::LtS, Rel::GeS => Rel::LeS, Rel::LtU => Rel::GtU, Rel::LeU => Rel::GeU, _ => rel }
}

pub open spec fn direct_condition(rel: Rel) -> bool { rel == Rel::GtS || rel == Rel::GeS || rel == Rel::LtU || rel == Rel::LeU || rel == Rel::Eq || rel == Rel::Ne }

/// Сравнение и переходы: каждое условие IL — это одно (у равенства два) условие процессора на прямых или переставленных операндах.
pub proof fn compare_agrees(rel: Rel, a: FloatVal, b: FloatVal, x: u64, y: u64)
    requires float_size(a) == float_size(b), float_agrees(a, x), float_agrees(b, y),
    ensures
        direct_condition(rel) ==> answered(rel, compare_flags(float_size(a), x, y)) == Some(float_rel(rel, a, b)),
        !direct_condition(rel) || rel == Rel::Eq || rel == Rel::Ne ==> answered(turned(rel), compare_flags(float_size(a), y, x)) == Some(float_rel(rel, a, b)),
{
    let size = float_size(a);
    lemma_agrees(a, x);
    lemma_agrees(b, y);
    lemma_trunc4(x);
    lemma_trunc4(y);
    // У NaN знак и биты слова могут быть другими, но ответа они не меняют.
    assert(is_nan(size, x) == is_nan(size, float_bits(a)) && is_nan(size, y) == is_nan(size, float_bits(b)));
    assert(7u8 >> 1 == 3 && 7u8 & 1 == 1 && 3u8 >> 1 == 1 && 3u8 & 1 == 1 && 2u8 >> 1 == 1 && 2u8 & 1 == 0 && 6u8 >> 1 == 3 && 6u8 & 1 == 0
        && 4u8 >> 1 == 2 && 4u8 & 1 == 0 && 11u8 >> 1 == 5 && 11u8 & 1 == 1 && 5u8 >> 1 == 2 && 5u8 & 1 == 1 && 10u8 >> 1 == 5 && 10u8 & 1 == 0) by (bit_vector);
}

// ---------- Дробное в целое ----------

/// Нуль меньше числа: условие A после ucomisd x, 0.
proof fn lemma_above_zero(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures less(size, 0, v) == (!is_nan(size, v) && !minus(size, v) && unsigned_bits(size, v) != 0),
{
    assert(0u64 & 0x7fff_ffff == 0 && 0u64 & 0x8000_0000 == 0 && 0u64 & 0x7fff_ffff_ffff_ffff == 0 && 0u64 & 0x8000_0000_0000_0000 == 0) by (bit_vector);
}

/// Число от 2^63 и выше — это показатель от 63: целая часть занимает старший бит.
proof fn lemma_whole(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures
        field(size, v) < bias(size) + 63 ==> whole(size, v) < 0x8000_0000_0000_0000,
        field(size, v) == bias(size) + 63 ==> whole(size, v) >= 0x8000_0000_0000_0000,
        unsigned_bits(size, v) == 0 ==> field(size, v) == 0 && whole(size, v) == 0,
        is_nan(size, v) ==> huge(size, v),
{
    lemma_fields(size, v);
    let e = field(size, v);
    let f = fraction_bits(size);
    let b = bias(size);
    if size == 4 {
        let s = v & 0x7f_ffff;
        assert(s < 0x80_0000 && (s | 0x80_0000) < 0x100_0000 && (s | 0x80_0000) >= 0x80_0000) by (bit_vector) requires s == v & 0x7f_ffff;
        assert(v & 0x7fff_ffff == 0 ==> (v >> 23) & 0xff == 0) by (bit_vector);
    } else {
        let s = v & 0xf_ffff_ffff_ffff;
        assert(s < 0x10_0000_0000_0000 && (s | 0x10_0000_0000_0000) < 0x20_0000_0000_0000 && (s | 0x10_0000_0000_0000) >= 0x10_0000_0000_0000) by (bit_vector) requires s == v & 0xf_ffff_ffff_ffff;
        assert(v & 0x7fff_ffff_ffff_ffff == 0 ==> (v >> 52) & 0x7ff == 0) by (bit_vector);
    }
    let m = significand(size, v);
    if b <= e < b + 64 {
        let up = (e - b) as u64;
        if up <= f {
            let k = (f - up) as u64;
            assert(m >> k <= m) by (bit_vector);
        } else if size == 4 {
            let k = (up - f) as u64;
            assert(k < 40 && m < 0x100_0000 ==> m << k < 0x8000_0000_0000_0000) by (bit_vector);
            assert(m < 0x100_0000 && m >= 0x80_0000 ==> m << 40 >= 0x8000_0000_0000_0000) by (bit_vector);
        } else {
            let k = (up - f) as u64;
            assert(k < 11 && m < 0x20_0000_0000_0000 ==> m << k < 0x8000_0000_0000_0000) by (bit_vector);
            assert(m < 0x20_0000_0000_0000 && m >= 0x10_0000_0000_0000 ==> m << 11 >= 0x8000_0000_0000_0000) by (bit_vector);
        }
    }
}

/// Слова, которые бывают ответом cvttsd2si в 8 байтов.
proof fn lemma_minus_word(m: u64)
    ensures
        m <= 0x8000_0000_0000_0000 && m != 0 ==> negative(8, 0u64.wrapping_sub(m)) && lsr(0u64.wrapping_sub(m), 32) != 0 && 0u64.wrapping_sub(m) != 0,
        m < 0x8000_0000_0000_0000 ==> !negative(8, m), !negative(8, 0), negative(8, 0x8000_0000_0000_0000),
        (lsr(m, 32) == 0) == (m <= 0xffff_ffff), 0u64.wrapping_sub(0) == 0, lsr(0x8000_0000_0000_0000, 32) != 0, lsr(0, 32) == 0,
        m <= 0x8000_0000 && m != 0 ==> trunc(4, 0u64.wrapping_sub(m)) == 0x1_0000_0000 - m, trunc(4, 0) == 0,
        m <= 0xffff_ffff ==> trunc(4, m) == m,
{
    let n = 0u64.wrapping_sub(m);
    let t = sub(0xffff_ffff_ffff_ffff, m);
    assert(m != 0 ==> t < 0xffff_ffff_ffff_ffff && n == add(t, 1));
    assert(m <= 0x8000_0000_0000_0000 && m != 0 && t == sub(0xffff_ffff_ffff_ffff, m) && n == add(t, 1) ==> n & 0x8000_0000_0000_0000 != 0 && n >> 32 != 0 && n != 0) by (bit_vector);
    assert(m < 0x8000_0000_0000_0000 ==> m & 0x8000_0000_0000_0000 == 0) by (bit_vector);
    assert(0u64 & 0x8000_0000_0000_0000 == 0 && 0x8000_0000_0000_0000u64 & 0x8000_0000_0000_0000 != 0 && 0x8000_0000_0000_0000u64 >> 32 != 0 && 0u64 >> 32 == 0 && 0u64 & 0xffff_ffff == 0) by (bit_vector);
    assert((m >> 32 == 0) == (m <= 0xffff_ffff)) by (bit_vector);
    assert(m <= 0x8000_0000 && m != 0 && t == sub(0xffff_ffff_ffff_ffff, m) && n == add(t, 1) ==> n & 0xffff_ffff == sub(0x1_0000_0000, m)) by (bit_vector);
    assert(m <= 0xffff_ffff ==> m & 0xffff_ffff == m) by (bit_vector);
}

/// conv.i4 и conv.i8 (Op.F2I, Op.F2L): cvttsd2si, а если ответ — наименьшее число, решает сравнение с нулём.
pub open spec fn emitted_signed(size: u8, to: u8, v: u64) -> u64 {
    let d = truncated(size, to, v);
    if d != sign_bit(to) { d } else if is_nan(size, v) { 0 } else if less(size, 0, v) { (sign_bit(to) - 1) as u64 } else { d }
}

pub proof fn signed_agrees(size: u8, to: u8, v: u64)
    requires size == 4 || size == 8, to == 4 || to == 8,
    ensures emitted_signed(size, to, v) == trunc(to, saturated(if to == 4 { Num::I4 } else { Num::I8 }, size, v)),
{
    lemma_above_zero(size, v);
    lemma_whole(size, v);
    lemma_minus_word(if huge(size, v) || whole(size, v) > sign_bit(to) { sign_bit(to) } else { whole(size, v) });
    lemma_minus_word(0x7fff_ffff);
}

/// conv.u4 (Op.F2UI): cvttsd2si в 8 байтов; если старшая половина не ноль, решает сравнение с нулём.
pub open spec fn emitted_u4(size: u8, v: u64) -> u64 {
    let d = truncated(size, 8, v);
    if lsr(d, 32) == 0 { d } else if less(size, 0, v) { 0xffff_ffff } else { 0 }
}

pub proof fn u4_agrees(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures emitted_u4(size, v) == trunc(4, saturated(Num::U4, size, v)),
{
    lemma_above_zero(size, v);
    lemma_whole(size, v);
    lemma_minus_word(whole(size, v));
    lemma_minus_word(0xffff_ffff);
}

/// conv.u8 (Op.F2UL): отрицательный ответ cvttsd2si у положительного числа значит, что оно не меньше 2^63; тогда 2^63
/// вычитается до перевода и возвращается после него.
pub open spec fn emitted_u8(size: u8, v: u64) -> u64 {
    let d = truncated(size, 8, v);
    if !negative(8, d) { d } else if !less(size, 0, v) { 0 } else {
        let e = truncated(size, 8, arithmetic(FloatOp::Sub, size, v, two63(size)));
        if negative(8, e) { 0xffff_ffff_ffff_ffff } else { e ^ 0x8000_0000_0000_0000 }
    }
}

pub proof fn u8_agrees(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures emitted_u8(size, v) == saturated(Num::U8, size, v),
{
    lemma_above_zero(size, v);
    lemma_whole(size, v);
    lemma_minus_word(whole(size, v));
    lemma_fields(size, v);
    if less(size, 0, v) && negative(8, truncated(size, 8, v)) {
        let a = unsigned_bits(size, v);
        assert(trunc(size, v) == a);
        assert(field(size, a) == field(size, v) && field(size, v) >= bias(size) + 63);
        assert(0x5f00_0000u64 & 0xffff_ffff == 0x5f00_0000 && 0x5f00_0000u64 & 0x7fff_ffff == 0x5f00_0000
            && 0x43e0_0000_0000_0000u64 & 0x7fff_ffff_ffff_ffff == 0x43e0_0000_0000_0000) by (bit_vector);
        let c = computed(FloatOp::Sub, size, a, two63(size));
        if field(size, v) == bias(size) + 63 {
            subtracts_exactly(size, a);
            assert(whole(size, a) == whole(size, v));
        } else {
            stays_large(size, a);
        }
        lemma_small(size, c);
        lemma_fields(size, c);
        lemma_whole(size, c);
        lemma_minus_word(whole(size, c));
        let w = whole(size, c);
        assert(w < 0x8000_0000_0000_0000 ==> w ^ 0x8000_0000_0000_0000 == add(w, 0x8000_0000_0000_0000)) by (bit_vector);
    }
}

/// Слово не больше бесконечности — неотрицательное число, и порядок слов согласован с показателями.
proof fn lemma_small(size: u8, c: u64)
    requires size == 4 || size == 8,
    ensures
        c == unsigned_bits(size, c) ==> trunc(size, c) == c && !minus(size, c),
        c <= infinity(size) ==> c == unsigned_bits(size, c) && !is_nan(size, c),
        two63(size) <= c <= infinity(size) ==> field(size, c) >= bias(size) + 63,
{
    lemma_fields(size, c);
    assert(c <= 0x7f80_0000 ==> c & 0x7fff_ffff == c) by (bit_vector);
    assert(c <= 0x7ff0_0000_0000_0000 ==> c & 0x7fff_ffff_ffff_ffff == c) by (bit_vector);
    assert(0x5f00_0000 <= c <= 0x7f80_0000 ==> (c >> 23) & 0xff >= 190) by (bit_vector);
    assert(0x43e0_0000_0000_0000 <= c <= 0x7ff0_0000_0000_0000 ==> (c >> 52) & 0x7ff >= 1086) by (bit_vector);
}

/// conv.i1, conv.u1, conv.i2, conv.u2: сначала int32, потом границы короткого типа.
pub proof fn short_agrees(to: Num, size: u8, v: u64)
    requires size == 4 || size == 8, to == Num::I1 || to == Num::U1 || to == Num::I2 || to == Num::U2,
    ensures ({
        let x = sval(4, saturated(Num::I4, size, v));
        let (lo, hi) = (-(num_min(to) as int), num_max(to) as int);
        sval(4, saturated(to, size, v)) == (if x < lo { lo } else if x > hi { hi } else { x })
    }),
{
    lemma_whole(size, v);
    let m = |n: Num| { let l = if minus(size, v) { num_min(n) } else { num_max(n) }; if huge(size, v) || whole(size, v) > l { l } else { whole(size, v) } };
    lemma_minus_word(m(to));
    lemma_minus_word(m(Num::I4));
}

// ---------- Целое в дробное ----------

/// conv.r.un из uint: число без знака переводит cvtsi2sd в 8 байтов.
pub proof fn u4_to_float_agrees(size: u8, v: u64)
    ensures of_signed(size, 8, trunc(4, v)) == of_unsigned(size, 4, v),
{
    assert(v & 0xffff_ffff < 0x8000_0000_0000_0000 && (v & 0xffff_ffff) & 0x8000_0000_0000_0000 == 0) by (bit_vector);
}

/// conv.r.un из ulong со старшим битом (Op.UL2F): половина с прилипшим младшим битом, переведённая и удвоенная.
pub proof fn u8_to_float_agrees(size: u8, v: u64)
    requires size == 4 || size == 8, negative(8, v),
    ensures ({ let h = of_signed(size, 8, v >> 1 | v & 1); arithmetic(FloatOp::Add, size, h, h) == of_unsigned(size, 8, v) }),
{
    let h = v >> 1 | v & 1;
    assert(v & 0x8000_0000_0000_0000 != 0 ==> v >= 0x8000_0000_0000_0000 && h >= 0x4000_0000_0000_0000 && h < 0x8000_0000_0000_0000 && h & 0x8000_0000_0000_0000 == 0 && h << 1 >= 0x8000_0000_0000_0000
        && v << 0 == v && h << 0 == h) by (bit_vector) requires h == v >> 1 | v & 1;
    assert(0u64 | 0 | 0 | 0 | 0 | 0 == 0 && 0u64 | 0 | 0 | 0 | 0 | 1 == 1) by (bit_vector);
    assert(lead(v) == 0 && lead(h) == 1);
    let x = h << 1;
    // Отрезаемые биты сравниваются с половиной одинаково: прилипший бит стоит ниже неё.
    let (p, q) = if size == 4 { (nearest(x, 40), nearest(v, 40)) } else { (nearest(x, 11), nearest(v, 11)) };
    assert(p == q) by {
        assert(x >> 40 == v >> 40 && x >> 11 == v >> 11) by (bit_vector) requires x == (v >> 1 | v & 1) << 1;
        let r4 = v & sub(1u64 << 40, 1);
        let s4 = x & sub(1u64 << 40, 1);
        assert((r4 > 1u64 << 39) == (s4 > 1u64 << 39) && (r4 == 1u64 << 39) == (s4 == 1u64 << 39)) by (bit_vector)
            requires x == (v >> 1 | v & 1) << 1, r4 == v & sub(1u64 << 40, 1), s4 == x & sub(1u64 << 40, 1);
        let r8 = v & sub(1u64 << 11, 1);
        let s8 = x & sub(1u64 << 11, 1);
        assert((r8 > 1u64 << 10) == (s8 > 1u64 << 10) && (r8 == 1u64 << 10) == (s8 == 1u64 << 10)) by (bit_vector)
            requires x == (v >> 1 | v & 1) << 1, r8 == v & sub(1u64 << 11, 1), s8 == x & sub(1u64 << 11, 1);
        assert(1u64 << 40 >= 1 && 1u64 << 11 >= 1) by (bit_vector);
    }
    let a = of_signed(size, 8, h);
    if size == 4 {
        assert(v >= 0x8000_0000_0000_0000 ==> 0x80_0000 <= v >> 40 <= 0xff_ffff) by (bit_vector);
        assert(188u64 << 23 == 0x5e00_0000 && 189u64 << 23 == 0x5e80_0000) by (bit_vector);
        assert(a == 0x5e00_0000 + p);
        assert(0x5e80_0000 <= a <= 0x5f00_0000 ==> a & 0x7fff_ffff == a && a & 0xffff_ffff == a && 0 < (a >> 23) & 0xff < 253) by (bit_vector);
        assert(a <= 0x5f00_0000 ==> add(a, 0x80_0000) & 0xffff_ffff == add(a, 0x80_0000)) by (bit_vector);
    } else {
        assert(v >= 0x8000_0000_0000_0000 ==> 0x10_0000_0000_0000 <= v >> 11 <= 0x1f_ffff_ffff_ffff) by (bit_vector);
        assert(1084u64 << 52 == 0x43c0_0000_0000_0000 && 1085u64 << 52 == 0x43d0_0000_0000_0000) by (bit_vector);
        assert(a == 0x43c0_0000_0000_0000 + p);
        assert(0x43d0_0000_0000_0000 <= a <= 0x43e0_0000_0000_0000 ==> a & 0x7fff_ffff_ffff_ffff == a && 0 < (a >> 52) & 0x7ff < 2045) by (bit_vector);
    }
    doubles(size, a);
}

} // verus!
