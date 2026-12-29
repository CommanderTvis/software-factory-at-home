// Деление на константу. Компиляторы заменяют его умножением и сдвигом, а здесь обе записи приводятся к одной.
// Множитель не из таблицы: какому делителю он отвечает, вычисляется, и условие верности проверяется на месте.
use crate::run::*;
use crate::term::*;
use crate::word::*;
use vstd::arithmetic::div_mod::*;
use vstd::arithmetic::power2::*;
use vstd::prelude::*;

verus! {

pub open spec fn bits(size: u8) -> u64 { if size == 8 { 64 } else { 32 } }

/// Деление с округлением так, что у отрицательных ответ на единицу меньше частного: его даёт умножение без поправки.
pub open spec fn below(x: int, c: int) -> int { if x >= 0 { x / c } else { -((-x) / c) - 1 } }

// ---------- Целые числа ----------

/// Частное по множителю m вместо деления на c, если ошибка e мала.
proof fn lemma_unsigned(x: int, m: int, two: int, c: int, e: int, lim: int)
    requires 0 <= x <= lim, 0 < c, 0 < two, m * c == two + e, 0 <= e, e * lim < two,
    ensures (x * m) / two == x / c,
{
    let q = x / c;
    let r = x % c;
    lemma_fundamental_div_mod(x, c);
    lemma_mod_bound(x, c);
    // c * (x*m - q*two) = r*two + x*e, а это от 0 до c*two.
    let rest = x * m - q * two;
    assert(c * rest == r * two + x * e) by (nonlinear_arith) requires rest == x * m - q * two, m * c == two + e, x == c * q + r;
    assert(0 <= x * e <= e * lim) by (nonlinear_arith) requires 0 <= x <= lim, 0 <= e;
    assert(r * two <= (c - 1) * two && 0 <= r * two) by (nonlinear_arith) requires 0 <= r <= c - 1, 0 < two;
    assert((c - 1) * two + two == c * two) by (nonlinear_arith);
    assert(0 <= rest < two) by (nonlinear_arith) requires 0 <= c * rest < c * two, 0 < c;
    lemma_fundamental_div_mod_converse(x * m, two, q, rest);
}

/// Наименьшее число может ошибиться ровно на границу: тогда важно, что его остаток не самый большой.
proof fn lemma_signed(x: int, m: int, two: int, c: int, e: int, lim: int)
    requires -lim <= x < lim, 0 < lim, 0 < c, 0 < two, m * c == two + e, 0 < e, e * lim <= two, e * lim < two || lim % c != c - 1,
    ensures (x * m) / two == below(x, c),
{
    if x >= 0 {
        assert(e * (lim - 1) < two) by (nonlinear_arith) requires e * lim <= two, 0 < e;
        lemma_unsigned(x, m, two, c, e, lim - 1);
    } else {
        let y = -x;
        let q = y / c;
        let r = y % c;
        lemma_fundamental_div_mod(y, c);
        lemma_mod_bound(y, c);
        // y*m лежит строго между q*two и (q+1)*two.
        let rest = y * m - q * two;
        assert(c * rest == r * two + y * e) by (nonlinear_arith) requires rest == y * m - q * two, m * c == two + e, y == c * q + r;
        assert(0 < y * e <= e * lim) by (nonlinear_arith) requires 0 < y <= lim, 0 < e;
        assert(r * two <= (c - 1) * two && 0 <= r * two) by (nonlinear_arith) requires 0 <= r <= c - 1, 0 < two;
        assert(r * two + y * e < c * two) by {
            assert((c - 1) * two + two == c * two) by (nonlinear_arith);
            if e * lim == two {
                if y == lim { assert(r * two <= (c - 2) * two) by (nonlinear_arith) requires 0 <= r <= c - 2, 0 < two; assert((c - 2) * two + 2 * two == c * two) by (nonlinear_arith); }
                else { assert(y * e < e * lim) by (nonlinear_arith) requires 0 < y < lim, 0 < e; }
            }
        }
        assert(0 < rest < two) by (nonlinear_arith) requires 0 < c * rest < c * two, 0 < c;
        assert(x * m == (-q - 1) * two + (two - rest)) by (nonlinear_arith) requires rest == y * m - q * two, y == -x;
        lemma_fundamental_div_mod_converse(x * m, two, -q - 1, two - rest);
    }
}

/// Сдвиг после деления — деление на большее число.
proof fn lemma_below_shift(x: int, c: int, two: int)
    requires 0 < c, 0 < two,
    ensures below(x, c) / two == below(x, c * two), 0 < c * two,
{
    assert(0 < c * two) by (nonlinear_arith) requires 0 < c, 0 < two;
    if x >= 0 {
        lemma_div_denominator(x, c, two);
    } else {
        let q = (-x) / c;
        lemma_div_denominator(-x, c, two);
        let (a, r) = (q / two, q % two);
        lemma_fundamental_div_mod(q, two);
        lemma_mod_bound(q, two);
        assert(-q - 1 == (-a - 1) * two + (two - 1 - r)) by (nonlinear_arith) requires q == two * a + r;
        lemma_fundamental_div_mod_converse(-q - 1, two, -a - 1, two - 1 - r);
    }
}

proof fn lemma_quotient(x: int, c: int)
    requires 0 < c,
    ensures quotient(x, c) == below(x, c) + (if x < 0 { 1int } else { 0 }), remainder(x, c) == x - c * quotient(x, c),
{
    lemma_fundamental_div_mod(magnitude(x), c);
    let q = magnitude(x) / c;
    assert(c * (-q) == -(c * q)) by (nonlinear_arith);
}

proof fn lemma_below_bound(x: int, c: int)
    requires 0 < c,
    ensures x >= 0 ==> 0 <= below(x, c) <= x, x < 0 ==> x - 1 <= below(x, c) <= -1, x < 0 && c >= 2 ==> x <= below(x, c),
{
    let y = magnitude(x);
    lemma_fundamental_div_mod(y, c);
    lemma_mod_bound(y, c);
    let q = y / c;
    assert(0 <= q <= y) by (nonlinear_arith) requires y == c * q + y % c, 0 <= y % c < c, 0 <= y, 0 < c;
    if c >= 2 && y > 0 { assert(q < y) by (nonlinear_arith) requires y == c * q + y % c, 0 <= y % c, 0 < y, 2 <= c, 0 <= q; }
}

// ---------- Слова как числа ----------

/// Младшие size байтов слова v — число z по модулю.
pub open spec fn means(size: u8, v: u64, z: int) -> bool { trunc(size, v) == wrap(size, z) }

proof fn lemma_wrap_mod(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures trunc(size, v) as int == v as int % modulus(size), uval(size, v) == trunc(size, v),
{
    assert(v & 0xffff_ffff == v % 0x1_0000_0000) by (bit_vector);
    lemma_small_mod(v as nat, 0x1_0000_0000_0000_0000);
}

proof fn lemma_means_self(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures means(size, v, v as int), means(size, v, uval(size, v)), means(size, v, sval(size, v)),
{
    lemma_wrap_mod(size, v);
    let m = modulus(size);
    lemma_mod_twice(v as int, m);
    lemma_mod_multiples_vanish(-1, uval(size, v), m);
}

proof fn lemma_means_sub(size: u8, a: u64, b: u64, x: int, y: int)
    requires size == 4 || size == 8, means(size, a, x), means(size, b, y),
    ensures means(size, add(a, b), x + y), means(size, mul(a, b), x * y), means(size, add(a, mul(0xffff_ffff_ffff_ffff, b)), x - y),
{
    let m = modulus(size);
    let w = 0x1_0000_0000_0000_0000int;
    lemma_wrap_mod(size, a);
    lemma_wrap_mod(size, b);
    lemma_wrapping(a, b);
    let (sum, prod, dif) = (add(a, b), mul(a, b), add(a, mul(0xffff_ffff_ffff_ffff, b)));
    lemma_wrap_mod(size, sum);
    lemma_wrap_mod(size, prod);
    lemma_wrap_mod(size, dif);
    // Модуль слова делится на модуль размера.
    assert forall|z: int| #[trigger] (z % w) % m == z % m by {
        if size == 4 { lemma_mod_mod(z, 0x1_0000_0000, 0x1_0000_0000); }
        else { lemma_mod_twice(z, m); }
    }
    assert(sum as int == (a + b) % w) by { if a + b >= w { lemma_fundamental_div_mod_converse(a + b, w, 1, a + b - w); } else { lemma_small_mod((a + b) as nat, w as nat); } }
    assert(dif as int == (a - b) % w) by { if a < b { lemma_fundamental_div_mod_converse(a - b, w, -1, a - b + w); } else { lemma_small_mod((a - b) as nat, w as nat); } }
    assert(prod as int == (a * b) % w);
    lemma_add_mod_noop(a as int, b as int, m);
    lemma_add_mod_noop(x, y, m);
    lemma_sub_mod_noop(a as int, b as int, m);
    lemma_sub_mod_noop(x, y, m);
    lemma_mul_mod_noop(a as int, b as int, m);
    lemma_mul_mod_noop(x, y, m);
}

/// Число, которое помещается, слово задаёт однозначно.
proof fn lemma_exact(size: u8, v: u64, z: int)
    requires size == 4 || size == 8, means(size, v, z),
    ensures fits_u(size, z) ==> uval(size, v) == z, fits_s(size, z) ==> sval(size, v) == z,
{
    let m = modulus(size);
    lemma_wrap_mod(size, v);
    if fits_u(size, z) { lemma_small_mod(z as nat, m as nat); }
    if fits_s(size, z) { if z < 0 { lemma_fundamental_div_mod_converse(z, m, -1, z + m); } else { lemma_small_mod(z as nat, m as nat); } }
}

proof fn lemma_shr(size: u8, v: u64, k: u64)
    requires size == 4 || size == 8, k < bits(size),
    ensures shr(size, v, k) as int == uval(size, v) / pow2(k as nat) as int, pow2(k as nat) > 0,
{
    lemma_count(size, k);
    vstd::bits::lemma_u64_shr_is_div(trunc(size, v), k);
    lemma_pow2_pos(k as nat);
}

/// Знаковый сдвиг — деление с округлением вниз.
proof fn lemma_sar(size: u8, v: u64, k: u64)
    requires size == 4 || size == 8, k < bits(size),
    ensures means(size, sar(size, v, k), sval(size, v) / pow2(k as nat) as int), pow2(k as nat) > 0,
{
    lemma_count(size, k);
    lemma_pow2_pos(k as nat);
    let two = pow2(k as nat) as int;
    let w = sext(size, v);
    let x = sval(size, v);
    lemma_sval_sext(size, v);
    let ones = 0xffff_ffff_ffff_ffffu64;
    if w & 0x8000_0000_0000_0000 != 0 {
        let n = (ones - w) as u64;
        assert(k < 64 && w & 0x8000_0000_0000_0000 != 0 ==> (w >> k) | !(ones >> k) == ones - (((ones - w) as u64) >> k)) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
        assert(w & 0x8000_0000_0000_0000 != 0 ==> w >= 0x8000_0000_0000_0000) by (bit_vector);
        vstd::bits::lemma_u64_shr_is_div(n, k);
        let q = n as int / two;
        lemma_fundamental_div_mod(n as int, two);
        lemma_mod_bound(n as int, two);
        let r = n as int % two;
        assert(x == -1 - n);
        assert(x == (-q - 1) * two + (two - 1 - r)) by (nonlinear_arith) requires x == -1 - n, n == two * q + r;
        lemma_fundamental_div_mod_converse(x, two, -q - 1, two - 1 - r);
        let o = lsr(w, k) | !lsr(ones, k);
        assert(o as int == 0x1_0000_0000_0000_0000 + x / two);
        lemma_means_self(size, o);
        if size == 4 { lemma_mod_multiples_vanish(0x1_0000_0000, x / two, 0x1_0000_0000); } else { lemma_mod_multiples_vanish(1, x / two, 0x1_0000_0000_0000_0000); }
        lemma_low(size, o, 0);
    } else {
        assert(w & 0x8000_0000_0000_0000 == 0 ==> w < 0x8000_0000_0000_0000 && (w >> k) | 0 == w >> k) by (bit_vector);
        vstd::bits::lemma_u64_shr_is_div(w, k);
        lemma_means_self(size, w >> k);
        lemma_low(size, w >> k, 0);
    }
}

proof fn lemma_sval_range(size: u8, v: u64)
    requires size == 4 || size == 8,
    ensures fits_s(size, sval(size, v)), fits_u(size, uval(size, v)), modulus(4) == pow2(32), modulus(8) == pow2(64), modulus(size) == pow2(bits(size) as nat),
{
    lemma_trunc_bound(size, v);
    lemma2_to64();
    lemma2_to64_rest();
}


// ---------- Делитель по множителю ----------

fn power(p: u32) -> (r: u128)
    requires p <= 126,
    ensures r == pow2(p as nat), r > 0, r <= 0x4000_0000_0000_0000_0000_0000_0000_0000,
{
    let mut r: u128 = 1;
    let mut i = 0;
    proof { lemma2_to64(); }
    while i < p
        invariant i <= p <= 126, r == pow2(i as nat),
        decreases p - i,
    {
        proof { lemma_pow2_unfold((i + 1) as nat); lemma_pow2_strictly_increases(i as nat, 126); lemma_pow2_adds(63, 63); lemma2_to64_rest(); assert(0x8000_0000_0000_0000int * 0x8000_0000_0000_0000int == 0x4000_0000_0000_0000_0000_0000_0000_0000int) by (compute); }
        r = r * 2;
        i += 1;
    }
    proof { lemma_pow2_pos(p as nat); if p < 126 { lemma_pow2_strictly_increases(p as nat, 126); } lemma_pow2_adds(63, 63); lemma2_to64_rest(); assert(0x8000_0000_0000_0000int * 0x8000_0000_0000_0000int == 0x4000_0000_0000_0000_0000_0000_0000_0000int) by (compute); }
    r
}

/// c подходит множителю m со сдвигом p для всех чисел до lim.
pub open spec fn magic(m: int, p: nat, lim: int, c: int) -> bool { 2 <= c && 0 <= m * c - pow2(p) && (m * c - pow2(p)) * lim < pow2(p) }

/// То же для знаковых чисел от -lim до lim.
pub open spec fn magic_signed(m: int, p: nat, lim: int, c: int) -> bool { 2 <= c && 0 < m * c - pow2(p) && (m * c - pow2(p)) * lim <= pow2(p) && ((m * c - pow2(p)) * lim < pow2(p) || lim % c != c - 1) }

/// Делитель, которому отвечает множитель, если такой есть. strict — с ненулевой ошибкой: без неё отрицательные округлятся не так.
fn divisor(m: u128, p: u32, lim: u64, strict: bool) -> (r: Option<u64>)
    requires p <= 126,
    ensures match r { Some(c) => c < 0x4000_0000_0000_0000 && if strict { magic_signed(m as int, p as nat, lim as int, c as int) } else { magic(m as int, p as nat, lim as int, c as int) }, None => true },
{
    if m < 3 || m >= 0x2_0000_0000_0000_0000 { return None; }
    let two = power(p);
    let c = two / m + 1;
    if c < 2 || c >= 0x4000_0000_0000_0000 { return None; }
    assert(m * c < 0x2_0000_0000_0000_0000 * 0x4000_0000_0000_0000) by (nonlinear_arith) requires m < 0x2_0000_0000_0000_0000, c < 0x4000_0000_0000_0000, 0 <= m, 0 <= c;
    let full = m * c;
    if full < two || full - two >= 0x4000_0000_0000_0000 { return None; }
    let e = full - two;
    if strict && e == 0 { return None; }
    assert(e * lim < 0x4000_0000_0000_0000 * 0x1_0000_0000_0000_0000) by (nonlinear_arith) requires 0 <= e < 0x4000_0000_0000_0000, 0 <= lim < 0x1_0000_0000_0000_0000;
    let off = e * (lim as u128);
    if off > two || off == two && !(strict && lim % (c as u64) != c as u64 - 1) { return None; }
    Some(c as u64)
}

/// Показатель, если c — степень двойки.
fn log(c: u64) -> (r: Option<u64>)
    ensures match r { Some(k) => k < 64 && c == pow2(k as nat), None => true },
{
    let mut k: u64 = 0;
    while k < 64
        invariant k <= 64,
        decreases 64 - k,
    {
        proof { vstd::bits::lemma_u64_pow2_no_overflow(k as nat); vstd::bits::lemma_u64_shl_is_mul(1, k); }
        if c == 1u64 << k { return Some(k); }
        k += 1;
    }
    None
}

// ---------- Частное как терм ----------

pub open spec fn wide_size(size: u8) -> bool { size == 4 || size == 8 }

fn half(size: u8) -> (h: u64) requires wide_size(size), ensures h == modulus(size) / 2, h == pow2((bits(size) - 1) as nat) { proof { lemma2_to64(); lemma2_to64_rest(); } if size == 8 { 0x8000_0000_0000_0000 } else { 0x8000_0000 } }

fn bits_x(size: u8) -> (b: u64) ensures b == bits(size) { if size == 8 { 64 } else { 32 } }

/// Умножение на pow2(k), если ответ меньше предела.
fn grow(c: u64, k: u64, lim: u64) -> (r: Option<u64>)
    requires k < 64,
    ensures match r { Some(d) => d < lim && d == c * pow2(k as nat) && (c >= 2 ==> d >= 2), None => true },
{
    let two = power(k as u32);
    proof { lemma_pow2_strictly_increases(k as nat, 64); lemma2_to64_rest(); }
    assert(c * two < 0x1_0000_0000_0000_0000 * 0x1_0000_0000_0000_0000) by (nonlinear_arith) requires 0 <= c < 0x1_0000_0000_0000_0000, 0 < two < 0x1_0000_0000_0000_0000;
    assert(c * two >= c) by (nonlinear_arith) requires 0 <= c, 1 <= two;
    let d = c as u128 * two;
    if d < lim as u128 { Some(d as u64) } else { None }
}

/// x / c без знака.
fn quot_u(size: u8, x: &T, c: u64) -> (r: T)
    requires wide_size(size), 1 <= c, c < modulus(size),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**x, env)] eval(*r, env) as int == uval(size, eval(**x, env)) / c as int,
{
    let a = mk_trunc(size, x);
    proof { assert forall|env: Env| #[trigger] eval(*a, env) as int == uval(size, eval(**x, env)) by { } }
    if let Some(k) = log(c) {
        if k < bits_x(size) {
            let n = con(k);
            let r = mk_shr(size, &a, &n);
            proof { assert forall|env: Env| #[trigger] eval(*r, env) as int == uval(size, eval(**x, env)) / c as int by { assert(eval(*n, env) == k); lemma_shr(size, eval(*a, env), k); lemma_nested(size, size, eval(**x, env)); } }
            return r;
        }
    }
    // (x >> j) / c = x / (c << j).
    if let Term::B(BOp::Shr, s, y, n) = &*a {
        if let Some(j) = constant(n) {
            if *s == size && j < bits_x(size) {
                if let Some(d) = grow(c, j, if size == 8 { 0xffff_ffff_ffff_ffff } else { 0x1_0000_0000 }) {
                    let r = raw(BOp::DivU, size, y, &con(d));
                    proof { assert forall|env: Env| #[trigger] eval(*r, env) as int == uval(size, eval(**x, env)) / c as int by {
                        let v = eval(**y, env);
                        assert(eval(**n, env) == j);
                        lemma_shr(size, v, j);
                        let two = pow2(j as nat) as int;
                        lemma_div_denominator(uval(size, v), two, c as int);
                        assert(two * c == c * two) by (nonlinear_arith);
                        assert(eval(*a, env) == shr(size, v, j));
                        assert(uval(size, d) == d) by { lemma_wrap_mod(size, d); lemma_small_mod(d as nat, modulus(size) as nat); }
                        lemma_quot_fits(size, v, d);
                    } }
                    return r;
                }
            }
        }
    }
    let y = mk_wide(BOp::DivU, size, &a, &con(c));
    proof { assert forall|env: Env| #[trigger] eval(*y, env) as int == uval(size, eval(**x, env)) / c as int by {
        assert(uval(size, c) == c) by { lemma_wrap_mod(size, c); lemma_small_mod(c as nat, modulus(size) as nat); }
        lemma_nested(size, size, eval(**x, env));
        lemma_quot_fits(size, eval(*a, env), c);
    } }
    y
}

