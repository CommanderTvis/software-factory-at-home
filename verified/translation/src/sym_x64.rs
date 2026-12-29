// Выполнение машинного кода в термах. Всё, что описание x64 оставляет без ответа, здесь тоже Fail,
// а то, чего не знает эта сторона (слово кадра, флаги), может быть у процессора любым.
use crate::divide::*;
use crate::facts::*;
use crate::il::Exn;
use crate::run::*;
use crate::sym_il::*;
use crate::term::*;
use crate::word::*;
use crate::x64::*;
use vstd::prelude::*;

verus! {

/// Номер переменной, значение которой — rsp на входе в метод.
pub const TOP: u32 = 0xffff_ff04;

pub enum SFlags { Unknown, Sub(u8, T, T), Add(u8, T, T), Logic(u8, T), Mul(T) }

pub enum SWord { Unknown, Low(T), Full(T) }

pub struct SymCpu { pub pc: u64, pub regs: Vec<T>, pub flags: SFlags, /// Слова за концом списка неизвестны.
    pub frame: Vec<SWord> }

pub enum McSym { Next(SymCpu), Return(SymCpu), Throw(Exn), Split(T), Fail }

pub open spec fn flags_ok(f: SFlags, env: Env, x: Flags) -> bool {
    match f {
        SFlags::Unknown => true,
        SFlags::Sub(size, a, b) => x == alu_flags(AluOp::Sub, size, eval(*a, env), eval(*b, env)),
        SFlags::Add(size, a, b) => x == alu_flags(AluOp::Add, size, eval(*a, env), eval(*b, env)),
        SFlags::Logic(size, r) => x == result_flags(size, eval(*r, env), Some(false), Some(false)),
        SFlags::Mul(o) => x == mul_flags(eval(*o, env) != 0),
    }
}

pub open spec fn word_ok(w: SWord, env: Env, x: Word) -> bool {
    match w {
        SWord::Unknown => true,
        SWord::Low(t) => match x { Word::Empty => false, Word::Low(y) => trunc(4, y) == trunc(4, eval(*t, env)), Word::Full(y) => trunc(4, y) == trunc(4, eval(*t, env)) },
        SWord::Full(t) => x == Word::Full(eval(*t, env)),
    }
}

/// Процессор c находится в одном из состояний, которые описывает s при данных значениях переменных.
#[verifier::opaque]
pub open spec fn rep(s: SymCpu, env: Env, c: Cpu) -> bool {
    &&& s.regs@.len() == 16 && c.regs.len() == 16 && c.frame.len() == FRAME_WORDS && s.frame@.len() <= FRAME_WORDS
    &&& c.pc == s.pc
    &&& forall|r: int| 0 <= r < 16 ==> #[trigger] c.regs[r] == eval(*s.regs@[r], env)
    &&& flags_ok(s.flags, env, c.flags)
    &&& c.top == env(TOP)
    &&& forall|i: int| 0 <= i < s.frame@.len() ==> word_ok(#[trigger] s.frame@[i], env, c.frame[i])
}

/// rsp на входе: вызов уже положил адрес возврата, под ним помещается кадр.
pub open spec fn good(env: Env) -> bool { env(TOP) >= 8 * FRAME_WORDS && env(TOP) % 16 == 8 && env(TOP) + 8 <= 0xffff_ffff_ffff_ffff }

pub open spec fn mc_agrees(r: McSym, env: Env, step: Step) -> bool {
    match r {
        McSym::Next(t) => step is Next && rep(t, env, step->Next_0),
        McSym::Return(t) => step is Return && rep(t, env, step->Return_0),
        McSym::Throw(e) => step == Step::Throw(e),
        _ => true,
    }
}

fn copy_word(w: &SWord) -> (r: SWord) ensures r == *w { match w { SWord::Unknown => SWord::Unknown, SWord::Low(t) => SWord::Low(t.clone()), SWord::Full(t) => SWord::Full(t.clone()) } }

fn copy_flags(w: &SFlags) -> (r: SFlags) ensures r == *w {
    match w {
        SFlags::Unknown => SFlags::Unknown, SFlags::Sub(s, a, b) => SFlags::Sub(*s, a.clone(), b.clone()), SFlags::Add(s, a, b) => SFlags::Add(*s, a.clone(), b.clone()),
        SFlags::Logic(s, a) => SFlags::Logic(*s, a.clone()), SFlags::Mul(a) => SFlags::Mul(a.clone()),
    }
}

proof fn lemma_put(size: u8, old: u64, v: u64)
    requires size == 1 || size == 2,
    ensures put_low(size, old, v) == add(old.wrapping_sub(trunc(size, old)), trunc(size, v)),
{
    lemma_wrapping(old, trunc(size, old));
    let ones = 0xffff_ffff_ffff_ffffu64;
    assert((old & 0xffff_ffff_ffff_ff00) | (v & 0xff) == add(add(old, mul(ones, old & 0xff)), v & 0xff)) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
    assert((old & 0xffff_ffff_ffff_0000) | (v & 0xffff) == add(add(old, mul(ones, old & 0xffff)), v & 0xffff)) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
}

impl SymCpu {
    pub fn copy(&self, pc: u64) -> (r: SymCpu)
        ensures r.pc == pc, r.regs@ == self.regs@, r.flags == self.flags, r.frame@ == self.frame@,
    {
        let mut regs = Vec::new();
        let mut i = 0;
        while i < self.regs.len()
            invariant i <= self.regs.len(), regs@ == self.regs@.take(i as int),
            decreases self.regs.len() - i,
        {
            regs.push(self.regs[i].clone());
            proof { assert(self.regs@.take(i as int + 1) =~= self.regs@.take(i as int).push(self.regs@[i as int])); }
            i += 1;
        }
        let mut frame = Vec::new();
        let mut j = 0;
        while j < self.frame.len()
            invariant j <= self.frame.len(), frame@ == self.frame@.take(j as int),
            decreases self.frame.len() - j,
        {
            frame.push(copy_word(&self.frame[j]));
            proof { assert(self.frame@.take(j as int + 1) =~= self.frame@.take(j as int).push(self.frame@[j as int])); }
            j += 1;
        }
        proof { assert(self.regs@.take(self.regs@.len() as int) =~= self.regs@); assert(self.frame@.take(self.frame@.len() as int) =~= self.frame@); }
        SymCpu { pc, regs, flags: copy_flags(&self.flags), frame }
    }

    pub fn reg(&self, r: u8) -> (t: T)
        ensures forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) ==> c.reg(r) == eval(*t, env),
    { proof { reveal(rep); }
        if r < 16 && self.regs.len() == 16 { self.regs[r as usize].clone() } else { con(0) }
    }

    fn set(self, size: u8, r: u8, v: &T) -> (s: SymCpu)
        requires is_size(size),
        ensures forall|env: Env, c: Cpu| #![trigger rep(self, env, c)] rep(self, env, c) ==> rep(s, env, c.set(size, r, eval(**v, env))),
    { proof { reveal(rep); }
        if r >= 16 || self.regs.len() != 16 { return self; }
        let word = if size == 8 { v.clone() } else if size == 4 { mk_trunc(4, v) } else {
            let old = self.reg(r);
            let low = mk_trunc(size, &old);
            let rest = mk_sub(&old, &low);
            let part = mk_trunc(size, v);
            let w = mk_add(&rest, &part);
            proof { assert forall|env: Env| #![trigger eval(*w, env)] eval(*w, env) == put_low(size, eval(*old, env), eval(**v, env)) by { lemma_put(size, eval(*old, env), eval(**v, env)); } }
            w
        };
        let mut s = self;
        s.regs.set(r as usize, word);
        s
    }

    fn address(&self, a: Addr) -> (t: T)
        ensures forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) ==> c.address(a) == eval(*t, env),
    { proof { reveal(rep); }
        let base = match a.base { Some(r) => self.reg(r), None => con(0) };
        let index = match a.index { Some(r) => self.reg(r), None => con(0) };
        let x = mk_scale(a.scale, &index);
        let y = mk_add(&base, &x);
        let t = mk_add(&y, &con(a.disp));
        proof { assert forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) implies c.address(a) == eval(*t, env) by {
            let (b, i) = (eval(*base, env), eval(*index, env));
            lemma_wrapping(i, a.scale);
            lemma_sum(0, 0, i, a.scale, 0);
            lemma_wrapping(b, mul(a.scale, i));
            lemma_wrapping(add(b, mul(a.scale, i)), a.disp);
        } }
        t
    }

    /// На сколько байтов ниже начального rsp находится адрес.
    fn below(at: &T) -> (k: Option<u64>)
        ensures match k { Some(k) => k <= 8 * FRAME_WORDS && forall|env: Env| #![trigger eval(**at, env)] good(env) ==> eval(**at, env) == env(TOP) - k, None => true },
    {
        let d = mk_sub(&var(TOP), at);
        match constant(&d) {
            Some(k) => if k <= 8 * FRAME_WORDS as u64 {
                proof { assert forall|env: Env| #![trigger eval(**at, env)] good(env) implies eval(**at, env) == env(TOP) - k by { assert(eval(*d, env) == k); } }
                Some(k)
            } else { None },
            None => None,
        }
    }

    fn slot(&self, size: u8, at: &T) -> (i: Option<usize>)
        ensures match i {
            Some(i) => i < FRAME_WORDS && forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) ==> c.slot(size, eval(**at, env)) == Some(i as int),
            None => true,
        },
    { proof { reveal(rep); }
        match (Self::below(at), Self::below(&self.reg(RSP))) {
            (Some(k), Some(d)) => if (size == 4 || size == 8) && k % 8 == 0 && 8 <= k && k <= d {
                let i = (k / 8 - 1) as usize;
                proof { assert forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) implies c.slot(size, eval(**at, env)) == Some(i as int) by {
                    assert(eval(**at, env) == env(TOP) - k);
                    assert(c.reg(RSP) == env(TOP) - d);
                    assert((env(TOP) - k) % 8 == env(TOP) % 8);
                } }
                Some(i)
            } else { None },
            _ => None,
        }
    }

    fn load(&self, size: u8, at: &T) -> (t: Option<T>)
        ensures match t {
            Some(t) => forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) ==> c.load(size, eval(**at, env)) == Some(eval(*t, env)),
            None => true,
        },
    { proof { reveal(rep); }
        match self.slot(size, at) {
            Some(i) => if i < self.frame.len() {
                match &self.frame[i] {
                    SWord::Full(t) => {
                        let r = mk_trunc(size, t);
                        proof { assert forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) implies c.load(size, eval(**at, env)) == Some(eval(*r, env)) by { assert(word_ok(self.frame@[i as int], env, c.frame[i as int])); } }
                        Some(r)
                    },
                    SWord::Low(t) => if size == 4 {
                        let r = mk_trunc(4, t);
                        proof { assert forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) implies c.load(size, eval(**at, env)) == Some(eval(*r, env)) by { assert(word_ok(self.frame@[i as int], env, c.frame[i as int])); } }
                        Some(r)
                    } else { None },
                    SWord::Unknown => None,
                }
            } else { None },
            None => None,
        }
    }

    fn store(self, size: u8, at: &T, v: &T) -> (s: Option<SymCpu>)
        ensures match s {
            Some(s) => forall|env: Env, c: Cpu| #![trigger rep(self, env, c)] rep(self, env, c) && good(env) ==> c.store(size, eval(**at, env), eval(**v, env)) is Some && rep(s, env, c.store(size, eval(**at, env), eval(**v, env))->0),
            None => true,
        },
    { proof { reveal(rep); }
        match self.slot(size, at) {
            Some(i) => {
                if self.frame.len() > FRAME_WORDS { return None; }
                let mut s = self;
                while s.frame.len() <= i
                    invariant
                        i < FRAME_WORDS, self.frame@.len() <= s.frame@.len() <= FRAME_WORDS, s.pc == self.pc, s.regs == self.regs, s.flags == self.flags,
                        forall|j: int| 0 <= j < s.frame@.len() ==> #[trigger] s.frame@[j] == (if j < self.frame@.len() { self.frame@[j] } else { SWord::Unknown }),
                    decreases FRAME_WORDS - s.frame@.len(),
                { s.frame.push(SWord::Unknown); }
                let ghost before = s;
                let word = if size == 8 { SWord::Full(v.clone()) } else {
                    match &s.frame[i] {
                        SWord::Full(old) => {
                            let low = mk_trunc(4, old);
                            let rest = mk_sub(old, &low);
                            let part = mk_trunc(4, v);
                            let w = mk_add(&rest, &part);
                            proof { assert forall|env: Env| #![trigger eval(*w, env)] eval(*w, env) == put_low(4, eval(**old, env), eval(**v, env)) by { lemma_put4(eval(**old, env), eval(**v, env)); } }
                            SWord::Full(w)
                        },
                        _ => SWord::Low(v.clone()),
                    }
                };
                s.frame.set(i, word);
                proof { assert forall|env: Env, c: Cpu| #![trigger rep(self, env, c)] rep(self, env, c) && good(env) implies c.store(size, eval(**at, env), eval(**v, env)) is Some && rep(s, env, c.store(size, eval(**at, env), eval(**v, env))->0) by {
                    let c2 = c.store(size, eval(**at, env), eval(**v, env))->0;
                    assert(c.slot(size, eval(**at, env)) == Some(i as int));
                    assert(word_ok(before.frame@[i as int], env, c.frame[i as int]));
                    assert(size == 4 || size == 8);
                    lemma_put4(match c.frame[i as int] { Word::Full(w) => w, _ => 0 }, eval(**v, env));
                    lemma_trunc_twice(4, eval(**v, env));
                    assert(word_ok(word, env, c2.frame[i as int]));
                    assert forall|j: int| 0 <= j < s.frame@.len() implies word_ok(#[trigger] s.frame@[j], env, c2.frame[j]) by { if j != i { assert(word_ok(before.frame@[j], env, c.frame[j])); } }
                } }
                Some(s)
            },
            None => None,
        }
    }

    fn read(&self, size: u8, o: Opnd) -> (t: Option<T>)
        ensures match t {
            Some(t) => forall|env: Env, c: Cpu| #![trigger rep(*self, env, c)] rep(*self, env, c) && good(env) ==> c.read(size, o) == Some(eval(*t, env)),
            None => true,
        },
    { proof { reveal(rep); }
        match o {
            Opnd::Reg(r) => { let t = self.reg(r); Some(mk_trunc(size, &t)) },
            Opnd::Mem(a) => { let at = self.address(a); self.load(size, &at) },
            Opnd::Imm(v) => Some(con(trunc(size, v))),
        }
    }

    fn write(self, size: u8, o: Opnd, v: &T) -> (s: Option<SymCpu>)
        requires is_size(size),
        ensures match s {
            Some(s) => forall|env: Env, c: Cpu| #![trigger rep(self, env, c)] rep(self, env, c) && good(env) ==> c.write(size, o, eval(**v, env)) is Some && rep(s, env, c.write(size, o, eval(**v, env))->0),
            None => true,
        },
    { proof { reveal(rep); }
        match o {
            Opnd::Reg(r) => Some(self.set(size, r, v)),
            Opnd::Mem(a) => { let at = self.address(a); self.store(size, &at, v) },
            Opnd::Imm(_) => None,
        }
    }

    /// Новые флаги f, какими бы ни были настоящие, если они подходят под f.
    fn with(self, f: SFlags) -> (s: SymCpu)
        ensures s.regs == self.regs, s.frame == self.frame, s.pc == self.pc, s.flags == f,
    { let mut s = self; s.flags = f; s }

    fn at(self, pc: u64) -> (s: SymCpu)
        ensures forall|env: Env, c: Cpu| #![trigger rep(self, env, c)] rep(self, env, c) ==> rep(s, env, c.at(pc)),
    { proof { reveal(rep); } let mut s = self; s.pc = pc; s }
}

