// Исполнители: те же определения IL и x64 в виде кода. Каждая функция возвращает ровно то, что сказано
// в определении, поэтому проверка исполнителей на настоящей среде и процессоре проверяет и сами определения.
use crate::il::*;
use crate::word::*;
use crate::x64::*;
#[allow(unused_imports)]
use vstd::arithmetic::div_mod::*;
use vstd::prelude::*;

verus! {

// ---------- Числа ----------

pub fn modulus_x(size: u8) -> (m: i128)
    ensures m == modulus(size), 0x100 <= m <= 0x1_0000_0000_0000_0000,
{
    match size { 1 => 0x100, 2 => 0x1_0000, 4 => 0x1_0000_0000, _ => 0x1_0000_0000_0000_0000 }
}

pub proof fn lemma_trunc_bound(size: u8, v: u64)
    ensures 0 <= trunc(size, v) < modulus(size),
{
    assert(v & 0xff <= 0xff) by (bit_vector);
    assert(v & 0xffff <= 0xffff) by (bit_vector);
    assert(v & 0xffff_ffff <= 0xffff_ffff) by (bit_vector);
}

pub fn uval_x(size: u8, v: u64) -> (x: i128)
    ensures x == uval(size, v), 0 <= x < modulus(size),
{
    proof { lemma_trunc_bound(size, v); }
    trunc(size, v) as i128
}

pub fn sval_x(size: u8, v: u64) -> (x: i128)
    ensures x == sval(size, v), -(modulus(size) / 2) <= x < modulus(size) / 2,
{
    let u = uval_x(size, v);
    let m = modulus_x(size);
    if u < m / 2 { u } else { u - m }
}

pub fn fits_s_x(size: u8, x: i128) -> (r: bool) ensures r == fits_s(size, x as int) {
    let m = modulus_x(size);
    -(m / 2) <= x && x < m / 2
}

pub fn fits_u_x(size: u8, x: i128) -> (r: bool) ensures r == fits_u(size, x as int) { 0 <= x && x < modulus_x(size) }

pub proof fn lemma_mod_neg(y: int, m: int)
    requires m > 0,
    ensures (-y) % m == (if y % m == 0 { 0 } else { m - y % m }),
{
    let q = y / m;
    let k = y % m;
    lemma_fundamental_div_mod(y, m);
    if k == 0 {
        assert(-y == (-q) * m + 0) by (nonlinear_arith) requires y == m * q + k, k == 0;
        lemma_fundamental_div_mod_converse(-y, m, -q, 0);
    } else {
        assert(-y == (-q - 1) * m + (m - k)) by (nonlinear_arith) requires y == m * q + k;
        lemma_fundamental_div_mod_converse(-y, m, -q - 1, m - k);
    }
}

pub fn wrap_x(size: u8, x: i128) -> (r: u64)
    requires -0x8000_0000_0000_0000_0000_0000_0000_0000 < x,
    ensures r == wrap(size, x as int),
{
    let m = modulus_x(size);
    if x >= 0 {
        (x % m) as u64
    } else {
        let k = (-x) % m;
        proof {
            let (y, m) = (-x as int, m as int);
            lemma_mod_neg(y, m);
        }
        if k == 0 { 0 } else { (m - k) as u64 }
    }
}

pub fn lt_u_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == lt_u(size, a, b) { trunc(size, a) < trunc(size, b) }
pub fn lt_s_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == lt_s(size, a, b) { sval_x(size, a) < sval_x(size, b) }
pub fn eq_w_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == eq_w(size, a, b) { trunc(size, a) == trunc(size, b) }
pub fn add_ovf_s_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == add_ovf_s(size, a, b) { !fits_s_x(size, sval_x(size, a) + sval_x(size, b)) }
pub fn add_ovf_u_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == add_ovf_u(size, a, b) { !fits_u_x(size, uval_x(size, a) + uval_x(size, b)) }
pub fn sub_ovf_s_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == sub_ovf_s(size, a, b) { !fits_s_x(size, sval_x(size, a) - sval_x(size, b)) }

fn product_s(size: u8, a: u64, b: u64) -> (p: i128)
    ensures p == sval(size, a) * sval(size, b), -0x4000_0000_0000_0000_0000_0000_0000_0000 <= p <= 0x4000_0000_0000_0000_0000_0000_0000_0000,
{
    let (x, y) = (sval_x(size, a), sval_x(size, b));
    proof {
        assert(-0x4000_0000_0000_0000_0000_0000_0000_0000 <= x * y <= 0x4000_0000_0000_0000_0000_0000_0000_0000) by (nonlinear_arith)
            requires -0x8000_0000_0000_0000 <= x <= 0x8000_0000_0000_0000, -0x8000_0000_0000_0000 <= y <= 0x8000_0000_0000_0000;
    }
    x * y
}

fn product_u(size: u8, a: u64, b: u64) -> (p: u128)
    ensures p == uval(size, a) * uval(size, b),
{
    let (x, y) = (trunc(size, a) as u128, trunc(size, b) as u128);
    proof { assert(0 <= x * y <= 0xffff_ffff_ffff_ffff_ffff_ffff_ffff_ffff) by (nonlinear_arith) requires 0 <= x <= 0xffff_ffff_ffff_ffff, 0 <= y <= 0xffff_ffff_ffff_ffff; }
    x * y
}

pub fn mul_ovf_s_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == mul_ovf_s(size, a, b) { !fits_s_x(size, product_s(size, a, b)) }
pub fn mul_ovf_u_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == mul_ovf_u(size, a, b) {
    proof { assert(uval(size, a) * uval(size, b) >= 0) by (nonlinear_arith) requires uval(size, a) >= 0, uval(size, b) >= 0; }
    product_u(size, a, b) >= modulus_x(size) as u128
}

pub fn mul_hi_s_x(size: u8, a: u64, b: u64) -> (r: u64)
    ensures r == mul_hi_s(size, a, b),
{
    let p = product_s(size, a, b);
    let m = modulus_x(size);
    if p >= 0 {
        wrap_x(size, p / m)
    } else {
        // Деление с округлением вниз.
        let q = (-p + (m - 1)) / m;
        proof {
            let (p, m) = (p as int, m as int);
            assert(p / m == -((-p + (m - 1)) / m)) by (nonlinear_arith) requires m > 0;
            assert(0 <= q <= -p + (m - 1)) by (nonlinear_arith) requires m > 0, q == (-p + (m - 1)) / m, p < 0;
        }
        wrap_x(size, -q)
    }
}

pub fn mul_hi_u_x(size: u8, a: u64, b: u64) -> (r: u64)
    ensures r == mul_hi_u(size, a, b),
{
    let m = modulus_x(size) as u128;
    ((product_u(size, a, b) / m) % m) as u64
}

pub fn div_ovf_x(size: u8, a: u64, b: u64) -> (r: bool) ensures r == div_ovf(size, a, b) {
    sval_x(size, a) == -(modulus_x(size) / 2) && sval_x(size, b) == -1
}

pub proof fn lemma_zero(size: u8, v: u64)
    ensures (trunc(size, v) == 0) == (sval(size, v) == 0), (trunc(size, v) == 0) == (uval(size, v) == 0),
{
    lemma_trunc_bound(size, v);
}

pub fn div_s_x(size: u8, a: u64, b: u64) -> (r: u64)
    requires trunc(size, b) != 0,
    ensures r == div_s(size, a, b),
{
    proof { lemma_zero(size, b); }
    let (x, y) = (sval_x(size, a), sval_x(size, b));
    let (p, d) = (if x < 0 { -x } else { x }, if y < 0 { -y } else { y });
    let q = p / d;
    proof { assert(0 <= q <= p) by (nonlinear_arith) requires q == p as int / d as int, d > 0, p >= 0; }
    wrap_x(size, if (x < 0) != (y < 0) { -q } else { q })
}

pub fn rem_s_x(size: u8, a: u64, b: u64) -> (r: u64)
    requires trunc(size, b) != 0,
    ensures r == rem_s(size, a, b),
{
    proof { lemma_zero(size, b); }
    let (x, y) = (sval_x(size, a), sval_x(size, b));
    let (p, d) = (if x < 0 { -x } else { x }, if y < 0 { -y } else { y });
    let q = p % d;
    proof { assert(0int % d as int == 0) by (nonlinear_arith) requires d > 0; }
    wrap_x(size, if x < 0 { -q } else { q })
}

pub fn div_u_x(size: u8, a: u64, b: u64) -> (r: u64)
    requires trunc(size, b) != 0,
    ensures r == div_u(size, a, b),
{
    wrap_x(size, uval_x(size, a) / uval_x(size, b))
}

pub fn rem_u_x(size: u8, a: u64, b: u64) -> (r: u64)
    requires trunc(size, b) != 0,
    ensures r == rem_u(size, a, b),
{
    wrap_x(size, uval_x(size, a) % uval_x(size, b))
}

// ---------- x64 ----------

pub struct CpuX { pub pc: u64, pub regs: [u64; 16], pub flags: Flags, pub top: u64, pub frame: Vec<Word> }

pub enum StepX { Next(CpuX), Return(CpuX), Throw(Exn), Stuck }

impl CpuX {
    pub open spec fn spec(self) -> Cpu { Cpu { pc: self.pc, regs: self.regs@, flags: self.flags, top: self.top, frame: self.frame@ } }

    pub fn reg(&self, r: u8) -> (v: u64) ensures v == self.spec().reg(r) { if r < 16 { self.regs[r as usize] } else { 0 } }

    pub fn set(self, size: u8, r: u8, v: u64) -> (s: CpuX) ensures s.spec() == self.spec().set(size, r, v) {
        let word = if size == 4 { trunc(4, v) } else { put_low(size, self.reg(r), v) };
        let mut s = self;
        if r < 16 { s.regs[r as usize] = word; }
        s
    }

    pub fn address(&self, a: Addr) -> (v: u64) ensures v == self.spec().address(a) {
        let base = match a.base { Some(r) => self.reg(r), None => 0 };
        let index = match a.index { Some(r) => self.reg(r), None => 0 };
        base.wrapping_add(index.wrapping_mul(a.scale)).wrapping_add(a.disp)
    }

    pub fn slot(&self, size: u8, at: u64) -> (i: Option<usize>)
        ensures match i { Some(i) => self.spec().slot(size, at) == Some(i as int) && i < self.frame.len(), None => self.spec().slot(size, at).is_none() },
    {
        if (size == 4 || size == 8) && at % 8 == self.top % 8 && self.reg(RSP) <= at && at < self.top {
            let i = (self.top - at) / 8 - 1;
            if i < self.frame.len() as u64 { Some(i as usize) } else { None }
        } else {
            None
        }
    }

    pub fn load(&self, size: u8, at: u64) -> (v: Option<u64>) ensures v == self.spec().load(size, at) {
        match self.slot(size, at) {
            Some(i) => match self.frame[i] {
                Word::Full(w) => Some(trunc(size, w)),
                Word::Low(w) => if size == 4 { Some(trunc(4, w)) } else { None },
                Word::Empty => None,
            },
            None => None,
        }
    }

    pub fn store(self, size: u8, at: u64, v: u64) -> (s: Option<CpuX>)
        ensures match s { Some(s) => self.spec().store(size, at, v) == Some(s.spec()), None => self.spec().store(size, at, v).is_none() },
    {
        match self.slot(size, at) {
            Some(i) => {
                let word = if size == 8 { Word::Full(v) } else {
                    match self.frame[i] { Word::Full(w) => Word::Full(put_low(4, w, v)), _ => Word::Low(trunc(4, v)) }
                };
                let mut s = self;
                s.frame.set(i, word);
                Some(s)
            },
            None => None,
        }
    }

    pub fn read(&self, size: u8, o: Opnd) -> (v: Option<u64>) ensures v == self.spec().read(size, o) {
        match o {
            Opnd::Reg(r) => Some(trunc(size, self.reg(r))),
            Opnd::Mem(a) => self.load(size, self.address(a)),
            Opnd::Imm(v) => Some(trunc(size, v)),
        }
    }

    pub fn write(self, size: u8, o: Opnd, v: u64) -> (s: Option<CpuX>)
        ensures match s { Some(s) => self.spec().write(size, o, v) == Some(s.spec()), None => self.spec().write(size, o, v).is_none() },
    {
        match o {
            Opnd::Reg(r) => Some(self.set(size, r, v)),
            Opnd::Mem(a) => { let at = self.address(a); self.store(size, at, v) },
            Opnd::Imm(_) => None,
        }
    }

    pub fn with(self, flags: Flags) -> (s: CpuX) ensures s.spec() == self.spec().with(flags) { let mut s = self; s.flags = flags; s }

    pub fn at(self, pc: u64) -> (s: CpuX) ensures s.spec() == self.spec().at(pc) { let mut s = self; s.pc = pc; s }

    pub fn settle(self) -> (s: CpuX) ensures s.spec() == self.spec().settle() {
        let mut s = self;
        let sp = s.reg(RSP);
        let n = s.frame.len();
        for i in 0..n
            invariant
                n == s.frame.len() == self.frame.len(), sp == self.spec().reg(RSP),
                s.pc == self.pc, s.regs == self.regs, s.flags == self.flags, s.top == self.top,
                forall|j: int| 0 <= j < n ==> s.frame@[j] == (if j < i && self.top - 8 * (j + 1) < sp { Word::Empty } else { self.frame@[j] }),
        {
            if (s.top as i128) - 8 * (i as i128 + 1) < sp as i128 { s.frame.set(i, Word::Empty); }
        }
        assert(s.frame@ =~= self.spec().settle().frame);
        s
    }
}

impl StepX {
    pub open spec fn spec(self) -> Step {
        match self { StepX::Next(s) => Step::Next(s.spec()), StepX::Return(s) => Step::Return(s.spec()), StepX::Throw(e) => Step::Throw(e), StepX::Stuck => Step::Stuck }
    }
}

fn next_x(s: Option<CpuX>) -> (r: StepX)
    ensures match s { Some(s) => r.spec() == next(Some(s.spec())), None => r.spec() == Step::Stuck },
{
    match s { Some(s) => StepX::Next(s.settle()), None => StepX::Stuck }
}

pub fn alu_result_x(op: AluOp, size: u8, a: u64, b: u64) -> (r: u64) ensures r == alu_result(op, size, a, b) {
    match op {
        AluOp::Add => add_w(size, a, b),
        AluOp::Sub | AluOp::Cmp => sub_w(size, a, b),
        AluOp::And => trunc(size, a & b),
        AluOp::Or => trunc(size, a | b),
        AluOp::Xor => trunc(size, a ^ b),
    }
}

pub fn alu_flags_x(op: AluOp, size: u8, a: u64, b: u64) -> (f: Flags) ensures f == alu_flags(op, size, a, b) {
    let r = alu_result_x(op, size, a, b);
    match op {
        AluOp::Add => result_flags(size, r, Some(add_ovf_u_x(size, a, b)), Some(add_ovf_s_x(size, a, b))),
        AluOp::Sub | AluOp::Cmp => result_flags(size, r, Some(lt_u_x(size, a, b)), Some(sub_ovf_s_x(size, a, b))),
        _ => result_flags(size, r, Some(false), Some(false)),
    }
}

pub fn helper_at_x(helpers: &Vec<(u64, Exn)>, rel: u64) -> (e: Option<Exn>) ensures e == helper_at(helpers@, rel) {
    let mut i = 0;
    assert(helpers@.skip(0) =~= helpers@);
    while i < helpers.len()
        invariant i <= helpers.len(), helper_at(helpers@, rel) == helper_at(helpers@.skip(i as int), rel),
        decreases helpers.len() - i,
    {
        if helpers[i].0 == rel { return Some(helpers[i].1); }
        assert(helpers@.skip(i as int).skip(1) =~= helpers@.skip(i as int + 1));
        i += 1;
    }
    None
}

pub fn execute_x(code: &Code, s: CpuX, ins: Ins) -> (r: StepX)
    ensures r.spec() == execute(*code, s.spec(), ins),
{
    match ins {
        Ins::Nop => next_x(Some(s)),
        Ins::Ret => if s.reg(RSP) == s.top { let sp = s.top.wrapping_add(8); StepX::Return(s.set(8, RSP, sp)) } else { StepX::Stuck },
        Ins::Call { rel } => match helper_at_x(&code.helpers, rel) {
            Some(e) => if s.reg(RSP) % 16 == 0 { StepX::Throw(e) } else { StepX::Stuck },
            None => StepX::Stuck,
        },
        Ins::Jmp { to } => next_x(Some(s.at(to))),
        Ins::Jcc { cc, to } => match holds(cc, s.flags) {
            Some(yes) => next_x(Some(if yes { s.at(to) } else { s })),
            None => StepX::Stuck,
        },
        Ins::Push { reg } => {
            let sp = s.reg(RSP).wrapping_sub(8);
            let v = s.reg(reg);
            next_x(s.set(8, RSP, sp).store(8, sp, v))
        },
        Ins::Pop { reg } => match s.load(8, s.reg(RSP)) {
            Some(v) => { let sp = s.reg(RSP).wrapping_add(8); next_x(Some(s.set(8, RSP, sp).set(8, reg, v))) },
            None => StepX::Stuck,
        },
        Ins::Mov { size, dst, src } => match s.read(size, src) {
            Some(v) => next_x(s.write(size, dst, v)),
            None => StepX::Stuck,
        },
        Ins::Extend { signed, from, size, dst, src } => match s.read(from, src) {
            Some(v) => next_x(Some(s.set(size, dst, if signed { sext(from, v) } else { v }))),
            None => StepX::Stuck,
        },
        Ins::Lea { size, dst, addr } => { let v = s.address(addr); next_x(Some(s.set(size, dst, v))) },
        Ins::Alu { op, size, dst, src } => match (s.read(size, dst), s.read(size, src)) {
            (Some(a), Some(b)) => {
                let t = s.with(alu_flags_x(op, size, a, b));
                if op == AluOp::Cmp { next_x(Some(t)) } else { next_x(t.write(size, dst, alu_result_x(op, size, a, b))) }
            },
            _ => StepX::Stuck,
        },
        Ins::Test { size, a, b } => match (s.read(size, a), s.read(size, b)) {
            (Some(a), Some(b)) => next_x(Some(s.with(alu_flags_x(AluOp::And, size, a, b)))),
            _ => StepX::Stuck,
        },
        Ins::Imul { size, dst, a, b } => match (s.read(size, a), s.read(size, b)) {
            (Some(a), Some(b)) => next_x(Some(s.with(mul_flags(mul_ovf_s_x(size, a, b))).set(size, dst, mul_w(size, a, b)))),
            _ => StepX::Stuck,
        },
        Ins::Not { size, dst } => match s.read(size, dst) {
            Some(a) => next_x(s.write(size, dst, !a)),
            None => StepX::Stuck,
        },
        Ins::Neg { size, dst } => match s.read(size, dst) {
            Some(a) => next_x(s.with(alu_flags_x(AluOp::Sub, size, 0, a)).write(size, dst, sub_w(size, 0, a))),
            None => StepX::Stuck,
        },
        Ins::Inc { size, dst } => match s.read(size, dst) {
            Some(a) => {
                let mut f = alu_flags_x(AluOp::Add, size, a, 1);
                f.cf = s.flags.cf;
                next_x(s.with(f).write(size, dst, add_w(size, a, 1)))
            },
            None => StepX::Stuck,
        },
        Ins::Dec { size, dst } => match s.read(size, dst) {
            Some(a) => {
                let mut f = alu_flags_x(AluOp::Sub, size, a, 1);
                f.cf = s.flags.cf;
                next_x(s.with(f).write(size, dst, sub_w(size, a, 1)))
            },
            None => StepX::Stuck,
        },
        Ins::MulWide { signed, size, src } => match s.read(size, src) {
            Some(b) => {
                let a = s.reg(RAX);
                let high = if signed { mul_hi_s_x(size, a, b) } else { mul_hi_u_x(size, a, b) };
                let flags = mul_flags(if signed { mul_ovf_s_x(size, a, b) } else { mul_ovf_u_x(size, a, b) });
                next_x(Some(s.with(flags).set(size, RAX, mul_w(size, a, b)).set(size, RDX, high)))
            },
            None => StepX::Stuck,
        },
        Ins::Div { signed, size, src } => match s.read(size, src) {
            Some(b) => {
                let a = s.reg(RAX);
                let fill = if signed { sar(size, a, 63) } else { 0 };
                if trunc(size, b) == 0 {
                    StepX::Throw(Exn::DivideByZero)
                } else if trunc(size, s.reg(RDX)) != fill {
                    StepX::Stuck
                } else if signed && div_ovf_x(size, a, b) {
                    StepX::Throw(Exn::Overflow)
                } else if signed {
                    next_x(Some(s.with(no_flags()).set(size, RAX, div_s_x(size, a, b)).set(size, RDX, rem_s_x(size, a, b))))
                } else {
                    next_x(Some(s.with(no_flags()).set(size, RAX, div_u_x(size, a, b)).set(size, RDX, rem_u_x(size, a, b))))
                }
            },
            None => StepX::Stuck,
        },
        Ins::Shift { op, size, dst, count } => match s.read(size, dst) {
            Some(a) => {
                let n = (match count { Count::Imm(n) => n, Count::Cl => s.reg(RCX) }) & count_mask(size);
                let r = match op { ShiftOp::Shl => shl(size, a, n), ShiftOp::Shr => shr(size, a, n), ShiftOp::Sar => sar(size, a, n) };
                let f = shift_flags(op, size, a, n, s.flags);
                next_x(s.with(f).write(size, dst, r))
            },
            None => StepX::Stuck,
        },
        Ins::Set { cc, dst } => match holds(cc, s.flags) {
            Some(yes) => next_x(Some(s.set(1, dst, flag(yes)))),
            None => StepX::Stuck,
        },
        Ins::Cmov { cc, size, dst, src } => match (holds(cc, s.flags), s.read(size, src)) {
            (Some(yes), Some(v)) => { let old = s.reg(dst); next_x(Some(s.set(size, dst, if yes { v } else { old }))) },
            _ => StepX::Stuck,
        },
        Ins::SignRdx { size } => { let v = sar(size, s.reg(RAX), 63); next_x(Some(s.set(size, RDX, v))) },
        Ins::SignRax { size } => { let v = if size == 8 { sext(4, s.reg(RAX)) } else { sext(2, s.reg(RAX)) }; next_x(Some(s.set(size, RAX, v))) },
        Ins::Xchg { size, a, b } => { let (x, y) = (s.reg(a), s.reg(b)); next_x(Some(s.set(size, a, y).set(size, b, x))) },
    }
}

pub fn step_x(code: &Code, s: CpuX) -> (r: StepX)
    ensures r.spec() == step(*code, s.spec()),
{
    match decode(&code.bytes, s.pc) {
        Some(d) => execute_x(code, s.at(d.next), d.ins),
        None => StepX::Stuck,
    }
}

} // verus!