proof fn lemma_quot_fits(size: u8, v: u64, c: u64)
    requires wide_size(size), 1 <= c, uval(size, c) == c,
    ensures div_u(size, v, c) as int == uval(size, v) / c as int, 0 <= uval(size, v) / c as int <= uval(size, v),
{
    lemma_sval_range(size, v);
    let x = uval(size, v);
    lemma_fundamental_div_mod(x, c as int);
    lemma_mod_bound(x, c as int);
    let q = x / c as int;
    assert(0 <= q <= x) by (nonlinear_arith) requires x == c * q + x % c as int, 0 <= x % c as int, x % (c as int) < c, 0 <= x, 1 <= c;
    lemma_small_mod(q as nat, modulus(size) as nat);
}

proof fn lemma_sign(size: u8, v: u64)
    requires wide_size(size),
    ensures shr(size, v, (bits(size) - 1) as u64) == (if sval(size, v) < 0 { 1u64 } else { 0 }),
{
    lemma_shr(size, v, (bits(size) - 1) as u64);
    lemma_sval_range(size, v);
    lemma2_to64();
    lemma2_to64_rest();
    let h = modulus(size) / 2;
    let x = uval(size, v);
    if x < h { lemma_fundamental_div_mod_converse(x, h, 0, x); } else { lemma_fundamental_div_mod_converse(x, h, 1, x - h); }
}

