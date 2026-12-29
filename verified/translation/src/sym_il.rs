// Выполнение IL в термах: одна функция на шаг, верная для всех начальных значений сразу.
use crate::divide::*;
use crate::facts::*;
use crate::il::*;
use crate::run::*;
use crate::term::*;
use crate::word::*;
use vstd::prelude::*;

verus! {

/// Значение на стеке: wide — int64, иначе int32.
pub struct SVal { pub wide: bool, pub t: T }

pub struct SymIl { pub pc: u64, pub args: Vec<SVal>, pub locals: Vec<SVal>, pub stack: Vec<SVal> }

pub open spec fn width(wide: bool) -> u8 { if wide { 8 } else { 4 } }
pub open spec fn value(x: SVal, env: Env) -> Val { val(width(x.wide), eval(*x.t, env)) }
pub open spec fn values(s: Seq<SVal>, env: Env) -> Seq<Val> { Seq::new(s.len(), |i: int| value(s[i], env)) }

impl SymIl {
    /// Настоящее состояние при данных значениях переменных.
    pub open spec fn state(self, env: Env) -> IlState { IlState { pc: self.pc, args: values(self.args@, env), locals: values(self.locals@, env), stack: values(self.stack@, env) } }
}

pub enum IlSym { Next(SymIl), Return(Option<SVal>), Throw(Exn), /// Сначала надо узнать, выполнено ли условие.
    Split(T), Fail }

pub open spec fn il_agrees(r: IlSym, env: Env, step: IlStep) -> bool {
    match r {
        IlSym::Next(t) => step == IlStep::Next(t.state(env)),
        IlSym::Return(None) => step == IlStep::Done(Outcome::Return(None)),
        IlSym::Return(Some(x)) => step == IlStep::Done(Outcome::Return(Some(value(x, env)))),
        IlSym::Throw(e) => step == IlStep::Done(Outcome::Throw(e)),
        _ => true,
    }
}

pub proof fn lemma_val(size: u8, w: u64)
    requires size == 4 || size == 8,
    ensures size_of(val(size, w)) == size, word_of(val(size, w)) == trunc(size, w), val(size, trunc(size, w)) == val(size, w),
{
    lemma_trunc_twice(size, w);
    lemma_trunc_bound(size, w);
}

fn width_x(wide: bool) -> (s: u8) ensures s == width(wide) { if wide { 8 } else { 4 } }

fn copy(x: &SVal) -> (r: SVal) ensures r == *x { SVal { wide: x.wide, t: x.t.clone() } }

fn copies(s: &Vec<SVal>) -> (r: Vec<SVal>) ensures r@ == s@ {
    let mut r = Vec::new();
    let mut i = 0;
    while i < s.len()
        invariant i <= s.len(), r@ == s@.take(i as int),
        decreases s.len() - i,
    {
        r.push(copy(&s[i]));
        proof { assert(s@.take(i as int + 1) =~= s@.take(i as int).push(s@[i as int])); }
        i += 1;
    }
    proof { assert(s@.take(s@.len() as int) =~= s@); }
    r
}

/// Слово значения: у int32 старшая половина — нули.
pub fn word(x: &SVal) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger value(*x, env)] eval(*r, env) == word_of(value(*x, env)),
{
    proof { assert forall|env: Env| #![trigger value(*x, env)] word_of(value(*x, env)) == trunc(width(x.wide), eval(*x.t, env)) by { lemma_val(width(x.wide), eval(*x.t, env)); } }
    if x.wide { x.t.clone() } else { mk_trunc(4, &x.t) }
}

fn int32(t: T) -> (r: SVal)
    ensures !r.wide, forall|env: Env| #![trigger value(r, env)] value(r, env) == val(4, eval(*t, env)),
{
    let r = mk_trunc(4, &t);
    proof { assert forall|env: Env| #![trigger eval(*r, env)] val(4, eval(*r, env)) == val(4, eval(*t, env)) by { lemma_val(4, eval(*t, env)); } }
    SVal { wide: false, t: r }
}

fn sized(wide: bool, t: T) -> (r: SVal)
    ensures r.wide == wide, forall|env: Env| #![trigger value(r, env)] value(r, env) == val(width(wide), eval(*t, env)),
{
    if wide { SVal { wide, t } } else { int32(t) }
}

pub fn sym_narrow(ty: Ty, x: &SVal) -> (r: Option<SVal>)
    ensures match r { Some(y) => forall|env: Env| #![trigger value(y, env)] #![trigger value(*x, env)] narrow(ty, value(*x, env)) == Some(value(y, env)), None => true },
{
    proof { assert forall|env: Env| #![trigger value(*x, env)] size_of(value(*x, env)) == width(x.wide) by { lemma_val(width(x.wide), eval(*x.t, env)); } }
    let w = word(x);
    match ty {
        Ty::I8 => if x.wide { Some(copy(x)) } else { None },
        Ty::N => if x.wide { Some(copy(x)) } else {
            let y = SVal { wide: true, t: mk_sext(4, &w) };
            proof { assert forall|env: Env| #![trigger value(y, env)] #![trigger value(*x, env)] narrow(ty, value(*x, env)) == Some(value(y, env)) by { assert(eval(*w, env) == word_of(value(*x, env))); } }
            Some(y)
        },
        _ if x.wide => None,
        Ty::I4 => Some(copy(x)),
        Ty::I1 => Some(int32(mk_sext(1, &w))),
        Ty::U1 => Some(int32(mk_trunc(1, &w))),
        Ty::I2 => Some(int32(mk_sext(2, &w))),
        Ty::U2 => Some(int32(mk_trunc(2, &w))),
    }
}

/// Условие rel как терм.
pub fn sym_rel(rel: Rel, size: u8, a: &T, b: &T) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**a, env)] eval(*r, env) == flag(rel_holds(rel, size, eval(**a, env), eval(**b, env))),
{
    let (base, not) = match rel {
        Rel::Eq => (mk_eq(size, a, b), false),
        Rel::Ne => (mk_eq(size, a, b), true),
        Rel::LtS => (mk_lt_s(size, a, b), false),
        Rel::GeS => (mk_lt_s(size, a, b), true),
        Rel::GtS => (mk_lt_s(size, b, a), false),
        Rel::LeS => (mk_lt_s(size, b, a), true),
        Rel::LtU => (mk_lt_u(size, a, b), false),
        Rel::GeU => (mk_lt_u(size, a, b), true),
        Rel::GtU => (mk_lt_u(size, b, a), false),
        Rel::LeU => (mk_lt_u(size, b, a), true),
    };
    let r = if not { mk_zero(&base) } else { base.clone() };
    proof { assert forall|env: Env| #[trigger] eval(*r, env) == flag(rel_holds(rel, size, eval(**a, env), eval(**b, env))) by { let _ = eval(*base, env); let _ = eval(**b, env); } }
    r
}

/// Условие «число не помещается в тип» для conv.ovf.
fn sym_out_of_range(to: Num, unsigned: bool, size: u8, w: &T) -> (r: T)
    requires size == 4 || size == 8,
    ensures forall|env: Env| #![trigger eval(*r, env)] #![trigger eval(**w, env)]
        (eval(*r, env) != 0) == !in_range(to, if unsigned { uval(size, eval(**w, env)) } else { sval(size, eval(**w, env)) }),
{
    // Знаковый тип: наименьшее слово и наибольшее расстояние от него. Беззнаковый: наибольшее слово.
    let (signed, bytes) = match to { Num::I1 => (true, 1u8), Num::U1 => (false, 1), Num::I2 => (true, 2), Num::U2 => (false, 2), Num::I4 => (true, 4), Num::U4 => (false, 4), Num::I8 => (true, 8), Num::U8 => (false, 8) };
    let half = match bytes { 1 => 0x80u64, 2 => 0x8000, 4 => 0x8000_0000, _ => 0x8000_0000_0000_0000 };
    let most = half - 1 + half;
    let r = if signed == !unsigned && bytes >= size || unsigned && bytes > size {
        con(0)
    } else if bytes >= size {
        // Меняется только знак: мешает старший бит.
        mk_lt_s(size, w, &con(0))
    } else if signed && !unsigned {
        let moved = mk_add(w, &con(half));
        mk_lt_u(size, &con(most), &moved)
    } else {
        mk_lt_u(size, &con(if signed { half - 1 } else { most }), w)
    };
    proof { assert forall|env: Env| #![trigger eval(*r, env)] (eval(*r, env) != 0) == !in_range(to, if unsigned { uval(size, eval(**w, env)) } else { sval(size, eval(**w, env)) }) by {
        let v = eval(**w, env);
        lemma_trunc_bound(size, v);
        lemma_zero(size, 0);
        assert(0u64 & 0xffff_ffff == 0) by (bit_vector);
        assert(half <= 0xffff_ffff ==> half & 0xffff_ffff == half) by (bit_vector);
        let less = (half - 1) as u64;
        assert(less <= 0xffff_ffff ==> less & 0xffff_ffff == less) by (bit_vector);
        assert(most <= 0xffff_ffff ==> most & 0xffff_ffff == most) by (bit_vector);
        if bytes < size { lemma_shifted_range(size, v, half); }
    } }
    r
}

/// Прибавить половину диапазона — переставить знаковые числа в порядок без знака.
proof fn lemma_shifted_range(size: u8, v: u64, half: u64)
    requires size == 4 || size == 8, 0 < half < modulus(size) / 2,
    ensures uval(size, add(v, half)) == (if sval(size, v) >= -half { sval(size, v) + half } else { sval(size, v) + half + modulus(size) }),
{
    lemma_wrapping(v, half);
    lemma_trunc_bound(size, v);
    if size == 4 {
        assert(half < 0x8000_0000 ==> add(v, half) & 0xffff_ffff == (if (v & 0xffff_ffff) + half < 0x1_0000_0000 { (v & 0xffff_ffff) + half } else { (v & 0xffff_ffff) + half - 0x1_0000_0000 })) by (bit_vector);
    }
}

impl SymIl {
    pub fn copy(&self, pc: u64) -> (r: SymIl) ensures r.pc == pc, r.args@ == self.args@, r.locals@ == self.locals@, r.stack@ == self.stack@ { SymIl { pc, args: copies(&self.args), locals: copies(&self.locals), stack: copies(&self.stack) } }

    /// Копия с новым pc, где k верхних значений сняты.
    fn cut(&self, pc: u64, k: usize) -> (r: SymIl)
        requires k <= self.stack.len(),
        ensures forall|env: Env| #![trigger r.state(env)] r.state(env) == self.state(env).at(pc).drop(k as int), r.args@ == self.args@, r.locals@ == self.locals@,
    {
        let mut r = self.copy(pc);
        let n = r.stack.len() - k;
        r.stack.truncate(n);
        proof { assert forall|env: Env| #![trigger r.state(env)] r.state(env) == self.state(env).at(pc).drop(k as int) by { assert(r.state(env).stack =~= self.state(env).stack.take(n as int)); } }
        r
    }

    fn put(&self, pc: u64, k: usize, x: SVal) -> (r: SymIl)
        requires k <= self.stack.len(),
        ensures forall|env: Env| #![trigger r.state(env)] r.state(env) == self.state(env).at(pc).drop(k as int).push(value(x, env)),
    {
        let mut r = self.cut(pc, k);
        let ghost before = r;
        r.stack.push(x);
        proof { assert forall|env: Env| #![trigger r.state(env)] r.state(env) == self.state(env).at(pc).drop(k as int).push(value(x, env)) by {
            assert(before.state(env) == self.state(env).at(pc).drop(k as int));
            assert(r.state(env).stack =~= before.state(env).stack.push(value(x, env)));
        } }
        r
    }

    fn top(&self, k: usize) -> (r: Option<SVal>)
        ensures match r {
            Some(x) => k < self.stack.len() && x == self.stack@[self.stack.len() - 1 - k] && forall|env: Env| #![trigger self.state(env)] self.state(env).top(k as int) == Some(value(x, env)),
            None => k >= self.stack.len() && forall|env: Env| #![trigger self.state(env)] self.state(env).top(k as int).is_none(),
        },
    {
        if k < self.stack.len() { Some(copy(&self.stack[self.stack.len() - 1 - k])) } else { None }
    }

    /// Два верхних значения одного типа.
    fn pair(&self, mix: bool) -> (r: Option<(u8, T, T)>)
        ensures match r {
            Some((size, a, b)) => (size == 4 || size == 8) && self.stack.len() >= 2 && forall|env: Env| #![trigger self.state(env)] pair(self.state(env), mix) == Some((size, eval(*a, env), eval(*b, env))),
            None => true,
        },
    {
        match (self.top(1), self.top(0)) {
            (Some(x), Some(y)) => if x.wide == y.wide {
                let (a, b) = (word(&x), word(&y));
                proof { assert forall|env: Env| #![trigger self.state(env)] pair(self.state(env), mix) == Some((width(x.wide), eval(*a, env), eval(*b, env))) by {
                    lemma_val(width(x.wide), eval(*x.t, env));
                    lemma_val(width(y.wide), eval(*y.t, env));
                    assert(eval(*a, env) == word_of(value(x, env)) && eval(*b, env) == word_of(value(y, env)));
                } }
                Some((width_x(x.wide), a, b))
            } else if mix {
                let (a, b) = (word(&x), word(&y));
                let (c, d) = (mk_sext(width_x(x.wide), &a), mk_sext(width_x(y.wide), &b));
                proof { assert forall|env: Env| #![trigger self.state(env)] pair(self.state(env), mix) == Some((8u8, eval(*c, env), eval(*d, env))) by {
                    lemma_val(width(x.wide), eval(*x.t, env));
                    lemma_val(width(y.wide), eval(*y.t, env));
                    assert(eval(*a, env) == word_of(value(x, env)) && eval(*b, env) == word_of(value(y, env)));
                } }
                Some((8, c, d))
            } else { None },
            _ => None,
        }
    }
}

/// Ответ двуместной операции, исключение или вопрос.
pub enum Answer { Value(T), Throw(Exn), Split(T), Fail }

/// Делитель и частное проверяются по порядку: ноль, потом переполнение.
pub fn sym_divide(facts: &Vec<Fact>, op: BOp, signed: bool, size: u8, a: &T, b: &T) -> (r: Answer)
    requires size == 4 || size == 8, op == BOp::DivS || op == BOp::DivU || op == BOp::RemS || op == BOp::RemU,
    ensures forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) ==> {
        let (x, y) = (eval(**a, env), eval(**b, env));
        match r {
            Answer::Value(t) => trunc(size, y) != 0 && !(signed && div_ovf(size, x, y)) && eval(*t, env) == apply(op, size, x, y),
            Answer::Throw(e) => if trunc(size, y) == 0 { e == Exn::DivideByZero } else { signed && div_ovf(size, x, y) && e == Exn::Overflow },
            _ => true,
        }
    },
{
    let w = mk_trunc(size, b);
    let zero = mk_zero(&w);
    let ghost inv = forall|env: Env| #![trigger eval(**a, env)] eval(*zero, env) == flag(trunc(size, eval(**b, env)) == 0);
    proof { assert forall|env: Env| #![trigger eval(**a, env)] eval(*zero, env) == flag(trunc(size, eval(**b, env)) == 0) by { assert(eval(*w, env) == trunc(size, eval(**b, env))); } }
    match decide(facts, &zero) {
        None => return Answer::Split(zero),
        Some(true) => return Answer::Throw(Exn::DivideByZero),
        Some(false) => {},
    }
    if signed {
        let (p, q) = mk_div_ovf(size, a, b);
        match decide(facts, &q) {
            None => return Answer::Split(q),
            Some(false) => {},
            Some(true) => match decide(facts, &p) {
                None => return Answer::Split(p),
                Some(true) => {
                    proof { assert forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) implies trunc(size, eval(**b, env)) != 0 && div_ovf(size, eval(**a, env), eval(**b, env)) by { assert(eval(*zero, env) == 0); assert(eval(*p, env) != 0 && eval(*q, env) != 0); } }
                    return Answer::Throw(Exn::Overflow);
                },
                Some(false) => {},
            },
        }
        proof { assert forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) implies !div_ovf(size, eval(**a, env), eval(**b, env)) by { let _ = (eval(*p, env), eval(*q, env)); } }
    }
    let r = div_wide(op, size, a, b);
    proof { assert forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) implies trunc(size, eval(**b, env)) != 0 by { assert(eval(*zero, env) == 0); } }
    Answer::Value(r)
}

