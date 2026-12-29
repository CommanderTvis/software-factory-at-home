// Дробные числа IEEE 754 как слова: float — младшие 4 байта слова, double — все 8. size — 4 или 8.
// Сравнения, смена размера и переводы из целых и в целые вычислимы. Арифметика — одна неизвестная функция computed:
// доказательству перевода важно лишь то, что IL и процессор берут одну и ту же. Что о ней принято на веру, сказано
// в конце файла и проверено на процессоре в tests/float_processor.rs.
// Округление — к ближайшему, при равенстве к чётному; денормализованные числа не обнуляются: так .NET запускает поток.
use crate::word::*;
use vstd::prelude::*;

verus! {

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum FloatOp { Add, Sub, Mul, Div, Rem }

/// Ответ операции, когда ни один операнд не NaN.
pub uninterp spec fn s_computed(op: FloatOp, size: u8, a: u64, b: u64) -> u64;

/// То же кодом: операция процессора (у Rem — fmod, как и в среде .NET).
#[verifier::when_used_as_spec(s_computed)]
#[verifier::external_body] pub fn computed(op: FloatOp, size: u8, a: u64, b: u64) -> (r: u64)
    ensures r == s_computed(op, size, a, b),
{
    if size == 4 {
        let (x, y) = (f32::from_bits(a as u32), f32::from_bits(b as u32));
        (match op { FloatOp::Add => x + y, FloatOp::Sub => x - y, FloatOp::Mul => x * y, FloatOp::Div => x / y, FloatOp::Rem => x % y }).to_bits() as u64
    } else {
        let (x, y) = (f64::from_bits(a), f64::from_bits(b));
        (match op { FloatOp::Add => x + y, FloatOp::Sub => x - y, FloatOp::Mul => x * y, FloatOp::Div => x / y, FloatOp::Rem => x % y }).to_bits()
    }
}

} // verus!

// ---------- Поля слова ----------

twin! {
    /// Сколько битов занимает дробная часть.
    fn fraction_bits / s_fraction_bits(size: u8) -> u64 { if size == 4 { 23 } else { 52 } }

    /// Показатель бесконечности и NaN; показатель единицы.
    fn top_field / s_top_field(size: u8) -> u64 { if size == 4 { 0xff } else { 0x7ff } }
    fn bias / s_bias(size: u8) -> u64 { if size == 4 { 127 } else { 1023 } }

    fn sign_bit / s_sign_bit(size: u8) -> u64 { if size == 4 { 0x8000_0000 } else { 0x8000_0000_0000_0000 } }
    fn fraction_mask / s_fraction_mask(size: u8) -> u64 { if size == 4 { 0x7f_ffff } else { 0xf_ffff_ffff_ffff } }
    fn hidden_bit / s_hidden_bit(size: u8) -> u64 { if size == 4 { 0x80_0000 } else { 0x10_0000_0000_0000 } }
    fn quiet_bit / s_quiet_bit(size: u8) -> u64 { if size == 4 { 0x40_0000 } else { 0x8_0000_0000_0000 } }
    fn infinity / s_infinity(size: u8) -> u64 { if size == 4 { 0x7f80_0000 } else { 0x7ff0_0000_0000_0000 } }

    fn field / s_field(size: u8, v: u64) -> u64 { lsr(v, fraction_bits(size)) & top_field(size) }
    fn fraction / s_fraction(size: u8, v: u64) -> u64 { v & fraction_mask(size) }
    fn minus / s_minus(size: u8, v: u64) -> bool { v & sign_bit(size) != 0 }

    /// Слово без знака числа: у чисел одного знака порядок тот же, что у этих слов.
    fn unsigned_bits / s_unsigned_bits(size: u8, v: u64) -> u64 { v & if size == 4 { 0x7fff_ffff } else { 0x7fff_ffff_ffff_ffff } }

    fn is_nan / s_is_nan(size: u8, v: u64) -> bool { unsigned_bits(size, v) > infinity(size) }

    /// Знак, приписанный слову без знака.
    fn signed / s_signed(size: u8, minus: bool, v: u64) -> u64 { if minus { v | sign_bit(size) } else { v } }
}

// ---------- Сравнение ----------

