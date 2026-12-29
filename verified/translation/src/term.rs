// Термы: что лежит в регистре или на стеке IL как формула от начальных значений. Обе стороны выполняются в термах,
// а сравнение сводится к равенству записи после упрощения. Каждая функция здесь обещает одно: значение терма
// прежнее. Насколько хорошо она упрощает, на верность не влияет — от этого зависит только, сколько кода принимается.
use crate::run::*;
use crate::word::*;
use std::rc::Rc;
use vstd::prelude::*;

verus! {

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum UOp { Trunc, Sext }

#[derive(Copy, Clone, PartialEq, Eq, Structural, Debug)]
pub enum BOp { Mul, And, Or, Xor, Shl, Shr, Sar, Eq, LtU, LtS, AddOvS, AddOvU, SubOvS, MulOvS, MulOvU, DivS, DivU, RemS, RemU, MulHiS, MulHiU }

pub enum Term {
    C(u64),
    V(u32),
    /// k * a + rest. Цепочка таких звеньев с константой в конце — сумма по модулю 2^64.
    Sum(u64, Rc<Term>, Rc<Term>),
    U(UOp, u8, Rc<Term>),
    B(BOp, u8, Rc<Term>, Rc<Term>),
}

pub type T = Rc<Term>;
pub type Env = spec_fn(u32) -> u64;

pub open spec fn apply(op: BOp, size: u8, a: u64, b: u64) -> u64 {
    match op {
        BOp::Mul => mul(a, b),
        BOp::And => a & b,
        BOp::Or => a | b,
        BOp::Xor => a ^ b,
        BOp::Shl => shl(size, a, b),
        BOp::Shr => shr(size, a, b),
        BOp::Sar => sar(size, a, b),
        BOp::Eq => flag(eq_w(size, a, b)),
        BOp::LtU => flag(lt_u(size, a, b)),
        BOp::LtS => flag(lt_s(size, a, b)),
        BOp::AddOvS => flag(add_ovf_s(size, a, b)),
        BOp::AddOvU => flag(add_ovf_u(size, a, b)),
        BOp::SubOvS => flag(sub_ovf_s(size, a, b)),
        BOp::MulOvS => flag(mul_ovf_s(size, a, b)),
        BOp::MulOvU => flag(mul_ovf_u(size, a, b)),
        BOp::DivS => div_s(size, a, b),
        BOp::DivU => div_u(size, a, b),
        BOp::RemS => rem_s(size, a, b),
        BOp::RemU => rem_u(size, a, b),
        BOp::MulHiS => mul_hi_s(size, a, b),
        BOp::MulHiU => mul_hi_u(size, a, b),
    }
}

/// Значение терма, когда значения переменных даёт env.
pub open spec fn eval(t: Term, env: Env) -> u64
    decreases t,
{
    match t {
        Term::C(c) => c,
        Term::V(v) => env(v),
        Term::Sum(k, a, rest) => add(mul(k, eval(*a, env)), eval(*rest, env)),
        Term::U(UOp::Trunc, size, a) => trunc(size, eval(*a, env)),
        Term::U(UOp::Sext, size, a) => sext(size, eval(*a, env)),
        Term::B(op, size, a, b) => apply(op, size, eval(*a, env), eval(*b, env)),
    }
}

// ---------- Порядок ----------

fn uop_number(op: UOp) -> (n: u8) ensures n == (match op { UOp::Trunc => 0u8, UOp::Sext => 1 }) { match op { UOp::Trunc => 0, UOp::Sext => 1 } }

fn compare(a: u64, b: u64) -> (r: i32) ensures r == 0 ==> a == b { if a < b { -1 } else if a > b { 1 } else { 0 } }

/// Порядок записи термов: ноль только для одинаковых.
pub fn order(a: &Term, b: &Term) -> (r: i32)
    ensures r == 0 ==> *a == *b,
    decreases a,
{
    match (a, b) {
        (Term::V(x), Term::V(y)) => compare(*x as u64, *y as u64),
        (Term::V(_), _) => -1,
        (_, Term::V(_)) => 1,
        (Term::U(o, s, x), Term::U(p, t, y)) => {
            let r = compare(uop_number(*o) as u64 * 16 + *s as u64 % 16, uop_number(*p) as u64 * 16 + *t as u64 % 16);
            if r != 0 { r } else if *s != *t || *o != *p { 1 } else { order(x, y) }
        },
        (Term::U(..), _) => -1,
        (_, Term::U(..)) => 1,
        (Term::B(o, s, x, u), Term::B(p, t, y, v)) => {
            let r = compare(op_number(*o) * 16 + *s as u64 % 16, op_number(*p) * 16 + *t as u64 % 16);
            if r != 0 { r } else if *s != *t || *o != *p { 1 } else {
                let r = order(x, y);
                if r != 0 { r } else { order(u, v) }
            }
        },
        (Term::B(..), _) => -1,
        (_, Term::B(..)) => 1,
        (Term::Sum(k, x, u), Term::Sum(j, y, v)) => {
            let r = order(x, y);
            if r != 0 { r } else { let r = compare(*k, *j); if r != 0 { r } else { order(u, v) } }
        },
        (Term::Sum(..), _) => -1,
        (_, Term::Sum(..)) => 1,
        (Term::C(x), Term::C(y)) => compare(*x, *y),
    }
}

fn op_number(op: BOp) -> (n: u64) ensures n < 32 {
    match op {
        BOp::Mul => 0, BOp::And => 1, BOp::Or => 2, BOp::Xor => 3, BOp::Shl => 4, BOp::Shr => 5, BOp::Sar => 6, BOp::Eq => 7, BOp::LtU => 8, BOp::LtS => 9, BOp::AddOvS => 10,
        BOp::AddOvU => 11, BOp::SubOvS => 12, BOp::MulOvS => 13, BOp::MulOvU => 14, BOp::DivS => 15, BOp::DivU => 16, BOp::RemS => 17, BOp::RemU => 18, BOp::MulHiS => 19, BOp::MulHiU => 20,
    }
}

pub fn same(a: &T, b: &T) -> (r: bool)
    ensures r ==> **a == **b,
{
    order(a, b) == 0
}

// ---------- Арифметика по модулю 2^64 ----------

pub proof fn lemma_wrapping(a: u64, b: u64)
    ensures a.wrapping_mul(b) == mul(a, b), a.wrapping_add(b) == add(a, b), a.wrapping_sub(b) == add(a, mul(0xffff_ffff_ffff_ffff, b)),
{
    assert(((a * b) % 0x1_0000_0000_0000_0000) as u64 == mul(a, b)) by (bit_vector);
    assert(a + b > 0xffff_ffff_ffff_ffff ==> ((a + b) - 0x1_0000_0000_0000_0000) as u64 == add(a, b)) by (bit_vector);
    assert(a - b < 0 ==> ((a - b) + 0x1_0000_0000_0000_0000) as u64 == add(a, mul(0xffff_ffff_ffff_ffff, b))) by (bit_vector);
    assert(a - b >= 0 ==> (a - b) as u64 == add(a, mul(0xffff_ffff_ffff_ffff, b))) by (bit_vector);
}

pub proof fn lemma_sum(j: u64, k: u64, a: u64, b: u64, c: u64)
    ensures
        add(a, b) == add(b, a),
        add(add(a, b), c) == add(a, add(b, c)),
        add(add(a, b), c) == add(b, add(a, c)),
        add(a, 0) == a,
        add(0, a) == a,
        mul(0, a) == 0,
        mul(1, a) == a,
        mul(a, b) == mul(b, a),
        mul(k, add(a, b)) == add(mul(k, a), mul(k, b)),
        mul(add(j, k), a) == add(mul(j, a), mul(k, a)),
        mul(k, mul(j, a)) == mul(mul(k, j), a),
{
    assert(add(a, b) == add(b, a)) by (bit_vector);
    assert(add(add(a, b), c) == add(a, add(b, c))) by (bit_vector);
    assert(add(add(a, b), c) == add(b, add(a, c))) by (bit_vector);
    assert(add(a, 0) == a && add(0, a) == a && mul(0, a) == 0 && mul(1, a) == a) by (bit_vector);
    assert(mul(a, b) == mul(b, a)) by (bit_vector);
    assert(mul(k, add(a, b)) == add(mul(k, a), mul(k, b))) by (bit_vector);
    assert(mul(add(j, k), a) == add(mul(j, a), mul(k, a))) by (bit_vector);
    assert(mul(k, mul(j, a)) == mul(mul(k, j), a)) by (bit_vector);
}

/// Младшие байты ответа зависят только от младших байтов операндов.
pub proof fn lemma_low(size: u8, a: u64, b: u64)
    ensures
        trunc(size, add(trunc(size, a), trunc(size, b))) == trunc(size, add(a, b)),
        trunc(size, mul(trunc(size, a), trunc(size, b))) == trunc(size, mul(a, b)),
        trunc(size, trunc(size, a) & trunc(size, b)) == trunc(size, a & b),
        trunc(size, trunc(size, a) | trunc(size, b)) == trunc(size, a | b),
        trunc(size, trunc(size, a) ^ trunc(size, b)) == trunc(size, a ^ b),
        trunc(size, trunc(size, a)) == trunc(size, a),
{
    assert(forall|m: u64| m == 0xff || m == 0xffff || m == 0xffff_ffff ==> #[trigger] (a & m) & m == a & m) by (bit_vector);
    assert(add(a & 0xff, b & 0xff) & 0xff == add(a, b) & 0xff) by (bit_vector);
    assert(add(a & 0xffff, b & 0xffff) & 0xffff == add(a, b) & 0xffff) by (bit_vector);
    assert(add(a & 0xffff_ffff, b & 0xffff_ffff) & 0xffff_ffff == add(a, b) & 0xffff_ffff) by (bit_vector);
    assert(mul(a & 0xff, b & 0xff) & 0xff == mul(a, b) & 0xff) by (bit_vector);
    assert(mul(a & 0xffff, b & 0xffff) & 0xffff == mul(a, b) & 0xffff) by (bit_vector);
    assert(mul(a & 0xffff_ffff, b & 0xffff_ffff) & 0xffff_ffff == mul(a, b) & 0xffff_ffff) by (bit_vector);
    assert(((a & 0xff) & (b & 0xff)) & 0xff == (a & b) & 0xff && ((a & 0xff) | (b & 0xff)) & 0xff == (a | b) & 0xff && ((a & 0xff) ^ (b & 0xff)) & 0xff == (a ^ b) & 0xff) by (bit_vector);
    assert(((a & 0xffff) & (b & 0xffff)) & 0xffff == (a & b) & 0xffff && ((a & 0xffff) | (b & 0xffff)) & 0xffff == (a | b) & 0xffff && ((a & 0xffff) ^ (b & 0xffff)) & 0xffff == (a ^ b) & 0xffff) by (bit_vector);
    assert(((a & 0xffff_ffff) & (b & 0xffff_ffff)) & 0xffff_ffff == (a & b) & 0xffff_ffff && ((a & 0xffff_ffff) | (b & 0xffff_ffff)) & 0xffff_ffff == (a | b) & 0xffff_ffff
        && ((a & 0xffff_ffff) ^ (b & 0xffff_ffff)) & 0xffff_ffff == (a ^ b) & 0xffff_ffff) by (bit_vector);
}

pub open spec fn low_eq(size: u8, a: u64, b: u64) -> bool { trunc(size, a) == trunc(size, b) }

/// Равенство младших байтов сохраняют сложение, умножение и побитовые операции.
pub proof fn lemma_low_eq(size: u8, a: u64, b: u64, x: u64, y: u64)
    requires low_eq(size, a, x), low_eq(size, b, y),
    ensures low_eq(size, add(a, b), add(x, y)), low_eq(size, mul(a, b), mul(x, y)), low_eq(size, a & b, x & y), low_eq(size, a | b, x | y), low_eq(size, a ^ b, x ^ y),
{
    lemma_low(size, a, b);
    lemma_low(size, x, y);
}

pub proof fn lemma_nested(outer: u8, inner: u8, v: u64)
    ensures
        outer <= inner && is_size(outer) && is_size(inner) ==> trunc(outer, trunc(inner, v)) == trunc(outer, v) && trunc(outer, sext(inner, v)) == trunc(outer, v),
        inner <= outer && is_size(outer) && is_size(inner) ==> trunc(outer, trunc(inner, v)) == trunc(inner, v) && sext(outer, sext(inner, v)) == sext(inner, v),
        sext(outer, trunc(outer, v)) == sext(outer, v),
{
    assert((v & 0xffff) & 0xff == v & 0xff && (v & 0xffff_ffff) & 0xff == v & 0xff && (v & 0xffff_ffff) & 0xffff == v & 0xffff && (v & 0xff) & 0xff == v & 0xff && (v & 0xffff) & 0xffff == v & 0xffff && (v & 0xffff_ffff) & 0xffff_ffff == v & 0xffff_ffff) by (bit_vector);
    assert((v & 0xff) & 0xffff == v & 0xff && (v & 0xff) & 0xffff_ffff == v & 0xff && (v & 0xffff) & 0xffff_ffff == v & 0xffff) by (bit_vector);
    assert((v | 0xffff_ffff_ffff_ff00) & 0xff == v & 0xff && (v | 0xffff_ffff_ffff_0000) & 0xffff == v & 0xffff && (v | 0xffff_ffff_ffff_0000) & 0xff == v & 0xff
        && (v | 0xffff_ffff_0000_0000) & 0xffff_ffff == v & 0xffff_ffff && (v | 0xffff_ffff_0000_0000) & 0xffff == v & 0xffff && (v | 0xffff_ffff_0000_0000) & 0xff == v & 0xff) by (bit_vector);
    assert((v & 0xff) & 0x80 == v & 0x80 && (v & 0xffff) & 0x8000 == v & 0x8000 && (v & 0xffff_ffff) & 0x8000_0000 == v & 0x8000_0000) by (bit_vector);
    assert((v & 0xff) | 0xffff_ffff_ffff_ff00 == v | 0xffff_ffff_ffff_ff00 && (v & 0xffff) | 0xffff_ffff_ffff_0000 == v | 0xffff_ffff_ffff_0000 && (v & 0xffff_ffff) | 0xffff_ffff_0000_0000 == v | 0xffff_ffff_0000_0000) by (bit_vector);
    // Расширенное знаком ещё раз не меняется.
    assert(v & 0x80 != 0 ==> { let w = v | 0xffff_ffff_ffff_ff00; w & 0x80 != 0 && w & 0x8000 != 0 && w & 0x8000_0000 != 0 && w | 0xffff_ffff_ffff_ff00 == w && w | 0xffff_ffff_ffff_0000 == w && w | 0xffff_ffff_0000_0000 == w }) by (bit_vector);
    assert(v & 0x80 == 0 ==> { let w = v & 0xff; w & 0x80 == 0 && w & 0x8000 == 0 && w & 0x8000_0000 == 0 && w & 0xff == w && w & 0xffff == w && w & 0xffff_ffff == w }) by (bit_vector);
    assert(v & 0x8000 != 0 ==> { let w = v | 0xffff_ffff_ffff_0000; w & 0x8000 != 0 && w & 0x8000_0000 != 0 && w | 0xffff_ffff_ffff_0000 == w && w | 0xffff_ffff_0000_0000 == w }) by (bit_vector);
    assert(v & 0x8000 == 0 ==> { let w = v & 0xffff; w & 0x8000 == 0 && w & 0x8000_0000 == 0 && w & 0xffff == w && w & 0xffff_ffff == w }) by (bit_vector);
    assert(v & 0x8000_0000 != 0 ==> { let w = v | 0xffff_ffff_0000_0000; w & 0x8000_0000 != 0 && w | 0xffff_ffff_0000_0000 == w }) by (bit_vector);
    assert(v & 0x8000_0000 == 0 ==> { let w = v & 0xffff_ffff; w & 0x8000_0000 == 0 && w & 0xffff_ffff == w }) by (bit_vector);
}

pub open spec fn is_size(size: u8) -> bool { size == 1 || size == 2 || size == 4 || size == 8 }

/// Наибольшее число из size байтов.
pub fn mask(size: u8) -> (m: u64)
    ensures forall|v: u64| #[trigger] trunc(size, v) <= m, forall|v: u64| v <= m ==> #[trigger] trunc(size, v) == v,
{
    assert(forall|v: u64| #[trigger] (v & 0xff) <= 0xff) by (bit_vector);
    assert(forall|v: u64| #[trigger] (v & 0xffff) <= 0xffff) by (bit_vector);
    assert(forall|v: u64| #[trigger] (v & 0xffff_ffff) <= 0xffff_ffff) by (bit_vector);
    assert(forall|v: u64| v <= 0xff ==> #[trigger] (v & 0xff) == v) by (bit_vector);
    assert(forall|v: u64| v <= 0xffff ==> #[trigger] (v & 0xffff) == v) by (bit_vector);
    assert(forall|v: u64| v <= 0xffff_ffff ==> #[trigger] (v & 0xffff_ffff) == v) by (bit_vector);
    match size { 1 => 0xff, 2 => 0xffff, 4 => 0xffff_ffff, _ => 0xffff_ffff_ffff_ffff }
}

// ---------- Построение ----------

pub fn con(c: u64) -> (r: T) ensures *r == Term::C(c), forall|env: Env| #[trigger] eval(*r, env) == c { Rc::new(Term::C(c)) }
pub fn var(v: u32) -> (r: T) ensures *r == Term::V(v) { Rc::new(Term::V(v)) }

pub fn constant(t: &T) -> (c: Option<u64>)
    ensures match c { Some(c) => **t == Term::C(c) && forall|env: Env| #[trigger] eval(**t, env) == c, None => !(**t is C) },
{
    match &**t { Term::C(c) => Some(*c), _ => None }
}

fn link(k: u64, a: T, rest: T) -> (r: T)
    ensures forall|env: Env| #[trigger] eval(*r, env) == add(mul(k, eval(*a, env)), eval(*rest, env)),
{
    proof { assert forall|env: Env| true implies #[trigger] eval(*a, env) == eval(*a, env) && ({ let (x, y) = (eval(*a, env), eval(*rest, env)); mul(0, x) == 0 && add(0, y) == y && mul(1, x) == x && add(x, 0) == x }) by { lemma_sum(0, 0, eval(*a, env), 0, 0); lemma_sum(0, 0, eval(*rest, env), 0, 0); } }
    if k == 0 { return rest; }
    if k == 1 {
        if let Some(c) = constant(&rest) { if c == 0 { return a; } }
    }
    Rc::new(Term::Sum(k, a, rest))
}

pub open spec fn chain(t: Term) -> nat decreases t { match t { Term::C(_) => 0, Term::Sum(_, _, r) => 1 + chain(*r), _ => 1 } }

/// Первое звено суммы: множитель, слагаемое, остальное. None — константа.
pub fn head(t: &T) -> (r: Option<(u64, T, T)>)
    ensures match r {
        Some((k, a, rest)) => chain(*rest) < chain(**t) && forall|env: Env| #[trigger] eval(**t, env) == add(mul(k, eval(*a, env)), eval(*rest, env)),
        None => **t is C,
    },
{
    match &**t {
        Term::C(_) => None,
        Term::Sum(k, a, rest) => Some((*k, a.clone(), rest.clone())),
        _ => {
            proof { assert forall|env: Env| #[trigger] eval(**t, env) == add(mul(1, eval(**t, env)), 0) by { lemma_sum(0, 0, eval(**t, env), 0, 0); } }
            Some((1, t.clone(), con(0)))
        },
    }
}

pub fn mk_add(p: &T, q: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**p, env)] eval(*r, env) == add(eval(**p, env), eval(**q, env)),
    decreases chain(**p) + chain(**q),
{
    proof {
        assert forall|env: Env| true implies #[trigger] add(eval(**p, env), eval(**q, env)) == add(eval(**q, env), eval(**p, env)) by { lemma_sum(0, 0, eval(**p, env), eval(**q, env), 0); }
    }
    match (head(p), head(q)) {
        (None, None) => match (&**p, &**q) {
            (Term::C(a), Term::C(b)) => { proof { lemma_wrapping(*a, *b); } con(a.wrapping_add(*b)) },
            _ => { assert(false); con(0) },
        },
        (Some((k, a, rest)), None) => {
            let r = mk_add(&rest, q);
            proof { assert forall|env: Env| #[trigger] add(mul(k, eval(*a, env)), eval(*r, env)) == add(eval(**p, env), eval(**q, env)) by { lemma_sum(0, 0, mul(k, eval(*a, env)), eval(*rest, env), eval(**q, env)); } }
            link(k, a, r)
        },
        (None, Some((k, a, rest))) => {
            let r = mk_add(p, &rest);
            proof { assert forall|env: Env| #[trigger] add(mul(k, eval(*a, env)), eval(*r, env)) == add(eval(**p, env), eval(**q, env)) by {
                lemma_sum(0, 0, eval(**p, env), eval(**q, env), 0);
                lemma_sum(0, 0, eval(*rest, env), eval(**p, env), 0);
                lemma_sum(0, 0, mul(k, eval(*a, env)), eval(*rest, env), eval(**p, env));
            } }
            link(k, a, r)
        },
        (Some((k, a, u)), Some((j, b, v))) => {
            let c = order(&a, &b);
            if c == 0 {
                let r = mk_add(&u, &v);
                proof {
                    lemma_wrapping(k, j);
                    assert forall|env: Env| #[trigger] add(mul(add(k, j), eval(*a, env)), eval(*r, env)) == add(eval(**p, env), eval(**q, env)) by {
                        let (x, y, z) = (eval(*a, env), eval(*u, env), eval(*v, env));
                        assert(add(mul(add(k, j), x), add(y, z)) == add(add(mul(k, x), y), add(mul(j, x), z))) by (bit_vector);
                    }
                }
                link(k.wrapping_add(j), a, r)
            } else if c < 0 {
                let r = mk_add(&u, q);
                proof { assert forall|env: Env| #[trigger] add(mul(k, eval(*a, env)), eval(*r, env)) == add(eval(**p, env), eval(**q, env)) by { lemma_sum(0, 0, mul(k, eval(*a, env)), eval(*u, env), eval(**q, env)); } }
                link(k, a, r)
            } else {
                let r = mk_add(p, &v);
                proof { assert forall|env: Env| #[trigger] add(mul(j, eval(*b, env)), eval(*r, env)) == add(eval(**p, env), eval(**q, env)) by {
                    lemma_sum(0, 0, mul(j, eval(*b, env)), eval(**p, env), eval(*v, env));
                    lemma_sum(0, 0, eval(**p, env), mul(j, eval(*b, env)), eval(*v, env));
                } }
                link(j, b, r)
            }
        },
    }
}

pub fn mk_scale(k: u64, p: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**p, env)] eval(*r, env) == mul(k, eval(**p, env)),
    decreases chain(**p),
{
    match head(p) {
        None => match &**p {
            Term::C(c) => { proof { lemma_wrapping(k, *c); } con(k.wrapping_mul(*c)) },
            _ => { assert(false); con(0) },
        },
        Some((j, a, rest)) => {
            let r = mk_scale(k, &rest);
            proof {
                lemma_wrapping(k, j);
                assert forall|env: Env| #[trigger] add(mul(mul(k, j), eval(*a, env)), eval(*r, env)) == mul(k, eval(**p, env)) by {
                    lemma_sum(j, k, mul(j, eval(*a, env)), eval(*rest, env), 0);
                    lemma_sum(j, k, eval(*a, env), 0, 0);
                }
            }
            link(k.wrapping_mul(j), a, r)
        },
    }
}

pub fn mk_neg(p: &T) -> (r: T) ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**p, env)] eval(*r, env) == mul(0xffff_ffff_ffff_ffff, eval(**p, env)) { mk_scale(0xffff_ffff_ffff_ffff, p) }

pub fn mk_sub(p: &T, q: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**p, env)] eval(*r, env) == eval(**p, env).wrapping_sub(eval(**q, env)),
{
    proof { assert forall|env: Env| #[trigger] eval(**p, env).wrapping_sub(eval(**q, env)) == add(eval(**p, env), mul(0xffff_ffff_ffff_ffff, eval(**q, env))) by { lemma_wrapping(eval(**p, env), eval(**q, env)); } }
    let n = mk_neg(q);
    mk_add(p, &n)
}

/// !x = -x - 1.
pub fn mk_not(p: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**p, env)] eval(*r, env) == !eval(**p, env),
{
    let n = mk_neg(p);
    proof { assert forall|env: Env| #[trigger] add(mul(0xffff_ffff_ffff_ffff, eval(**p, env)), 0xffff_ffff_ffff_ffff) == !eval(**p, env) by {
        let x = eval(**p, env);
        assert(add(mul(0xffff_ffff_ffff_ffff, x), 0xffff_ffff_ffff_ffff) == !x) by (bit_vector);
    } }
    mk_add(&n, &con(0xffff_ffff_ffff_ffff))
}

pub fn raw(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    Rc::new(Term::B(op, size, a.clone(), b.clone()))
}

/// Для операций, которым порядок операндов безразличен.
fn sorted(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    requires forall|x: u64, y: u64| #[trigger] apply(op, size, x, y) == apply(op, size, y, x),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    if order(a, b) <= 0 { raw(op, size, a, b) } else { raw(op, size, b, a) }
}

pub fn mk_mul(a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == mul(eval(**a, env), eval(**b, env)),
{
    if let Some(k) = constant(a) { return mk_scale(k, b); }
    proof { assert forall|x: u64, y: u64| #[trigger] mul(x, y) == mul(y, x) by { lemma_sum(0, 0, x, y, 0); } }
    if let Some(k) = constant(b) { return mk_scale(k, a); }
    proof { assert forall|x: u64, y: u64| #[trigger] apply(BOp::Mul, 8, x, y) == apply(BOp::Mul, 8, y, x) by { lemma_sum(0, 0, x, y, 0); } }
    sorted(BOp::Mul, 8, a, b)
}

// ---------- Границы значения ----------

fn least(a: u64, b: u64) -> (r: u64) ensures r <= a, r <= b, r == a || r == b { if a < b { a } else { b } }

/// Верхняя граница значения терма.
pub fn limit(t: &Term) -> (m: u64)
    ensures forall|env: Env| #[trigger] eval(*t, env) <= m,
    decreases t,
{
    match t {
        Term::C(c) => *c,
        Term::Sum(k, a, rest) => {
            let (k, m, n) = (*k, limit(a), limit(rest));
            assert(k * m <= 0xffff_ffff_ffff_ffffu128 * 0xffff_ffff_ffff_ffffu128) by (nonlinear_arith) requires 0 <= k <= 0xffff_ffff_ffff_ffff, 0 <= m <= 0xffff_ffff_ffff_ffff;
            let most = k as u128 * m as u128 + n as u128;
            if most <= 0xffff_ffff_ffff_ffff {
                proof { assert forall|env: Env| #[trigger] eval(*t, env) <= most by {
                    let (x, y) = (eval(**a, env), eval(**rest, env));
                    assert(k * x <= k * m) by (nonlinear_arith) requires 0 <= x <= m, 0 <= k;
                    lemma_wrapping(k, x);
                    lemma_wrapping(mul(k, x), y);
                    vstd::arithmetic::div_mod::lemma_small_mod((k * x) as nat, 0x1_0000_0000_0000_0000);
                } }
                most as u64
            } else { 0xffff_ffff_ffff_ffff }
        },
        Term::U(UOp::Trunc, size, a) => {
            let m = limit(a);
            let k = mask(*size);
            proof { assert forall|env: Env| #[trigger] eval(*t, env) <= m && eval(*t, env) <= k by { let v = eval(**a, env); lemma_trunc_le(*size, v); } }
            least(k, m)
        },
        Term::B(BOp::And, _, a, b) => {
            let (m, n) = (limit(a), limit(b));
            proof { assert forall|env: Env| #[trigger] eval(*t, env) <= m && eval(*t, env) <= n by { let (x, y) = (eval(**a, env), eval(**b, env)); assert(x & y <= x && x & y <= y) by (bit_vector); } }
            least(m, n)
        },
        Term::B(BOp::Or, _, a, b) | Term::B(BOp::Xor, _, a, b) => {
            let (m, n) = (limit(a), limit(b));
            proof { assert forall|env: Env| (m <= 1 && n <= 1 ==> #[trigger] eval(*t, env) <= 1) && (m <= 0xff && n <= 0xff ==> eval(*t, env) <= 0xff) && (m <= 0xffff && n <= 0xffff ==> eval(*t, env) <= 0xffff) && (m <= 0xffff_ffff && n <= 0xffff_ffff ==> eval(*t, env) <= 0xffff_ffff) by {
                let (x, y) = (eval(**a, env), eval(**b, env));
                assert(x <= 1 && y <= 1 ==> x | y <= 1 && x ^ y <= 1) by (bit_vector);
                assert(x <= 0xff && y <= 0xff ==> x | y <= 0xff && x ^ y <= 0xff) by (bit_vector);
                assert(x <= 0xffff && y <= 0xffff ==> x | y <= 0xffff && x ^ y <= 0xffff) by (bit_vector);
                assert(x <= 0xffff_ffff && y <= 0xffff_ffff ==> x | y <= 0xffff_ffff && x ^ y <= 0xffff_ffff) by (bit_vector);
            } }
            if m <= 1 && n <= 1 { 1 } else if m <= 0xff && n <= 0xff { 0xff } else if m <= 0xffff && n <= 0xffff { 0xffff } else if m <= 0xffff_ffff && n <= 0xffff_ffff { 0xffff_ffff } else { 0xffff_ffff_ffff_ffff }
        },
        Term::B(BOp::Eq, ..) | Term::B(BOp::LtU, ..) | Term::B(BOp::LtS, ..) | Term::B(BOp::AddOvS, ..) | Term::B(BOp::AddOvU, ..) | Term::B(BOp::SubOvS, ..) | Term::B(BOp::MulOvS, ..) | Term::B(BOp::MulOvU, ..) => 1,
        Term::B(BOp::Shr, size, a, n) => {
            let k = mask(*size);
            proof { assert forall|env: Env| #[trigger] eval(*t, env) <= k by { lemma_shift_trunc(*size, eval(**a, env), eval(**n, env)); } }
            match &**n {
                Term::C(c0) => {
                    let m = least(limit(a), k);
                    let c = *c0 & count_mask(*size);
                    proof { assert forall|env: Env| #[trigger] eval(*t, env) <= lsr(m, c) by {
                        let x = trunc(*size, eval(**a, env));
                        assert(eval(**n, env) == *c0);
                        lemma_trunc_le(*size, eval(**a, env));
                        lemma_count(*size, *c0);
                        assert(c < 64 && x <= m ==> x >> c <= m >> c) by (bit_vector);
                    } }
                    lsr(m, c)
                },
                _ => k,
            }
        },
        Term::B(BOp::Shl, size, a, n) | Term::B(BOp::Sar, size, a, n) => {
            proof { assert forall|env: Env| #[trigger] eval(*t, env) == trunc(*size, eval(*t, env)) by { lemma_shift_trunc(*size, eval(**a, env), eval(**n, env)); } }
            mask(*size)
        },
        Term::B(BOp::DivS, size, a, b) | Term::B(BOp::DivU, size, a, b) | Term::B(BOp::RemS, size, a, b) | Term::B(BOp::RemU, size, a, b) => {
            proof { assert forall|env: Env| #[trigger] eval(*t, env) < modulus(*size) by {
                let x = match t { Term::B(BOp::DivS, ..) => quotient(sval(*size, eval(**a, env)), sval(*size, eval(**b, env))), Term::B(BOp::RemS, ..) => remainder(sval(*size, eval(**a, env)), sval(*size, eval(**b, env))),
                    Term::B(BOp::DivU, ..) => uval(*size, eval(**a, env)) / uval(*size, eval(**b, env)), _ => uval(*size, eval(**a, env)) % uval(*size, eval(**b, env)) };
                lemma_wrap_bound(*size, x);
            } }
            if let (Term::B(BOp::DivU, _, x, _), Term::C(c0)) = (t, &**b) {
                let (m, c) = (limit(x), trunc(*size, *c0));
                if c != 0 {
                    proof { assert forall|env: Env| #[trigger] eval(*t, env) <= m / c by {
                        let v = trunc(*size, eval(**a, env));
                        assert(eval(**b, env) == *c0);
                        lemma_trunc_le(*size, eval(**a, env));
                        vstd::arithmetic::div_mod::lemma_div_is_ordered(v as int, m as int, c as int);
                        assert(0 <= v as int / c as int <= v) by (nonlinear_arith) requires c >= 1, v >= 0;
                        lemma_trunc_bound(*size, eval(**a, env));
                        vstd::arithmetic::div_mod::lemma_small_mod((v as int / c as int) as nat, modulus(*size) as nat);
                    } }
                    return m / c;
                }
            }
            if *size == 1 || *size == 2 || *size == 4 { mask4(*size) } else { 0xffff_ffff_ffff_ffff }
        },
        _ => 0xffff_ffff_ffff_ffff,
    }
}

fn mask4(size: u8) -> (m: u64) requires size == 1 || size == 2 || size == 4, ensures m == modulus(size) - 1 { match size { 1 => 0xff, 2 => 0xffff, _ => 0xffff_ffff } }

pub proof fn lemma_count(size: u8, n: u64)
    ensures n & count_mask(size) <= count_mask(size), count_mask(size) < 64, n <= count_mask(size) ==> n & count_mask(size) == n,
{
    assert(n & 63 <= 63 && n & 31 <= 31 && (n <= 63 ==> n & 63 == n) && (n <= 31 ==> n & 31 == n)) by (bit_vector);
}

pub proof fn lemma_wrap_bound(size: u8, x: int) ensures 0 <= wrap(size, x) < modulus(size) { }

pub proof fn lemma_trunc_le(size: u8, v: u64) ensures trunc(size, v) <= v {
    assert(v & 0xff <= v && v & 0xffff <= v && v & 0xffff_ffff <= v) by (bit_vector);
}

} // verus!

// ---------- Упрощение ----------

verus! {

/// Обрезает множители и константы суммы, когда важны только младшие size байтов.
fn reduce(size: u8, t: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] low_eq(size, eval(*r, env), eval(**t, env)),
    decreases **t,
{
    match &**t {
        Term::C(c) => { proof { lemma_low(size, *c, 0); } con(trunc(size, *c)) },
        Term::Sum(k, a, rest) => {
            let r = reduce(size, rest);
            let j = trunc(size, *k);
            let l = link(j, a.clone(), r);
            proof { assert forall|env: Env| low_eq(size, #[trigger] eval(*l, env), eval(**t, env)) by {
                lemma_low(size, *k, 0);
                lemma_low_eq(size, j, eval(**a, env), *k, eval(**a, env));
                lemma_low_eq(size, mul(j, eval(**a, env)), eval(*r, env), mul(*k, eval(**a, env)), eval(**rest, env));
            } }
            l
        },
        _ => t.clone(),
    }
}

/// Терм попроще с теми же младшими байтами: внутренние обрезания и расширения не нужны.
fn strip(size: u8, t: &T, fuel: usize) -> (r: T)
    requires is_size(size),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] low_eq(size, eval(*r, env), eval(**t, env)),
    decreases fuel, 1nat,
{
    if fuel == 0 { return t.clone(); }
    match &**t {
        Term::Sum(k, a, rest) => {
            let a1 = strip(size, a, fuel - 1);
            let rest1 = strip(size, rest, fuel - 1);
            let part = mk_scale(*k, &a1);
            let r = mk_add(&part, &rest1);
            proof { assert forall|env: Env| low_eq(size, #[trigger] eval(*r, env), eval(**t, env)) by {
                lemma_low_eq(size, *k, eval(*a1, env), *k, eval(**a, env));
                lemma_low_eq(size, mul(*k, eval(*a1, env)), eval(*rest1, env), mul(*k, eval(**a, env)), eval(**rest, env));
                assert(eval(*part, env) == mul(*k, eval(*a1, env)));
            } }
            reduce(size, &r)
        },
        Term::U(op, inner, a) => if size <= *inner && (*inner == 1 || *inner == 2 || *inner == 4 || *inner == 8) {
            let r = strip(size, a, fuel - 1);
            proof { assert forall|env: Env| low_eq(size, #[trigger] eval(*r, env), eval(**t, env)) by { lemma_nested(size, *inner, eval(**a, env)); } }
            r
        } else { t.clone() },
        Term::B(op, s, a, b) => {
            if *op != BOp::And && *op != BOp::Or && *op != BOp::Xor && *op != BOp::Mul { return t.clone(); }
            let a1 = strip(size, a, fuel - 1);
            let b1 = strip(size, b, fuel - 1);
            proof { assert forall|env: Env| #![trigger eval(*a1, env)] low_eq(size, apply(*op, *s, eval(*a1, env), eval(*b1, env)), eval(**t, env)) by { lemma_low_eq(size, eval(*a1, env), eval(*b1, env), eval(**a, env), eval(**b, env)); } }
            match op {
                BOp::Mul => { let r = mk_mul(&a1, &b1); reduce(size, &r) },
                BOp::Xor => {
                    // xor со всеми единицами — отрицание.
                    if let Some(c) = constant(&b1) {
                        if c == trunc(size, 0xffff_ffff_ffff_ffff) {
                            let r = mk_not(&a1);
                            proof { assert forall|env: Env| low_eq(size, #[trigger] eval(*r, env), eval(**t, env)) by {
                                let (x, y) = (eval(*a1, env), 0xffff_ffff_ffff_ffffu64);
                                assert(!x == x ^ y) by (bit_vector) requires y == 0xffff_ffff_ffff_ffffu64;
                                lemma_low(size, y, 0);
                                lemma_low_eq(size, x, c, x, y);
                            } }
                            return reduce(size, &r);
                        }
                    }
                    raw(BOp::Xor, 8, &a1, &b1)
                },
                _ => raw(*op, 8, &a1, &b1),
            }
        },
        _ => reduce(size, t),
    }
}

const DEEP: usize = 200;

/// Младшие size байтов терма.
pub fn mk_trunc(size: u8, t: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] eval(*r, env) == trunc(size, eval(**t, env)),
{
    if size != 1 && size != 2 && size != 4 { return t.clone(); }
    let s = strip(size, t, DEEP);
    let q = reduce(size, &s);
    if limit(&q) <= mask(size) { return q; }
    Rc::new(Term::U(UOp::Trunc, size, q))
}

/// Операнд, у которого важны только младшие size байтов.
pub fn operand(size: u8, t: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] low_eq(size, eval(*r, env), eval(**t, env)),
{
    if size != 1 && size != 2 && size != 4 { return t.clone(); }
    let s = strip(size, t, DEEP);
    reduce(size, &s)
}

/// Наибольшее положительное число со знаком.
fn mask_s(size: u8) -> (m: u64)
    ensures forall|v: u64| v <= m ==> #[trigger] sext(size, v) == v, m < 0x8000_0000_0000_0000,
{
    assert(forall|v: u64| v <= 0x7f ==> #[trigger] (v & 0x80) == 0 && v & 0xff == v) by (bit_vector);
    assert(forall|v: u64| v <= 0x7fff ==> #[trigger] (v & 0x8000) == 0 && v & 0xffff == v) by (bit_vector);
    assert(forall|v: u64| v <= 0x7fff_ffff ==> #[trigger] (v & 0x8000_0000) == 0 && v & 0xffff_ffff == v) by (bit_vector);
    match size { 1 => 0x7f, 2 => 0x7fff, 4 => 0x7fff_ffff, _ => 0x7fff_ffff_ffff_ffff }
}

/// Младшие size байтов, расширенные знаком.
pub fn mk_sext(size: u8, t: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] eval(*r, env) == sext(size, eval(**t, env)),
{
    if size != 1 && size != 2 && size != 4 { return t.clone(); }
    let q = operand(size, t);
    proof { assert forall|env: Env| #[trigger] sext(size, eval(*q, env)) == sext(size, eval(**t, env)) by {
        lemma_nested(size, size, eval(*q, env));
        lemma_nested(size, size, eval(**t, env));
    } }
    if limit(&q) <= mask_s(size) {
        proof { assert forall|env: Env| #[trigger] eval(*q, env) == sext(size, eval(*q, env)) by { } }
        return q;
    }
    match &*q {
        Term::C(c) => return con(sext(size, *c)),
        Term::U(UOp::Sext, inner, a) => if *inner <= size && (*inner == 1 || *inner == 2 || *inner == 4) {
            proof { assert forall|env: Env| #[trigger] eval(*q, env) == sext(size, eval(*q, env)) by { lemma_nested(size, *inner, eval(**a, env)); } }
            return q;
        },
        _ => {},
    }
    Rc::new(Term::U(UOp::Sext, size, q))
}

/// Наименьший размер, в который помещается маска.
fn size_for(m: u64) -> (size: u8) ensures is_size(size), trunc(size, m) == m {
    let _ = (mask(1), mask(2), mask(4));
    assert(trunc(1, m) <= 0xff && (m <= 0xff ==> m & 0xff == m) && (m <= 0xffff ==> m & 0xffff == m) && (m <= 0xffff_ffff ==> m & 0xffff_ffff == m)) by { assert((m & 0xff) <= 0xff && (m <= 0xff ==> m & 0xff == m) && (m <= 0xffff ==> m & 0xffff == m) && (m <= 0xffff_ffff ==> m & 0xffff_ffff == m)) by (bit_vector); }
    if m <= 0xff { 1 } else if m <= 0xffff { 2 } else if m <= 0xffff_ffff { 4 } else { 8 }
}

/// t & m.
fn mk_mask(t: &T, m: u64) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] eval(*r, env) == eval(**t, env) & m,
{
    proof { assert forall|x: u64| #![trigger x & m] x & 0 == 0 && x & 0xff == trunc(1, x) && x & 0xffff == trunc(2, x) && x & 0xffff_ffff == trunc(4, x) && x & 0xffff_ffff_ffff_ffff == x && (m & add(m, 1) == 0 && x <= m ==> x & m == x) by {
        assert(x & 0 == 0 && x & 0xffff_ffff_ffff_ffff == x && (m & add(m, 1) == 0 && x <= m ==> x & m == x)) by (bit_vector);
    } }
    if m == 0 { return con(0); }
    if m == 0xff { return mk_trunc(1, t); }
    if m == 0xffff { return mk_trunc(2, t); }
    if m == 0xffff_ffff { return mk_trunc(4, t); }
    if m == 0xffff_ffff_ffff_ffff { return t.clone(); }
    proof { lemma_wrapping(m, 1); }
    let size = size_for(m);
    let q = operand(size, t);
    proof { assert forall|env: Env| #[trigger] eval(*q, env) & m == eval(**t, env) & m by {
        let (x, y) = (eval(*q, env), eval(**t, env));
        assert(m & 0xff == m && x & 0xff == y & 0xff ==> x & m == y & m) by (bit_vector);
        assert(m & 0xffff == m && x & 0xffff == y & 0xffff ==> x & m == y & m) by (bit_vector);
        assert(m & 0xffff_ffff == m && x & 0xffff_ffff == y & 0xffff_ffff ==> x & m == y & m) by (bit_vector);
    } }
    if m & m.wrapping_add(1) == 0 && limit(&q) <= m { return q; }
    match &*q {
        Term::C(c) => return con(*c & m),
        Term::B(BOp::And, _, a, b) => if let Some(n) = constant(b) {
            proof { assert forall|env: Env| #[trigger] eval(*q, env) & m == eval(**a, env) & (n & m) by { let x = eval(**a, env); assert(eval(**b, env) == n); assert(eval(*q, env) == x & n); assert((x & n) & m == x & (n & m)) by (bit_vector); } }
            if n & m == 0 {
                proof { assert forall|x: u64| #[trigger] (x & 0) == 0 by { assert(x & 0 == 0) by (bit_vector); } }
                return con(0);
            }
            let c = con(n & m);
            return raw(BOp::And, 8, a, &c);
        },
        _ => {},
    }
    raw(BOp::And, 8, &q, &con(m))
}

pub fn mk_and(a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == eval(**a, env) & eval(**b, env),
{
    proof { assert forall|x: u64, y: u64| #[trigger] (x & y) == y & x && x & x == x by { assert(x & y == y & x && x & x == x) by (bit_vector); } }
    if let Some(m) = constant(b) { return mk_mask(a, m); }
    if let Some(m) = constant(a) { return mk_mask(b, m); }
    if same(a, b) { return a.clone(); }
    proof { assert forall|x: u64, y: u64| #[trigger] apply(BOp::And, 8, x, y) == apply(BOp::And, 8, y, x) by { assert(x & y == y & x); } }
    sorted(BOp::And, 8, a, b)
}

pub fn mk_or(a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == eval(**a, env) | eval(**b, env),
{
    proof { assert forall|x: u64, y: u64| #[trigger] (x | y) == y | x && x | x == x && x | 0 == x by { assert(x | y == y | x && x | x == x && x | 0 == x) by (bit_vector); } }
    match (constant(a), constant(b)) {
        (Some(x), Some(y)) => return con(x | y),
        (Some(x), None) => if x == 0 { return b.clone(); } else { return raw(BOp::Or, 8, b, a); },
        (None, Some(y)) => if y == 0 { return a.clone(); } else { return raw(BOp::Or, 8, a, b); },
        _ => {},
    }
    if same(a, b) { return a.clone(); }
    proof { assert forall|x: u64, y: u64| #[trigger] apply(BOp::Or, 8, x, y) == apply(BOp::Or, 8, y, x) by { assert(x | y == y | x); } }
    sorted(BOp::Or, 8, a, b)
}

pub fn mk_xor(a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == eval(**a, env) ^ eval(**b, env),
{
    proof { assert forall|x: u64, y: u64| #[trigger] (x ^ y) == y ^ x && x ^ x == 0 && x ^ 0 == x && x ^ 0xffff_ffff_ffff_ffff == !x by { assert(x ^ y == y ^ x && x ^ x == 0 && x ^ 0 == x && x ^ 0xffff_ffff_ffff_ffff == !x) by (bit_vector); } }
    match (constant(a), constant(b)) {
        (Some(x), Some(y)) => return con(x ^ y),
        (Some(x), None) => if x == 0 { return b.clone(); } else if x == 0xffff_ffff_ffff_ffff { return mk_not(b); } else { return raw(BOp::Xor, 8, b, a); },
        (None, Some(y)) => if y == 0 { return a.clone(); } else if y == 0xffff_ffff_ffff_ffff { return mk_not(a); } else { return raw(BOp::Xor, 8, a, b); },
        _ => {},
    }
    if same(a, b) { return con(0); }
    proof { assert forall|x: u64, y: u64| #[trigger] apply(BOp::Xor, 8, x, y) == apply(BOp::Xor, 8, y, x) by { assert(x ^ y == y ^ x); } }
    sorted(BOp::Xor, 8, a, b)
}

// ---------- Сдвиги ----------

/// Счётчик: важны только биты маски.
fn mk_count(size: u8, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**n, env)] eval(*r, env) & count_mask(size) == eval(**n, env) & count_mask(size),
{
    let m = count_mask(size);
    let q = operand(1, n);
    proof { assert forall|env: Env| #[trigger] eval(*q, env) & m == eval(**n, env) & m by {
        let (x, y) = (eval(*q, env), eval(**n, env));
        assert(x & 0xff == y & 0xff ==> x & 63 == y & 63 && x & 31 == y & 31) by (bit_vector);
    } }
    match &*q {
        Term::C(c) => {
            let c = *c;
            proof { assert((c & 63) & 63 == c & 63 && (c & 31) & 31 == c & 31) by (bit_vector); }
            con(c & m)
        },
        Term::B(BOp::And, _, a, b) => match constant(b) {
            Some(k) => if k & m == m {
                proof { assert forall|env: Env| #[trigger] eval(**a, env) & m == eval(*q, env) & m by { let x = eval(**a, env); assert(eval(**b, env) == k); assert(eval(*q, env) == x & k); assert(k & m == m ==> (x & k) & m == x & m) by (bit_vector); } }
                a.clone()
            } else { q },
            None => q,
        },
        _ => q,
    }
}

proof fn lemma_shl_is_mul(v: u64, k: u64)
    requires k < 64,
    ensures lsl(v, k) == mul(lsl(1, k), v),
{
    assert(k < 64 ==> v << k == mul(1u64 << k, v)) by (bit_vector);
}

pub proof fn lemma_shl_low(size: u8, a: u64, b: u64, n: u64)
    requires low_eq(size, a, b),
    ensures shl(size, a, n) == shl(size, b, n), shr(size, a, n) == shr(size, b, n), sar(size, a, n) == sar(size, b, n),
{
    let k = n & count_mask(size);
    lemma_count(size, n);
    lemma_shl_is_mul(a, k);
    lemma_shl_is_mul(b, k);
    lemma_low_eq(size, lsl(1, k), a, lsl(1, k), b);
    lemma_nested(size, size, a);
    lemma_nested(size, size, b);
}

pub fn mk_shl(size: u8, a: &T, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == shl(size, eval(**a, env), eval(**n, env)),
{
    let n1 = mk_count(size, n);
    let a1 = operand(size, a);
    proof { assert forall|env: Env| #[trigger] shl(size, eval(*a1, env), eval(*n1, env)) == shl(size, eval(**a, env), eval(**n, env)) by { lemma_shl_low(size, eval(*a1, env), eval(**a, env), eval(*n1, env)); } }
    if let Some(c) = constant(&n1) {
        let k = c & count_mask(size);
        let s = mk_scale(lsl(1, k), &a1);
        proof { assert forall|env: Env| #[trigger] eval(*s, env) == lsl(eval(*a1, env), k) by { lemma_count(size, c); lemma_shl_is_mul(eval(*a1, env), k); } }
        let r = mk_trunc(size, &s);
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == shl(size, eval(**a, env), eval(**n, env)) by {
            assert(eval(*n1, env) == c);
            assert(shl(size, eval(*a1, env), eval(*n1, env)) == shl(size, eval(**a, env), eval(**n, env)));
        } }
        return r;
    }
    if let Some(0) = constant(&a1) {
        let r = con(0);
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == shl(size, eval(**a, env), eval(**n, env)) by { let k = eval(*n1, env) & count_mask(size); lemma_count(size, eval(*n1, env)); assert(k < 64 ==> 0u64 << k == 0) by (bit_vector); assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0) by (bit_vector); assert(shl(size, eval(*a1, env), eval(*n1, env)) == 0); } }
        return r;
    }
    raw(BOp::Shl, size, &a1, &n1)
}

/// Логический сдвиг на константу k, которая меньше ширины.
fn shr_const(size: u8, a: &T, k: u64) -> (r: T)
    requires k <= count_mask(size), is_size(size),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == lsr(trunc(size, eval(**a, env)), k),
{
    proof { assert(count_mask(size) < 64); }
    let t = mk_trunc(size, a);
    if k == 0 {
        proof { assert forall|x: u64| #[trigger] lsr(x, 0) == x by { assert(x >> 0 == x) by (bit_vector); } }
        return t;
    }
    let m = limit(&t);
    if lsr(m, k) == 0 {
        proof { assert forall|env: Env| #[trigger] eval(*t, env) <= m implies lsr(eval(*t, env), k) == 0 by { let x = eval(*t, env); assert(x <= m && k < 64 && m >> k == 0 ==> x >> k == 0) by (bit_vector); } }
        return con(0);
    }
    match &*t {
        Term::C(c) => return con(lsr(*c, k)),
        Term::B(BOp::Shr, s, x, n) => if let Some(j) = constant(n) {
            // Два сдвига подряд — один.
            if j <= count_mask(*s) && j + k <= count_mask(*s) {
                let c = con(j + k);
                let r = raw(BOp::Shr, *s, x, &c);
                proof { assert forall|env: Env| #[trigger] eval(*r, env) == lsr(eval(*t, env), k) by {
                    let y = trunc(*s, eval(**x, env));
                    assert(eval(**n, env) == j);
                    assert(eval(*c, env) == j + k);
                    lemma_count(*s, j);
                    lemma_count(*s, (j + k) as u64);
                    let sum = (j + k) as u64;
                    assert(j < 64 && k < 64 && sum < 64 && sum == j + k ==> (y >> j) >> k == y >> sum) by (bit_vector);
                } }
                return r;
            }
        },
        _ => {},
    }
    if limit(&t) <= mask(4) && k <= 31 {
        // Одинаковые числа сдвигаются одинаково в 4 и 8 байтах; пишем как 4.
        let a1 = operand(4, &t);
        let r = raw(BOp::Shr, 4, &a1, &con(k));
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == lsr(eval(*t, env), k) by { lemma_count(4, k); assert(trunc(4, eval(*t, env)) == eval(*t, env)); } }
        return r;
    }
    let a1 = operand(size, &t);
    let r = raw(BOp::Shr, size, &a1, &con(k));
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == lsr(eval(*t, env), k) by { lemma_count(size, k); lemma_low(size, eval(**a, env), 0); } }
    r
}

pub fn mk_shr(size: u8, a: &T, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == shr(size, eval(**a, env), eval(**n, env)),
{
    let n1 = mk_count(size, n);
    if size == 1 || size == 2 || size == 4 || size == 8 {
        if let Some(c) = constant(&n1) {
            proof { lemma_count(size, c); }
            return shr_const(size, a, c & count_mask(size));
        }
    }
    let a1 = operand(size, a);
    proof { assert forall|env: Env| #[trigger] shr(size, eval(*a1, env), eval(*n1, env)) == shr(size, eval(**a, env), eval(**n, env)) by { lemma_shl_low(size, eval(*a1, env), eval(**a, env), eval(*n1, env)); } }
    raw(BOp::Shr, size, &a1, &n1)
}

pub fn mk_sar(size: u8, a: &T, n: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == sar(size, eval(**a, env), eval(**n, env)),
{
    let n1 = mk_count(size, n);
    let a1 = operand(size, a);
    proof { assert forall|env: Env| #[trigger] sar(size, eval(*a1, env), eval(*n1, env)) == sar(size, eval(**a, env), eval(**n, env)) by { lemma_shl_low(size, eval(*a1, env), eval(**a, env), eval(*n1, env)); } }
    if let Some(c) = constant(&n1) {
        let k = c & count_mask(size);
        proof { lemma_count(size, c); }
        if let Some(v) = constant(&a1) { return con(sar(size, v, c)); }
        if k == 0 {
            let r = mk_trunc(size, &a1);
            proof { assert forall|env: Env| #[trigger] trunc(size, eval(*a1, env)) == sar(size, eval(*a1, env), c) by { lemma_count(size, 0); lemma_sar_zero(size, eval(*a1, env)); } }
            return r;
        }
        if let Term::B(BOp::Sar, s, x, m) = &*a1 {
            if let Some(j) = constant(m) {
                if *s == size && j <= count_mask(size) && j + k <= count_mask(size) {
                    let sum = con(j + k);
                    let r = raw(BOp::Sar, size, x, &sum);
                    proof { assert forall|env: Env| #[trigger] eval(*r, env) == sar(size, eval(*a1, env), c) by { assert(eval(**m, env) == j); assert(eval(*sum, env) == j + k); lemma_count(size, j); lemma_count(size, k); lemma_count(size, (j + k) as u64); lemma_sar_twice(size, eval(**x, env), j, k); } }
                    return r;
                }
            }
        }
    }
    if let Some(0) = constant(&a1) {
        let r = con(0);
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == sar(size, eval(**a, env), eval(**n, env)) by {
            let k = eval(*n1, env) & count_mask(size);
            lemma_count(size, eval(*n1, env));
            assert(k < 64 ==> 0u64 >> k == 0 && 0u64 | 0 == 0) by (bit_vector);
            assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0 && 0u64 & 0x80 == 0 && 0u64 & 0x8000 == 0 && 0u64 & 0x8000_0000 == 0 && 0u64 & 0x8000_0000_0000_0000 == 0) by (bit_vector);
            assert(sar(size, eval(*a1, env), eval(*n1, env)) == 0);
        } }
        return r;
    }
    raw(BOp::Sar, size, &a1, &n1)
}

pub proof fn lemma_sar_zero(size: u8, v: u64)
    ensures sar(size, v, 0) == trunc(size, v),
{
    let w = sext(size, v);
    lemma_count(size, 0);
    assert(w >> 0 == w && !(0xffff_ffff_ffff_ffffu64 >> 0) == 0 && w | 0 == w) by (bit_vector);
    if is_size(size) { lemma_nested(size, size, v); }
}

proof fn lemma_sar_twice(size: u8, v: u64, j: u64, k: u64)
    requires j + k <= count_mask(size),
    ensures sar(size, sar(size, v, j), k) == sar(size, v, (j + k) as u64),
{
    let sum = (j + k) as u64;
    lemma_count(size, j);
    lemma_count(size, k);
    lemma_count(size, sum);
    let w = sext(size, v);
    let one = lsr(w, j) | (if negative(8, w) { !lsr(0xffff_ffff_ffff_ffff, j) } else { 0u64 });
    let ones = 0xffff_ffff_ffff_ffffu64;
    let top = 0x8000_0000_0000_0000u64;
    // Знаковый сдвиг расширенного числа остаётся расширенным.
    assert(sext(size, trunc(size, one)) == one) by {
        assert(j < 64 && w & top != 0 && w | 0xffff_ffff_ffff_ff80 == w ==> { let o = (w >> j) | !(ones >> j); o & 0x80 != 0 && o | 0xffff_ffff_ffff_ff00 == o && (o & 0xff) & 0x80 != 0 && (o & 0xff) | 0xffff_ffff_ffff_ff00 == o }) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64, top == 0x8000_0000_0000_0000u64;
        assert(j < 64 && w <= 0x7f ==> { let o = (w >> j) | 0; (o & 0xff) & 0x80 == 0 && (o & 0xff) & 0xff == o }) by (bit_vector);
        assert(j < 64 && w & top != 0 && w | 0xffff_ffff_ffff_8000 == w ==> { let o = (w >> j) | !(ones >> j); (o & 0xffff) & 0x8000 != 0 && (o & 0xffff) | 0xffff_ffff_ffff_0000 == o }) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64, top == 0x8000_0000_0000_0000u64;
        assert(j < 64 && w <= 0x7fff ==> { let o = (w >> j) | 0; (o & 0xffff) & 0x8000 == 0 && (o & 0xffff) & 0xffff == o }) by (bit_vector);
        assert(j < 64 && w & top != 0 && w | 0xffff_ffff_8000_0000 == w ==> { let o = (w >> j) | !(ones >> j); (o & 0xffff_ffff) & 0x8000_0000 != 0 && (o & 0xffff_ffff) | 0xffff_ffff_0000_0000 == o }) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64, top == 0x8000_0000_0000_0000u64;
        assert(j < 64 && w <= 0x7fff_ffff ==> { let o = (w >> j) | 0; (o & 0xffff_ffff) & 0x8000_0000 == 0 && (o & 0xffff_ffff) & 0xffff_ffff == o }) by (bit_vector);
        assert(v & 0x80 != 0 ==> (v | 0xffff_ffff_ffff_ff00) & top != 0 && (v | 0xffff_ffff_ffff_ff00) | 0xffff_ffff_ffff_ff80 == v | 0xffff_ffff_ffff_ff00) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
        assert(v & 0x80 == 0 ==> v & 0xff <= 0x7f && (v & 0xff) & top == 0) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
        assert(v & 0x8000 != 0 ==> (v | 0xffff_ffff_ffff_0000) & top != 0 && (v | 0xffff_ffff_ffff_0000) | 0xffff_ffff_ffff_8000 == v | 0xffff_ffff_ffff_0000) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
        assert(v & 0x8000 == 0 ==> v & 0xffff <= 0x7fff && (v & 0xffff) & top == 0) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
        assert(v & 0x8000_0000 != 0 ==> (v | 0xffff_ffff_0000_0000) & top != 0 && (v | 0xffff_ffff_0000_0000) | 0xffff_ffff_8000_0000 == v | 0xffff_ffff_0000_0000) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
        assert(v & 0x8000_0000 == 0 ==> v & 0xffff_ffff <= 0x7fff_ffff && (v & 0xffff_ffff) & top == 0) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
    }
    assert(j < 64 && k < 64 && sum < 64 && sum == j + k && w & top != 0 ==> { let o = (w >> j) | !(ones >> j); o & top != 0 && (o >> k) | !(ones >> k) == (w >> sum) | !(ones >> sum) }) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64, top == 0x8000_0000_0000_0000u64;
    assert(j < 64 && k < 64 && sum < 64 && sum == j + k && w & top == 0 ==> { let o = (w >> j) | 0; o & top == 0 && (o >> k) | 0 == (w >> sum) | 0 }) by (bit_vector) requires top == 0x8000_0000_0000_0000u64;
}

} // verus!

// ---------- Сравнения и деление ----------

verus! {

/// Терм со значением 0 или 1.
pub fn is_bool(t: &T) -> (r: bool)
    ensures r ==> forall|env: Env| #[trigger] eval(**t, env) <= 1,
{
    limit(t) <= 1
}

proof fn lemma_eq(size: u8, a: u64, b: u64)
    ensures
        eq_w(size, a, b) == (trunc(size, a) == trunc(size, b)),
        eq_w(8, trunc(size, a), trunc(size, b)) == eq_w(size, a, b),
        lt_u(8, trunc(size, a), trunc(size, b)) == lt_u(size, a, b),
        lt_s(8, sext(size, a), sext(size, b)) == lt_s(size, a, b),
        sval(8, sext(size, a)) == sval(size, a),
{
    lemma_sval_sext(size, a);
    lemma_sval_sext(size, b);
}

pub proof fn lemma_sval_sext(size: u8, v: u64)
    ensures sval(8, sext(size, v)) == sval(size, v),
{
    assert(v & 0x80 != 0 ==> v & 0xff >= 0x80 && (v | 0xffff_ffff_ffff_ff00) - (v & 0xff) == 0xffff_ffff_ffff_ff00) by (bit_vector);
    assert(v & 0x80 == 0 ==> v & 0xff < 0x80) by (bit_vector);
    assert(v & 0x8000 != 0 ==> v & 0xffff >= 0x8000 && (v | 0xffff_ffff_ffff_0000) - (v & 0xffff) == 0xffff_ffff_ffff_0000) by (bit_vector);
    assert(v & 0x8000 == 0 ==> v & 0xffff < 0x8000) by (bit_vector);
    assert(v & 0x8000_0000 != 0 ==> v & 0xffff_ffff >= 0x8000_0000 && (v | 0xffff_ffff_0000_0000) - (v & 0xffff_ffff) == 0xffff_ffff_0000_0000) by (bit_vector);
    assert(v & 0x8000_0000 == 0 ==> v & 0xffff_ffff < 0x8000_0000) by (bit_vector);
}

/// 1, если t = 0, иначе 0. Для условий это отрицание.
pub fn mk_zero(t: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**t, env)] eval(*r, env) == flag(eval(**t, env) == 0),
{
    match &**t {
        Term::C(c) => return con(flag(*c == 0)),
        Term::B(BOp::Eq, size, a, z) => if let Some(c) = constant(z) {
            if c == 0 && *size == 8 && is_bool(a) {
                proof { assert forall|env: Env| #[trigger] eval(**a, env) == flag(eval(**t, env) == 0) by { assert(eval(**z, env) == 0); assert(eval(**a, env) <= 1); } }
                return a.clone();
            }
        },
        _ => {},
    }
    raw(BOp::Eq, 8, t, &con(0))
}

/// Терм не бывает равен c.
fn never(t: &T, c: u64) -> (r: bool)
    ensures r ==> forall|env: Env| #[trigger] eval(**t, env) != c,
{
    if c > limit(t) { return true; }
    if let Term::U(UOp::Sext, size, a) = &**t {
        let size = *size;
        if (size == 1 || size == 2 || size == 4) && sext(size, c) != c {
            proof { assert forall|env: Env| #[trigger] eval(**t, env) != c by { lemma_nested(size, size, eval(**a, env)); } }
            return true;
        }
    }
    false
}

pub fn mk_eq(size: u8, a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == flag(eq_w(size, eval(**a, env), eval(**b, env))),
{
    let x = mk_trunc(size, a);
    let y = mk_trunc(size, b);
    let r = match (constant(&x), constant(&y)) {
        (Some(c), Some(d)) => con(flag(c == d)),
        (Some(c), None) => if c == 0 { mk_zero(&y) } else if never(&y, c) { con(0) } else { raw(BOp::Eq, 8, &y, &x) },
        (None, Some(d)) => if d == 0 { mk_zero(&x) } else if never(&x, d) { con(0) } else { raw(BOp::Eq, 8, &x, &y) },
        _ => if same(&x, &y) { con(1) } else { sorted(BOp::Eq, 8, &x, &y) },
    };
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == flag(eq_w(size, eval(**a, env), eval(**b, env))) by {
        assert(eval(*x, env) == trunc(size, eval(**a, env)) && eval(*y, env) == trunc(size, eval(**b, env)));
    } }
    r
}

pub fn mk_lt_u(size: u8, a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == flag(lt_u(size, eval(**a, env), eval(**b, env))),
{
    let x = mk_trunc(size, a);
    let y = mk_trunc(size, b);
    let (m, n) = (limit(&x), limit(&y));
    let r = match (constant(&x), constant(&y)) {
        (Some(c), Some(d)) => con(flag(c < d)),
        // 0 < y — это y != 0.
        (Some(c), None) => if c == 0 { let z = mk_zero(&y); mk_zero(&z) } else if c >= n { con(0) } else { raw(BOp::LtU, 8, &x, &y) },
        (None, Some(d)) => if d == 0 { con(0) } else if d == 1 { mk_zero(&x) } else if m < d { con(1) } else { raw(BOp::LtU, 8, &x, &y) },
        _ => if same(&x, &y) { con(0) } else { raw(BOp::LtU, 8, &x, &y) },
    };
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == flag(lt_u(size, eval(**a, env), eval(**b, env))) by {
        assert(eval(*x, env) == trunc(size, eval(**a, env)) && eval(*y, env) == trunc(size, eval(**b, env)));
        assert(eval(*x, env) <= m && eval(*y, env) <= n);
    } }
    r
}

pub fn mk_lt_s(size: u8, a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == flag(lt_s(size, eval(**a, env), eval(**b, env))),
{
    let x = mk_sext(size, a);
    let y = mk_sext(size, b);
    let (m, n) = (limit(&x), limit(&y));
    let r = if m <= 0x7fff_ffff_ffff_ffff && n <= 0x7fff_ffff_ffff_ffff {
        mk_lt_u(8, &x, &y)
    } else {
        match (constant(&x), constant(&y)) {
            (Some(c), Some(d)) => con(flag(lt_s_x(8, c, d))),
            _ => if same(&x, &y) { con(0) } else { raw(BOp::LtS, 8, &x, &y) },
        }
    };
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == flag(lt_s(size, eval(**a, env), eval(**b, env))) by {
        assert(eval(*x, env) == sext(size, eval(**a, env)) && eval(*y, env) == sext(size, eval(**b, env)));
        assert(eval(*x, env) <= m && eval(*y, env) <= n);
        lemma_eq(size, eval(**a, env), eval(**b, env));
    } }
    r
}

proof fn lemma_opposite(size: u8, c: u64, v: u64, d: u64)
    requires size == 4 || size == 8, v == trunc(size, c), v != 0, d == trunc(size, 0u64.wrapping_sub(v)), v != (if size == 4 { 0x8000_0000u64 } else { 0x8000_0000_0000_0000 }),
    ensures sval(size, d) == -sval(size, c),
{
    let n = 0u64.wrapping_sub(v);
    assert(n as int == 0x1_0000_0000_0000_0000 - v);
    lemma_trunc_bound(size, c);
    if size == 4 {
        assert(!v == 0xffff_ffff_ffff_ffffu64 - v) by (bit_vector);
        assert(v <= 0xffff_ffff && v != 0 && n == add(!v, 1) ==> n & 0xffff_ffff == 0x1_0000_0000 - v) by (bit_vector);
        assert(d == 0x1_0000_0000 - v);
        assert(d & 0xffff_ffff == d) by { assert((n & 0xffff_ffff) & 0xffff_ffff == n & 0xffff_ffff) by (bit_vector); }
    }
}

/// Как знаковое число терм лежит от -2^31 до ответа, а тот меньше 2^32.
fn small(t: &T) -> (r: Option<u64>)
    ensures match r { Some(m) => m <= 0xffff_ffff && forall|env: Env| -0x8000_0000 <= sval(8, #[trigger] eval(**t, env)) <= m, None => true },
{
    let m = limit(t);
    if m <= 0xffff_ffff { return Some(m); }
    if let Term::U(UOp::Sext, size, a) = &**t {
        let size = *size;
        if size == 1 || size == 2 || size == 4 {
            proof { assert forall|env: Env| -0x8000_0000 <= sval(8, #[trigger] eval(**t, env)) <=  0x7fff_ffff by { lemma_sval_sext(size, eval(**a, env)); lemma_trunc_bound(size, eval(**a, env)); } }
            return Some(0x7fff_ffff);
        }
    }
    None
}

/// Ответ помещается при любых значениях.
fn fits_always(op: BOp, size: u8, x: &T, y: &T) -> (r: bool)
    ensures r ==> forall|env: Env| #[trigger] apply(op, size, eval(**x, env), eval(**y, env)) == 0,
{
    if op == BOp::SubOvS && same(x, y) { return true; }
    if size != 4 && size != 8 { return false; }
    let top = if size == 8 { 0xffff_ffff_ffff_ffffu64 } else { 0xffff_ffff };
    if op == BOp::AddOvU || op == BOp::MulOvU {
        let (m, n) = (limit(x), limit(y));
        assert(m * n <= 0xffff_ffff_ffff_ffffu128 * 0xffff_ffff_ffff_ffffu128) by (nonlinear_arith) requires 0 <= m <= 0xffff_ffff_ffff_ffff, 0 <= n <= 0xffff_ffff_ffff_ffff;
        if op == BOp::AddOvU && m as u128 + n as u128 <= top as u128 {
            proof { assert forall|env: Env| #[trigger] apply(op, size, eval(**x, env), eval(**y, env)) == 0 by { lemma_trunc_le(size, eval(**x, env)); lemma_trunc_le(size, eval(**y, env)); } }
            return true;
        }
        if op == BOp::MulOvU && m as u128 * n as u128 <= top as u128 {
            proof { assert forall|env: Env| #[trigger] apply(op, size, eval(**x, env), eval(**y, env)) == 0 by {
                lemma_trunc_le(size, eval(**x, env)); lemma_trunc_le(size, eval(**y, env));
                let (a, b) = (uval(size, eval(**x, env)), uval(size, eval(**y, env)));
                assert(0 <= a * b <= m * n) by (nonlinear_arith) requires 0 <= a <= m, 0 <= b <= n;
            } }
            return true;
        }
    }
    if size != 8 || !(op == BOp::AddOvS || op == BOp::SubOvS || op == BOp::MulOvS) { return false; }
    if let (Some(m), Some(n)) = (small(x), small(y)) {
        if op == BOp::MulOvS && m > 0x7fff_ffff && n > 0x7fff_ffff { return false; }
        proof { assert forall|env: Env| #[trigger] apply(op, size, eval(**x, env), eval(**y, env)) == 0 by {
            let (a, b) = (sval(8, eval(**x, env)), sval(8, eval(**y, env)));
            if op == BOp::MulOvS { assert(-0x8000_0000_0000_0000 <= a * b < 0x8000_0000_0000_0000) by (nonlinear_arith) requires -0x8000_0000 <= a <= 0xffff_ffff, -0x8000_0000 <= b <= 0xffff_ffff, a <= 0x7fff_ffff || b <= 0x7fff_ffff; }
        } }
        return true;
    }
    false
}

fn wide_rest(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    requires !(op is And) && !(op is Or) && !(op is Xor) && !(op is Mul) && !(op is Shl) && !(op is Shr) && !(op is Sar),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    let x = operand(size, a);
    let y = operand(size, b);
    proof { assert forall|env: Env| #[trigger] apply(op, size, eval(*x, env), eval(*y, env)) == apply(op, size, eval(**a, env), eval(**b, env)) by {
        assert(low_eq(size, eval(*x, env), eval(**a, env)) && low_eq(size, eval(*y, env), eval(**b, env)));
    } }
    if let Some(c) = constant(&y) {
        if c == 0 && (op == BOp::AddOvS || op == BOp::AddOvU || op == BOp::SubOvS) {
            proof { assert forall|env: Env| #[trigger] apply(op, size, eval(*x, env), eval(*y, env)) == 0 by {
                lemma_zero(size, 0);
                lemma_trunc_bound(size, eval(*x, env));
                assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0) by (bit_vector);
            } }
            let r = con(0);
            proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { assert(apply(op, size, eval(*x, env), eval(*y, env)) == 0); } }
            return r;
        }
        if let Some(v) = constant(&x) {
            if trunc(size, c) != 0 {
                let w = match op {
                    BOp::DivS => Some(div_s_x(size, v, c)), BOp::DivU => Some(div_u_x(size, v, c)), BOp::RemS => Some(rem_s_x(size, v, c)), BOp::RemU => Some(rem_u_x(size, v, c)),
                    BOp::AddOvS => Some(flag(add_ovf_s_x(size, v, c))), BOp::AddOvU => Some(flag(add_ovf_u_x(size, v, c))), BOp::SubOvS => Some(flag(sub_ovf_s_x(size, v, c))),
                    BOp::MulOvS => Some(flag(mul_ovf_s_x(size, v, c))), BOp::MulOvU => Some(flag(mul_ovf_u_x(size, v, c))),
                    _ => None,
                };
                if let Some(w) = w {
                    let r = con(w);
                    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { assert(eval(*x, env) == v && eval(*y, env) == c); assert(apply(op, size, v, c) == w); } }
                    return r;
                }
            }
        }
    }
    let commutes = op == BOp::AddOvS || op == BOp::AddOvU || op == BOp::MulOvS || op == BOp::MulOvU || op == BOp::MulHiS || op == BOp::MulHiU;
    let r = if commutes {
        proof { assert forall|x: u64, y: u64| #[trigger] apply(op, size, x, y) == apply(op, size, y, x) by {
            assert(sval(size, x) * sval(size, y) == sval(size, y) * sval(size, x)) by (nonlinear_arith);
            assert(uval(size, x) * uval(size, y) == uval(size, y) * uval(size, x)) by (nonlinear_arith);
        } }
        sorted(op, size, &x, &y)
    } else {
        raw(op, size, &x, &y)
    };
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { assert(eval(*r, env) == apply(op, size, eval(*x, env), eval(*y, env))); } }
    r
}

/// Условия переполнения и деление: важны только младшие size байтов обоих операндов.
pub fn mk_wide(op: BOp, size: u8, a: &T, b: &T) -> (r: T)
    requires !(op is And) && !(op is Or) && !(op is Xor) && !(op is Mul) && !(op is Shl) && !(op is Shr) && !(op is Sar),
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)),
{
    let x = operand(size, a);
    let y = operand(size, b);
    proof { assert forall|env: Env| #[trigger] apply(op, size, eval(*x, env), eval(*y, env)) == apply(op, size, eval(**a, env), eval(**b, env)) by {
        assert(low_eq(size, eval(*x, env), eval(**a, env)) && low_eq(size, eval(*y, env), eval(**b, env)));
    } }
    if fits_always(op, size, &x, &y) {
        let r = con(0);
        proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { assert(apply(op, size, eval(*x, env), eval(*y, env)) == 0); } }
        return r;
    }
    if op == BOp::SubOvS {
        if let Some(c) = constant(&y) {
            // x - c и x + (-c) переполняются вместе, если -c помещается.
            let v = trunc(size, c);
            let least = match size { 1 => 0x80u64, 2 => 0x8000, 4 => 0x8000_0000, _ => 0x8000_0000_0000_0000 };
            if v != 0 && v != least && (size == 4 || size == 8) {
                let d = trunc(size, 0u64.wrapping_sub(v));
                let r = wide_rest(BOp::AddOvS, size, &x, &con(d));
                proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by {
                    lemma_opposite(size, c, v, d);
                    assert(eval(*y, env) == c);
                    assert(eval(*r, env) == flag(add_ovf_s(size, eval(*x, env), d)));
                } }
                return r;
            }
        }
    }
    let r = wide_rest(op, size, &x, &y);
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == apply(op, size, eval(**a, env), eval(**b, env)) by { assert(eval(*r, env) == apply(op, size, eval(*x, env), eval(*y, env))); } }
    r
}

/// Частное не помещается: наименьшее число делится на -1. Запись та же, что у двух сравнений.
pub fn mk_div_ovf(size: u8, a: &T, b: &T) -> (r: (T, T))
    requires is_size(size),
    ensures forall|env: Env| #![trigger eval(*r.0, env)] #![trigger eval(*r.1, env)] div_ovf(size, eval(**a, env), eval(**b, env)) == (eval(*r.0, env) != 0 && eval(*r.1, env) != 0),
{
    let least = match size { 1 => 0x80u64, 2 => 0x8000, 4 => 0x8000_0000, _ => 0x8000_0000_0000_0000 };
    let p = mk_eq(size, a, &con(least));
    let q = mk_eq(size, b, &con(0xffff_ffff_ffff_ffff));
    proof { assert forall|env: Env| #![trigger eval(*p, env)] #![trigger eval(*q, env)] div_ovf(size, eval(**a, env), eval(**b, env)) == (eval(*p, env) != 0 && eval(*q, env) != 0) by {
        let (x, y) = (eval(**a, env), eval(**b, env));
        assert(eval(*p, env) == flag(eq_w(size, x, least)));
        assert(eval(*q, env) == flag(eq_w(size, y, 0xffff_ffff_ffff_ffff)));
        lemma_trunc_bound(size, x);
        lemma_trunc_bound(size, y);
        assert(0x80u64 & 0xff == 0x80 && 0x8000u64 & 0xffff == 0x8000 && 0x8000_0000u64 & 0xffff_ffff == 0x8000_0000 && 0xffff_ffff_ffff_ffffu64 & 0xff == 0xff && 0xffff_ffff_ffff_ffffu64 & 0xffff == 0xffff
            && 0xffff_ffff_ffff_ffffu64 & 0xffff_ffff == 0xffff_ffff) by (bit_vector);
    } }
    (p, q)
}

} // verus!