// ---------- IL ----------

verus! {

/// Как .NET отвечает там, где стандарт молчит: счётчик сдвига по маске, переменные с нулями, исключение у остатка.
pub open spec fn usual() -> Unspecified {
    Unspecified {
        shift: |op: Shift, size: u8, a: u64, n: u64| match op { Shift::Left => shl(size, a, n), Shift::RightS => sar(size, a, n), Shift::RightU => shr(size, a, n) },
        local: |i: int| 0u64,
        rem_throws: true,
    }
}

pub struct IlX { pub pc: u64, pub args: Vec<Val>, pub locals: Vec<Val>, pub stack: Vec<Val> }

pub enum IlStepX { Next(IlX), Done(Outcome), Stuck }

pub fn size_of_x(v: Val) -> (r: u8) ensures r == size_of(v) { match v { Val::I4(_) => 4, Val::I8(_) => 8 } }
pub fn word_of_x(v: Val) -> (r: u64) ensures r == word_of(v) { match v { Val::I4(x) => x as u64, Val::I8(x) => x } }
pub fn val_x(size: u8, w: u64) -> (r: Val) ensures r == val(size, w) { if size == 8 { Val::I8(w) } else { Val::I4(word32(w)) } }

pub fn narrow_x(ty: Ty, v: Val) -> (r: Option<Val>) ensures r == narrow(ty, v) {
    match (ty, v) {
        (Ty::I8, Val::I8(_)) | (Ty::N, Val::I8(_)) | (Ty::I4, Val::I4(_)) => Some(v),
        (Ty::N, Val::I4(x)) => Some(Val::I8(sext(4, x as u64))),
        (Ty::I1, Val::I4(x)) => Some(val_x(4, sext(1, x as u64))),
        (Ty::U1, Val::I4(x)) => Some(val_x(4, trunc(1, x as u64))),
        (Ty::I2, Val::I4(x)) => Some(val_x(4, sext(2, x as u64))),
        (Ty::U2, Val::I4(x)) => Some(val_x(4, trunc(2, x as u64))),
        _ => None,
    }
}

pub fn rel_holds_x(rel: Rel, size: u8, a: u64, b: u64) -> (r: bool) ensures r == rel_holds(rel, size, a, b) {
    match rel {
        Rel::Eq => eq_w_x(size, a, b),
        Rel::Ne => !eq_w_x(size, a, b),
        Rel::LtS => lt_s_x(size, a, b),
        Rel::LtU => lt_u_x(size, a, b),
        Rel::GtS => lt_s_x(size, b, a),
        Rel::GtU => lt_u_x(size, b, a),
        Rel::LeS => !lt_s_x(size, b, a),
        Rel::LeU => !lt_u_x(size, b, a),
        Rel::GeS => !lt_s_x(size, a, b),
        Rel::GeU => !lt_u_x(size, a, b),
    }
}

fn checked_x(overflow: bool, r: u64) -> (v: Result<u64, Exn>) ensures v == checked(overflow, r) { if overflow { Err(Exn::Overflow) } else { Ok(r) } }

pub fn binary_x(op: BinOp, size: u8, a: u64, b: u64) -> (r: Result<u64, Exn>) ensures r == binary(usual(), op, size, a, b) {
    let zero = trunc(size, b) == 0;
    match op {
        BinOp::Add => Ok(add_w(size, a, b)),
        BinOp::Sub => Ok(sub_w(size, a, b)),
        BinOp::Mul => Ok(mul_w(size, a, b)),
        BinOp::And => Ok(trunc(size, a & b)),
        BinOp::Or => Ok(trunc(size, a | b)),
        BinOp::Xor => Ok(trunc(size, a ^ b)),
        BinOp::DivS => if zero { Err(Exn::DivideByZero) } else { checked_x(div_ovf_x(size, a, b), div_s_x(size, a, b)) },
        BinOp::RemS => if zero { Err(Exn::DivideByZero) } else { checked_x(div_ovf_x(size, a, b), rem_s_x(size, a, b)) },
        BinOp::DivU => if zero { Err(Exn::DivideByZero) } else { Ok(div_u_x(size, a, b)) },
        BinOp::RemU => if zero { Err(Exn::DivideByZero) } else { Ok(rem_u_x(size, a, b)) },
        BinOp::AddOvS => checked_x(add_ovf_s_x(size, a, b), add_w(size, a, b)),
        BinOp::AddOvU => checked_x(add_ovf_u_x(size, a, b), add_w(size, a, b)),
        BinOp::SubOvS => checked_x(sub_ovf_s_x(size, a, b), sub_w(size, a, b)),
        BinOp::SubOvU => checked_x(lt_u_x(size, a, b), sub_w(size, a, b)),
        BinOp::MulOvS => checked_x(mul_ovf_s_x(size, a, b), mul_w(size, a, b)),
        BinOp::MulOvU => checked_x(mul_ovf_u_x(size, a, b), mul_w(size, a, b)),
    }
}

/// Ответ сдвига уже обрезан до своего размера.
pub proof fn lemma_shift_trunc(size: u8, v: u64, n: u64)
    ensures
        trunc(size, shl(size, v, n)) == shl(size, v, n),
        trunc(size, shr(size, v, n)) == shr(size, v, n),
        trunc(size, sar(size, v, n)) == sar(size, v, n),
{
    lemma_trunc_twice(size, v);
    lemma_trunc_twice(size, lsl(v, n & count_mask(size)));
    lemma_trunc_twice(size, lsr(sext(size, v), n & count_mask(size)) | (if negative(8, sext(size, v)) { !lsr(0xffff_ffff_ffff_ffff, n & count_mask(size)) } else { 0u64 }));
    let k = n & count_mask(size);
    let t = trunc(size, v);
    if k < 64 {
        assert(t & 0xff == t ==> (t >> k) & 0xff == t >> k) by (bit_vector);
        assert(t & 0xffff == t ==> (t >> k) & 0xffff == t >> k) by (bit_vector);
        assert(t & 0xffff_ffff == t ==> (t >> k) & 0xffff_ffff == t >> k) by (bit_vector);
    } else {
        assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0) by (bit_vector);
    }
}