proof fn lemma_put4(old: u64, v: u64)
    ensures put_low(4, old, v) == add(old.wrapping_sub(trunc(4, old)), trunc(4, v)), trunc(4, put_low(4, old, v)) == trunc(4, v),
{
    lemma_wrapping(old, trunc(4, old));
    let ones = 0xffff_ffff_ffff_ffffu64;
    assert((old & 0xffff_ffff_0000_0000) | (v & 0xffff_ffff) == add(add(old, mul(ones, old & 0xffff_ffff)), v & 0xffff_ffff)) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
    assert(((old & 0xffff_ffff_0000_0000) | (v & 0xffff_ffff)) & 0xffff_ffff == v & 0xffff_ffff) by (bit_vector);
}

/// Конец обычной инструкции: слова ниже rsp забываются.
fn settled(s: Option<SymCpu>) -> (r: McSym)
    ensures
        r is Next || r is Fail,
        match s {
            Some(s) => r is Next ==> forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) ==> rep(r->Next_0, env, c.settle()),
            None => r is Fail,
        },
{ proof { reveal(rep); }
    match s {
        None => McSym::Fail,
        Some(s) => match SymCpu::below(&s.reg(RSP)) {
            None => McSym::Fail,
            Some(d) => {
                let mut r = s.copy(s.pc);
                let n = (d / 8) as usize;
                if n < r.frame.len() { r.frame.truncate(n); }
                proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) implies rep(r, env, c.settle()) by {
                    assert(c.reg(RSP) == env(TOP) - d);
                    assert forall|i: int| 0 <= i < r.frame@.len() implies word_ok(#[trigger] r.frame@[i], env, c.settle().frame[i]) by { assert(word_ok(s.frame@[i], env, c.frame[i])); }
                } }
                McSym::Next(r)
            },
        },
    }
}