/// x / c со знаком, 2 <= c.
fn quot_s(size: u8, x: &T, c: u64) -> (r: T)
    requires wide_size(size), 2 <= c, c < modulus(size) / 2,
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**x, env)] means(size, eval(*r, env), quotient(sval(size, eval(**x, env)), c as int)),
{
    let a = mk_trunc(size, x);
    proof { assert forall|env: Env| #[trigger] uval(size, eval(*a, env)) == uval(size, eval(**x, env)) by { lemma_nested(size, size, eval(**x, env)); } }
    if limit(&a) < half(size) {
        let r = quot_u(size, &a, c);
        proof { assert forall|env: Env| means(size, #[trigger] eval(*r, env), quotient(sval(size, eval(**x, env)), c as int)) by {
            assert(uval(size, eval(*a, env)) == eval(*a, env));
            lemma_means_self(size, eval(*r, env));
        } }
        return r;
    }
    let b = bits_x(size);
    if let Some(k) = log(c) {
        // (x + (2^k - 1, если x < 0)) >> k.
        if 0 < k && k < b {
            let sign = if k == 1 { a.clone() } else { mk_sar(size, &a, &con(b - 1)) };
            let bias = mk_shr(size, &sign, &con(b - k));
            let sum = mk_add(&a, &bias);
            let r = mk_sar(size, &sum, &con(k));
            proof { assert forall|env: Env| means(size, #[trigger] eval(*r, env), quotient(sval(size, eval(**x, env)), c as int)) by {
                lemma_bias(size, eval(**x, env), eval(*a, env), eval(*sign, env), k);
                assert(eval(*sum, env) == add(eval(*a, env), eval(*bias, env)));
                assert(eval(*bias, env) == shr(size, eval(*sign, env), (b - k) as u64));
                assert(eval(*r, env) == sar(size, eval(*sum, env), k));
            } }
            return r;
        }
    }
    let r = mk_wide(BOp::DivS, size, &a, &con(c));
    proof { assert forall|env: Env| means(size, #[trigger] eval(*r, env), quotient(sval(size, eval(**x, env)), c as int)) by {
        lemma_wrap_mod(size, c);
        lemma_small_mod(c as nat, modulus(size) as nat);
        let q = quotient(sval(size, eval(*a, env)), c as int);
        lemma_wrap_again(size, q);
    } }
    r
}

proof fn lemma_wrap_again(size: u8, z: int)
    requires wide_size(size),
    ensures means(size, wrap(size, z), z),
{
    lemma_wrap_mod(size, wrap(size, z));
    lemma_mod_twice(z, modulus(size));
}

proof fn lemma_bias(size: u8, x: u64, a: u64, sign: u64, k: u64)
    requires
        wide_size(size), 0 < k < bits(size), uval(size, a) == uval(size, x),
        sign == (if k == 1 { a } else { sar(size, a, (bits(size) - 1) as u64) }),
    ensures means(size, sar(size, add(a, shr(size, sign, (bits(size) - k) as u64)), k), quotient(sval(size, x), pow2(k as nat) as int)),
{
    let b = bits(size);
    let v = sval(size, x);
    let c = pow2(k as nat) as int;
    let bias = shr(size, sign, (b - k) as u64);
    lemma_pow2_pos(k as nat);
    lemma2_to64();
    lemma2_to64_rest();
    lemma_sval_range(size, x);
    lemma_pow2_strictly_increases(k as nat, b as nat);
    lemma_shr(size, sign, (b - k) as u64);
    // Поправка: 2^k - 1 у отрицательных, 0 у остальных.
    if k == 1 {
        lemma_sign(size, a);
    } else {
        lemma_sar(size, a, (b - 1) as u64);
        let h = modulus(size) / 2;
        assert(h == pow2((b - 1) as nat));
        let two = pow2((b - k) as nat) as int;
        lemma_pow2_adds((b - k) as nat, k as nat);
        if v < 0 {
            lemma_fundamental_div_mod_converse(v, h, -1, v + h);
            lemma_exact(size, sign, -1);
            assert(uval(size, sign) == modulus(size) - 1);
            assert(modulus(size) - 1 == (c - 1) * two + (two - 1)) by (nonlinear_arith) requires modulus(size) == two * c;
            lemma_fundamental_div_mod_converse(modulus(size) - 1, two, c - 1, two - 1);
        } else {
            lemma_fundamental_div_mod_converse(v, h, 0, v);
            lemma_exact(size, sign, 0);
            lemma_fundamental_div_mod_converse(0, two, 0, 0);
        }
    }
    let up = if v < 0 { c - 1 } else { 0 };
    assert(bias == up);
    lemma_means_self(size, a);
    lemma_means_self(size, bias);
    lemma_means_sub(size, a, bias, v, up);
    let s = add(a, bias);
    if size == 8 { lemma_pow2_strictly_increases(k as nat, 64); if k < 63 { lemma_pow2_strictly_increases(k as nat, 63); } } else if k < 31 { lemma_pow2_strictly_increases(k as nat, 31); }
    lemma_exact(size, s, v + up);
    lemma_sar(size, s, k);
    if v < 0 {
        let y = -v;
        lemma_fundamental_div_mod(y, c);
        lemma_mod_bound(y, c);
        assert(v + c - 1 == (-(y / c)) * c + (c - 1 - y % c)) by (nonlinear_arith) requires y == c * (y / c) + y % c, y == -v;
        lemma_fundamental_div_mod_converse(v + c - 1, c, -(y / c), c - 1 - y % c);
    }
}

/// Частное с округлением, которое даёт умножение: частное минус знак.
fn quot_below(size: u8, x: &T, c: u64) -> (r: T)
    requires wide_size(size), 2 <= c, c < modulus(size) / 2,
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**x, env)] means(size, eval(*r, env), below(sval(size, eval(**x, env)), c as int)),
{
    let q = quot_s(size, x, c);
    let sign = mk_shr(size, x, &con(bits_x(size) - 1));
    let r = mk_sub(&q, &sign);
    proof { assert forall|env: Env| means(size, #[trigger] eval(*r, env), below(sval(size, eval(**x, env)), c as int)) by {
        let v = eval(**x, env);
        lemma_sign(size, v);
        lemma_quotient(sval(size, v), c as int);
        lemma_means_self(size, eval(*sign, env));
        lemma_wrapping(eval(*q, env), eval(*sign, env));
        lemma_means_sub(size, eval(*q, env), eval(*sign, env), quotient(sval(size, v), c as int), eval(*sign, env) as int);
    } }
    let t = mk_trunc(size, &r);
    proof { assert forall|env: Env| means(size, #[trigger] eval(*t, env), below(sval(size, eval(**x, env)), c as int)) by { lemma_nested(size, size, eval(*r, env)); assert(means(size, eval(*r, env), below(sval(size, eval(**x, env)), c as int))); } }
    t
}


// ---------- Что умножение и сдвиг говорят о делении ----------

proof fn lemma_add_shifts(p: u64, q: u64)
    ensures pow2(p as nat) * pow2(q as nat) == pow2((p + q) as nat),
{ lemma_pow2_adds(p as nat, q as nat); }

/// Терм — 32-битное число со знаком, расширенное до 64 битов.
fn narrow_s(t: &T) -> (r: Option<T>)
    ensures match r { Some(x) => forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) == sext(4, eval(*x, env)), None => true },
{
    if limit(t) <= 0x7fff_ffff {
        proof { assert forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) == sext(4, eval(**t, env)) by { let v = eval(**t, env); assert(v <= 0x7fff_ffff ==> v & 0x8000_0000 == 0 && v & 0xffff_ffff == v) by (bit_vector); } }
        return Some(t.clone());
    }
    if let Term::U(UOp::Sext, size, a) = &**t {
        let size = *size;
        if size == 4 { return Some(a.clone()); }
        if size == 1 || size == 2 {
            proof { assert forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) == sext(4, eval(**t, env)) by { lemma_nested(4, size, eval(**a, env)); } }
            return Some(t.clone());
        }
    }
    None
}

