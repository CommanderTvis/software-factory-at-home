// Проверка перевода. Код метода разрезан подсказкой на куски: в каждом разрезе сказано, где стоит IL, где процессор и
// как их состояния связаны. От входа и от каждого разреза обе стороны выполняются в термах до возврата или до
// следующего разреза, и связь должна получиться снова. На каждом куске IL делает хотя бы один шаг, поэтому машинный
// код, который крутится вечно там, где IL кончается, принять нельзя.
use crate::divide::*;
use crate::facts::*;
use crate::il::*;
use crate::run::*;
use crate::sym_il::*;
use crate::sym_x64::*;
use crate::term::*;
use crate::theorem::*;
use crate::word::*;
use crate::x64::*;
use vstd::prelude::*;

verus! {

/// Разрез: состояния обеих сторон в общих переменных и то, что о переменных известно.
pub struct Cut { pub il: SymIl, pub mc: SymCpu, pub facts: Vec<Fact> }

/// Переменная ENTRY + r равна регистру r на входе в метод. У всех разрезов она одна и та же.
pub const ENTRY: u32 = 0xffff_ff00;

pub open spec fn entry(env: Env, start: Cpu) -> bool {
    &&& start.regs.len() == 16 && start.reg(RSP) == start.top
    &&& forall|r: u8| r < 16 ==> #[trigger] start.reg(r) == env((ENTRY + r) as u32)
}

// ---------- Подстановка ----------

/// Значения переменных после подстановки.
pub open spec fn sub_env(map: Seq<T>, env: Env) -> Env { |v: u32| if v < map.len() { eval(*map[v as int], env) } else { env(v) } }

/// Число, если известное говорит, что терм ему равен.
fn known(facts: &Vec<Fact>, t: &T) -> (r: Option<u64>)
    ensures match r { Some(c) => forall|env: Env| #![trigger eval(**t, env)] hold(facts@, env) ==> eval(**t, env) == c, None => true },
{
    if facts.len() == 0 { return None; }
    if let Some(c) = constant(t) { return Some(c); }
    if is_bool(t) {
        if let Some(b) = decide(facts, t) { return Some(if b { 1 } else { 0 }); }
    }
    let mut i = 0;
    while i < facts.len()
        invariant i <= facts.len(),
        decreases facts.len() - i,
    {
        if facts[i].yes {
            if let Term::B(BOp::Eq, size, a, z) = &*facts[i].cond {
                if let Some(c) = constant(z) {
                    if *size == 8 && same(a, t) {
                        proof { assert forall|env: Env| #![trigger eval(**t, env)] hold(facts@, env) implies eval(**t, env) == c by {
                            assert((eval(*facts@[i as int].cond, env) != 0) == facts@[i as int].yes);
                            assert(eval(**z, env) == c);
                        } }
                        return Some(c);
                    }
                }
            }
        }
        i += 1;
    }
    None
}

/// Терм заново: переменные заменены по map, известное подставлено, всё упрощено.
fn subst(t: &T, map: &Vec<T>, facts: &Vec<Fact>) -> (r: T)
    ensures forall|env: Env| #![trigger eval(*r, env)] hold(facts@, env) ==> eval(*r, env) == eval(**t, sub_env(map@, env)),
    decreases **t,
{
    let r = match &**t {
        Term::C(c) => con(*c),
        Term::V(v) => if (*v as u64) < map.len() as u64 { map[*v as usize].clone() } else { var(*v) },
        Term::Sum(k, a, rest) => { let x = subst(a, map, facts); let y = subst(rest, map, facts); let z = mk_scale(*k, &x); mk_add(&z, &y) },
        Term::U(op, size, a) => { let x = subst(a, map, facts); match op { UOp::Trunc => mk_trunc(*size, &x), UOp::Sext => mk_sext(*size, &x) } },
        Term::B(op, size, a, b) => {
            let x = subst(a, map, facts);
            let y = subst(b, map, facts);
            proof { assert forall|env: Env| #![trigger eval(*x, env)] hold(facts@, env) implies apply(*op, *size, eval(*x, env), eval(*y, env)) == eval(**t, sub_env(map@, env)) by { let _ = eval(*y, env); } }
            match op {
                BOp::Mul => mk_mul(&x, &y),
                BOp::And => mk_and(&x, &y),
                BOp::Or => mk_or(&x, &y),
                BOp::Xor => mk_xor(&x, &y),
                BOp::Shl => mk_shl(*size, &x, &y),
                BOp::Shr => div_shr(*size, &x, &y),
                BOp::Sar => div_sar(*size, &x, &y),
                BOp::Eq => mk_eq(*size, &x, &y),
                BOp::LtU => mk_lt_u(*size, &x, &y),
                BOp::LtS => mk_lt_s(*size, &x, &y),
                _ => div_wide(*op, *size, &x, &y),
            }
        },
    };
    let q = match known(facts, &r) { Some(c) => con(c), None => r.clone() };
    proof { assert forall|env: Env| #![trigger eval(*q, env)] hold(facts@, env) implies eval(*q, env) == eval(**t, sub_env(map@, env)) by { assert(eval(*r, env) == eval(**t, sub_env(map@, env))); } }
    q
}

/// Равны ли t после подстановки и x при всём известном.
pub fn equal(t: &T, map: &Vec<T>, facts: &Vec<Fact>, x: &T) -> (yes: bool)
    ensures yes ==> forall|env: Env| #![trigger eval(**x, env)] #![trigger eval(**t, sub_env(map@, env))] hold(facts@, env) ==> eval(**t, sub_env(map@, env)) == eval(**x, env),
{
    let none: Vec<T> = Vec::new();
    let a = subst(t, map, facts);
    if same(&a, x) {
        proof { assert forall|env: Env| #![trigger eval(**x, env)] #![trigger eval(**t, sub_env(map@, env))] hold(facts@, env) implies eval(**t, sub_env(map@, env)) == eval(**x, env) by { assert(eval(*a, env) == eval(**x, env)); } }
        return true;
    }
    let b = subst(&a, &none, facts);
    let c = subst(x, &none, facts);
    proof { assert forall|env: Env| #![trigger eval(**x, env)] #![trigger eval(**t, sub_env(map@, env))] hold(facts@, env) && *b == *c implies eval(**t, sub_env(map@, env)) == eval(**x, env) by {
        assert(sub_env(none@, env) =~= env);
        assert(eval(*b, env) == eval(*a, sub_env(none@, env)));
        assert(eval(*c, env) == eval(**x, sub_env(none@, env)));
        assert(eval(*a, env) == eval(**t, sub_env(map@, env)));
    } }
    same(&b, &c)
}

// ---------- Вход в разрез ----------

/// Метка переменной, которую ещё не нашли.
const NOT_FOUND: u32 = 0xffff_fff0;

/// Если место pattern — ещё не найденная переменная, она равна тому, что в нём сейчас.
fn bind(map: &mut Vec<T>, pattern: &T, actual: &T)
    ensures final(map).len() == old(map).len(),
{
    let inner = match &**pattern { Term::U(_, _, a) => a, _ => pattern };
    if let Term::V(v) = &**inner {
        let v = *v as usize;
        if v < map.len() {
            let free = match &*map[v] { Term::V(w) => *w == NOT_FOUND, _ => false };
            if free { map.set(v, actual.clone()); }
        }
    }
}

pub const MAX_VARS: usize = 1000;

fn bind_values(map: &mut Vec<T>, p: &Vec<SVal>, a: &Vec<SVal>)
    ensures final(map).len() == old(map).len(),
{
    let ghost n = map.len();
    let mut i = 0;
    while i < p.len() && i < a.len() invariant map.len() == n, decreases p.len() - i, { bind(map, &p[i].t, &a[i].t); i += 1; }
}

/// Подстановка, при которой текущие состояния могут подойти разрезу. На веру она не принимается.
pub fn find_map(cut: &Cut, il: &SymIl, mc: &SymCpu) -> (map: Vec<T>)
    ensures map.len() == MAX_VARS,
{
    let mut map: Vec<T> = Vec::new();
    while map.len() < MAX_VARS invariant map.len() <= MAX_VARS, decreases MAX_VARS - map.len(), { map.push(var(NOT_FOUND)); }
    let mut i = 0;
    while i < cut.mc.regs.len() && i < mc.regs.len() invariant map.len() == MAX_VARS, decreases mc.regs.len() - i, { bind(&mut map, &cut.mc.regs[i], &mc.regs[i]); i += 1; }
    let mut i = 0;
    while i < cut.mc.frame.len() && i < mc.frame.len() invariant map.len() == MAX_VARS, decreases mc.frame.len() - i, {
        match (&cut.mc.frame[i], &mc.frame[i]) {
            (SWord::Full(p), SWord::Full(a)) | (SWord::Low(p), SWord::Full(a)) | (SWord::Low(p), SWord::Low(a)) => bind(&mut map, p, a),
            _ => {},
        }
        i += 1;
    }
    bind_values(&mut map, &cut.il.args, &il.args);
    bind_values(&mut map, &cut.il.locals, &il.locals);
    bind_values(&mut map, &cut.il.stack, &il.stack);
    map
}

fn values_match(p: &Vec<SVal>, a: &Vec<SVal>, map: &Vec<T>, facts: &Vec<Fact>) -> (yes: bool)
    ensures yes ==> forall|env: Env| #![trigger values(a@, env)] hold(facts@, env) ==> values(p@, sub_env(map@, env)) == values(a@, env),
{
    if p.len() != a.len() { return false; }
    let mut i = 0;
    while i < p.len()
        invariant i <= p.len(), p.len() == a.len(), forall|j: int, env: Env| #![trigger value(a@[j], env)] 0 <= j < i && hold(facts@, env) ==> value(p@[j], sub_env(map@, env)) == value(a@[j], env),
        decreases p.len() - i,
    {
        if p[i].wide != a[i].wide { return false; }
        let (x, y) = if p[i].wide { (p[i].t.clone(), a[i].t.clone()) } else { (mk_trunc(4, &p[i].t), mk_trunc(4, &a[i].t)) };
        if !equal(&x, map, facts, &y) { return false; }
        proof { assert forall|env: Env| #![trigger value(a@[i as int], env)] hold(facts@, env) implies value(p@[i as int], sub_env(map@, env)) == value(a@[i as int], env) by {
            let e = sub_env(map@, env);
            lemma_val(4, eval(*p@[i as int].t, e));
            lemma_val(4, eval(*a@[i as int].t, env));
            assert(eval(*x, e) == eval(*y, env));
        } }
        i += 1;
    }
    proof { assert forall|env: Env| #![trigger values(a@, env)] hold(facts@, env) implies values(p@, sub_env(map@, env)) == values(a@, env) by {
        assert forall|j: int| 0 <= j < a@.len() implies values(p@, sub_env(map@, env))[j] == values(a@, env)[j] by { assert(value(p@[j], sub_env(map@, env)) == value(a@[j], env)); }
        assert(values(p@, sub_env(map@, env)) =~= values(a@, env));
    } }
    true
}

fn mc_match(p: &SymCpu, a: &SymCpu, map: &Vec<T>, facts: &Vec<Fact>) -> (yes: bool)
    requires map.len() == MAX_VARS,
    ensures yes ==> forall|env: Env, c: Cpu| #![trigger rep(*a, env, c)] rep(*a, env, c) && hold(facts@, env) ==> rep(*p, sub_env(map@, env), c),
{
    if p.pc != a.pc || p.regs.len() != 16 || a.regs.len() != 16 || p.frame.len() > a.frame.len() { return false; }
    match p.flags { SFlags::Unknown => {}, _ => return false }
    let mut i = 0;
    while i < 16
        invariant i <= 16, p.regs.len() == 16, a.regs.len() == 16, forall|j: int, env: Env| #![trigger eval(*a.regs@[j], env)] 0 <= j < i && hold(facts@, env) ==> eval(*p.regs@[j], sub_env(map@, env)) == eval(*a.regs@[j], env),
        decreases 16 - i,
    {
        if !equal(&p.regs[i], map, facts, &a.regs[i]) { return false; }
        i += 1;
    }
    let mut i = 0;
    while i < p.frame.len()
        invariant i <= p.frame.len() <= a.frame.len(),
            forall|j: int, env: Env, x: Word| #![trigger word_ok(a.frame@[j], env, x)] 0 <= j < i && hold(facts@, env) && word_ok(a.frame@[j], env, x) ==> word_ok(p.frame@[j], sub_env(map@, env), x),
        decreases p.frame.len() - i,
    {
        let ok = match (&p.frame[i], &a.frame[i]) {
            (SWord::Unknown, _) => true,
            (SWord::Full(x), SWord::Full(y)) => equal(x, map, facts, y),
            (SWord::Low(x), SWord::Full(y)) | (SWord::Low(x), SWord::Low(y)) => {
                let (x4, y4) = (mk_trunc(4, x), mk_trunc(4, y));
                let ok = equal(&x4, map, facts, &y4);
                proof { assert forall|env: Env, w: Word| #![trigger word_ok(a.frame@[i as int], env, w)] ok && hold(facts@, env) && word_ok(a.frame@[i as int], env, w) implies word_ok(p.frame@[i as int], sub_env(map@, env), w) by {
                    assert(eval(*x4, sub_env(map@, env)) == eval(*y4, env));
                } }
                ok
            },
            _ => false,
        };
        if !ok { return false; }
        i += 1;
    }
    proof { assert forall|env: Env, c: Cpu| #![trigger rep(*a, env, c)] rep(*a, env, c) && hold(facts@, env) implies rep(*p, sub_env(map@, env), c) by {
        reveal(rep);
        let e = sub_env(map@, env);
        assert(e(TOP) == env(TOP));
        assert forall|r: int| 0 <= r < 16 implies #[trigger] c.regs[r] == eval(*p.regs@[r], e) by { assert(c.regs[r] == eval(*a.regs@[r], env)); }
        assert forall|j: int| 0 <= j < p.frame@.len() implies word_ok(#[trigger] p.frame@[j], e, c.frame[j]) by { assert(word_ok(a.frame@[j], env, c.frame[j])); }
    } }
    true
}