pub proof fn lemma_trunc_twice(size: u8, v: u64)
    ensures trunc(size, trunc(size, v)) == trunc(size, v),
{
    assert((v & 0xff) & 0xff == v & 0xff) by (bit_vector);
    assert((v & 0xffff) & 0xffff == v & 0xffff) by (bit_vector);
    assert((v & 0xffff_ffff) & 0xffff_ffff == v & 0xffff_ffff) by (bit_vector);
}

pub fn shifted_x(op: Shift, size: u8, a: u64, n: u32) -> (r: u64) ensures r == shifted(usual(), op, size, a, n) {
    proof { lemma_shift_trunc(size, a, n as u64); }
    match op { Shift::Left => shl(size, a, n as u64), Shift::RightS => sar(size, a, n as u64), Shift::RightU => shr(size, a, n as u64) }
}

pub fn converted_x(to: Num, from: u8, w: u64) -> (r: Val) ensures r == converted(to, from, w) {
    match to {
        Num::I1 => val_x(4, sext(1, w)),
        Num::U1 => val_x(4, trunc(1, w)),
        Num::I2 => val_x(4, sext(2, w)),
        Num::U2 => val_x(4, trunc(2, w)),
        Num::I4 | Num::U4 => val_x(4, w),
        Num::I8 => Val::I8(sext(from, w)),
        Num::U8 => Val::I8(trunc(from, w)),
    }
}