fn sym_checked(facts: &Vec<Fact>, overflow: T, r: T) -> (v: Answer)
    ensures forall|env: Env| #![trigger eval(*r, env)] hold(facts@, env) ==> match v {
        Answer::Value(t) => checked(eval(*overflow, env) != 0, eval(*r, env)) == Ok::<u64, Exn>(eval(*t, env)),
        Answer::Throw(e) => checked(eval(*overflow, env) != 0, eval(*r, env)) == Err::<u64, Exn>(e),
        _ => true,
    },
{
    proof { assert forall|env: Env| #![trigger eval(*r, env)] eval(*overflow, env) == eval(*overflow, env) by { } }
    match decide(facts, &overflow) { None => Answer::Split(overflow), Some(true) => Answer::Throw(Exn::Overflow), Some(false) => Answer::Value(r) }
}

pub fn sym_binary(facts: &Vec<Fact>, op: BinOp, size: u8, a: &T, b: &T) -> (r: Answer)
    requires size == 4 || size == 8,
    ensures forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) ==> match r {
        Answer::Value(t) => binary(usual(), op, size, eval(**a, env), eval(**b, env)) == Ok::<u64, Exn>(eval(*t, env)),
        Answer::Throw(e) => binary(usual(), op, size, eval(**a, env), eval(**b, env)) == Err::<u64, Exn>(e),
        _ => true,
    },
{
    match op {
        BinOp::DivS => return sym_divide(facts, BOp::DivS, true, size, a, b),
        BinOp::RemS => return sym_divide(facts, BOp::RemS, true, size, a, b),
        BinOp::DivU => return sym_divide(facts, BOp::DivU, false, size, a, b),
        BinOp::RemU => return sym_divide(facts, BOp::RemU, false, size, a, b),
        _ => {},
    }
    let full = match op {
        BinOp::Add | BinOp::AddOvS | BinOp::AddOvU => mk_add(a, b),
        BinOp::Sub | BinOp::SubOvS | BinOp::SubOvU => mk_sub(a, b),
        BinOp::Mul | BinOp::MulOvS | BinOp::MulOvU => mk_mul(a, b),
        BinOp::And => mk_and(a, b),
        BinOp::Or => mk_or(a, b),
        _ => mk_xor(a, b),
    };
    let r = mk_trunc(size, &full);
    let overflow = match op {
        BinOp::AddOvS => div_wide(BOp::AddOvS, size, a, b),
        BinOp::AddOvU => div_wide(BOp::AddOvU, size, a, b),
        BinOp::SubOvS => div_wide(BOp::SubOvS, size, a, b),
        BinOp::SubOvU => mk_lt_u(size, a, b),
        BinOp::MulOvS => div_wide(BOp::MulOvS, size, a, b),
        BinOp::MulOvU => div_wide(BOp::MulOvU, size, a, b),
        _ => con(0),
    };
    let v = sym_checked(facts, overflow.clone(), r.clone());
    proof { assert forall|env: Env| #![trigger eval(**a, env)] hold(facts@, env) implies match v {
        Answer::Value(t) => binary(usual(), op, size, eval(**a, env), eval(**b, env)) == Ok::<u64, Exn>(eval(*t, env)),
        Answer::Throw(e) => binary(usual(), op, size, eval(**a, env), eval(**b, env)) == Err::<u64, Exn>(e),
        _ => true,
    } by {
        lemma_wrapping(eval(**a, env), eval(**b, env));
        assert(eval(*r, env) == trunc(size, eval(*full, env)));
        let _ = eval(*overflow, env);
    } }
    v
}