fn facts_match(p: &Vec<Fact>, map: &Vec<T>, facts: &Vec<Fact>) -> (yes: bool)
    ensures yes ==> forall|env: Env| #![trigger hold(facts@, env)] hold(facts@, env) ==> hold(p@, sub_env(map@, env)),
{
    let mut i = 0;
    while i < p.len()
        invariant i <= p.len(), forall|j: int, env: Env| #![trigger eval(*p@[j].cond, sub_env(map@, env))] 0 <= j < i && hold(facts@, env) ==> (eval(*p@[j].cond, sub_env(map@, env)) != 0) == p@[j].yes,
        decreases p.len() - i,
    {
        let t = subst(&p[i].cond, map, facts);
        match decide(facts, &t) {
            Some(b) => if b != p[i].yes { return false; } else {
                proof { assert forall|env: Env| #![trigger eval(*p@[i as int].cond, sub_env(map@, env))] hold(facts@, env) implies (eval(*p@[i as int].cond, sub_env(map@, env)) != 0) == p@[i as int].yes by { assert(eval(*t, env) == eval(*p@[i as int].cond, sub_env(map@, env))); } }
            },
            None => return false,
        }
        i += 1;
    }
    true
}

/// Состояния обеих сторон — одни из тех, которые описывает разрез.
pub open spec fn at_cut(cut: Cut, start: Cpu, s: IlState, c: Cpu) -> bool {
    exists|env: Env| good(env) && #[trigger] entry(env, start) && hold(cut.facts@, env) && s == cut.il.state(env) && rep(cut.mc, env, c)
}

pub fn enter(cut: &Cut, facts: &Vec<Fact>, il: &SymIl, mc: &SymCpu) -> (yes: bool)
    ensures yes ==> forall|env: Env, start: Cpu, c: Cpu| #![trigger entry(env, start), rep(*mc, env, c)]
        good(env) && entry(env, start) && hold(facts@, env) && rep(*mc, env, c) ==> at_cut(*cut, start, il.state(env), c),
{
    if cut.il.pc != il.pc { return false; }
    let map = find_map(cut, il, mc);
    let yes = values_match(&cut.il.args, &il.args, &map, facts) && values_match(&cut.il.locals, &il.locals, &map, facts) && values_match(&cut.il.stack, &il.stack, &map, facts)
        && mc_match(&cut.mc, mc, &map, facts) && facts_match(&cut.facts, &map, facts);
    proof { assert forall|env: Env, start: Cpu, c: Cpu| #![trigger entry(env, start), rep(*mc, env, c)]
        yes && good(env) && entry(env, start) && hold(facts@, env) && rep(*mc, env, c) implies at_cut(*cut, start, il.state(env), c) by {
        let e = sub_env(map@, env);
        assert(e(TOP) == env(TOP));
        assert forall|r: u8| r < 16 implies #[trigger] start.reg(r) == e((ENTRY + r) as u32) by { }
        assert(entry(e, start));
        assert(values(il.args@, env) == values(cut.il.args@, e));
        assert(values(il.locals@, env) == values(cut.il.locals@, e));
        assert(values(il.stack@, env) == values(cut.il.stack@, e));
        assert(il.state(env) == cut.il.state(e));
    } }
    yes
}

// ---------- Обход ----------

/// Если IL из s кончается за n шагов, машинный код из c кончается так же.
#[verifier::opaque]
pub open spec fn done(m: Method, code: Code, start: Cpu, s: IlState, c: Cpu, n: nat) -> bool {
    il_run(m, usual(), s, n) is Some ==> ends(code, start, c, il_run(m, usual(), s, n)->0)
}

/// Это верно в каждом разрезе, пока IL остаётся меньше b шагов.
#[verifier::opaque]
pub open spec fn cuts_ok(m: Method, code: Code, cuts: Seq<Cut>, start: Cpu, b: nat) -> bool {
    forall|j: int, s: IlState, c: Cpu, n: nat| #![trigger at_cut(cuts[j], start, s, c), done(m, code, start, s, c, n)] 0 <= j < cuts.len() && n < b && at_cut(cuts[j], start, s, c) ==> done(m, code, start, s, c, n)
}

/// Куда пришёл IL: кончился или стоит в разрезе.
pub enum Goal { Value(Option<SVal>), Throw(Exn), State(SymIl) }

pub open spec fn answer(x: Option<SVal>, env: Env) -> Outcome { Outcome::Return(match x { Some(x) => Some(value(x, env)), None => None }) }

#[verifier::opaque]
pub open spec fn reached(m: Method, code: Code, start: Cpu, g: Goal, env: Env, c: Cpu, n: nat) -> bool {
    match g {
        Goal::Value(x) => ends(code, start, c, answer(x, env)),
        Goal::Throw(e) => ends(code, start, c, Outcome::Throw(e)),
        Goal::State(s) => done(m, code, start, s.state(env), c, n),
    }
}

proof fn lemma_mc_step(code: Code, start: Cpu, c: Cpu, o: Outcome)
    requires step(code, c) is Next, ends(code, start, step(code, c)->Next_0, o),
    ensures ends(code, start, c, o),
{
    hide(step);
    let d = step(code, c)->Next_0;
    let k = choose|k: nat| (#[trigger] mc_run(code, d, k)) is Some && same_end(start, o, mc_run(code, d, k)->0);
    assert(mc_run(code, c, k + 1) == mc_run(code, d, k));
}

proof fn lemma_mc_last(code: Code, start: Cpu, c: Cpu, o: Outcome)
    requires match step(code, c) { Step::Return(d) => same_end(start, o, End::Return(d)), Step::Throw(e) => same_end(start, o, End::Throw(e)), _ => false },
    ensures ends(code, start, c, o),
{
    hide(step); hide(same_end);
    assert(mc_run(code, c, 1) is Some);
}

proof fn lemma_reached(m: Method, code: Code, start: Cpu, g: Goal, env: Env, c: Cpu, n: nat)
    requires step(code, c) is Next, reached(m, code, start, g, env, step(code, c)->Next_0, n),
    ensures reached(m, code, start, g, env, c, n),
{
    hide(step);
    reveal(reached);
    reveal(done);
    match g {
        Goal::Value(x) => lemma_mc_step(code, start, c, answer(x, env)),
        Goal::Throw(e) => lemma_mc_step(code, start, c, Outcome::Throw(e)),
        Goal::State(s) => { if il_run(m, usual(), s.state(env), n) is Some { lemma_mc_step(code, start, c, il_run(m, usual(), s.state(env), n)->0); } },
    }
}

/// Что доказывает обход машинного кода из mc. Разрезы верны до n шагов включительно: IL уже сделал хотя бы один.
pub open spec fn mc_passes(m: Method, code: Code, cuts: Seq<Cut>, g: Goal, facts: Seq<Fact>, mc: SymCpu) -> bool {
    forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(m, code, cuts, start, n + 1)]
        good(env) && entry(env, start) && hold(facts, env) && rep(mc, env, c) && cuts_ok(m, code, cuts, start, n + 1) ==> reached(m, code, start, g, env, c, n)
}

/// Возвращённое состояние подходит: rsp, сохраняемые регистры и ответ.
pub fn returned(x: &Option<SVal>, facts: &Vec<Fact>, mc: &SymCpu) -> (yes: bool)
    ensures yes ==> forall|env: Env, start: Cpu, c: Cpu| #![trigger entry(env, start), rep(*mc, env, c)] good(env) && entry(env, start) && hold(facts@, env) && rep(*mc, env, c)
        ==> same_end(start, answer(*x, env), End::Return(c)),
{
    let none: Vec<T> = Vec::new();
    let sp = mc.reg(RSP);
    let up = mk_add(&var(TOP), &con(8));
    if !same(&sp, &up) { return false; }
    let saved = [3u8, 5, 12, 13, 14, 15];
    let mut i: usize = 0;
    while i < 6
        invariant i <= 6, saved@ == seq![3u8, 5, 12, 13, 14, 15], none@.len() == 0,
            forall|j: int, env: Env, c: Cpu| #![trigger rep(*mc, env, c), saved@[j]] 0 <= j < i && rep(*mc, env, c) && hold(facts@, env) ==> c.reg(saved@[j]) == env((ENTRY + saved@[j]) as u32),
        decreases 6 - i,
    {
        let r = saved[i];
        assert(r < 16);
        let t = mc.reg(r);
        let was = var(ENTRY + r as u32);
        if !equal(&t, &none, facts, &was) { return false; }
        proof { assert forall|env: Env, c: Cpu| #![trigger rep(*mc, env, c)] rep(*mc, env, c) && hold(facts@, env) implies c.reg(r) == env((ENTRY + r) as u32) by { assert(sub_env(none@, env) =~= env); assert(eval(*was, env) == env((ENTRY + r) as u32)); } }
        i += 1;
    }
    let ok = match x {
        None => true,
        Some(x) => {
            let rax = mc.reg(RAX);
            let a = if x.wide { rax.clone() } else { mk_trunc(4, &rax) };
            let b = word(x);
            let ok = equal(&a, &none, facts, &b);
            proof { assert forall|env: Env, c: Cpu| #![trigger rep(*mc, env, c)] ok && rep(*mc, env, c) && hold(facts@, env) implies trunc(size_of(value(*x, env)), c.reg(RAX)) == word_of(value(*x, env)) by {
                assert(sub_env(none@, env) =~= env);
                lemma_val(width(x.wide), eval(*x.t, env));
                assert(eval(*b, env) == word_of(value(*x, env)));
                assert(eval(*a, env) == trunc(width(x.wide), eval(*rax, env)));
            } }
            ok
        },
    };
    proof { assert forall|env: Env, start: Cpu, c: Cpu| #![trigger entry(env, start), rep(*mc, env, c)] ok && good(env) && entry(env, start) && hold(facts@, env) && rep(*mc, env, c)
        implies same_end(start, answer(*x, env), End::Return(c)) by {
        assert(start.reg(RSP) == env((ENTRY + RSP) as u32));
        assert(eval(*up, env) == add(env(TOP), 8));
        lemma_wrapping(env(TOP), 8);
        assert(c.reg(RSP) == eval(*sp, env));
        assert forall|r: u8| #[trigger] callee_saved(r) implies c.reg(r) == start.reg(r) by {
            let j = if r == 3 { 0 } else if r == 5 { 1 } else { r - 10 };
            assert(saved@[j] == r);
            assert(start.reg(r) == env((ENTRY + r) as u32));
        }
    } }
    ok
}