twin! {
    /// a < b. NaN ни с чем не сравним, нули обоих знаков равны.
    fn less / s_less(size: u8, a: u64, b: u64) -> bool {
        let x = unsigned_bits(size, a);
        let y = unsigned_bits(size, b);
        if is_nan(size, a) || is_nan(size, b) || (x == 0 && y == 0) {
            false
        } else if minus(size, a) {
            !minus(size, b) || y < x
        } else {
            !minus(size, b) && x < y
        }
    }

    fn same / s_same(size: u8, a: u64, b: u64) -> bool {
        let x = unsigned_bits(size, a);
        let y = unsigned_bits(size, b);
        !is_nan(size, a) && !is_nan(size, b) && x == y && (x == 0 || minus(size, a) == minus(size, b))
    }

    fn unordered / s_unordered(size: u8, a: u64, b: u64) -> bool { is_nan(size, a) || is_nan(size, b) }
}

// ---------- Округление и переводы ----------

twin! {
    /// Сколько нулей перед старшей единицей слова. Слово не ноль.
    fn lead / s_lead(v: u64) -> u64 {
        let a = if v < 0x1_0000_0000 { 32u64 } else { 0 };
        let v1 = lsl(v, a);
        let b = if v1 < 0x1_0000_0000_0000 { 16u64 } else { 0 };
        let v2 = lsl(v1, b);
        let c = if v2 < 0x100_0000_0000_0000 { 8u64 } else { 0 };
        let v3 = lsl(v2, c);
        let d = if v3 < 0x1000_0000_0000_0000 { 4u64 } else { 0 };
        let v4 = lsl(v3, d);
        let e = if v4 < 0x4000_0000_0000_0000 { 2u64 } else { 0 };
        let v5 = lsl(v4, e);
        let f = if v5 < 0x8000_0000_0000_0000 { 1u64 } else { 0 };
        a | b | c | d | e | f
    }

    /// m, делённое на 2^drop: к ближайшему целому, посередине к чётному.
    fn nearest / s_nearest(m: u64, drop: u64) -> u64 {
        if drop == 0 {
            m
        } else if drop > 64 {
            0
        } else {
            let q = lsr(m, drop);
            let rest = m & lsl(1, drop).wrapping_sub(1);
            let half = lsl(1, drop.wrapping_sub(1));
            if rest > half || (rest == half && q & 1 == 1) { q.wrapping_add(1) } else { q }
        }
    }

    /// Ближайшее дробное число размера size к точному значению. Значение задано целым m и местом: будь у m старший
    /// бит единицей, показатель ответа был бы place - 4096. (Сдвиг на 4096 держит числа неотрицательными.)
    fn rounded / s_rounded(size: u8, minus: bool, m: u64, place: u64) -> u64 {
        if m == 0 {
            signed(size, minus, 0)
        } else {
            let zeros = lead(m);
            let e = place.wrapping_sub(zeros);
            let drop = 63u64.wrapping_sub(fraction_bits(size));
            let x = lsl(m, zeros);
            if e >= top_field(size).wrapping_add(4096) {
                signed(size, minus, infinity(size))
            } else if e > 4096 {
                // Скрытая единица сама прибавляет к показателю 1; перенос при округлении — тоже, вплоть до бесконечности.
                signed(size, minus, lsl(e.wrapping_sub(4097), fraction_bits(size)).wrapping_add(nearest(x, drop)))
            } else {
                signed(size, minus, nearest(x, drop.wrapping_add(4097).wrapping_sub(e)))
            }
        }
    }

    /// Целое число с данной величиной.
    fn of_magnitude / s_of_magnitude(size: u8, minus: bool, m: u64) -> u64 { rounded(size, minus, m, bias(size).wrapping_add(4159)) }

    /// Целое размера from.
    fn of_signed / s_of_signed(size: u8, from: u8, v: u64) -> u64 {
        let w = sext(from, v);
        if negative(8, w) { of_magnitude(size, true, 0u64.wrapping_sub(w)) } else { of_magnitude(size, false, w) }
    }
    fn of_unsigned / s_of_unsigned(size: u8, from: u8, v: u64) -> u64 { of_magnitude(size, false, trunc(from, v)) }

    /// Дробная часть вместе со скрытой единицей.
    fn significand / s_significand(size: u8, v: u64) -> u64 {
        if field(size, v) == 0 { fraction(size, v) } else { fraction(size, v) | hidden_bit(size) }
    }

    /// Перевод между float и double: from — нынешний размер. NaN остаётся NaN с теми же старшими битами и становится тихим.
    fn resized / s_resized(from: u8, v: u64) -> u64 {
        let to = if from == 4 { 8u8 } else { 4 };
        if is_nan(from, v) {
            let kept = if from == 4 { lsl(fraction(4, v), 29) } else { lsr(fraction(8, v), 29) };
            signed(to, minus(from, v), infinity(to) | quiet_bit(to) | kept)
        } else if field(from, v) == top_field(from) {
            signed(to, minus(from, v), infinity(to))
        } else {
            let e = if field(from, v) == 0 { 1 } else { field(from, v) };
            // Старший бит слова стоит на 63 - fraction_bits выше скрытой единицы, показатели отличаются на разность bias.
            let place = if from == 4 { e.wrapping_add(5032) } else { e.wrapping_add(3211) };
            rounded(to, minus(from, v), significand(from, v), place)
        }
    }

    /// Величина числа не меньше 2^64, бесконечна или NaN.
    fn huge / s_huge(size: u8, v: u64) -> bool { field(size, v) >= bias(size).wrapping_add(64) }

    /// Целая часть величины числа, которое не huge.
    fn whole / s_whole(size: u8, v: u64) -> u64 {
        let e = field(size, v);
        if e < bias(size) {
            0
        } else {
            let up = e.wrapping_sub(bias(size));
            let f = fraction_bits(size);
            if up <= f { lsr(significand(size, v), f.wrapping_sub(up)) } else { lsl(significand(size, v), up.wrapping_sub(f)) }
        }
    }
}