fn finish(s: &SymIl, pc: u64, k: usize, wide: bool, v: Answer) -> (r: IlSym)
    requires k <= s.stack.len(),
    ensures match v {
        Answer::Value(t) => r is Next && forall|env: Env| #![trigger s.state(env)] r->Next_0.state(env) == s.state(env).at(pc).drop(k as int).push(val(width(wide), eval(*t, env))),
        Answer::Throw(e) => r == IlSym::Throw(e),
        _ => r is Split || r is Fail,
    },
{
    match v {
        Answer::Value(t) => IlSym::Next(s.put(pc, k, sized(wide, t))),
        Answer::Throw(e) => IlSym::Throw(e),
        Answer::Split(c) => IlSym::Split(c),
        Answer::Fail => IlSym::Fail,
    }
}

} // verus!

verus! {

/// Одна инструкция. next — место следующей.
fn sym_il_execute(m: &Method, facts: &Vec<Fact>, s: &SymIl, next: u64, ins: Il) -> (r: IlSym)
    ensures forall|env: Env| #![trigger s.state(env)] hold(facts@, env) ==> il_agrees(r, env, il_execute(*m, usual(), s.state(env).at(next), ins)),
{
    proof { assert forall|env: Env| #![trigger s.state(env)] s.state(env).stack.take(s.stack@.len() as int) == s.state(env).stack by { assert(s.state(env).stack.take(s.stack@.len() as int) =~= s.state(env).stack); } }
    match ins {
        Il::Nop => IlSym::Next(s.cut(next, 0)),
        Il::LdArg(n) => if n < s.args.len() as u64 { let v = copy(&s.args[n as usize]); IlSym::Next(s.put(next, 0, v)) } else { IlSym::Fail },
        Il::LdLoc(n) => if n < s.locals.len() as u64 { let v = copy(&s.locals[n as usize]); IlSym::Next(s.put(next, 0, v)) } else { IlSym::Fail },
        Il::StArg(n) => match s.top(0) {
            Some(v) => if n < s.args.len() as u64 && n < m.args.len() as u64 {
                match sym_narrow(m.args[n as usize], &v) {
                    Some(v) => {
                        let mut r = s.cut(next, 1);
                        let ghost before = r;
                        r.args.set(n as usize, v);
                        proof { assert forall|env: Env| #![trigger s.state(env)] r.state(env) == (IlState { args: s.state(env).args.update(n as int, value(v, env)), ..s.state(env).at(next).drop(1) }) by {
                            assert(before.state(env) == s.state(env).at(next).drop(1));
                            assert(r.state(env).args =~= s.state(env).args.update(n as int, value(v, env)));
                        } }
                        IlSym::Next(r)
                    },
                    None => IlSym::Fail,
                }
            } else { IlSym::Fail },
            None => IlSym::Fail,
        },
        Il::StLoc(n) => match s.top(0) {
            Some(v) => if n < s.locals.len() as u64 && n < m.locals.len() as u64 {
                match sym_narrow(m.locals[n as usize], &v) {
                    Some(v) => {
                        let mut r = s.cut(next, 1);
                        let ghost before = r;
                        r.locals.set(n as usize, v);
                        proof { assert forall|env: Env| #![trigger s.state(env)] r.state(env) == (IlState { locals: s.state(env).locals.update(n as int, value(v, env)), ..s.state(env).at(next).drop(1) }) by {
                            assert(before.state(env) == s.state(env).at(next).drop(1));
                            assert(r.state(env).locals =~= s.state(env).locals.update(n as int, value(v, env)));
                        } }
                        IlSym::Next(r)
                    },
                    None => IlSym::Fail,
                }
            } else { IlSym::Fail },
            None => IlSym::Fail,
        },
        Il::Const(v) => {
            let x = match v { Val::I4(c) => SVal { wide: false, t: con(c as u64) }, Val::I8(c) => SVal { wide: true, t: con(c) } };
            proof { assert forall|env: Env| #![trigger value(x, env)] value(x, env) == v by { if let Val::I4(c) = v { let w = c as u64; assert(w <= 0xffff_ffff ==> w & 0xffff_ffff == w) by (bit_vector); } } }
            IlSym::Next(s.put(next, 0, x))
        },
        Il::Dup => match s.top(0) { Some(v) => IlSym::Next(s.put(next, 0, v)), None => IlSym::Fail },
        Il::Pop => if s.stack.len() > 0 { IlSym::Next(s.cut(next, 1)) } else { IlSym::Fail },
        Il::Ret => match (m.ret, s.top(0)) {
            (None, None) => IlSym::Return(None),
            (Some(ty), Some(v)) => match sym_narrow(ty, &v) {
                Some(v) => if s.stack.len() == 1 { IlSym::Return(Some(v)) } else { IlSym::Fail },
                None => IlSym::Fail,
            },
            _ => IlSym::Fail,
        },
        Il::Br { to } => IlSym::Next(s.cut(to, 0)),
        Il::BrIf { .. } | Il::BrCmp { .. } | Il::Cmp(_) => sym_branch(m, facts, s, next, ins),
        Il::Bin(_) | Il::Shift(_) | Il::Neg | Il::Not => sym_value(m, facts, s, next, ins),
        Il::Conv(_) | Il::ConvOv { .. } => sym_convert(m, facts, s, next, ins),
    }
}

/// Одна инструкция из этой части списка; остальные — Fail.
fn sym_branch(m: &Method, facts: &Vec<Fact>, s: &SymIl, next: u64, ins: Il) -> (r: IlSym)
    ensures forall|env: Env| #![trigger s.state(env)] hold(facts@, env) ==> il_agrees(r, env, il_execute(*m, usual(), s.state(env).at(next), ins)),
{
    match ins {
        Il::BrIf { on, to } => match s.top(0) {
            Some(v) => {
                let w = word(&v);
                let zero = mk_zero(&w);
                match decide(facts, &zero) {
                    Some(z) => {
                        let r = s.cut(if z != on { to } else { next }, 1);
                        proof { assert forall|env: Env| #![trigger s.state(env)] hold(facts@, env) implies (word_of(value(v, env)) != 0) == !z by { assert(eval(*w, env) == word_of(value(v, env))); let _ = eval(*zero, env); } }
                        IlSym::Next(r)
                    },
                    None => IlSym::Split(zero),
                }
            },
            None => IlSym::Fail,
        },
        Il::BrCmp { rel, to } => match s.pair(mixes_rel(rel)) {
            Some((size, a, b)) => {
                let c = sym_rel(rel, size, &a, &b);
                match decide(facts, &c) {
                    Some(yes) => {
                        let r = s.cut(if yes { to } else { next }, 2);
                        proof { assert forall|env: Env| #![trigger s.state(env)] hold(facts@, env) implies rel_holds(rel, size, eval(*a, env), eval(*b, env)) == yes by { let _ = eval(*c, env); } }
                        IlSym::Next(r)
                    },
                    None => IlSym::Split(c),
                }
            },
            None => IlSym::Fail,
        },
        Il::Cmp(rel) => match s.pair(mixes_rel(rel)) {
            Some((size, a, b)) => {
                let c = sym_rel(rel, size, &a, &b);
                let x = int32(c);
                proof { assert forall|env: Env| #![trigger value(x, env)] value(x, env) == Val::I4(if rel_holds(rel, size, eval(*a, env), eval(*b, env)) { 1 } else { 0 }) by { let _ = eval(*c, env); assert(1u64 & 0xffff_ffff == 1 && 0u64 & 0xffff_ffff == 0) by (bit_vector); } }
                IlSym::Next(s.put(next, 2, x))
            },
            None => IlSym::Fail,
        },
        _ => IlSym::Fail,
    }
}

/// Одна инструкция из этой части списка; остальные — Fail.
fn sym_value(m: &Method, facts: &Vec<Fact>, s: &SymIl, next: u64, ins: Il) -> (r: IlSym)
    ensures forall|env: Env| #![trigger s.state(env)] hold(facts@, env) ==> il_agrees(r, env, il_execute(*m, usual(), s.state(env).at(next), ins)),
{
    match ins {

        Il::Bin(op) => match s.pair(mixes(op)) {
            Some((size, a, b)) => {
                let v = sym_binary(facts, op, size, &a, &b);
                let r = finish(s, next, 2, size == 8, v);
                proof { assert forall|env: Env| #![trigger s.state(env)] hold(facts@, env) implies il_agrees(r, env, il_execute(*m, usual(), s.state(env).at(next), ins)) by { let _ = eval(*a, env); assert(pair(s.state(env).at(next), mixes(op)) == pair(s.state(env), mixes(op))); } }
                r
            },
            None => IlSym::Fail,
        },
        Il::Shift(op) => match (s.top(1), s.top(0)) {
            (Some(a), Some(n)) => if n.wide { IlSym::Fail } else {
                let (x, y) = (word(&a), word(&n));
                let size = width_x(a.wide);
                let t = match op { Shift::Left => mk_shl(size, &x, &y), Shift::RightS => div_sar(size, &x, &y), Shift::RightU => div_shr(size, &x, &y) };
                let v = sized(a.wide, t);
                proof { assert forall|env: Env| #![trigger value(v, env)] value(v, env) == val(size, shifted(usual(), op, size, word_of(value(a, env)), value(n, env)->I4_0)) by {
                    lemma_val(size, eval(*a.t, env));
                    assert(eval(*x, env) == word_of(value(a, env)) && eval(*y, env) == word_of(value(n, env)));
                    lemma_shift_trunc(size, eval(*x, env), eval(*y, env));
                } }
                proof { assert forall|env: Env| #![trigger value(a, env)] size_of(value(a, env)) == size by { lemma_val(size, eval(*a.t, env)); } }
                IlSym::Next(s.put(next, 2, v))
            },
            _ => IlSym::Fail,
        },
        Il::Neg => match s.top(0) {
            Some(a) => {
                let x = word(&a);
                let t = mk_sub(&con(0), &x);
                let v = sized(a.wide, t);
                proof { assert forall|env: Env| #![trigger value(v, env)] value(v, env) == val(size_of(value(a, env)), sub_w(size_of(value(a, env)), 0, word_of(value(a, env)))) by {
                    lemma_val(width(a.wide), eval(*a.t, env));
                    assert(eval(*x, env) == word_of(value(a, env)));
                    lemma_val(width(a.wide), eval(*t, env));
                } }
                IlSym::Next(s.put(next, 1, v))
            },
            None => IlSym::Fail,
        },
        Il::Not => match s.top(0) {
            Some(a) => {
                let x = word(&a);
                let t = mk_not(&x);
                let v = sized(a.wide, t);
                proof { assert forall|env: Env| #![trigger value(v, env)] value(v, env) == val(size_of(value(a, env)), !word_of(value(a, env))) by { lemma_val(width(a.wide), eval(*a.t, env)); assert(eval(*x, env) == word_of(value(a, env))); } }
                IlSym::Next(s.put(next, 1, v))
            },
            None => IlSym::Fail,
        },
        _ => IlSym::Fail,
    }
}

/// Одна инструкция из этой части списка; остальные — Fail.
fn sym_convert(m: &Method, facts: &Vec<Fact>, s: &SymIl, next: u64, ins: Il) -> (r: IlSym)
    ensures forall|env: Env| #![trigger s.state(env)] hold(facts@, env) ==> il_agrees(r, env, il_execute(*m, usual(), s.state(env).at(next), ins)),
{
    match ins {

        Il::Conv(to) => match s.top(0) {
            Some(a) => {
                let x = word(&a);
                let v = sym_conv(to, width_x(a.wide), &x);
                proof { assert forall|env: Env| #![trigger value(v, env)] value(v, env) == converted(to, size_of(value(a, env)), word_of(value(a, env))) by { lemma_val(width(a.wide), eval(*a.t, env)); assert(eval(*x, env) == word_of(value(a, env))); } }
                IlSym::Next(s.put(next, 1, v))
            },
            None => IlSym::Fail,
        },
        Il::ConvOv { to, unsigned } => match s.top(0) {
            Some(a) => {
                let x = word(&a);
                let size = width_x(a.wide);
                let bad = sym_out_of_range(to, unsigned, size, &x);
                // Если число помещается, его слово получается обычным расширением.
                let t = if unsigned { mk_trunc(size, &x) } else { mk_sext(size, &x) };
                let v = sized(to == Num::I8 || to == Num::U8, t);
                proof { assert forall|env: Env| #![trigger value(a, env)] size_of(value(a, env)) == size && eval(*x, env) == word_of(value(a, env)) by { lemma_val(size, eval(*a.t, env)); } }
                match decide(facts, &bad) {
                    None => IlSym::Split(bad),
                    Some(b) => {
                        proof { assert forall|env: Env| #![trigger s.state(env)] hold(facts@, env) implies {
                            let n = if unsigned { uval(size, eval(*x, env)) } else { sval(size, eval(*x, env)) };
                            &&& in_range(to, n) == !b
                            &&& value(v, env) == (if to == Num::I8 || to == Num::U8 { Val::I8(wrap(8, n)) } else { val(4, wrap(4, n)) })
                        } by {
                            let _ = eval(*bad, env);
                            let _ = eval(*t, env);
                            lemma_wrap_word(size, eval(*x, env));
                        } }
                        proof { assert forall|env: Env| #![trigger s.state(env)] s.state(env).at(next).top(0) == Some(value(a, env)) by { assert(s.state(env).top(0) == Some(value(a, env))); } }
                        if b { IlSym::Throw(Exn::Overflow) } else { IlSym::Next(s.put(next, 1, v)) }
                    },
                }
            },
            None => IlSym::Fail,
        },
        _ => IlSym::Fail,
    }
}

proof fn lemma_wrap_word(size: u8, w: u64)
    requires size == 4 || size == 8,
    ensures
        wrap(8, uval(size, w)) == trunc(size, w), wrap(8, sval(size, w)) == sext(size, w),
        val(4, wrap(4, uval(size, w))) == val(4, trunc(size, w)), val(4, wrap(4, sval(size, w))) == val(4, sext(size, w)),
{
    lemma_trunc_bound(size, w);
    let t = trunc(size, w);
    assert(w & 0x8000_0000 != 0 ==> w & 0xffff_ffff >= 0x8000_0000 && (w | 0xffff_ffff_0000_0000) - (w & 0xffff_ffff) == 0xffff_ffff_0000_0000 && (w | 0xffff_ffff_0000_0000) & 0xffff_ffff == w & 0xffff_ffff) by (bit_vector);
    assert(w & 0x8000_0000 == 0 ==> w & 0xffff_ffff < 0x8000_0000) by (bit_vector);
    assert(t & 0xffff_ffff == t % 0x1_0000_0000) by (bit_vector);
    assert((t - 0x1_0000_0000) % 0x1_0000_0000 == t % 0x1_0000_0000);
    assert((t - 0x1_0000_0000_0000_0000) % 0x1_0000_0000 == t % 0x1_0000_0000);
    let r = wrap(4, sval(size, w));
    assert(r & 0xffff_ffff == r % 0x1_0000_0000) by (bit_vector);
    let q = wrap(4, uval(size, w));
    assert(q & 0xffff_ffff == q % 0x1_0000_0000) by (bit_vector);
    assert((w & 0xffff_ffff) & 0xffff_ffff == w & 0xffff_ffff) by (bit_vector);
}

fn sym_conv(to: Num, from: u8, x: &T) -> (v: SVal)
    ensures forall|env: Env| #![trigger value(v, env)] value(v, env) == converted(to, from, eval(**x, env)),
{
    match to {
        Num::I1 => int32(mk_sext(1, x)),
        Num::U1 => int32(mk_trunc(1, x)),
        Num::I2 => int32(mk_sext(2, x)),
        Num::U2 => int32(mk_trunc(2, x)),
        Num::I4 | Num::U4 => int32(x.clone()),
        Num::I8 => SVal { wide: true, t: mk_sext(from, x) },
        Num::U8 => SVal { wide: true, t: mk_trunc(from, x) },
    }
}

pub fn sym_il_step(m: &Method, facts: &Vec<Fact>, s: &SymIl) -> (r: IlSym)
    ensures forall|env: Env| #![trigger s.state(env)] hold(facts@, env) ==> il_agrees(r, env, il_step(*m, usual(), s.state(env))),
{
    match il_decode(&m.code, s.pc) { Some(d) => sym_il_execute(m, facts, s, d.next, d.ins), None => IlSym::Fail }
}

} // verus!