/// still — кусок начался в разрезе, и процессор ещё стоит в нём. Если связь уже верна, круг IL ничего не изменил (цикл
/// без следа в машинном коде), иначе процессору надо пройти свой круг.
fn explore_mc(m: &Method, code: &Code, cuts: &Vec<Cut>, g: &Goal, facts: &Vec<Fact>, mc: SymCpu, still: bool, fuel: &mut u64) -> (yes: bool)
    ensures yes ==> mc_passes(*m, *code, cuts@, *g, facts@, mc), *final(fuel) <= *old(fuel),
    decreases *old(fuel),
{
    hide(step); hide(same_end);
    if *fuel == 0 { return false; }
    *fuel = *fuel - 1;
    if let Goal::State(il) = g {
        let mut j = 0;
        while j < cuts.len()
            invariant j <= cuts.len(), *g == Goal::State(*il), *fuel < *old(fuel),
            decreases cuts.len() - j,
        {
            if cuts[j].il.pc == il.pc && cuts[j].mc.pc == mc.pc {
                let yes = enter(&cuts[j], facts, il, &mc);
                proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(*m, *code, cuts@, start, n + 1)]
                    yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies reached(*m, *code, start, *g, env, c, n) by {
                    reveal(cuts_ok);
                    reveal(reached);
                    assert(at_cut(cuts@[j as int], start, il.state(env), c));
                    assert(done(*m, *code, start, il.state(env), c, n));
                } }
                if yes || !still { return yes; }
            }
            j += 1;
        }
    }
    match sym_step(code, facts, &mc) {
        McSym::Next(t) => {
            let yes = explore_mc(m, code, cuts, g, facts, t, false, fuel);
            proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(*m, *code, cuts@, start, n + 1)]
                yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies reached(*m, *code, start, *g, env, c, n) by {
                assert(rep(t, env, step(*code, c)->Next_0));
                lemma_reached(*m, *code, start, *g, env, c, n);
            } }
            yes
        },
        McSym::Split(cond) => {
            let on = assume_fact(facts, &cond, true);
            let off = assume_fact(facts, &cond, false);
            let copy = mc.copy(mc.pc);
            proof { assert forall|env: Env, c: Cpu| #![trigger rep(mc, env, c)] rep(mc, env, c) implies rep(copy, env, c) by { reveal(rep); } }
            let yes = explore_mc(m, code, cuts, g, &on, copy, still, fuel) && explore_mc(m, code, cuts, g, &off, mc, still, fuel);
            proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(*m, *code, cuts@, start, n + 1)]
                yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies reached(*m, *code, start, *g, env, c, n) by {
                assert(rep(copy, env, c));
                assert(hold(on@, env) || hold(off@, env));
            } }
            yes
        },
        McSym::Return(t) => match g {
            Goal::Value(x) => {
                let yes = returned(x, facts, &t);
                proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(*m, *code, cuts@, start, n + 1)]
                    yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies reached(*m, *code, start, *g, env, c, n) by {
                    reveal(reached);
                    assert(rep(t, env, step(*code, c)->Return_0));
                    lemma_mc_last(*code, start, c, answer(*x, env));
                } }
                yes
            },
            _ => false,
        },
        McSym::Throw(e) => match g {
            Goal::Throw(f) => {
                let yes = e == *f;
                proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), cuts_ok(*m, *code, cuts@, start, n + 1)]
                    yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies reached(*m, *code, start, *g, env, c, n) by {
                    reveal(reached);
                    reveal(same_end);
                    lemma_mc_last(*code, start, c, Outcome::Throw(e));
                } }
                yes
            },
            _ => false,
        },
        McSym::Fail => false,
    }
}

