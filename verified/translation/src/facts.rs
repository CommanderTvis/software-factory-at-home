// Что известно на текущем пути: список условий с ответами. Условие, на которое список не отвечает, делит путь надвое.
use crate::term::*;
use crate::word::*;
use vstd::prelude::*;

verus! {

pub struct Fact { pub cond: T, pub yes: bool }

pub open spec fn hold(facts: Seq<Fact>, env: Env) -> bool {
    forall|i: int| 0 <= i < facts.len() ==> (eval(*(#[trigger] facts[i]).cond, env) != 0) == facts[i].yes
}

/// Условие вида a = 0, где a само условие, — это отрицание a. Возвращает условие без отрицаний и их чётность.
fn positive(t: &T) -> (r: (T, bool))
    ensures forall|env: Env| #![trigger eval(**t, env)] (eval(**t, env) != 0) == ((eval(*r.0, env) != 0) == r.1),
    decreases **t,
{
    if let Term::B(BOp::Eq, size, a, z) = &**t {
        if let Some(c) = constant(z) {
            if c == 0 && *size == 8 {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] (eval(**t, env) != 0) == (eval(**a, env) == 0) by { assert(eval(**z, env) == 0); } }
                let (p, plus) = positive(a);
                return (p, !plus);
            }
        }
    }
    (t.clone(), true)
}

/// x = c для константы c, не ноль.
fn equals(t: &T) -> (r: Option<(T, u64)>)
    ensures match r { Some((x, c)) => forall|env: Env| #![trigger eval(**t, env)] (eval(**t, env) != 0) == (eval(*x, env) == c), None => true },
{
    if let Term::B(BOp::Eq, size, a, z) = &**t {
        if let Some(c) = constant(z) {
            if *size == 8 {
                proof { assert forall|env: Env| #![trigger eval(**t, env)] (eval(**t, env) != 0) == (eval(**a, env) == c) by { assert(eval(**z, env) == c); } }
                return Some((a.clone(), c));
            }
        }
    }
    None
}

/// Ответ на условие, если он следует из известного.
pub fn decide(facts: &Vec<Fact>, cond: &T) -> (r: Option<bool>)
    ensures match r { Some(b) => forall|env: Env| #![trigger eval(**cond, env)] hold(facts@, env) ==> (eval(**cond, env) != 0) == b, None => true },
{
    if let Some(c) = constant(cond) { return Some(c != 0); }
    let (p, plus) = positive(cond);
    let e = equals(cond);
    let mut i = 0;
    while i < facts.len()
        invariant
            i <= facts.len(),
            forall|env: Env| #![trigger eval(**cond, env)] (eval(**cond, env) != 0) == ((eval(*p, env) != 0) == plus),
            match e { Some((x, c)) => forall|env: Env| #![trigger eval(**cond, env)] (eval(**cond, env) != 0) == (eval(*x, env) == c), None => true },
        decreases facts.len() - i,
    {
        let f = &facts[i];
        let (q, sign) = positive(&f.cond);
        if same(&p, &q) {
            let b = (f.yes == sign) == plus;
            proof { assert forall|env: Env| #![trigger eval(**cond, env)] hold(facts@, env) implies (eval(**cond, env) != 0) == b by { assert((eval(*facts@[i as int].cond, env) != 0) == facts@[i as int].yes); } }
            return Some(b);
        }
        if f.yes {
            if let (Some((x, c)), Some((y, d))) = (&e, equals(&f.cond)) {
                // Известно y = d, а спрашивают про то же число и другую константу.
                if same(x, &y) && *c != d {
                    proof { assert forall|env: Env| #![trigger eval(**cond, env)] hold(facts@, env) implies (eval(**cond, env) != 0) == false by { assert((eval(*facts@[i as int].cond, env) != 0) == facts@[i as int].yes); } }
                    return Some(false);
                }
            }
        }
        i += 1;
    }
    None
}

pub fn assume_fact(facts: &Vec<Fact>, cond: &T, yes: bool) -> (r: Vec<Fact>)
    ensures forall|env: Env| #![trigger hold(facts@, env)] hold(facts@, env) && (eval(**cond, env) != 0) == yes ==> hold(r@, env),
{
    let mut r: Vec<Fact> = Vec::new();
    let mut i = 0;
    while i < facts.len()
        invariant i <= facts.len(), r.len() == i, forall|j: int| 0 <= j < i ==> *(#[trigger] r@[j]).cond == *facts@[j].cond && r@[j].yes == facts@[j].yes,
        decreases facts.len() - i,
    {
        r.push(Fact { cond: facts[i].cond.clone(), yes: facts[i].yes });
        i += 1;
    }
    r.push(Fact { cond: cond.clone(), yes });
    proof { assert forall|env: Env| #![trigger hold(facts@, env)] hold(facts@, env) && (eval(**cond, env) != 0) == yes implies hold(r@, env) by {
        assert forall|j: int| 0 <= j < r@.len() implies (eval(*(#[trigger] r@[j]).cond, env) != 0) == r@[j].yes by { if j < facts@.len() { assert((eval(*facts@[j].cond, env) != 0) == facts@[j].yes); } }
    } }
    r
}

} // verus!