/// Старшая половина произведения x на константу k: MulHiS или 64-битное произведение 32-битных, сдвинутое на 32.
fn high_s(size: u8, t: &T) -> (r: Option<(T, u64)>)
    requires wide_size(size),
    ensures match r { Some((x, k)) => forall|env: Env| #![trigger eval(**t, env)] means(size, eval(**t, env), sval(size, eval(*x, env)) * sval(size, k) / modulus(size)), None => true },
{
    if let Term::B(BOp::MulHiS, s, x, c) = &**t {
        if let Some(k) = constant(c) {
            if *s == size {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] means(size, eval(**t, env), sval(size, eval(**x, env)) * sval(size, k) / modulus(size)) by {
                    assert(eval(**c, env) == k);
                    lemma_wrap_again(size, sval(size, eval(**x, env)) * sval(size, k) / modulus(size));
                } }
                return Some((x.clone(), k));
            }
        }
    }
    if size != 4 { return None; }
    if let Term::B(BOp::Shr, 8, w, n) = &**t {
        if let (Some(32), Term::Sum(k, a, z)) = (constant(n), &**w) {
            let k = *k;
            // Множитель помещается в 32 бита со знаком, а x — расширенные 32 бита.
            if let (Some(0), true, Some(y)) = (constant(z), sext(4, k) == k, narrow_s(a)) {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] means(4, eval(**t, env), sval(4, eval(*y, env)) * sval(4, k) / modulus(4)) by {
                    assert(eval(**n, env) == 32 && eval(**z, env) == 0);
                    assert(eval(**w, env) == add(mul(k, eval(**a, env)), eval(**z, env)) && eval(**a, env) == sext(4, eval(*y, env)));
                    assert(eval(**t, env) == shr(8, eval(**w, env), eval(**n, env)));
                    lemma_high(eval(*y, env), k, eval(**w, env));
                } }
                return Some((y, k));
            }
        }
    }
    None
}

proof fn lemma_product_s(x: int, y: int)
    requires fits_s(4, x), fits_s(4, y),
    ensures fits_s(8, x * y),
{
    assert(-0x4000_0000_0000_0000 <= x * y <= 0x4000_0000_0000_0000) by (nonlinear_arith) requires -0x8000_0000 <= x < 0x8000_0000, -0x8000_0000 <= y < 0x8000_0000;
}

proof fn lemma_product(a: u64, k: u64, w: u64)
    requires w == add(mul(k, a), 0),
    ensures means(8, w, sval(8, a) * sval(8, k)), means(8, w, uval(8, a) * uval(8, k)),
{
    lemma_sum(0, 0, mul(k, a), 0, 0);
    lemma_means_self(8, a);
    lemma_means_self(8, k);
    lemma_means_sub(8, k, a, sval(8, k), sval(8, a));
    lemma_means_sub(8, k, a, uval(8, k), uval(8, a));
    assert(sval(8, k) * sval(8, a) == sval(8, a) * sval(8, k)) by (nonlinear_arith);
    assert(uval(8, k) * uval(8, a) == uval(8, a) * uval(8, k)) by (nonlinear_arith);
}

proof fn lemma_high(y: u64, k: u64, w: u64)
    requires w == add(mul(k, sext(4, y)), 0), sext(4, k) == k,
    ensures means(4, shr(8, w, 32), sval(4, y) * sval(4, k) / modulus(4)),
{
    lemma_product(sext(4, y), k, w);
    lemma_sval_sext(4, y);
    lemma_sval_sext(4, k);
    lemma_sval_range(4, y);
    lemma_sval_range(4, k);
    let p = sval(4, y) * sval(4, k);
    lemma_product_s(sval(4, y), sval(4, k));
    lemma_exact(8, w, p);
    lemma_shr(8, w, 32);
    lemma2_to64();
    // Без знака то же число больше на 0 или 2^64, то есть старшая половина — на 0 или 2^32.
    let m = 0x1_0000_0000int;
    let h = shr(8, w, 32);
    lemma_means_self(4, h);
    if p < 0 {
        lemma_fundamental_div_mod(p, m);
        lemma_mod_bound(p, m);
        assert(uval(8, w) == p + m * m);
        assert(p + m * m == (p / m + m) * m + p % m) by (nonlinear_arith) requires p == m * (p / m) + p % m;
        lemma_fundamental_div_mod_converse(p + m * m, m, p / m + m, p % m);
        lemma_mod_multiples_vanish(1, p / m, m);
    }
}

/// То же без знака.
fn high_u(size: u8, t: &T) -> (r: Option<(T, u64)>)
    requires wide_size(size),
    ensures match r { Some((x, k)) => k < modulus(size) && forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) as int == uval(size, eval(*x, env)) * k as int / modulus(size), None => true },
{
    if let Term::B(BOp::MulHiU, s, x, c) = &**t {
        if let Some(k) = constant(c) {
            if *s == size && (size == 8 || k <= 0xffff_ffff) {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) as int == uval(size, eval(**x, env)) * k as int / modulus(size) by {
                    assert(eval(**c, env) == k);
                    lemma_wrap_mod(size, k);
                    lemma_small_mod(k as nat, modulus(size) as nat);
                    lemma_high_fits(size, eval(**x, env), k);
                } }
                return Some((x.clone(), k));
            }
        }
    }
    if size != 4 { return None; }
    if let Term::B(BOp::Shr, 8, w, n) = &**t {
        if let (Some(32), Term::Sum(k, a, z)) = (constant(n), &**w) {
            let k = *k;
            if let (Some(0), true) = (constant(z), k <= 0xffff_ffff && limit(a) <= 0xffff_ffff) {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] eval(**t, env) as int == uval(4, eval(**a, env)) * k as int / modulus(4) by {
                    assert(eval(**n, env) == 32 && eval(**z, env) == 0);
                    let x = eval(**a, env);
                    lemma_product_u(x, k, eval(**w, env), 0xffff_ffff);
                    lemma_wrap_mod(4, x);
                    lemma_small_mod(x as nat, 0x1_0000_0000);
                    lemma_shr(8, eval(**w, env), 32);
                    lemma2_to64();
                } }
                return Some((a.clone(), k));
            }
        }
    }
    None
}