/// Что доказывает обход IL. moved — IL сделал шаг с начала куска; без него можно полагаться только на меньшие прогоны.
pub open spec fn passes(m: Method, code: Code, cuts: Seq<Cut>, facts: Seq<Fact>, il: SymIl, mc: SymCpu, moved: bool) -> bool {
    forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), done(m, code, start, il.state(env), c, n)]
        good(env) && entry(env, start) && hold(facts, env) && rep(mc, env, c) && cuts_ok(m, code, cuts, start, if moved { n + 1 } else { n }) ==> done(m, code, start, il.state(env), c, n)
}

fn is_cut(cuts: &Vec<Cut>, pc: u64) -> bool {
    let mut j = 0;
    while j < cuts.len() decreases cuts.len() - j, { if cuts[j].il.pc == pc { return true; } j += 1; }
    false
}

proof fn lemma_fewer(m: Method, code: Code, cuts: Seq<Cut>, start: Cpu, a: nat, b: nat)
    requires cuts_ok(m, code, cuts, start, b), a <= b,
    ensures cuts_ok(m, code, cuts, start, a),
{
    reveal(cuts_ok);
}

fn explore(m: &Method, code: &Code, cuts: &Vec<Cut>, facts: &Vec<Fact>, il: SymIl, mc: SymCpu, moved: bool, still: bool, fuel: &mut u64) -> (yes: bool)
    ensures yes ==> passes(*m, *code, cuts@, facts@, il, mc, moved), *final(fuel) <= *old(fuel),
    decreases *old(fuel),
{
    hide(step); hide(il_step); hide(same_end);
    if *fuel == 0 { return false; }
    *fuel = *fuel - 1;
    if moved && is_cut(cuts, il.pc) {
        let g = Goal::State(il);
        let yes = explore_mc(m, code, cuts, &g, facts, mc, still, fuel);
        proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), done(*m, *code, start, il.state(env), c, n)]
            yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, n + 1) implies done(*m, *code, start, il.state(env), c, n) by {
            assert(reached(*m, *code, start, g, env, c, n));
            reveal(reached);
        } }
        return yes;
    }
    match sym_il_step(m, facts, &il) {
        IlSym::Next(t) => {
            let yes = explore(m, code, cuts, facts, t, mc, true, still, fuel);
            proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), done(*m, *code, start, il.state(env), c, n)]
                yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, if moved { n + 1 } else { n }) implies done(*m, *code, start, il.state(env), c, n) by {
                reveal(done);
                if n > 0 {
                    let k = (n - 1) as nat;
                    lemma_fewer(*m, *code, cuts@, start, k + 1, if moved { n + 1 } else { n });
                    assert(il_step(*m, usual(), il.state(env)) == IlStep::Next(t.state(env)));
                    assert(done(*m, *code, start, t.state(env), c, k));
                }
            } }
            yes
        },
        IlSym::Split(cond) => {
            let on = assume_fact(facts, &cond, true);
            let off = assume_fact(facts, &cond, false);
            let mc2 = mc.copy(mc.pc);
            let il2 = il.copy(il.pc);
            proof { assert forall|env: Env, c: Cpu| #![trigger rep(mc, env, c)] rep(mc, env, c) implies rep(mc2, env, c) by { reveal(rep); } }
            let yes = explore(m, code, cuts, &on, il2, mc2, moved, still, fuel) && explore(m, code, cuts, &off, il, mc, moved, still, fuel);
            proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), done(*m, *code, start, il.state(env), c, n)]
                yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) && cuts_ok(*m, *code, cuts@, start, if moved { n + 1 } else { n }) implies done(*m, *code, start, il.state(env), c, n) by {
                assert(rep(mc2, env, c));
                assert(il2.state(env) == il.state(env));
                assert(done(*m, *code, start, il2.state(env), c, n) || !done(*m, *code, start, il2.state(env), c, n));
                assert(hold(on@, env) || hold(off@, env));
            } }
            yes
        },
        IlSym::Return(x) => {
            let g = Goal::Value(x);
            finish_il(m, code, cuts, facts, &il, mc, &g, moved, fuel)
        },
        IlSym::Throw(e) => {
            let g = Goal::Throw(e);
            finish_il(m, code, cuts, facts, &il, mc, &g, moved, fuel)
        },
        IlSym::Fail => false,
    }
}