// ---------- Условия ----------

proof fn lemma_sub_flags(size: u8, a: u64, b: u64)
    requires is_size(size),
    ensures ({
        let r = sub_w(size, a, b);
        &&& (trunc(size, r) == 0) == eq_w(size, a, b)
        &&& (negative(size, r) != sub_ovf_s(size, a, b)) == lt_s(size, a, b)
        &&& negative(size, r) == lt_s(size, r, 0)
    }),
{
    lemma_trunc_bound(size, a);
    lemma_trunc_bound(size, b);
    lemma_negative(size, sub_w(size, a, b));
    let (x, y) = (trunc(size, a), trunc(size, b));
    let ones = 0xffff_ffff_ffff_ffffu64;
    lemma_wrapping(a, b);
    lemma_trunc_twice(size, a.wrapping_sub(b));
    assert(add(a, mul(ones, b)) & 0xff == (if a & 0xff >= b & 0xff { (a & 0xff) - (b & 0xff) } else { (a & 0xff) + 0x100 - (b & 0xff) })) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
    assert(add(a, mul(ones, b)) & 0xffff == (if a & 0xffff >= b & 0xffff { (a & 0xffff) - (b & 0xffff) } else { (a & 0xffff) + 0x1_0000 - (b & 0xffff) })) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
    assert(add(a, mul(ones, b)) & 0xffff_ffff == (if a & 0xffff_ffff >= b & 0xffff_ffff { (a & 0xffff_ffff) - (b & 0xffff_ffff) } else { (a & 0xffff_ffff) + 0x1_0000_0000 - (b & 0xffff_ffff) })) by (bit_vector) requires ones == 0xffff_ffff_ffff_ffffu64;
    let r = sub_w(size, a, b);
    assert(r == (if x >= y { x - y } else { x + modulus(size) - y }));
}