proof fn lemma_high_fits(size: u8, x: u64, k: u64)
    requires wide_size(size), k < modulus(size), uval(size, k) == k,
    ensures mul_hi_u(size, x, k) as int == uval(size, x) * k as int / modulus(size),
{
    lemma_sval_range(size, x);
    let m = modulus(size);
    let u = uval(size, x);
    assert(0 <= u * k <= u * m) by (nonlinear_arith) requires 0 <= u, 0 <= k < m;
    assert(u * (k as int) == u * k);
    lemma_fundamental_div_mod(u * k, m);
    lemma_mod_bound(u * k, m);
    let h = u * k / m;
    assert(0 <= h <= u) by (nonlinear_arith) requires u * k == m * h + (u * k) % m, 0 <= (u * k) % m < m, 0 <= u * k <= u * m, 0 < m;
    lemma_small_mod(h as nat, m as nat);
}

proof fn lemma_product_u(x: u64, k: u64, w: u64, lim: u64)
    requires w == add(mul(k, x), 0), x <= lim, lim as int * k as int <= 0xffff_ffff_ffff_ffff,
    ensures w as int == x as int * k as int,
{
    lemma_product(x, k, w);
    assert(0 <= x as int * k as int <= lim as int * k as int) by (nonlinear_arith) requires 0 <= x <= lim, 0 <= k;
    lemma_exact(8, w, x as int * k as int);
}

/// Терм — частное с округлением вниз (below) на c.
fn as_below(size: u8, t: &T) -> (r: Option<(T, u64)>)
    requires wide_size(size),
    ensures match r { Some((x, c)) => 2 <= c && c < modulus(size) / 2 && forall|env: Env| #![trigger eval(**t, env)] means(size, eval(**t, env), below(sval(size, eval(*x, env)), c as int)), None => true },
{
    let mut rest = operand(size, t);
    let mut fuel = 8;
    while fuel > 0
        invariant wide_size(size),
        decreases fuel,
    {
        let Some((_, a, next)) = head(&rest) else { return None };
        if let Term::B(BOp::DivS, s, x, d) = &*a {
            if let Some(c) = constant(d) {
                if *s == size && 2 <= c && c < half(size) {
                    let r = quot_below(size, x, c);
                    let u = mk_trunc(size, t);
                    if same(&r, &u) {
                        proof { assert forall|env: Env| #![trigger eval(**t, env)] means(size, eval(**t, env), below(sval(size, eval(**x, env)), c as int)) by {
                            assert(eval(*u, env) == trunc(size, eval(**t, env)));
                            assert(means(size, eval(*r, env), below(sval(size, eval(**x, env)), c as int)));
                            lemma_nested(size, size, eval(**t, env));
                        } }
                        return Some((x.clone(), c));
                    }
                }
            }
        }
        rest = next;
        fuel -= 1;
    }
    None
}

/// Знаковое умножение на обратное: h или x + h, где h — старшая половина, потом сдвиг на k. Ответ — делимое и делитель.
fn magic_s(size: u8, t: &T, k: u64) -> (r: Option<(T, u64)>)
    requires wide_size(size), k < bits(size), k <= 62,
    ensures match r { Some((x, c)) => 2 <= c && c < modulus(size) / 2 && forall|env: Env| #![trigger eval(**t, env)] means(size, sar(size, eval(**t, env), k), below(sval(size, eval(*x, env)), c as int)), None => true },
{
    let mut rest = operand(size, t);
    let mut fuel = 8;
    let h2 = half(size);
    while fuel > 0
        invariant wide_size(size), k < bits(size), k <= 62, h2 == modulus(size) / 2,
        decreases fuel,
    {
        let Some((_, h, next)) = head(&rest) else { return None };
        if let Some((x, m)) = high_s(size, &h) {
            let neg = negative(size, m);
            let u = mk_trunc(size, t);
            // Отрицательный множитель — это больший на 2^bits: x прибавляют отдельно.
            let want = if neg { let s = mk_add(&x, &h); mk_trunc(size, &s) } else { mk_trunc(size, &h) };
            if same(&u, &want) {
                let low = trunc(size, m);
                if let Some(c) = divisor(low as u128, bits_x(size) as u32 + k as u32, h2, true) {
                    if c < h2 {
                        proof { assert forall|env: Env| #![trigger eval(**t, env)] means(size, sar(size, eval(**t, env), k), below(sval(size, eval(*x, env)), c as int)) by {
                            let (v, th, tt) = (eval(*x, env), eval(*h, env), eval(**t, env));
                            assert(means(size, th, sval(size, v) * sval(size, m) / modulus(size)));
                            assert(eval(*u, env) == trunc(size, tt));
                            lemma_negative(size, m);
                            lemma_nested(size, size, tt);
                            lemma_nested(size, size, th);
                            lemma_nested(size, size, add(v, th));
                            assert(trunc(size, tt) == trunc(size, if neg { add(v, th) } else { th }));
                            lemma_magic_s(size, v, m, th, tt, k, c);
                        } }
                        return Some((x, c));
                    }
                }
            }
        }
        rest = next;
        fuel -= 1;
    }
    None
}

proof fn lemma_negative(size: u8, m: u64)
    requires wide_size(size),
    ensures negative(size, m) == (sval(size, m) < 0),
{
    if size == 4 {
        assert((m & 0x8000_0000 != 0) == (m & 0xffff_ffff >= 0x8000_0000)) by (bit_vector);
        assert(uval(4, m) == m & 0xffff_ffff);
        lemma_trunc_bound(4, m);
    } else {
        assert((m & 0x8000_0000_0000_0000 != 0) == (m >= 0x8000_0000_0000_0000)) by (bit_vector);
    }
}

proof fn lemma_magic_s(size: u8, v: u64, m: u64, h: u64, t: u64, k: u64, c: u64)
    requires
        wide_size(size), k < bits(size), k <= 62, means(size, h, sval(size, v) * sval(size, m) / modulus(size)),
        trunc(size, t) == trunc(size, if sval(size, m) < 0 { add(v, h) } else { h }),
        magic_signed(uval(size, m), (bits(size) + k) as nat, modulus(size) / 2, c as int),
    ensures means(size, sar(size, t, k), below(sval(size, v), c as int)),
{
    let b = modulus(size);
    let x = sval(size, v);
    let s = sval(size, m);
    let u = uval(size, m);
    lemma_sval_range(size, v);
    lemma_sval_range(size, m);
    lemma_means_self(size, v);
    let q = x * s / b;
    // floor(x * u / 2^bits) одинаков в обеих записях.
    let z = x * u / b;
    if s < 0 {
        assert(x * u == b * x + x * s) by (nonlinear_arith) requires u == s + b;
        lemma_hoist_over_denominator(x * s, x, b as nat);
        assert(x * b == b * x) by (nonlinear_arith);
        lemma_means_sub(size, v, h, x, q);
        assert(z == q + x);
    }
    assert(means(size, t, z));
    lemma_fundamental_div_mod(x * u, b);
    lemma_mod_bound(x * u, b);
    assert(-(b / 2) <= z < b / 2) by (nonlinear_arith) requires x * u == b * z + (x * u) % b, 0 <= (x * u) % b < b, -(b / 2) <= x < b / 2, 0 <= u < b, b == 0x1_0000_0000 || b == 0x1_0000_0000_0000_0000;
    lemma_exact(size, t, z);
    lemma_sar(size, t, k);
    let two = pow2(k as nat) as int;
    lemma_add_shifts(bits(size), k);
    lemma_pow2_pos((bits(size) + k) as nat);
    div_floor(x * u, b, two);
    lemma_signed(x, u, b * two, c as int, u * c - b * two, b / 2);
}

/// Два деления с округлением вниз — одно.
proof fn div_floor(x: int, a: int, b: int)
    requires 0 < a, 0 < b,
    ensures (x / a) / b == x / (a * b), 0 < a * b,
{
    assert(0 < a * b) by (nonlinear_arith) requires 0 < a, 0 < b;
    let (q, r) = (x / a, x % a);
    let (p, s) = (q / b, q % b);
    lemma_fundamental_div_mod(x, a);
    lemma_mod_bound(x, a);
    lemma_fundamental_div_mod(q, b);
    lemma_mod_bound(q, b);
    assert(x == p * (a * b) + (a * s + r)) by (nonlinear_arith) requires x == a * q + r, q == b * p + s;
    assert(0 <= a * s + r < a * b) by (nonlinear_arith) requires 0 <= s <= b - 1, 0 <= r < a, 0 < a;
    lemma_fundamental_div_mod_converse(x, a * b, p, a * s + r);
}

// ---------- Сдвиги и деление для обеих сторон ----------