/// IL кончился на этом шаге. Разрезы дальше не нужны, поэтому обход машинного кода их не получает.
fn finish_il(m: &Method, code: &Code, cuts: &Vec<Cut>, facts: &Vec<Fact>, il: &SymIl, mc: SymCpu, g: &Goal, moved: bool, fuel: &mut u64) -> (yes: bool)
    requires
        !(g is State),
        forall|env: Env| #![trigger il.state(env)] hold(facts@, env) ==> il_step(*m, usual(), il.state(env)) == IlStep::Done(match *g { Goal::Throw(e) => Outcome::Throw(e), Goal::Value(x) => answer(x, env), _ => Outcome::Return(None) }),
    ensures yes ==> passes(*m, *code, cuts@, facts@, *il, mc, moved), *final(fuel) <= *old(fuel),
{
    hide(step); hide(il_step); hide(same_end);
    let none: Vec<Cut> = Vec::new();
    let yes = explore_mc(m, code, &none, g, facts, mc, false, fuel);
    proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(mc, env, c), done(*m, *code, start, il.state(env), c, n)]
        yes && good(env) && entry(env, start) && hold(facts@, env) && rep(mc, env, c) implies done(*m, *code, start, il.state(env), c, n) by {
        assert(cuts_ok(*m, *code, none@, start, n + 1)) by { reveal(cuts_ok); }
        assert(reached(*m, *code, start, *g, env, c, n));
        reveal(reached);
        reveal(done);
    } }
    yes
}