pub proof fn lemma_negative(size: u8, v: u64)
    requires is_size(size),
    ensures negative(size, v) == (sval(size, v) < 0), sval(size, 0) == 0, trunc(size, 0) == 0,
{
    assert(v & 0x80 != 0 <==> v & 0xff >= 0x80) by (bit_vector);
    assert(v & 0x8000 != 0 <==> v & 0xffff >= 0x8000) by (bit_vector);
    assert(v & 0x8000_0000 != 0 <==> v & 0xffff_ffff >= 0x8000_0000) by (bit_vector);
    assert(v & 0x8000_0000_0000_0000 != 0 <==> v >= 0x8000_0000_0000_0000) by (bit_vector);
    lemma_trunc_bound(size, v);
    assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0) by (bit_vector);
}

/// Ответ на условие cc после вычитания, логической операции и сложения.
proof fn lemma_holds(cc: u8, size: u8, a: u64, b: u64)
    requires is_size(size),
    ensures ({
        let kind = cc >> 1;
        let odd = cc & 1 != 0;
        let sub = holds(cc, alu_flags(AluOp::Sub, size, a, b));
        let logic = holds(cc, result_flags(size, a, Some(false), Some(false)));
        let sum = holds(cc, alu_flags(AluOp::Add, size, a, b));
        let zero = 0u64;
        &&& kind == 0 ==> sub == Some(sub_ovf_s(size, a, b) != odd) && logic == Some(false != odd) && sum == Some(add_ovf_s(size, a, b) != odd)
        &&& kind == 1 ==> sub == Some(lt_u(size, a, b) != odd) && logic == Some(false != odd) && sum == Some(add_ovf_u(size, a, b) != odd)
        &&& kind == 2 ==> sub == Some(eq_w(size, a, b) != odd) && logic == Some(eq_w(size, a, zero) != odd) && sum == Some(eq_w(size, add_w(size, a, b), zero) != odd)
        &&& kind == 3 ==> sub == Some(lt_u(size, b, a) == odd) && logic == Some(eq_w(size, a, zero) != odd)
        &&& kind == 4 ==> sub == Some(lt_s(size, sub_w(size, a, b), zero) != odd) && logic == Some(lt_s(size, a, zero) != odd) && sum == Some(lt_s(size, add_w(size, a, b), zero) != odd)
        &&& kind == 6 ==> sub == Some(lt_s(size, a, b) != odd) && logic == Some(lt_s(size, a, zero) != odd)
        &&& kind != 0 && kind != 1 && kind != 2 && kind != 3 && kind != 4 && kind != 5 && kind != 6 ==> sub == Some(lt_s(size, b, a) == odd) && logic == Some(lt_s(size, zero, a) == odd)
    }),
{
    lemma_sub_flags(size, a, b);
    lemma_negative(size, a);
    lemma_negative(size, add_w(size, a, b));
    lemma_zero(size, a);
    lemma_trunc_bound(size, a);
    lemma_trunc_bound(size, b);
    lemma_trunc_twice(size, a.wrapping_add(b));
}