/// Как mk_sar, но умножение на обратное читается как деление.
pub fn div_sar(size: u8, a: &T, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == sar(size, eval(**a, env), eval(**n, env)),
{
    if size != 4 && size != 8 { return mk_sar(size, a, n); }
    let Some(c) = constant(n) else { return mk_sar(size, a, n) };
    let k = c & count_mask(size);
    proof { lemma_count(size, c); assert((c & 63) & 63 == c & 63 && (c & 31) & 31 == c & 31) by (bit_vector); }
    if k == 0 || k > 62 { return mk_sar(size, a, n); }
    let t = mk_trunc(size, a);
    proof { assert forall|env: Env| #[trigger] sar(size, eval(*t, env), k) == sar(size, eval(**a, env), eval(**n, env)) by { assert(eval(**n, env) == c); lemma_nested(size, size, eval(**a, env)); lemma_shl_low(size, eval(*t, env), eval(**a, env), c); } }
    if limit(&t) < half(size) {
        // Число неотрицательное: сдвиги совпадают.
        let r = div_shr(size, &t, &con(k));
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == sar(size, eval(**a, env), eval(**n, env)) by {
            let v = eval(*t, env);
            lemma_count(size, k);
            lemma_sval_range(size, v);
            lemma_means_self(size, v);
            lemma_exact(size, v, v as int);
            lemma_sar(size, v, k);
            lemma_shr(size, v, k);
            lemma_means_self(size, v);
            lemma_quot_fits_int(uval(size, v), pow2(k as nat) as int);
            lemma_exact(size, sar(size, v, k), uval(size, v) / pow2(k as nat) as int);
            lemma_wrap_mod(size, sar(size, v, k));
            lemma_low(size, sar_raw(size, v, k), 0);
        } }
        return r;
    }
    let found = match as_below(size, &t) {
        Some((x, c)) => {
            match grow(c, k, half(size)) {
                Some(d) => {
                    proof { assert forall|env: Env| #![trigger eval(*t, env)] means(size, sar(size, eval(*t, env), k), below(sval(size, eval(*x, env)), d as int)) by { lemma_sval_range(size, eval(*x, env)); lemma_below_sar(size, eval(*t, env), sval(size, eval(*x, env)), c, k); } }
                    Some((x, d))
                },
                None => None,
            }
        },
        None => magic_s(size, &t, k),
    };
    if let Some((x, d)) = found {
        let r = quot_below(size, &x, d);
        let w = mk_trunc(size, &r);
        proof { assert forall|env: Env| #[trigger] eval(*w, env) == sar(size, eval(**a, env), eval(**n, env)) by {
            assert(means(size, sar(size, eval(*t, env), k), below(sval(size, eval(*x, env)), d as int)));
            assert(means(size, eval(*r, env), below(sval(size, eval(*x, env)), d as int)));
            lemma_low(size, sar_raw(size, eval(*t, env), k), 0);
        } }
        return w;
    }
    // Произведение расширенных 32-битных чисел целиком, сдвинутое сразу на 32 + s.
    if size == 8 && k >= 32 {
        if let Term::Sum(m, y, z) = &*t {
            let m = *m;
            if let (Some(0), true, Some(x)) = (constant(z), 0 < m && m < 0x8000_0000, narrow_s(y)) {
                if let Some(c) = divisor(m as u128, k as u32, 0x8000_0000, true) {
                    if c < 0x8000_0000 {
                        let q = quot_below(4, &x, c);
                        let r = mk_sext(4, &q);
                        proof { assert forall|env: Env| #[trigger] eval(*r, env) == sar(size, eval(**a, env), eval(**n, env)) by {
                            assert(eval(**z, env) == 0);
                            let v = eval(*x, env);
                            assert(means(4, eval(*q, env), below(sval(4, v), c as int)));
                            assert(eval(**y, env) == sext(4, v) && eval(*t, env) == add(mul(m, eval(**y, env)), eval(**z, env)));
                            lemma_whole(v, m, eval(*t, env), k, c, eval(*q, env));
                        } }
                        return r;
                    }
                }
            }
        }
    }
    mk_sar(size, a, n)
}

spec fn sar_raw(size: u8, v: u64, n: u64) -> u64 {
    let wide = sext(size, v);
    let k = n & count_mask(size);
    lsr(wide, k) | (if negative(8, wide) { !lsr(0xffff_ffff_ffff_ffff, k) } else { 0u64 })
}

proof fn lemma_quot_fits_int(x: int, d: int)
    requires 0 <= x, 0 < d,
    ensures 0 <= x / d <= x,
{
    lemma_fundamental_div_mod(x, d);
    lemma_mod_bound(x, d);
    let q = x / d;
    assert(0 <= q <= x) by (nonlinear_arith) requires x == d * q + x % d, 0 <= x % d < d, 0 <= x, 0 < d;
}

proof fn lemma_below_sar(size: u8, t: u64, x: int, c: u64, k: u64)
    requires wide_size(size), k < bits(size), 2 <= c, means(size, t, below(x, c as int)), fits_s(size, x),
    ensures means(size, sar(size, t, k), below(x, c * pow2(k as nat))),
{
    lemma_below_bound(x, c as int);
    lemma_exact(size, t, below(x, c as int));
    lemma_sar(size, t, k);
    lemma_below_shift(x, c as int, pow2(k as nat) as int);
}

proof fn lemma_whole(v: u64, m: u64, t: u64, k: u64, c: u64, q: u64)
    requires
        t == add(mul(m, sext(4, v)), 0), 0 < m < 0x8000_0000, 32 <= k <= 62, 2 <= c < 0x8000_0000,
        magic_signed(m as int, k as nat, 0x8000_0000, c as int), means(4, q, below(sval(4, v), c as int)),
    ensures sext(4, q) == sar(8, t, k),
{
    let x = sval(4, v);
    lemma_product(sext(4, v), m, t);
    lemma_sval_sext(4, v);
    lemma_sval_range(4, v);
    lemma_means_self(8, m);
    lemma_means_self(4, m); lemma_wrap_mod(4, m); lemma_small_mod(m as nat, 0x1_0000_0000);
    lemma_exact(8, m, m as int);
    lemma_exact(4, m, m as int);
    lemma_product_s(x, m as int);
    lemma_exact(8, t, x * m as int);
    lemma_sar(8, t, k);
    lemma_signed(x, m as int, pow2(k as nat) as int, c as int, m * c - pow2(k as nat), 0x8000_0000);
    let z = below(x, c as int);
    lemma_below_bound(x, c as int);
    lemma_exact(4, q, z);
    lemma_exact(8, sar(8, t, k), z);
    lemma_sval_sext(4, q);
    lemma_wrap_mod(8, sext(4, q));
    lemma_wrap_mod(8, sar(8, t, k));
}

/// Умножение без знака на число 2^bits + m: (x - h) / 2 + h, где h — старшая половина x * m. Сдвиг ещё на k.
fn magic_long(size: u8, t: &T, k: u64) -> (r: Option<(T, u64)>)
    requires wide_size(size), k < bits(size), k <= 60,
    ensures match r { Some((x, c)) => 2 <= c && c < modulus(size) && forall|env: Env| #![trigger eval(**t, env)] shr(size, eval(**t, env), k) as int == uval(size, eval(*x, env)) / c as int, None => true },
{
    let mut rest = operand(size, t);
    let mut fuel = 8;
    while fuel > 0
        invariant wide_size(size), k < bits(size), k <= 60,
        decreases fuel,
    {
        let Some((_, h, next)) = head(&rest) else { return None };
        if let Some((x, m)) = high_u(size, &h) {
            let d = mk_sub(&x, &h);
            let e = mk_shr(size, &d, &con(1));
            let f = mk_add(&e, &h);
            let want = mk_trunc(size, &f);
            let u = mk_trunc(size, t);
            if same(&u, &want) {
                let full = m as u128 + if size == 8 { 0x1_0000_0000_0000_0000u128 } else { 0x1_0000_0000 };
                if let Some(c) = divisor(full, bits_x(size) as u32 + k as u32 + 1, if size == 8 { 0xffff_ffff_ffff_ffff } else { 0xffff_ffff }, false) {
                    if size == 8 || c <= 0xffff_ffff {
                        proof { assert forall|env: Env| #![trigger eval(**t, env)] shr(size, eval(**t, env), k) as int == uval(size, eval(*x, env)) / c as int by {
                            let (v, th) = (eval(*x, env), eval(*h, env));
                            assert(eval(*u, env) == trunc(size, eval(**t, env)));
                            assert(eval(*d, env) == v.wrapping_sub(th));
                            assert(eval(*e, env) == shr(size, eval(*d, env), 1));
                            assert(eval(*f, env) == add(eval(*e, env), th));
                            lemma_magic_long(size, v, m, th, k, c);
                            lemma_shl_low(size, eval(**t, env), eval(*f, env), k);
                        } }
                        return Some((x, c));
                    }
                }
            }
        }
        rest = next;
        fuel -= 1;
    }
    None
}