// ---------- Вход в метод ----------

fn arg_reg_x(i: usize) -> (r: u8) ensures r == arg_reg(i as int), r < 16 { if i == 0 { 7 } else if i == 1 { 6 } else if i == 2 { 2 } else if i == 3 { 1 } else if i == 4 { 8 } else { 9 } }

/// Старшие половины регистров на входе: в них у расширенных аргументов может лежать что угодно.
pub const HIGH: u32 = 0xffff_fe00;

/// Значения переменных на входе: только регистры.
pub open spec fn first_env(start: Cpu) -> Env { |v: u32| if ENTRY <= v < ENTRY + 16 { start.reg((v - ENTRY) as u8) } else if HIGH <= v < HIGH + 16 { lsr(start.reg((v - HIGH) as u8), 32) } else { 0 } }

proof fn lemma_arg(ty: Ty, v: Val, w: u64)
    requires narrow(ty, v) == Some(v), trunc(bytes_of(ty), w) == trunc(bytes_of(ty), word_of(v)) || trunc(stack_size(ty), w) == trunc(stack_size(ty), word_of(v)),
    ensures narrow(ty, val(stack_size(ty), w)) == Some(v), trunc(stack_size(ty), w) == trunc(stack_size(ty), word_of(v)) ==> val(stack_size(ty), w) == v,
{
    let x = word_of(v);
    let y = trunc(4, w);
    let size = bytes_of(ty);
    assert((w & 0xffff_ffff) & 0xff == w & 0xff && (w & 0xffff_ffff) & 0xffff == w & 0xffff) by (bit_vector);
    lemma_nested(size, size, y);
    lemma_nested(size, size, x);
    lemma_trunc_bound(4, w);
    match v { Val::I4(z) => { let z = z as u64; assert(z <= 0xffff_ffff ==> z & 0xffff_ffff == z) by (bit_vector); }, _ => {} }
}