/// Условие cc как терм.
fn sym_cond(f: &SFlags, cc: u8) -> (r: Option<T>)
    ensures match r { Some(t) => forall|env: Env, x: Flags| #![trigger flags_ok(*f, env, x)] flags_ok(*f, env, x) ==> holds(cc, x) == Some(eval(*t, env) != 0), None => true },
{
    let kind = cc >> 1;
    let not = cc & 1 != 0;
    let zero = con(0);
    // Терм и надо ли его отрицать.
    let (t, flip) = match f {
        SFlags::Unknown => return None,
        SFlags::Mul(o) => if kind <= 1 { (o.clone(), false) } else { return None },
        SFlags::Logic(size, r) => {
            let size = *size;
            if !(size == 1 || size == 2 || size == 4 || size == 8) { return None; }
            proof { assert forall|env: Env| #![trigger eval(**r, env)] negative(size, eval(**r, env)) == lt_s(size, eval(**r, env), 0) && (trunc(size, eval(**r, env)) == 0) == (sval(size, eval(**r, env)) == 0) && trunc(size, 0) == 0 && sval(size, 0) == 0 by { lemma_negative(size, eval(**r, env)); lemma_zero(size, eval(**r, env)); } }
            match kind {
                0 | 1 => (con(0), false),
                2 | 3 => (mk_eq(size, r, &zero), false),
                4 | 6 => (mk_lt_s(size, r, &zero), false),
                5 => return None,
                _ => (mk_lt_s(size, &zero, r), true),
            }
        },
        SFlags::Sub(size, a, b) => {
            let size = *size;
            if !(size == 1 || size == 2 || size == 4 || size == 8) { return None; }
            proof { assert forall|env: Env| #![trigger eval(**a, env)] true implies { let (x, y) = (eval(**a, env), eval(**b, env)); let r = sub_w(size, x, y);
                (trunc(size, r) == 0) == eq_w(size, x, y) && (negative(size, r) != sub_ovf_s(size, x, y)) == lt_s(size, x, y) && negative(size, r) == lt_s(size, r, 0) } by { lemma_sub_flags(size, eval(**a, env), eval(**b, env)); } }
            match kind {
                0 => (div_wide(BOp::SubOvS, size, a, b), false),
                1 => (mk_lt_u(size, a, b), false),
                2 => (mk_eq(size, a, b), false),
                3 => (mk_lt_u(size, b, a), true),
                4 => {
                    let d = mk_sub(a, b);
                    let w = mk_trunc(size, &d);
                    proof { assert forall|env: Env| #![trigger eval(**a, env)] eval(*w, env) == sub_w(size, eval(**a, env), eval(**b, env)) by { assert(eval(*d, env) == eval(**a, env).wrapping_sub(eval(**b, env))); } }
                    (mk_lt_s(size, &w, &zero), false)
                },
                5 => return None,
                6 => (mk_lt_s(size, a, b), false),
                _ => (mk_lt_s(size, b, a), true),
            }
        },
        SFlags::Add(size, a, b) => {
            let size = *size;
            if !(size == 1 || size == 2 || size == 4 || size == 8) { return None; }
            let d = mk_add(a, b);
            let w = mk_trunc(size, &d);
            proof { assert forall|env: Env| #![trigger eval(**a, env)] eval(*w, env) == add_w(size, eval(**a, env), eval(**b, env)) && trunc(size, 0) == 0 && negative(size, eval(*w, env)) == lt_s(size, eval(*w, env), 0) by {
                lemma_wrapping(eval(**a, env), eval(**b, env));
                assert(eval(*d, env) == add(eval(**a, env), eval(**b, env)));
                lemma_negative(size, eval(*w, env));
            } }
            match kind {
                0 => (div_wide(BOp::AddOvS, size, a, b), false),
                1 => (div_wide(BOp::AddOvU, size, a, b), false),
                2 => (mk_eq(size, &w, &zero), false),
                4 => (mk_lt_s(size, &w, &zero), false),
                _ => return None,
            }
        },
    };
    let r = if flip != not { mk_zero(&t) } else { t.clone() };
    proof { assert forall|env: Env, x: Flags| #![trigger flags_ok(*f, env, x)] flags_ok(*f, env, x) implies holds(cc, x) == Some(eval(*r, env) != 0) by {
        let v = eval(*t, env);
        match f {
            SFlags::Sub(size, a, b) => { lemma_holds(cc, *size, eval(**a, env), eval(**b, env)); assert(eval(*zero, env) == 0); },
            SFlags::Add(size, a, b) => { lemma_holds(cc, *size, eval(**a, env), eval(**b, env)); assert(eval(*zero, env) == 0); },
            SFlags::Logic(size, a) => { lemma_holds(cc, *size, eval(**a, env), 0); assert(eval(*zero, env) == 0); },
            _ => {},
        }
        assert(eval(*r, env) == (if flip != not { flag(v == 0) } else { v }));
    } }
    Some(r)
}

} // verus!

// ---------- Инструкции ----------

verus! {

fn sym_nop(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Nop => settled(Some(s)),
        _ => McSym::Fail,
    }
}

fn sym_ret(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Ret => match SymCpu::below(&s.reg(RSP)) {
            Some(d) => if d == 0 {
                let sp = mk_add(&var(TOP), &con(8));
                proof { assert forall|env: Env| #![trigger eval(*sp, env)] eval(*sp, env) == env(TOP).wrapping_add(8) by { lemma_wrapping(env(TOP), 8); } }
                McSym::Return(s.set(8, RSP, &sp))
            } else { McSym::Fail },
            None => McSym::Fail,
        },
        _ => McSym::Fail,
    }
}

fn sym_call(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Call { rel } => match (helper_at_x(&code.helpers, rel), SymCpu::below(&s.reg(RSP))) {
            (Some(e), Some(d)) => if d % 16 == 8 { McSym::Throw(e) } else { McSym::Fail },
            _ => McSym::Fail,
        },
        _ => McSym::Fail,
    }
}

fn sym_jmp(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Jmp { to } => settled(Some(s.at(to))),
        _ => McSym::Fail,
    }
}

fn sym_jcc(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Jcc { cc, to } => match sym_cond(&s.flags, cc) {
            Some(t) => match decide(facts, &t) {
                Some(yes) => {
                    let n = if yes { s.copy(to) } else { s.copy(s.pc) };
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && hold(facts@, env) implies holds(cc, c.flags) == Some(yes) && rep(n, env, if yes { c.at(to) } else { c }) by { assert(flags_ok(s.flags, env, c.flags)); let _ = eval(*t, env); reveal(rep); } }
                    settled(Some(n))
                },
                None => McSym::Split(t),
            },
            None => McSym::Fail,
        },
        _ => McSym::Fail,
    }
}

fn sym_push(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Push { reg } => {
            let old = s.reg(RSP);
            let v = s.reg(reg);
            let sp = mk_sub(&old, &con(8));
            settled(s.set(8, RSP, &sp).store(8, &sp, &v))
        },
        _ => McSym::Fail,
    }
}