proof fn lemma_magic_long(size: u8, v: u64, m: u64, h: u64, k: u64, c: u64)
    requires
        wide_size(size), k < bits(size), k <= 60, m < modulus(size), h as int == uval(size, v) * m as int / modulus(size),
        magic(m + modulus(size), (bits(size) + k + 1) as nat, modulus(size) - 1, c as int),
    ensures shr(size, add(shr(size, v.wrapping_sub(h), 1), h), k) as int == uval(size, v) / c as int,
{
    let b = modulus(size);
    let x = uval(size, v);
    lemma_sval_range(size, v);
    let p = x * m as int;
    lemma_fundamental_div_mod(p, b);
    lemma_mod_bound(p, b);
    assert(0 <= p <= x * b) by (nonlinear_arith) requires p == x * m, 0 <= x, 0 <= m < b;
    assert(0 <= h <= x) by (nonlinear_arith) requires p == b * h + p % b, 0 <= p % b < b, 0 <= p <= x * b, 0 < b;
    // (x - h) >> 1 + h = (x + h) >> 1.
    lemma_means_self(size, v);
    lemma_means_self(size, h);
    lemma_wrapping(v, h);
    lemma_means_sub(size, v, h, x, h as int);
    let d = v.wrapping_sub(h);
    lemma_exact(size, d, x - h);
    lemma_shr(size, d, 1);
    lemma2_to64();
    let e = shr(size, d, 1);
    assert(e as int == (x - h) / 2);
    lemma_means_self(size, e);
    lemma_means_sub(size, e, h, e as int, h as int);
    let f = add(e, h);
    let y = (x + h) / 2;
    assert(e + h == y);
    lemma_exact(size, f, y);
    lemma_shr(size, f, k);
    let two = pow2(k as nat) as int;
    div_floor(x + h, 2, two);
    let u = m + b;
    assert(x * u == b * x + p) by (nonlinear_arith) requires u == m + b, p == x * m;
    lemma_hoist_over_denominator(p, x, b as nat);
    assert(x * b == b * x) by (nonlinear_arith);
    assert((x * u) / b == x + h);
    div_floor(x * u, b, 2 * two);
    lemma_add_shifts(bits(size), (k + 1) as u64);
    lemma_pow2_unfold((k + 1) as nat);
    lemma_unsigned(x, u, b * (2 * two), c as int, u * c - b * (2 * two), b - 1);
}

/// Как mk_shr, но умножение на обратное читается как деление.
pub fn div_shr(size: u8, a: &T, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)),
{
    if size != 4 && size != 8 { return mk_shr(size, a, n); }
    let Some(c) = constant(n) else { return mk_shr(size, a, n) };
    let k = c & count_mask(size);
    proof { lemma_count(size, c); assert((c & 63) & 63 == c & 63 && (c & 31) & 31 == c & 31) by (bit_vector); }
    if k == 0 { return mk_shr(size, a, n); }
    let t = mk_trunc(size, a);
    let top = if size == 8 { 0xffff_ffff_ffff_ffffu64 } else { 0xffff_ffff };
    proof { assert forall|env: Env| #[trigger] shr(size, eval(*t, env), k) == shr(size, eval(**a, env), eval(**n, env)) by { assert(eval(**n, env) == c); lemma_nested(size, size, eval(**a, env)); lemma_shl_low(size, eval(*t, env), eval(**a, env), c); } }
    if k == bits_x(size) - 1 {
        // Знак частного — знак делимого.
        if let Some((x, c)) = as_below(size, &t) {
            let r = mk_shr(size, &x, &con(k));
            proof { assert forall|env: Env| #[trigger] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)) by {
                let v = eval(*x, env);
                assert(means(size, eval(*t, env), below(sval(size, v), c as int)));
                lemma_sval_range(size, v);
                lemma_below_bound(sval(size, v), c as int);
                lemma_exact(size, eval(*t, env), below(sval(size, v), c as int));
                lemma_sign(size, v);
                lemma_sign(size, eval(*t, env));
            } }
            return r;
        }
    }
    if let Term::B(BOp::DivU, s, x, d0) = &*t {
        if let Some(c) = constant(d0) {
            if *s == size && 2 <= c && c <= top {
                if let Some(d) = grow(c, k, top) {
                    let r = quot_u(size, x, d);
                    proof { assert forall|env: Env| #[trigger] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)) by {
                        let v = eval(**x, env);
                        lemma_nested(size, size, eval(**a, env));
                        assert(eval(**d0, env) == c);
                        lemma_wrap_mod(size, c);
                        lemma_small_mod(c as nat, modulus(size) as nat);
                        lemma_quot_fits(size, v, c);
                        lemma_shr(size, eval(*t, env), k);
                        assert(uval(size, eval(*t, env)) == eval(*t, env));
                        lemma_div_denominator(uval(size, v), c as int, pow2(k as nat) as int);
                    } }
                    return r;
                }
            }
        }
    }
    if k <= 60 {
        let found = match high_u(size, &t) {
            Some((x, m)) => match divisor(m as u128, bits_x(size) as u32 + k as u32, top, false) {
                Some(c) => if c <= top {
                    proof { assert forall|env: Env| #![trigger eval(*t, env)] shr(size, eval(*t, env), k) as int == uval(size, eval(*x, env)) / c as int by { lemma_magic_u(size, eval(*x, env), m, eval(*t, env), k, c); } }
                    Some((x, c))
                } else { None },
                None => None,
            },
            None => magic_long(size, &t, k),
        };
        if let Some((x, c)) = found {
            let r = quot_u(size, &x, c);
            proof { assert forall|env: Env| #[trigger] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)) by { assert(shr(size, eval(*t, env), k) as int == uval(size, eval(*x, env)) / c as int); } }
            return r;
        }
    }
    if size == 8 {
        if let Term::Sum(m, x, z) = &*t {
            let m = *m;
            let lim = limit(x);
            if let (Some(0), true) = (constant(z), lim <= 0xffff_ffff && m <= 0xffff_ffff) {
                if let Some(c) = divisor(m as u128, k as u32, lim, false) {
                    // Делимое короткое, поэтому и частное 32-битное.
                    if c <= 0xffff_ffff {
                        let r = quot_u(4, x, c);
                        proof { assert forall|env: Env| #[trigger] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)) by {
                            let v = eval(**x, env);
                            assert(eval(**z, env) == 0);
                            assert(lim as int * m as int <= 0xffff_ffff_ffff_ffff) by (nonlinear_arith) requires 0 <= lim <= 0xffff_ffff, 0 <= m <= 0xffff_ffff;
                            lemma_product_u(v, m, eval(*t, env), lim);
                            lemma_shr(8, eval(*t, env), k);
                            lemma_unsigned(v as int, m as int, pow2(k as nat) as int, c as int, m * c - pow2(k as nat), lim as int);
                            lemma_wrap_mod(4, v);
                            lemma_small_mod(v as nat, 0x1_0000_0000);
                        } }
                        return r;
                    }
                }
            }
        }
    }
    mk_shr(size, a, n)
}

proof fn lemma_magic_u(size: u8, v: u64, m: u64, h: u64, k: u64, c: u64)
    requires
        wide_size(size), k < bits(size), k <= 60, h as int == uval(size, v) * m as int / modulus(size),
        magic(m as int, (bits(size) + k) as nat, modulus(size) - 1, c as int), m < modulus(size),
    ensures shr(size, h, k) as int == uval(size, v) / c as int,
{
    let b = modulus(size);
    let x = uval(size, v);
    lemma_sval_range(size, v);
    let p = x * m as int;
    lemma_fundamental_div_mod(p, b);
    lemma_mod_bound(p, b);
    assert(0 <= p <= x * b) by (nonlinear_arith) requires p == x * m, 0 <= x, 0 <= m < b;
    assert(0 <= h <= x) by (nonlinear_arith) requires p == b * h + p % b, 0 <= p % b < b, 0 <= p <= x * b, 0 < b;
    lemma_means_self(size, h);
    lemma_exact(size, h, h as int);
    lemma_shr(size, h, k);
    let two = pow2(k as nat) as int;
    div_floor(p, b, two);
    lemma_add_shifts(bits(size), k);
    lemma_unsigned(x, m as int, b * two, c as int, m * c - b * two, b - 1);
}

/// Как mk_wide, но деление на константу раскрывается, а старшая половина произведения читается как деление.
pub fn div_wide(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    requires !(op is And) && !(op is Or) && !(op is Xor) && !(op is Mul) && !(op is Shl) && !(op is Shr) && !(op is Sar),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    if size != 4 && size != 8 { return mk_wide(op, size, a, b); }
    let x = mk_trunc(size, a);
    let y = mk_trunc(size, b);
    proof { assert forall|env: Env| #[trigger] apply(op, size, eval(*x, env), eval(*y, env)) == apply(op, size, eval(**a, env), eval(**b, env)) by {
        lemma_nested(size, size, eval(**a, env));
        lemma_nested(size, size, eval(**b, env));
    } }
    let h = half(size);
    proof {
        assert forall|env: Env| #![trigger eval(**a, env)] uval(size, eval(*x, env)) == uval(size, eval(**a, env)) by { lemma_nested(size, size, eval(**a, env)); }
        assert forall|env: Env| #![trigger eval(**b, env)] eval(*y, env) == uval(size, eval(**b, env)) by { }
    }
    match constant(&y) {
        None => if limit(&x) < h && limit(&y) < h {
            // Оба числа неотрицательные: деление со знаком и без совпадает.
            let same_op = match op { BOp::DivS => BOp::DivU, BOp::RemS => BOp::RemU, _ => op };
            let r = mk_wide(same_op, size, &x, &y);
            proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by {
                let (v, w) = (eval(*x, env), eval(*y, env));
                lemma_nested(size, size, eval(**a, env));
                lemma_nested(size, size, eval(**b, env));
                assert(eval(*r, env) == apply(same_op, size, v, w));
                assert(uval(size, v) == v && uval(size, w) == w);
            } }
            return r;
        },
        Some(c) => {
            if constant(&x).is_none() && c != 0 && (op == BOp::DivU || op == BOp::RemU) { return const_u(op, size, a, b, &x, c); }
            if constant(&x).is_none() && (op == BOp::DivS || op == BOp::RemS) {
                if let Some(r) = const_s(op, size, a, b, &x, c) { return r; }
            }
            if op == BOp::MulHiS || op == BOp::MulHiU { return high(op, size, a, b); }
        },
    }
    mk_wide(op, size, a, b)
}