pub fn first_il(m: &Method) -> (r: Option<SymIl>)
    ensures match r {
        Some(s) => m.args.len() <= 6 && forall|args: Seq<Val>, start: Cpu| #![trigger mc_start(*m, args, start)] args_ok(*m, args) && mc_start(*m, args, start) ==> s.state(first_env(start)) == il_start(*m, usual(), args),
        None => true,
    },
{
    if m.args.len() > 6 { return None; }
    let mut args: Vec<SVal> = Vec::new();
    while args.len() < m.args.len()
        invariant args.len() <= m.args.len() <= 6,
            forall|i: int, a: Seq<Val>, start: Cpu| #![trigger mc_start(*m, a, start), args@[i]] 0 <= i < args.len() && args_ok(*m, a) && mc_start(*m, a, start) ==> value(args@[i], first_env(start)) == a[i],
        decreases m.args.len() - args.len(),
    {
        let i = args.len();
        let ty = m.args[i];
        let r = arg_reg_x(i);
        let raw = SVal { wide: ty == Ty::I8, t: var(ENTRY + r as u32) };
        match sym_narrow(ty, &raw) {
            Some(x) => {
                proof { assert forall|a: Seq<Val>, start: Cpu| #![trigger mc_start(*m, a, start)] args_ok(*m, a) && mc_start(*m, a, start) implies value(x, first_env(start)) == a[i as int] by {
                    let env = first_env(start);
                    assert(narrow(m.args@[i as int], a[i as int]) == Some(a[i as int]));
                    assert(eval(*raw.t, env) == start.reg(r));
                    lemma_arg(ty, a[i as int], start.reg(r));
                    assert(narrow(ty, value(raw, env)) == Some(value(x, env)));
                } }
                args.push(x);
            },
            None => return None,
        }
    }
    let mut locals: Vec<SVal> = Vec::new();
    while locals.len() < m.locals.len()
        invariant locals.len() <= m.locals.len(),
            forall|i: int, env: Env| #![trigger value(locals@[i], env)] 0 <= i < locals.len() ==> value(locals@[i], env) == first_local(*m, usual(), i),
        decreases m.locals.len() - locals.len(),
    {
        let x = SVal { wide: m.locals[locals.len()] == Ty::I8, t: con(0) };
        proof {
            assert(0u64 & 0xff == 0 && 0u64 & 0xffff == 0 && 0u64 & 0xffff_ffff == 0 && 0u64 & 0x80 == 0 && 0u64 & 0x8000 == 0) by (bit_vector);
            assert forall|env: Env| #![trigger value(x, env)] value(x, env) == first_local(*m, usual(), locals@.len() as int) by { assert(eval(*x.t, env) == 0); }
        }
        locals.push(x);
    }
    let s = SymIl { pc: 0, args, locals, stack: Vec::new() };
    proof { assert forall|a: Seq<Val>, start: Cpu| #![trigger mc_start(*m, a, start)] args_ok(*m, a) && mc_start(*m, a, start) implies s.state(first_env(start)) == il_start(*m, usual(), a) by {
        let env = first_env(start);
        assert forall|i: int| 0 <= i < a.len() implies values(s.args@, env)[i] == a[i] by { assert(value(s.args@[i], env) == a[i]); }
        assert(values(s.args@, env) =~= a);
        assert(values(s.locals@, env) =~= il_start(*m, usual(), a).locals);
        assert(values(s.stack@, env) =~= Seq::<Val>::empty());
    } }
    Some(s)
}