fn sym_pop(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Pop { reg } => {
            let old = s.reg(RSP);
            match s.load(8, &old) {
                Some(v) => {
                    let sp = mk_add(&old, &con(8));
                    proof { assert forall|env: Env| #![trigger eval(*sp, env)] eval(*sp, env) == eval(*old, env).wrapping_add(8) by { lemma_wrapping(eval(*old, env), 8); } }
                    settled(Some(s.set(8, RSP, &sp).set(8, reg, &v)))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_mov(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Mov { size, dst, src } => if !size_ok(size) { McSym::Fail } else { match s.read(size, src) { Some(v) => settled(s.write(size, dst, &v)), None => McSym::Fail } },
        _ => McSym::Fail,
    }
}

fn sym_extend(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Extend { signed, from, size, dst, src } => if !size_ok(size) { McSym::Fail } else {
            match s.read(from, src) {
                Some(v) => { let w = if signed { mk_sext(from, &v) } else { v.clone() }; settled(Some(s.set(size, dst, &w))) },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_lea(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Lea { size, dst, addr } => if !size_ok(size) { McSym::Fail } else { let v = s.address(addr); settled(Some(s.set(size, dst, &v))) },
        _ => McSym::Fail,
    }
}

fn sym_set(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Set { cc, dst } => match sym_cond(&s.flags, cc) {
            Some(t) => {
                let z = mk_zero(&t);
                let v = mk_zero(&z);
                proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies holds(cc, c.flags) == Some(eval(*t, env) != 0) && eval(*v, env) == flag(eval(*t, env) != 0) by { assert(flags_ok(s.flags, env, c.flags)); let _ = eval(*z, env); } }
                settled(Some(s.set(1, dst, &v)))
            },
            None => McSym::Fail,
        },
        _ => McSym::Fail,
    }
}

fn sym_cmov(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Cmov { cc, size, dst, src } => if !size_ok(size) { McSym::Fail } else {
            match (sym_cond(&s.flags, cc), s.read(size, src)) {
                (Some(t), Some(v)) => match decide(facts, &t) {
                    Some(yes) => {
                        let old = s.reg(dst);
                        let w = if yes { v } else { old };
                        proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && hold(facts@, env) implies holds(cc, c.flags) == Some(yes) by { assert(flags_ok(s.flags, env, c.flags)); let _ = eval(*t, env); } }
                        settled(Some(s.set(size, dst, &w)))
                    },
                    None => McSym::Split(t),
                },
                _ => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_signrdx(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::SignRdx { size } => if !size_ok(size) { McSym::Fail } else { let a = s.reg(RAX); let v = div_sar(size, &a, &con(63)); settled(Some(s.set(size, RDX, &v))) },
        _ => McSym::Fail,
    }
}

fn sym_signrax(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::SignRax { size } => if !size_ok(size) { McSym::Fail } else { let a = s.reg(RAX); let v = if size == 8 { mk_sext(4, &a) } else { mk_sext(2, &a) }; settled(Some(s.set(size, RAX, &v))) },
        _ => McSym::Fail,
    }
}

fn sym_xchg(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Xchg { size, a, b } => if !size_ok(size) { McSym::Fail } else { let (x, y) = (s.reg(a), s.reg(b)); settled(Some(s.set(size, a, &y).set(size, b, &x))) },
        _ => McSym::Fail,
    }
}

/// Ответ двуместной операции.
fn alu_terms(op: AluOp, size: u8, a: &T, b: &T) -> (r: (T, SFlags))
    ensures forall|env: Env| #![trigger eval(**a, env)] eval(*r.0, env) == alu_result(op, size, eval(**a, env), eval(**b, env)) && flags_ok(r.1, env, alu_flags(op, size, eval(**a, env), eval(**b, env))),
{
    proof { assert forall|env: Env| #![trigger eval(**a, env)] true implies {
        let (x, y) = (eval(**a, env), eval(**b, env));
        &&& add(x, y) == x.wrapping_add(y)
        &&& trunc(size, x & y) == trunc(size, trunc(size, x & y))
    } by { lemma_wrapping(eval(**a, env), eval(**b, env)); lemma_trunc_twice(size, eval(**a, env) & eval(**b, env)); } }
    match op {
        AluOp::Add => { let t = mk_add(a, b); (mk_trunc(size, &t), SFlags::Add(size, a.clone(), b.clone())) },
        AluOp::Sub | AluOp::Cmp => { let t = mk_sub(a, b); (mk_trunc(size, &t), SFlags::Sub(size, a.clone(), b.clone())) },
        AluOp::And => { let t = mk_and(a, b); let r = mk_trunc(size, &t); (r.clone(), SFlags::Logic(size, r)) },
        AluOp::Or => { let t = mk_or(a, b); let r = mk_trunc(size, &t); (r.clone(), SFlags::Logic(size, r)) },
        AluOp::Xor => { let t = mk_xor(a, b); let r = mk_trunc(size, &t); (r.clone(), SFlags::Logic(size, r)) },
    }
}

fn sym_alu(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Alu { op, size, dst, src } => if !size_ok(size) { McSym::Fail } else {
            match (s.read(size, dst), s.read(size, src)) {
                (Some(a), Some(b)) => {
                    let (r, f) = alu_terms(op, size, &a, &b);
                    let t = s.copy(s.pc).with(f);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(alu_flags(op, size, eval(*a, env), eval(*b, env)))) by { lemma_with(s, t, f, env, c, alu_flags(op, size, eval(*a, env), eval(*b, env))); } }
                    if op == AluOp::Cmp { settled(Some(t)) } else { settled(t.write(size, dst, &r)) }
                },
                _ => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_test(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Test { size, a, b } => match (s.read(size, a), s.read(size, b)) {
            (Some(a), Some(b)) => {
                let (r, f) = alu_terms(AluOp::And, size, &a, &b);
                let t = s.copy(s.pc).with(f);
                proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(alu_flags(AluOp::And, size, eval(*a, env), eval(*b, env)))) by { lemma_with(s, t, f, env, c, alu_flags(AluOp::And, size, eval(*a, env), eval(*b, env))); } }
                settled(Some(t))
            },
            _ => McSym::Fail,
        },
        _ => McSym::Fail,
    }
}