pub fn in_range_x(to: Num, x: i128) -> (r: bool) ensures r == in_range(to, x as int) {
    match to {
        Num::I1 => fits_s_x(1, x), Num::U1 => fits_u_x(1, x), Num::I2 => fits_s_x(2, x), Num::U2 => fits_u_x(2, x),
        Num::I4 => fits_s_x(4, x), Num::U4 => fits_u_x(4, x), Num::I8 => fits_s_x(8, x), Num::U8 => fits_u_x(8, x),
    }
}

impl IlX {
    pub open spec fn spec(self) -> IlState { IlState { pc: self.pc, args: self.args@, locals: self.locals@, stack: self.stack@ } }

    fn top(&self, k: usize) -> (v: Option<Val>) ensures v == self.spec().top(k as int) {
        if k < self.stack.len() { Some(self.stack[self.stack.len() - 1 - k]) } else { None }
    }

    fn pair(&self, mix: bool) -> (r: Option<(u8, u64, u64)>) ensures r == pair(self.spec(), mix) {
        match (self.top(1), self.top(0)) {
            (Some(a), Some(b)) => if size_of_x(a) == size_of_x(b) { Some((size_of_x(a), word_of_x(a), word_of_x(b))) }
                else if mix { Some((8, sext(size_of_x(a), word_of_x(a)), sext(size_of_x(b), word_of_x(b)))) } else { None },
            _ => None,
        }
    }