pub fn first_mc(m: &Method) -> (s: SymCpu)
    ensures forall|args: Seq<Val>, start: Cpu| #![trigger mc_start(*m, args, start)] args_ok(*m, args) && mc_start(*m, args, start) ==> rep(s, first_env(start), start) && good(first_env(start)) && entry(first_env(start), start),
{
    let mut regs: Vec<T> = Vec::new();
    while regs.len() < 16
        invariant regs.len() <= 16, forall|i: int| 0 <= i < regs.len() ==> *(#[trigger] regs@[i]) == Term::V((ENTRY + i) as u32),
        decreases 16 - regs.len(),
    { let v = ENTRY + regs.len() as u32; regs.push(var(v)); }
    let ghost plain = regs@;
    let mut i = 0;
    while i < m.args.len() && i < 6
        invariant
            i <= 6, i <= m.args.len(), regs.len() == 16,
            forall|args: Seq<Val>, start: Cpu, r: int| #![trigger mc_start(*m, args, start), regs@[r]] args_ok(*m, args) && mc_start(*m, args, start) && 0 <= r < 16 ==> eval(*regs@[r], first_env(start)) == start.reg(r as u8),
        decreases 6 - i,
    {
        let ty = m.args[i];
        let r = arg_reg_x(i);
        if m.extended && !(ty == Ty::I8 || ty == Ty::I4) {
            // Младшая половина — значение объявленного типа, старшая неизвестна.
            let raw = SVal { wide: false, t: var(ENTRY + r as u32) };
            if let Some(x) = sym_narrow(ty, &raw) {
                let low = word(&x);
                let up = mk_scale(0x1_0000_0000, &var(HIGH + r as u32));
                let t = mk_add(&low, &up);
                proof { assert forall|args: Seq<Val>, start: Cpu| #![trigger mc_start(*m, args, start)] args_ok(*m, args) && mc_start(*m, args, start) implies eval(*t, first_env(start)) == start.reg(r) by {
                    let env = first_env(start);
                    let a = args[i as int];
                    let w = start.reg(r);
                    assert(narrow(m.args@[i as int], a) == Some(a));
                    assert(eval(*raw.t, env) == w);
                    lemma_arg(ty, a, w);
                    assert(narrow(ty, value(raw, env)) == Some(value(x, env)));
                    assert(eval(*low, env) == word_of(value(x, env)));
                    assert(value(raw, env) == a);
                    lemma_nested(4, 4, w);
                    assert(w & 0xffff_ffff == word_of(a));
                    assert(w == add(w & 0xffff_ffff, mul(0x1_0000_0000, w >> 32))) by (bit_vector);
                } }
                regs.set(r as usize, t);
            }
        }
        i += 1;
    }
    let s = SymCpu { pc: 0, regs, flags: SFlags::Unknown, frame: Vec::new() };
    proof { assert forall|args: Seq<Val>, start: Cpu| #![trigger mc_start(*m, args, start)] args_ok(*m, args) && mc_start(*m, args, start) implies rep(s, first_env(start), start) && good(first_env(start)) && entry(first_env(start), start) by {
        reveal(rep);
        let env = first_env(start);
        assert(env(TOP) == start.reg(RSP));
        assert forall|r: int| 0 <= r < 16 implies #[trigger] start.regs[r] == eval(*s.regs@[r], env) by { assert(start.reg(r as u8) == start.regs[r]); assert(eval(*regs@[r], env) == start.reg(r as u8)); }
    } }
    s
}

/// Индукция по числу шагов IL.
proof fn lemma_cuts(m: Method, code: Code, cuts: Seq<Cut>, start: Cpu, b: nat)
    requires forall|j: int| 0 <= j < cuts.len() ==> passes(m, code, cuts, (#[trigger] cuts[j]).facts@, cuts[j].il, cuts[j].mc, false),
    ensures cuts_ok(m, code, cuts, start, b),
    decreases b,
{
    if b > 0 {
        let n0 = (b - 1) as nat;
        lemma_cuts(m, code, cuts, start, n0);
        assert forall|j: int, s: IlState, c: Cpu, n: nat| #![trigger at_cut(cuts[j], start, s, c), done(m, code, start, s, c, n)] 0 <= j < cuts.len() && n < b && at_cut(cuts[j], start, s, c) implies done(m, code, start, s, c, n) by {
            let cut = cuts[j];
            let env = choose|env: Env| good(env) && #[trigger] entry(env, start) && hold(cut.facts@, env) && s == cut.il.state(env) && rep(cut.mc, env, c);
            lemma_fewer(m, code, cuts, start, n, n0);
            assert(passes(m, code, cuts, cut.facts@, cut.il, cut.mc, false));
            assert(done(m, code, start, cut.il.state(env), c, n));
        }
        reveal(cuts_ok);
    } else {
        reveal(cuts_ok);
    }
}

/// Шагов обхода на один кусок.
const FUEL: u64 = 200_000;

pub fn check(m: &Method, code: &Code, cuts: &Vec<Cut>) -> (yes: bool)
    ensures yes ==> correct(*m, *code),
{
    let il = match first_il(m) { Some(s) => s, None => return false };
    let mc = first_mc(m);
    let nothing: Vec<Fact> = Vec::new();
    let mut fuel = FUEL;
    let ghost (il0, mc0) = (il, mc);
    if !explore(m, code, cuts, &nothing, il, mc, false, false, &mut fuel) { return false; }
    let mut j = 0;
    while j < cuts.len()
        invariant j <= cuts.len(), forall|i: int| 0 <= i < j ==> passes(*m, *code, cuts@, (#[trigger] cuts@[i]).facts@, cuts@[i].il, cuts@[i].mc, false),
        decreases cuts.len() - j,
    {
        let cut = &cuts[j];
        let (il, mc) = (cut.il.copy(cut.il.pc), cut.mc.copy(cut.mc.pc));
        let mut fuel = FUEL;
        if !explore(m, code, cuts, &cut.facts, il, mc, false, true, &mut fuel) { return false; }
        proof { assert forall|env: Env, start: Cpu, c: Cpu, n: nat| #![trigger entry(env, start), rep(cut.mc, env, c), done(*m, *code, start, cut.il.state(env), c, n)]
            good(env) && entry(env, start) && hold(cut.facts@, env) && rep(cut.mc, env, c) && cuts_ok(*m, *code, cuts@, start, n) implies done(*m, *code, start, cut.il.state(env), c, n) by {
            assert(rep(mc, env, c)) by { reveal(rep); }
            assert(il.state(env) == cut.il.state(env));
            assert(done(*m, *code, start, il.state(env), c, n));
        } }
        j += 1;
    }
    proof {
        let u = usual();
        assert forall|args: Seq<Val>, c: Cpu, n: nat| #[trigger] mc_start(*m, args, c) && args_ok(*m, args) && (#[trigger] il_run(*m, u, il_start(*m, u, args), n)) is Some
            implies ends(*code, c, c, il_run(*m, u, il_start(*m, u, args), n)->0) by {
            lemma_cuts(*m, *code, cuts@, c, n);
            let env = first_env(c);
            assert(entry(env, c) && rep(mc0, env, c));
            assert(hold(nothing@, env));
            assert(done(*m, *code, c, il0.state(env), c, n));
            reveal(done);
        }
        assert(implements(*m, u, *code));
    }
    true
}

} // verus!