fn sym_imul(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Imul { size, dst, a, b } => if !size_ok(size) { McSym::Fail } else {
            match (s.read(size, a), s.read(size, b)) {
                (Some(a), Some(b)) => {
                    let f = SFlags::Mul(div_wide(BOp::MulOvS, size, &a, &b));
                    let p = mk_mul(&a, &b);
                    let r = mk_trunc(size, &p);
                    let t = s.copy(s.pc).with(f);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(mul_flags(mul_ovf_s(size, eval(*a, env), eval(*b, env))))) && eval(*r, env) == mul_w(size, eval(*a, env), eval(*b, env)) by {
                        assert(eval(*f->Mul_0, env) == flag(mul_ovf_s(size, eval(*a, env), eval(*b, env))));
                        lemma_with(s, t, f, env, c, mul_flags(mul_ovf_s(size, eval(*a, env), eval(*b, env))));
                        assert(eval(*p, env) == mul(eval(*a, env), eval(*b, env)));
                        lemma_wrapping(eval(*a, env), eval(*b, env));
                    } }
                    settled(Some(t.set(size, dst, &r)))
                },
                _ => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_not(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Not { size, dst } => if !size_ok(size) { McSym::Fail } else { match s.read(size, dst) { Some(a) => { let v = mk_not(&a); settled(s.write(size, dst, &v)) }, None => McSym::Fail } },
        _ => McSym::Fail,
    }
}