// ---------- Арифметика ----------

twin! {
    /// Ответ addsd и других: NaN из операнда (первый важнее) становится тихим, иначе computed.
    fn arithmetic / s_arithmetic(op: FloatOp, size: u8, a: u64, b: u64) -> u64 {
        let x = trunc(size, a);
        let y = trunc(size, b);
        if is_nan(size, x) {
            x | quiet_bit(size)
        } else if is_nan(size, y) {
            y | quiet_bit(size)
        } else {
            trunc(size, computed(op, size, x, y))
        }
    }

    /// 2^63.
    fn two63 / s_two63(size: u8) -> u64 { if size == 4 { 0x5f00_0000 } else { 0x43e0_0000_0000_0000 } }
}

verus! {

// ---------- Принято на веру об арифметике; проверено на процессоре ----------

/// Сумма и произведение не зависят от порядка операндов.
pub axiom fn commutes(op: FloatOp, size: u8, a: u64, b: u64)
    requires op == FloatOp::Add || op == FloatOp::Mul, !is_nan(size, trunc(size, a)), !is_nan(size, trunc(size, b)),
    ensures computed(op, size, trunc(size, a), trunc(size, b)) == computed(op, size, trunc(size, b), trunc(size, a));

/// Нормальное число, сложенное с собой, отличается от себя показателем, большим на единицу.
pub axiom fn doubles(size: u8, a: u64)
    requires size == 4 || size == 8, a == unsigned_bits(size, a), 0 < field(size, a) < top_field(size) - 2,
    ensures computed(FloatOp::Add, size, a, a) == a + hidden_bit(size);

/// Из числа от 2^63 до 2^64 число 2^63 вычитается точно.
pub axiom fn subtracts_exactly(size: u8, a: u64)
    requires size == 4 || size == 8, a == unsigned_bits(size, a), field(size, a) == bias(size) + 63,
    ensures ({
        let c = computed(FloatOp::Sub, size, a, two63(size));
        c == unsigned_bits(size, c) && field(size, c) < bias(size) + 63 && whole(size, c) == whole(size, a) - 0x8000_0000_0000_0000
    });

/// Из числа от 2^64, в том числе бесконечного, после вычитания 2^63 остаётся не меньше 2^63.
pub axiom fn stays_large(size: u8, a: u64)
    requires size == 4 || size == 8, a == unsigned_bits(size, a), a <= infinity(size), field(size, a) >= bias(size) + 64,
    ensures two63(size) <= computed(FloatOp::Sub, size, a, two63(size)) <= infinity(size);

} // verus!