/// Старшая половина произведения: сама по себе она бывает делением.
fn high(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    requires wide_size(size), op == BOp::MulHiS || op == BOp::MulHiU,
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    let t = mk_wide(op, size, a, b);
    if op == BOp::MulHiU {
        if let Some((z, m)) = high_u(size, &t) {
            let top = if size == 8 { 0xffff_ffff_ffff_ffffu64 } else { 0xffff_ffff };
            if let Some(d) = divisor(m as u128, bits_x(size) as u32, top, false) {
                if d <= top {
                    let r = quot_u(size, &z, d);
                    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { lemma_wrap_again(size, uval(size, eval(**a, env)) * uval(size, eval(**b, env)) / modulus(size)); lemma_magic_u(size, eval(*z, env), m, eval(*t, env), 0, d); lemma_shr_zero(size, eval(*t, env)); assert(eval(*t, env) == mul_hi_u(size, eval(**a, env), eval(**b, env))); } }
                    return r;
                }
            }
        }
    } else if let Some((z, d)) = magic_s(size, &t, 0) {
        let r = quot_below(size, &z, d);
        let w = mk_trunc(size, &r);
        proof { assert forall|env: Env| #[trigger] eval(*w, env) == apply(op, size, eval(**a, env), eval(**b, env)) by {
            let v = eval(*t, env);
            lemma_count(size, 0);
            lemma_sar_zero(size, v);
            assert(means(size, sar(size, v, 0), below(sval(size, eval(*z, env)), d as int)));
            assert(means(size, eval(*r, env), below(sval(size, eval(*z, env)), d as int)));
            assert(v == mul_hi_s(size, eval(**a, env), eval(**b, env)));
            lemma_wrap_again(size, sval(size, eval(**a, env)) * sval(size, eval(**b, env)) / modulus(size));
            lemma_nested(size, size, v);
        } }
        return w;
    }
    t
}

proof fn lemma_shr_zero(size: u8, v: u64)
    requires wide_size(size), 
    ensures trunc(size, v) == v ==> shr(size, v, 0) == v, uval(size, wrap(size, v as int)) == trunc(size, v),
{
    lemma_shr(size, v, 0);
    lemma2_to64();
    lemma_wrap_mod(size, v);
    lemma_wrap_again(size, v as int);
}

proof fn lemma_fits_const(size: u8, b: T, c: u64)
    requires wide_size(size), forall|env: Env| #![trigger eval(*b, env)] c == uval(size, eval(*b, env)),
    ensures c < modulus(size), uval(size, c) == c,
{
    assert forall|env: Env| #![trigger eval(*b, env)] c < modulus(size) by { lemma_sval_range(size, eval(*b, env)); }
    let zero: Env = |v: u32| 0u64;
    assert(c == uval(size, eval(*b, zero)));
    lemma_wrap_mod(size, c);
    lemma_small_mod(c as nat, modulus(size) as nat);
}

fn const_u(op: BOp, size: u8, a: &T, b: &T, x: &T, c: u64) -> (r: T)
    requires wide_size(size), op == BOp::DivU || op == BOp::RemU, c != 0, forall|env: Env| #![trigger eval(**a, env)] uval(size, eval(**x, env)) == uval(size, eval(**a, env)), forall|env: Env| #![trigger eval(**b, env)] c == uval(size, eval(**b, env)),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    proof { lemma_fits_const(size, *b, c); lemma_wrap_mod(size, c); lemma_small_mod(c as nat, modulus(size) as nat); }
    let q = quot_u(size, x, c);
    if op == BOp::DivU {
        proof { assert forall|env: Env| #[trigger] eval(*q, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { let v = eval(**a, env); assert(c == uval(size, eval(**b, env))); lemma_quot_fits(size, v, c); } }
        return q;
    }
    // Остаток — это x - c * (x / c), у степени двойки — младшие биты.
    if let Some(k) = log(c) {
        if k < bits_x(size) {
            let m = con(c - 1);
            let w = mk_and(x, &m);
            let r = mk_trunc(size, &w);
            proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { let v = eval(**x, env); assert(uval(size, eval(**a, env)) == uval(size, v)); assert(c == uval(size, eval(**b, env))); assert(eval(*w, env) == v & (c - 1) as u64); lemma_low_bits(size, v, c, k); } }
            return r;
        }
    }
    let p = mk_scale(c, &q);
    let d = mk_sub(x, &p);
    let r = mk_trunc(size, &d);
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by {
        let v = eval(**x, env);
        let u = uval(size, v);
        assert(uval(size, eval(**a, env)) == u && c == uval(size, eval(**b, env)));
        let e = eval(*q, env);
        lemma_means_self(size, v);
        lemma_means_self(size, c);
        lemma_means_self(size, e);
        lemma_means_sub(size, c, e, c as int, e as int);
        lemma_wrapping(v, eval(*p, env));
        lemma_means_sub(size, v, eval(*p, env), u, c as int * e as int);
        lemma_fundamental_div_mod(u, c as int);
    } }
    r
}

proof fn lemma_low_bits(size: u8, v: u64, c: u64, k: u64)
    requires wide_size(size), k < bits(size), c == pow2(k as nat),
    ensures trunc(size, v & (c - 1) as u64) == wrap(size, uval(size, v) % c as int),
{
    let u = trunc(size, v);
    lemma_sval_range(size, v);
    lemma_pow2_pos(k as nat);
    lemma_pow2_strictly_increases(k as nat, bits(size) as nat);
    let low = (c - 1) as u64;
    vstd::bits::lemma_u64_low_bits_mask_is_mod(u, k as nat);
    assert(low == vstd::bits::low_bits_mask(k as nat)) by { reveal(vstd::bits::low_bits_mask); }
    assert(u & low == u % c);
    lemma_mod_bound(u as int, c as int);
    lemma_small_mod((u % c) as nat, modulus(size) as nat);
    if size == 4 { assert(low <= 0xffff_ffff ==> (v & low) & 0xffff_ffff == (v & 0xffff_ffff) & low) by (bit_vector); }
}

fn const_s(op: BOp, size: u8, a: &T, b: &T, x: &T, c: u64) -> (r: Option<T>)
    requires wide_size(size), op == BOp::DivS || op == BOp::RemS, forall|env: Env| #![trigger eval(**a, env)] uval(size, eval(**x, env)) == uval(size, eval(**a, env)), forall|env: Env| #![trigger eval(**b, env)] c == uval(size, eval(**b, env)),
    ensures match r { Some(r) => forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)), None => true },
{
    let h = half(size);
    proof { lemma_fits_const(size, *b, c); }
    let neg = c > h;
    // Модуль делителя: частное меняет знак вместе с ним, остаток — нет.
    let d = if neg { if size == 8 { 0xffff_ffff_ffff_ffff - c + 1 } else { 0x1_0000_0000 - c } } else { c };
    if d < 2 || d >= h { return None; }
    let q = quot_s(size, x, d);
    let w = if op == BOp::DivS { if neg { mk_neg(&q) } else { q.clone() } } else { let p = mk_scale(d, &q); mk_sub(x, &p) };
    let r = mk_trunc(size, &w);
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by {
        let v = eval(**x, env);
        let s = sval(size, v);
        assert(uval(size, eval(**a, env)) == uval(size, v) && c == uval(size, eval(**b, env)));
        assert(sval(size, eval(**a, env)) == s);
        let t = sval(size, eval(**b, env));
        assert(t == if neg { -(d as int) } else { d as int });
        let z = quotient(s, d as int);
        let e = eval(*q, env);
        assert(means(size, e, z));
        lemma_quotient(s, d as int);
        if op == BOp::DivS {
            if neg {
                lemma_means_self(size, 0);
                lemma_means_sub(size, 0, e, 0, z);
                lemma_sum(0, 0, mul(0xffff_ffff_ffff_ffff, e), 0, 0);
                if magnitude(s) / d as int == 0 { } 
                assert(quotient(s, t) == -z);
            }
        } else {
            lemma_means_self(size, d);
            lemma_means_self(size, v);
            lemma_means_sub(size, d, e, d as int, z);
            lemma_wrapping(v, mul(d, e));
            lemma_means_sub(size, v, mul(d, e), s, d as int * z);
            assert(remainder(s, t) == remainder(s, d as int));
        }
    } }
    Some(r)
}

} // verus!