fn sym_neg(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Neg { size, dst } => if !size_ok(size) { McSym::Fail } else {
            match s.read(size, dst) {
                Some(a) => {
                    let zero = con(0);
                    let (r, f) = alu_terms(AluOp::Sub, size, &zero, &a);
                    let t = s.copy(s.pc).with(f);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(alu_flags(AluOp::Sub, size, 0, eval(*a, env)))) && eval(*r, env) == sub_w(size, 0, eval(*a, env)) by {
                        assert(eval(*zero, env) == 0);
                        lemma_with(s, t, f, env, c, alu_flags(AluOp::Sub, size, 0, eval(*a, env)));
                    } }
                    settled(t.write(size, dst, &r))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

// inc и dec: о флагах после них эта сторона молчит.

fn sym_inc(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Inc { size, dst } => if !size_ok(size) { McSym::Fail } else {
            match s.read(size, dst) {
                Some(a) => {
                    let one = con(1);
                    let (r, _) = alu_terms(AluOp::Add, size, &a, &one);
                    let t = s.copy(s.pc).with(SFlags::Unknown);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(Flags { cf: c.flags.cf, ..alu_flags(AluOp::Add, size, eval(*a, env), 1) })) && eval(*r, env) == add_w(size, eval(*a, env), 1) by {
                        assert(eval(*one, env) == 1);
                        let _ = eval(*a, env);
                        lemma_with(s, t, SFlags::Unknown, env, c, Flags { cf: c.flags.cf, ..alu_flags(AluOp::Add, size, eval(*a, env), 1) });
                    } }
                    settled(t.write(size, dst, &r))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_dec(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Dec { size, dst } => if !size_ok(size) { McSym::Fail } else {
            match s.read(size, dst) {
                Some(a) => {
                    let one = con(1);
                    let (r, _) = alu_terms(AluOp::Sub, size, &a, &one);
                    let t = s.copy(s.pc).with(SFlags::Unknown);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(Flags { cf: c.flags.cf, ..alu_flags(AluOp::Sub, size, eval(*a, env), 1) })) && eval(*r, env) == sub_w(size, eval(*a, env), 1) by {
                        assert(eval(*one, env) == 1);
                        let _ = eval(*a, env);
                        lemma_with(s, t, SFlags::Unknown, env, c, Flags { cf: c.flags.cf, ..alu_flags(AluOp::Sub, size, eval(*a, env), 1) });
                    } }
                    settled(t.write(size, dst, &r))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_mulwide(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::MulWide { signed, size, src } => if !size_ok(size) { McSym::Fail } else {
            match s.read(size, src) {
                Some(b) => {
                    let a = s.reg(RAX);
                    let f = SFlags::Mul(div_wide(if signed { BOp::MulOvS } else { BOp::MulOvU }, size, &a, &b));
                    let high = div_wide(if signed { BOp::MulHiS } else { BOp::MulHiU }, size, &a, &b);
                    let p = mk_mul(&a, &b);
                    let low = mk_trunc(size, &p);
                    let t = s.copy(s.pc).with(f);
                    let ghost overflow = |env: Env| if signed { mul_ovf_s(size, eval(*a, env), eval(*b, env)) } else { mul_ovf_u(size, eval(*a, env), eval(*b, env)) };
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(mul_flags(overflow(env)))) && eval(*low, env) == mul_w(size, eval(*a, env), eval(*b, env)) by {
                        assert(eval(*f->Mul_0, env) == flag(overflow(env)));
                        lemma_with(s, t, f, env, c, mul_flags(overflow(env)));
                        assert(eval(*p, env) == mul(eval(*a, env), eval(*b, env)));
                        lemma_wrapping(eval(*a, env), eval(*b, env));
                    } }
                    settled(Some(t.set(size, RAX, &low).set(size, RDX, &high)))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_shift(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Shift { op, size, dst, count } => if !size_ok(size) { McSym::Fail } else {
            match s.read(size, dst) {
                Some(a) => {
                    let n = match count { Count::Imm(n) => con(n), Count::Cl => s.reg(RCX) };
                    let r = match op { ShiftOp::Shl => mk_shl(size, &a, &n), ShiftOp::Shr => div_shr(size, &a, &n), ShiftOp::Sar => div_sar(size, &a, &n) };
                    let t = s.copy(s.pc).with(SFlags::Unknown);
                    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) implies ({
                        let k = match count { Count::Imm(n) => n, Count::Cl => c.reg(RCX) } & count_mask(size);
                        let x = eval(*a, env);
                        &&& rep(t, env, c.with(shift_flags(op, size, x, k, c.flags)))
                        &&& eval(*r, env) == (match op { ShiftOp::Shl => shl(size, x, k), ShiftOp::Shr => shr(size, x, k), ShiftOp::Sar => sar(size, x, k) })
                    }) by {
                        let k = match count { Count::Imm(n) => n, Count::Cl => c.reg(RCX) };
                        lemma_with(s, t, SFlags::Unknown, env, c, shift_flags(op, size, eval(*a, env), k & count_mask(size), c.flags));
                        assert(eval(*n, env) == k);
                        assert((k & 63) & 63 == k & 63 && (k & 31) & 31 == k & 31) by (bit_vector);
                    } }
                    settled(t.write(size, dst, &r))
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

fn sym_div(code: &Code, facts: &Vec<Fact>, s: SymCpu, ins: Ins) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, execute(*code, c, ins)),
{
    hide(Cpu::set); hide(Cpu::store); hide(Cpu::load); hide(Cpu::settle); hide(Cpu::with); hide(Cpu::address); hide(Cpu::reg); hide(alu_flags);
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies flags_ok(s.flags, env, c.flags) && c.top == env(TOP) by { reveal(rep); } }
    match ins {
        Ins::Div { signed, size, src } => if size != 4 && size != 8 { McSym::Fail } else {
            match s.read(size, src) {
                Some(b) => {
                    let a = s.reg(RAX);
                    let (div, rem) = if signed { (BOp::DivS, BOp::RemS) } else { (BOp::DivU, BOp::RemU) };
                    let v = sym_divide(facts, div, signed, size, &a, &b);
                    let d = s.reg(RDX);
                    let high = mk_trunc(size, &d);
                    let fill = if signed { div_sar(size, &a, &con(63)) } else { con(0) };
                    match v {
                        Answer::Value(q) => if same(&high, &fill) {
                            let r = div_wide(rem, size, &a, &b);
                            let t = s.copy(s.pc).with(SFlags::Unknown);
                            proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies rep(t, env, c.with(no_flags())) by { lemma_with(s, t, SFlags::Unknown, env, c, no_flags()); } }
                            proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) implies trunc(size, c.reg(RDX)) == (if signed { sar(size, c.reg(RAX), 63) } else { 0 }) by { assert(eval(*high, env) == trunc(size, eval(*d, env))); assert(eval(*fill, env) == eval(*high, env)); } }
                            settled(Some(t.set(size, RAX, &q).set(size, RDX, &r)))
                        } else { McSym::Fail },
                        Answer::Throw(e) => {
                            // Деление на ноль — исключение при любом rdx, переполнение — только при верном.
                            if same(&high, &fill) || e == Exn::DivideByZero && !signed {
                                proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && same_terms(*high, *fill) implies trunc(size, c.reg(RDX)) == (if signed { sar(size, c.reg(RAX), 63) } else { 0 }) by { assert(eval(*high, env) == trunc(size, eval(*d, env))); assert(eval(*fill, env) == eval(*high, env)); } }
                                proof { assert forall|env: Env, c: Cpu| #![trigger rep(s, env, c)] rep(s, env, c) && good(env) && hold(facts@, env) implies execute(*code, c, ins) == Step::Throw(e) by { let _ = eval(*a, env); } }
                                McSym::Throw(e)
                            } else { McSym::Fail }
                        },
                        Answer::Split(t) => McSym::Split(t),
                        Answer::Fail => McSym::Fail,
                    }
                },
                None => McSym::Fail,
            }
        },
        _ => McSym::Fail,
    }
}

spec fn same_terms(a: Term, b: Term) -> bool { a == b }

fn size_ok(size: u8) -> (r: bool) ensures r == is_size(size) { size == 1 || size == 2 || size == 4 || size == 8 }

proof fn lemma_with(s: SymCpu, t: SymCpu, f: SFlags, env: Env, c: Cpu, x: Flags)
    requires rep(s, env, c), flags_ok(f, env, x), t.regs@ == s.regs@, t.frame@ == s.frame@, t.pc == s.pc, t.flags == f,
    ensures rep(t, env, c.with(x)),
{
    reveal(rep);
}

pub fn sym_step(code: &Code, facts: &Vec<Fact>, s: &SymCpu) -> (r: McSym)
    ensures forall|env: Env, c: Cpu| #![trigger rep(*s, env, c)] rep(*s, env, c) && good(env) && hold(facts@, env) ==> mc_agrees(r, env, step(*code, c)),
{
    hide(execute); hide(s_decode);
    match decode(&code.bytes, s.pc) {
        Some(d) => {
            let t = s.copy(d.next);
            proof { assert forall|env: Env, c: Cpu| #![trigger rep(*s, env, c)] rep(*s, env, c) implies rep(t, env, c.at(d.next)) && c.pc == s.pc by { reveal(rep); } }
            match d.ins {
                Ins::Nop => sym_nop(code, facts, t, d.ins),
                Ins::Ret => sym_ret(code, facts, t, d.ins),
                Ins::Call { .. } => sym_call(code, facts, t, d.ins),
                Ins::Jmp { .. } => sym_jmp(code, facts, t, d.ins),
                Ins::Jcc { .. } => sym_jcc(code, facts, t, d.ins),
                Ins::Push { .. } => sym_push(code, facts, t, d.ins),
                Ins::Pop { .. } => sym_pop(code, facts, t, d.ins),
                Ins::Mov { .. } => sym_mov(code, facts, t, d.ins),
                Ins::Extend { .. } => sym_extend(code, facts, t, d.ins),
                Ins::Lea { .. } => sym_lea(code, facts, t, d.ins),
                Ins::Set { .. } => sym_set(code, facts, t, d.ins),
                Ins::Cmov { .. } => sym_cmov(code, facts, t, d.ins),
                Ins::SignRdx { .. } => sym_signrdx(code, facts, t, d.ins),
                Ins::SignRax { .. } => sym_signrax(code, facts, t, d.ins),
                Ins::Xchg { .. } => sym_xchg(code, facts, t, d.ins),
                Ins::Alu { .. } => sym_alu(code, facts, t, d.ins),
                Ins::Test { .. } => sym_test(code, facts, t, d.ins),
                Ins::Imul { .. } => sym_imul(code, facts, t, d.ins),
                Ins::Not { .. } => sym_not(code, facts, t, d.ins),
                Ins::Neg { .. } => sym_neg(code, facts, t, d.ins),
                Ins::Inc { .. } => sym_inc(code, facts, t, d.ins),
                Ins::Dec { .. } => sym_dec(code, facts, t, d.ins),
                Ins::MulWide { .. } => sym_mulwide(code, facts, t, d.ins),
                Ins::Shift { .. } => sym_shift(code, facts, t, d.ins),
                Ins::Div { .. } => sym_div(code, facts, t, d.ins),
            }
        },
        None => McSym::Fail,
    }
}

} // verus!