    /// Снять k значений и положить одно.
    fn put(self, k: usize, v: Val) -> (s: IlX)
        requires k <= self.stack.len(),
        ensures s.spec() == self.spec().drop(k as int).push(v),
    {
        let mut s = self;
        let n = s.stack.len() - k;
        s.stack.truncate(n);
        s.stack.push(v);
        s
    }

    fn cut(self, k: usize) -> (s: IlX)
        requires k <= self.stack.len(),
        ensures s.spec() == self.spec().drop(k as int),
    {
        let mut s = self;
        let n = s.stack.len() - k;
        s.stack.truncate(n);
        s
    }

    fn at(self, pc: u64) -> (s: IlX) ensures s.spec() == self.spec().at(pc) { let mut s = self; s.pc = pc; s }
}

impl IlStepX {
    pub open spec fn spec(self) -> IlStep {
        match self { IlStepX::Next(s) => IlStep::Next(s.spec()), IlStepX::Done(o) => IlStep::Done(o), IlStepX::Stuck => IlStep::Stuck }
    }
}

pub fn il_execute_x(m: &Method, s: IlX, ins: Il) -> (r: IlStepX)
    ensures r.spec() == il_execute(*m, usual(), s.spec(), ins),
{
    assert(s.stack@.take(s.stack@.len() as int) =~= s.stack@);
    match ins {
        Il::Nop => IlStepX::Next(s),
        Il::LdArg(n) => if n < s.args.len() as u64 { let v = s.args[n as usize]; IlStepX::Next(s.put(0, v)) } else { IlStepX::Stuck },
        Il::LdLoc(n) => if n < s.locals.len() as u64 { let v = s.locals[n as usize]; IlStepX::Next(s.put(0, v)) } else { IlStepX::Stuck },
        Il::StArg(n) => match s.top(0) {
            Some(v) => if n < s.args.len() as u64 && n < m.args.len() as u64 {
                match narrow_x(m.args[n as usize], v) {
                    Some(v) => { let mut t = s.cut(1); t.args.set(n as usize, v); IlStepX::Next(t) },
                    None => IlStepX::Stuck,
                }
            } else { IlStepX::Stuck },
            None => IlStepX::Stuck,
        },
        Il::StLoc(n) => match s.top(0) {
            Some(v) => if n < s.locals.len() as u64 && n < m.locals.len() as u64 {
                match narrow_x(m.locals[n as usize], v) {
                    Some(v) => { let mut t = s.cut(1); t.locals.set(n as usize, v); IlStepX::Next(t) },
                    None => IlStepX::Stuck,
                }
            } else { IlStepX::Stuck },
            None => IlStepX::Stuck,
        },
        Il::Const(v) => IlStepX::Next(s.put(0, v)),
        Il::Dup => match s.top(0) { Some(v) => IlStepX::Next(s.put(0, v)), None => IlStepX::Stuck },
        Il::Pop => match s.top(0) { Some(_) => IlStepX::Next(s.cut(1)), None => IlStepX::Stuck },
        Il::Ret => match (m.ret, s.top(0)) {
            (None, None) => IlStepX::Done(Outcome::Return(None)),
            (Some(ty), Some(v)) => match narrow_x(ty, v) {
                Some(v) => if s.stack.len() == 1 { IlStepX::Done(Outcome::Return(Some(v))) } else { IlStepX::Stuck },
                None => IlStepX::Stuck,
            },
            _ => IlStepX::Stuck,
        },
        Il::Br { to } => IlStepX::Next(s.at(to)),
        Il::BrIf { on, to } => match s.top(0) {
            Some(v) => { let t = s.cut(1); IlStepX::Next(if (word_of_x(v) != 0) == on { t.at(to) } else { t }) },
            None => IlStepX::Stuck,
        },
        Il::BrCmp { rel, to } => match s.pair(mixes_rel(rel)) {
            Some((size, a, b)) => { let t = s.cut(2); IlStepX::Next(if rel_holds_x(rel, size, a, b) { t.at(to) } else { t }) },
            None => IlStepX::Stuck,
        },
        Il::Cmp(rel) => match s.pair(mixes_rel(rel)) {
            Some((size, a, b)) => IlStepX::Next(s.put(2, Val::I4(if rel_holds_x(rel, size, a, b) { 1 } else { 0 }))),
            None => IlStepX::Stuck,
        },
        Il::Bin(op) => match s.pair(mixes(op)) {
            Some((size, a, b)) => match binary_x(op, size, a, b) {
                Ok(r) => IlStepX::Next(s.put(2, val_x(size, r))),
                Err(e) => IlStepX::Done(Outcome::Throw(e)),
            },
            None => IlStepX::Stuck,
        },
        Il::Shift(op) => match (s.top(1), s.top(0)) {
            (Some(a), Some(Val::I4(n))) => IlStepX::Next(s.put(2, val_x(size_of_x(a), shifted_x(op, size_of_x(a), word_of_x(a), n)))),
            _ => IlStepX::Stuck,
        },
        Il::Neg => match s.top(0) {
            Some(a) => IlStepX::Next(s.put(1, val_x(size_of_x(a), sub_w(size_of_x(a), 0, word_of_x(a))))),
            None => IlStepX::Stuck,
        },
        Il::Not => match s.top(0) {
            Some(a) => IlStepX::Next(s.put(1, val_x(size_of_x(a), !word_of_x(a)))),
            None => IlStepX::Stuck,
        },
        Il::Conv(to) => match s.top(0) {
            Some(a) => IlStepX::Next(s.put(1, converted_x(to, size_of_x(a), word_of_x(a)))),
            None => IlStepX::Stuck,
        },
        Il::ConvOv { to, unsigned } => match s.top(0) {
            Some(a) => {
                let x = if unsigned { uval_x(size_of_x(a), word_of_x(a)) } else { sval_x(size_of_x(a), word_of_x(a)) };
                if in_range_x(to, x) {
                    IlStepX::Next(s.put(1, if to == Num::I8 || to == Num::U8 { Val::I8(wrap_x(8, x)) } else { val_x(4, wrap_x(4, x)) }))
                } else {
                    IlStepX::Done(Outcome::Throw(Exn::Overflow))
                }
            },
            None => IlStepX::Stuck,
        },
    }
}

pub fn il_step_x(m: &Method, s: IlX) -> (r: IlStepX)
    ensures r.spec() == il_step(*m, usual(), s.spec()),
{
    match il_decode(&m.code, s.pc) {
        Some(d) => il_execute_x(m, s.at(d.next), d.ins),
        None => IlStepX::Stuck,
    }
}

} // verus!
