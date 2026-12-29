// Арифметика машинных слов: общие определения для IL, x64 и термов проверки.
// Слово — u64. Значение короче 8 байтов хранится расширенным нулями. size — размер в байтах: 1, 2, 4 или 8.
use vstd::prelude::*;

/// Функция, у которой текст определения и текст кода совпадают: `имя / имя_в_утверждениях`.
/// Verus доказывает, что код возвращает ровно то, что сказано в определении.
macro_rules! twin {
    ($($(#[$m:meta])* fn $n:ident / $s:ident ($($a:ident : $t:ty),*) -> $r:ty $b:block)*) => { $( verus! {
        $(#[$m])*
        pub open spec fn $s($($a: $t),*) -> $r $b
        #[verifier::when_used_as_spec($s)]
        pub fn $n($($a: $t),*) -> (result: $r)
            ensures result == $s($($a),*)
        $b
    } )* };
}


twin! {
    /// Младшие size байтов слова.
    fn trunc / s_trunc(size: u8, v: u64) -> u64 {
        match size { 1 => v & 0xff, 2 => v & 0xffff, 4 => v & 0xffff_ffff, _ => v }
    }

    /// Младшие size байтов, расширенные знаком до 64 битов.
    fn sext / s_sext(size: u8, v: u64) -> u64 {
        match size {
            1 => if v & 0x80 != 0 { v | 0xffff_ffff_ffff_ff00 } else { v & 0xff },
            2 => if v & 0x8000 != 0 { v | 0xffff_ffff_ffff_0000 } else { v & 0xffff },
            4 => if v & 0x8000_0000 != 0 { v | 0xffff_ffff_0000_0000 } else { v & 0xffff_ffff },
            _ => v,
        }
    }

    /// Старший бит числа размера size.
    fn negative / s_negative(size: u8, v: u64) -> bool {
        match size { 1 => v & 0x80 != 0, 2 => v & 0x8000 != 0, 4 => v & 0x8000_0000 != 0, _ => v & 0x8000_0000_0000_0000 != 0 }
    }

    /// Запись size байтов в младшую часть слова, остальные биты прежние.
    fn put_low / s_put_low(size: u8, old: u64, v: u64) -> u64 {
        match size {
            1 => (old & 0xffff_ffff_ffff_ff00) | (v & 0xff),
            2 => (old & 0xffff_ffff_ffff_0000) | (v & 0xffff),
            4 => (old & 0xffff_ffff_0000_0000) | (v & 0xffff_ffff),
            _ => v,
        }
    }

    /// Сдвиги слова; за шириной слова остаётся ноль.
    fn lsl / s_lsl(v: u64, n: u64) -> u64 { if n < 64 { v << n } else { 0 } }
    fn lsr / s_lsr(v: u64, n: u64) -> u64 { if n < 64 { v >> n } else { 0 } }

    /// Номер бита сдвига: процессор берёт счётчик по модулю 32 или 64.
    fn count_mask / s_count_mask(size: u8) -> u64 { if size == 8 { 63 } else { 31 } }

    /// Сдвиги; счётчик берётся по маске.
    fn shl / s_shl(size: u8, v: u64, n: u64) -> u64 {
        trunc(size, lsl(v, n & count_mask(size)))
    }
    fn shr / s_shr(size: u8, v: u64, n: u64) -> u64 {
        lsr(trunc(size, v), n & count_mask(size))
    }
    fn sar / s_sar(size: u8, v: u64, n: u64) -> u64 {
        let wide = sext(size, v);
        let k = n & count_mask(size);
        let sign = if negative(8, wide) { !lsr(0xffff_ffff_ffff_ffff, k) } else { 0u64 };
        trunc(size, lsr(wide, k) | sign)
    }

    fn add_w / s_add_w(size: u8, a: u64, b: u64) -> u64 { trunc(size, a.wrapping_add(b)) }
    fn sub_w / s_sub_w(size: u8, a: u64, b: u64) -> u64 { trunc(size, a.wrapping_sub(b)) }
    fn mul_w / s_mul_w(size: u8, a: u64, b: u64) -> u64 { trunc(size, a.wrapping_mul(b)) }

    fn flag / s_flag(b: bool) -> u64 { if b { 1 } else { 0 } }
}

verus! {

/// Сколько разных чисел помещается в size байтов.
pub open spec fn modulus(size: u8) -> int {
    match size { 1 => 0x100, 2 => 0x1_0000, 4 => 0x1_0000_0000, _ => 0x1_0000_0000_0000_0000 }
}

/// Значение слова как числа без знака и со знаком.
pub open spec fn uval(size: u8, v: u64) -> int {
    trunc(size, v) as int
}

pub open spec fn sval(size: u8, v: u64) -> int {
    if uval(size, v) < modulus(size) / 2 { uval(size, v) } else { uval(size, v) - modulus(size) }
}

pub open spec fn fits_u(size: u8, x: int) -> bool {
    0 <= x < modulus(size)
}

pub open spec fn fits_s(size: u8, x: int) -> bool {
    -(modulus(size) / 2) <= x < modulus(size) / 2
}

/// Целое число как слово: по модулю 2^(8*size).
pub open spec fn wrap(size: u8, x: int) -> u64 {
    (x % modulus(size)) as u64
}

// Сравнения.
pub open spec fn lt_u(size: u8, a: u64, b: u64) -> bool { uval(size, a) < uval(size, b) }
pub open spec fn lt_s(size: u8, a: u64, b: u64) -> bool { sval(size, a) < sval(size, b) }
pub open spec fn eq_w(size: u8, a: u64, b: u64) -> bool { trunc(size, a) == trunc(size, b) }

// Точный ответ не помещается в size байтов.
pub open spec fn add_ovf_s(size: u8, a: u64, b: u64) -> bool { !fits_s(size, sval(size, a) + sval(size, b)) }
pub open spec fn add_ovf_u(size: u8, a: u64, b: u64) -> bool { !fits_u(size, uval(size, a) + uval(size, b)) }
pub open spec fn sub_ovf_s(size: u8, a: u64, b: u64) -> bool { !fits_s(size, sval(size, a) - sval(size, b)) }
pub open spec fn mul_ovf_s(size: u8, a: u64, b: u64) -> bool { !fits_s(size, sval(size, a) * sval(size, b)) }
pub open spec fn mul_ovf_u(size: u8, a: u64, b: u64) -> bool { !fits_u(size, uval(size, a) * uval(size, b)) }

/// Старшая половина точного произведения.
pub open spec fn mul_hi_s(size: u8, a: u64, b: u64) -> u64 { wrap(size, (sval(size, a) * sval(size, b)) / modulus(size)) }
pub open spec fn mul_hi_u(size: u8, a: u64, b: u64) -> u64 { wrap(size, (uval(size, a) * uval(size, b)) / modulus(size)) }

pub open spec fn magnitude(x: int) -> int { if x < 0 { -x } else { x } }

/// Деление с округлением к нулю.
pub open spec fn quotient(x: int, y: int) -> int {
    let q = magnitude(x) / magnitude(y);
    if (x < 0) != (y < 0) { -q } else { q }
}

/// Остаток имеет знак делимого.
pub open spec fn remainder(x: int, y: int) -> int {
    let r = magnitude(x) % magnitude(y);
    if x < 0 { -r } else { r }
}

// Деление слов. Делитель не ноль.
pub open spec fn div_s(size: u8, a: u64, b: u64) -> u64 { wrap(size, quotient(sval(size, a), sval(size, b))) }
pub open spec fn rem_s(size: u8, a: u64, b: u64) -> u64 { wrap(size, remainder(sval(size, a), sval(size, b))) }
pub open spec fn div_u(size: u8, a: u64, b: u64) -> u64 { wrap(size, uval(size, a) / uval(size, b)) }
pub open spec fn rem_u(size: u8, a: u64, b: u64) -> u64 { wrap(size, uval(size, a) % uval(size, b)) }

/// Наименьшее число со знаком, делённое на -1: единственное частное, которое не помещается.
pub open spec fn div_ovf(size: u8, a: u64, b: u64) -> bool {
    sval(size, a) == -(modulus(size) / 2) && sval(size, b) == -1
}

} // verus!
