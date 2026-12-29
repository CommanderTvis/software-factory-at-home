// Проверяющий и его доказательство. Условие теоремы — в theorem.rs, здесь только то, как она доказана.
//
// Состояние проверяющего — список фактов «первые width байтов с места place те же, что у значения what».
// Факты на входе в блоки (claims) считает недоверенный код в claims.rs; здесь они проверяются одним проходом.
use crate::theorem::*;
use vstd::prelude::*;

verus! {

#[derive(Clone, Copy, PartialEq, Eq, Debug, Structural)]
pub struct Fact {
    pub place: u32,
    pub width: u32,
    pub what: Arg,
}

/// Почему метод отвергнут. Номера — как в теореме: блок, инструкция в нём, операнд или переход.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Refusal {
    /// Неверная форма записи: нет корня, пустой блок, номер за пределами.
    Shape { block: usize },
    /// Операнд читают не там, где значение лежит.
    Operand { block: usize, index: usize, operand: usize },
    /// На переходе не хватает факта, который обещан на входе в следующий блок.
    Edge { block: usize, edge: usize, claim: usize },
    /// То же при входе через корень.
    Root { root: usize, claim: usize },
}

// ---------- Что значат факты ----------

pub open spec fn fact_holds(u: Unknown, values: Values, places: Bytes, f: Fact) -> bool {
    forall|i: int| 0 <= i < f.width ==> #[trigger] places(f.place + i) == arg_bytes(u, values, f.what)(i)
}

pub open spec fn holds(u: Unknown, values: Values, places: Bytes, facts: Seq<Fact>) -> bool {
    forall|k: int| 0 <= k < facts.len() ==> fact_holds(u, values, places, #[trigger] facts[k])
}

pub open spec fn apart(f: Fact, from: int, to: int) -> bool {
    f.width == 0 || f.place + f.width <= from || to <= f.place
}

/// post — это pre без фактов, задетых участком [from, to).
pub open spec fn trimmed(pre: Seq<Fact>, post: Seq<Fact>, from: int, to: int) -> bool {
    forall|k: int| 0 <= k < post.len() ==> pre.contains(#[trigger] post[k]) && apart(post[k], from, to)
}

/// Что известно об источнике копии.
pub open spec fn known(pre: Seq<Fact>, from: Source, what: Arg, width: int) -> bool {
    match from {
        Source::Place(p) => exists|j: int| 0 <= j < pre.len() && #[trigger] pre[j].place == p && pre[j].what == what && width <= pre[j].width,
        Source::Constant(k) => what == Arg::Constant(k),
    }
}

// ---------- Действия над фактами ----------

fn hit_from(place: u32) -> (r: u64)
    ensures r == first_hit(place as int),
{
    if place < FRAME { (place / 64 * 64) as u64 } else { place as u64 }
}

fn hit_to(place: u32, width: u32) -> (r: u64)
    ensures r == end_hit(place as int, width as int),
{
    let end = place as u64 + width as u64;
    if place < FRAME && (place / 64 * 64 + 64) as u64 > end { (place / 64 * 64 + 64) as u64 } else { end }
}

/// Убирает факты, задетые участком [from, to).
pub fn trim(facts: &mut Vec<Fact>, from: u64, to: u64)
    ensures trimmed(old(facts)@, final(facts)@, from as int, to as int),
{
    let ghost pre = facts@;
    let len = facts.len();
    let mut kept: usize = 0;
    let mut k: usize = 0;
    while k < len
        invariant
            kept <= k <= len,
            facts@.len() == len,
            pre.len() == len,
            forall|j: int| k <= j < len ==> #[trigger] facts@[j] == pre[j],
            forall|j: int| 0 <= j < kept ==> pre.contains(#[trigger] facts@[j]) && apart(facts@[j], from as int, to as int),
        decreases len - k,
    {
        let f = facts[k];
        if f.width == 0 || f.place as u64 + f.width as u64 <= from || to <= f.place as u64 {
            assert(pre[k as int] == f);
            facts.set(kept, f);
            kept += 1;
        }
        k += 1;
    }
    facts.truncate(kept);
}

/// Убирает факты о значении: оно определяется заново.
fn forget(facts: &mut Vec<Fact>, value: u32)
    ensures
        forall|k: int| 0 <= k < final(facts)@.len() ==> old(facts)@.contains(#[trigger] final(facts)@[k]) && final(facts)@[k].what != Arg::Value(value),
{
    let ghost pre = facts@;
    let len = facts.len();
    let mut kept: usize = 0;
    let mut k: usize = 0;
    while k < len
        invariant
            kept <= k <= len,
            facts@.len() == len,
            pre.len() == len,
            forall|j: int| k <= j < len ==> #[trigger] facts@[j] == pre[j],
            forall|j: int| 0 <= j < kept ==> pre.contains(#[trigger] facts@[j]) && facts@[j].what != Arg::Value(value),
        decreases len - k,
    {
        let f = facts[k];
        let same = match f.what { Arg::Value(v) => v == value, Arg::Constant(_) => false };
        if !same {
            assert(pre[k as int] == f);
            facts.set(kept, f);
            kept += 1;
        }
        k += 1;
    }
    facts.truncate(kept);
}

/// Одна копия.
fn copy(facts: &mut Vec<Fact>, c: &Copy)
    ensures
        forall|u: Unknown, values: Values, places: Bytes, now: int|
            #[trigger] holds(u, values, places, old(facts)@) ==> holds(u, values, #[trigger] write(u, places, now, c.to as int, c.width as int, source_bytes(u, places, c.from)), final(facts)@),
{
    let ghost pre = facts@;
    let mut fresh: Vec<Fact> = Vec::new();
    match c.from {
        Source::Constant(k) => {
            fresh.push(Fact { place: c.to, width: c.width, what: Arg::Constant(k) });
        }
        Source::Place(p) => {
            let mut k: usize = 0;
            while k < facts.len()
                invariant
                    0 <= k <= facts@.len(),
                    facts@ == pre,
                    c.from == Source::Place(p),
                    forall|j: int| 0 <= j < fresh@.len() ==> (#[trigger] fresh@[j]).place == c.to && fresh@[j].width <= c.width && known(pre, c.from, fresh@[j].what, fresh@[j].width as int),
                decreases facts@.len() - k,
            {
                let f = facts[k];
                if f.place == p {
                    let width = if f.width < c.width { f.width } else { c.width };
                    assert(pre[k as int].place == p);
                    fresh.push(Fact { place: c.to, width, what: f.what });
                }
                k += 1;
            }
        }
    }
    trim(facts, hit_from(c.to), hit_to(c.to, c.width));
    let ghost middle = facts@;
    let mut k: usize = 0;
    while k < fresh.len()
        invariant
            0 <= k <= fresh@.len(),
            facts@ == middle + fresh@.subrange(0, k as int),
        decreases fresh@.len() - k,
    {
        facts.push(fresh[k]);
        k += 1;
        assert(facts@ =~= middle + fresh@.subrange(0, k as int));
    }
    proof {
        assert forall|u: Unknown, values: Values, places: Bytes, now: int| #[trigger] holds(u, values, places, pre) implies
            holds(u, values, #[trigger] write(u, places, now, c.to as int, c.width as int, source_bytes(u, places, c.from)), facts@) by {
            let after = write(u, places, now, c.to as int, c.width as int, source_bytes(u, places, c.from));
            assert forall|j: int| 0 <= j < facts@.len() implies fact_holds(u, values, after, #[trigger] facts@[j]) by {
                let f = facts@[j];
                if j < middle.len() {
                    assert(f == middle[j]);
                    let g = choose|g: int| 0 <= g < pre.len() && pre[g] == f;
                    assert(fact_holds(u, values, places, pre[g]));
                    assert forall|i: int| 0 <= i < f.width implies #[trigger] after(f.place + i) == arg_bytes(u, values, f.what)(i) by {
                        assert(places(f.place + i) == arg_bytes(u, values, f.what)(i));
                    }
                } else {
                    assert(f == fresh@[j - middle.len()]);
                    assert(known(pre, c.from, f.what, f.width as int));
                    assert forall|i: int| 0 <= i < f.width implies #[trigger] after(f.place + i) == arg_bytes(u, values, f.what)(i) by {
                        if let Source::Place(p) = c.from {
                            let g = choose|g: int| 0 <= g < pre.len() && #[trigger] pre[g].place == p && pre[g].what == f.what && f.width <= pre[g].width;
                            assert(fact_holds(u, values, places, pre[g]));
                            assert(places(pre[g].place + i) == arg_bytes(u, values, f.what)(i));
                        }
                    }
                }
            }
        }
    }
}

pub open spec fn source_bytes(u: Unknown, places: Bytes, from: Source) -> Bytes {
    match from {
        Source::Place(p) => at(places, p as int),
        Source::Constant(k) => (u.constant)(k as int),
    }
}

/// Есть ли факт, из которого следует этот.
fn find(facts: &Vec<Fact>, place: u32, width: u32, what: Arg) -> (r: bool)
    ensures r ==> follows(facts@, place, width, what),
{
    let mut k: usize = 0;
    while k < facts.len()
        invariant 0 <= k <= facts@.len(),
        decreases facts@.len() - k,
    {
        let f = &facts[k];
        if f.place == place && f.width >= width && same(f.what, what) {
            assert(facts@[k as int].place == place);
            return true;
        }
        k += 1;
    }
    false
}

fn same(a: Arg, b: Arg) -> (r: bool)
    ensures r == (a == b),
{
    match (a, b) {
        (Arg::Value(x), Arg::Value(y)) => x == y,
        (Arg::Constant(x), Arg::Constant(y)) => x == y,
        _ => false,
    }
}

pub open spec fn follows(facts: Seq<Fact>, place: u32, width: u32, what: Arg) -> bool {
    exists|j: int| 0 <= j < facts.len() && (#[trigger] facts[j]).place == place && facts[j].width >= width && facts[j].what == what
}

proof fn follows_is_true(u: Unknown, values: Values, places: Bytes, facts: Seq<Fact>, place: u32, width: u32, what: Arg)
    requires
        holds(u, values, places, facts),
        follows(facts, place, width, what),
    ensures
        forall|i: int| 0 <= i < width ==> #[trigger] places(place + i) == arg_bytes(u, values, what)(i),
        low(at(places, place as int), width as int) == low(arg_bytes(u, values, what), width as int),
{
    let j = choose|j: int| 0 <= j < facts.len() && (#[trigger] facts[j]).place == place && facts[j].width >= width && facts[j].what == what;
    assert(fact_holds(u, values, places, facts[j]));
    assert(low(at(places, place as int), width as int) =~= low(arg_bytes(u, values, what), width as int));
}

// ---------- Результаты ----------

/// Состояние до записи результатов подходит и новым значениям, и новым местам.
pub open spec fn stores(pre: Seq<Fact>, post: Seq<Fact>, defs: Seq<Def>, n: nat) -> bool {
    forall|u: Unknown, values: Values, places: Bytes, now: int, results: Seq<Bytes>|
        #[trigger] holds(u, values, places, pre) ==> holds(u, define(values, defs, results, n), #[trigger] stored(u, places, now, defs, results, n), post)
}

fn store(facts: &mut Vec<Fact>, defs: &Vec<Def>)
    ensures stores(old(facts)@, final(facts)@, defs@, defs@.len()),
{
    let ghost pre = facts@;
    let mut k: usize = 0;
    while k < defs.len()
        invariant
            0 <= k <= defs@.len(),
            stores(pre, facts@, defs@, k as nat),
        decreases defs@.len() - k,
    {
        let d = defs[k];
        let ghost before = facts@;
        forget(facts, d.value);
        let ghost clean = facts@;
        if d.place != NOWHERE {
            trim(facts, hit_from(d.place), hit_to(d.place, d.width));
            let ghost cut = facts@;
            facts.push(Fact { place: d.place, width: d.width, what: Arg::Value(d.value) });
            proof {
                assert forall|j: int| 0 <= j < facts@.len() - 1 implies before.contains(#[trigger] facts@[j]) && facts@[j].what != Arg::Value(d.value)
                    && apart(facts@[j], first_hit(d.place as int), end_hit(d.place as int, d.width as int)) by {
                    assert(facts@[j] == cut[j]);
                    let g = choose|g: int| 0 <= g < clean.len() && clean[g] == cut[j];
                    assert(clean[g].what != Arg::Value(d.value));
                }
            }
        }
        proof {
            assert forall|u: Unknown, values: Values, places: Bytes, now: int, results: Seq<Bytes>| #[trigger] holds(u, values, places, pre) implies
                holds(u, define(values, defs@, results, (k + 1) as nat), #[trigger] stored(u, places, now, defs@, results, (k + 1) as nat), facts@) by {
                let v0 = define(values, defs@, results, k as nat);
                let p0 = stored(u, places, now, defs@, results, k as nat);
                let v1 = define(values, defs@, results, (k + 1) as nat);
                let p1 = stored(u, places, now, defs@, results, (k + 1) as nat);
                assert(holds(u, v0, p0, before));
                assert(d == defs@[k as int]);
                assert forall|j: int| 0 <= j < facts@.len() implies fact_holds(u, v1, p1, #[trigger] facts@[j]) by {
                    let f = facts@[j];
                    if d.place == NOWHERE || j < facts@.len() - 1 {
                        assert(before.contains(f));
                        assert(f.what != Arg::Value(d.value));
                        let g = choose|g: int| 0 <= g < before.len() && before[g] == f;
                        assert(fact_holds(u, v0, p0, before[g]));
                        assert forall|i: int| 0 <= i < f.width implies #[trigger] p1(f.place + i) == arg_bytes(u, v1, f.what)(i) by {
                            assert(p0(f.place + i) == arg_bytes(u, v0, f.what)(i));
                        }
                    }
                }
            }
        }
        k += 1;
    }
}

// ---------- Инструкция ----------

/// Копии перед инструкцией.
pub open spec fn copies_done(pre: Seq<Fact>, post: Seq<Fact>, copies: Seq<Copy>, n: nat) -> bool {
    forall|u: Unknown, values: Values, places: Bytes, now: int|
        #[trigger] holds(u, values, places, pre) ==> holds(u, values, #[trigger] copied(u, places, now, copies, n), post)
}

fn copy_all(facts: &mut Vec<Fact>, copies: &Vec<Copy>)
    ensures copies_done(old(facts)@, final(facts)@, copies@, copies@.len()),
{
    let ghost pre = facts@;
    let mut k: usize = 0;
    while k < copies.len()
        invariant
            0 <= k <= copies@.len(),
            copies_done(pre, facts@, copies@, k as nat),
        decreases copies@.len() - k,
    {
        let ghost before = facts@;
        copy(facts, &copies[k]);
        proof {
            let c = copies@[k as int];
            assert forall|u: Unknown, values: Values, places: Bytes, now: int| #[trigger] holds(u, values, places, pre) implies
                holds(u, values, #[trigger] copied(u, places, now, copies@, (k + 1) as nat), facts@) by {
                let b = copied(u, places, now, copies@, k as nat);
                assert(holds(u, values, b, before));
                assert(copied(u, places, now, copies@, (k + 1) as nat) == write(u, b, now + (k + 1), c.to as int, c.width as int, source_bytes(u, b, c.from)));
            }
        }
        k += 1;
    }
}

/// Порча: своя у инструкции и в местах будущих результатов.
pub open spec fn breaks(pre: Seq<Fact>, post: Seq<Fact>, spans: Seq<Span>, n: nat, defs: Seq<Def>, d: nat) -> bool {
    forall|u: Unknown, values: Values, places: Bytes, now: int|
        #[trigger] holds(u, values, places, pre) ==> holds(u, values, #[trigger] begun(u, destroyed(u, places, now, spans, n), now, defs, d), post)
}

proof fn trimmed_holds(u: Unknown, values: Values, places: Bytes, now: int, pre: Seq<Fact>, post: Seq<Fact>, from: int, to: int)
    requires
        holds(u, values, places, pre),
        trimmed(pre, post, from, to),
    ensures
        holds(u, values, destroy(u, places, now, from, to), post),
{
    let after = destroy(u, places, now, from, to);
    assert forall|j: int| 0 <= j < post.len() implies fact_holds(u, values, after, #[trigger] post[j]) by {
        let f = post[j];
        let g = choose|g: int| 0 <= g < pre.len() && pre[g] == f;
        assert(fact_holds(u, values, places, pre[g]));
        assert forall|i: int| 0 <= i < f.width implies #[trigger] after(f.place + i) == arg_bytes(u, values, f.what)(i) by {
            assert(places(f.place + i) == arg_bytes(u, values, f.what)(i));
        }
    }
}

fn break_all(facts: &mut Vec<Fact>, i: &Ins)
    ensures breaks(old(facts)@, final(facts)@, i.destroys@, i.destroys@.len(), i.defs@, i.defs@.len()),
{
    let ghost pre = facts@;
    let mut k: usize = 0;
    while k < i.destroys.len()
        invariant
            0 <= k <= i.destroys@.len(),
            breaks(pre, facts@, i.destroys@, k as nat, i.defs@, 0),
        decreases i.destroys@.len() - k,
    {
        let s = i.destroys[k];
        let ghost before = facts@;
        trim(facts, s.from as u64, s.to as u64);
        proof {
            assert forall|u: Unknown, values: Values, places: Bytes, now: int| #[trigger] holds(u, values, places, pre) implies
                holds(u, values, #[trigger] begun(u, destroyed(u, places, now, i.destroys@, (k + 1) as nat), now, i.defs@, 0), facts@) by {
                let b = begun(u, destroyed(u, places, now, i.destroys@, k as nat), now, i.defs@, 0);
                assert(holds(u, values, b, before));
                trimmed_holds(u, values, b, now, before, facts@, s.from as int, s.to as int);
            }
        }
        k += 1;
    }
    let mut d: usize = 0;
    while d < i.defs.len()
        invariant
            0 <= d <= i.defs@.len(),
            breaks(pre, facts@, i.destroys@, i.destroys@.len(), i.defs@, d as nat),
        decreases i.defs@.len() - d,
    {
        let def = i.defs[d];
        let ghost before = facts@;
        if def.place != NOWHERE {
            trim(facts, hit_from(def.place), hit_to(def.place, def.width));
        }
        proof {
            assert forall|u: Unknown, values: Values, places: Bytes, now: int| #[trigger] holds(u, values, places, pre) implies
                holds(u, values, #[trigger] begun(u, destroyed(u, places, now, i.destroys@, i.destroys@.len()), now, i.defs@, (d + 1) as nat), facts@) by {
                let b = begun(u, destroyed(u, places, now, i.destroys@, i.destroys@.len()), now, i.defs@, d as nat);
                assert(holds(u, values, b, before));
                if def.place != NOWHERE {
                    trimmed_holds(u, values, b, now, before, facts@, first_hit(def.place as int), end_hit(def.place as int, def.width as int));
                }
            }
        }
        d += 1;
    }
}

/// Номер первого операнда, который прочтут не там; late выбирает ранние или поздние.
fn wrong_use(facts: &Vec<Fact>, uses: &Vec<Use>, late: bool) -> (r: Option<usize>)
    ensures
        r is None ==> forall|k: int| 0 <= k < uses@.len() && (#[trigger] uses@[k]).late == late ==> follows(facts@, uses@[k].place, uses@[k].width, Arg::Value(uses@[k].value)),
{
    let mut k: usize = 0;
    while k < uses.len()
        invariant
            0 <= k <= uses@.len(),
            forall|j: int| 0 <= j < k && (#[trigger] uses@[j]).late == late ==> follows(facts@, uses@[j].place, uses@[j].width, Arg::Value(uses@[j].value)),
        decreases uses@.len() - k,
    {
        let x = &uses[k];
        if x.late == late && !find(facts, x.place, x.width, Arg::Value(x.value)) {
            return Some(k);
        }
        k += 1;
    }
    None
}

pub open spec fn results_done(u: Unknown, s: Code, i: Ins, results: Seq<Bytes>) -> Bytes {
    stored(u, broken(u, s, i), s.now + i.copies@.len() + 2, i.defs@, results, i.defs@.len())
}

/// Инструкция переводит факты pre в post.
pub open spec fn carries(pre: Seq<Fact>, post: Seq<Fact>, i: Ins) -> bool {
    forall|u: Unknown, values: Values, s: Code, results: Seq<Bytes>|
        #[trigger] holds(u, values, s.places, pre) ==> holds(u, define(values, i.defs@, results, i.defs@.len()), #[trigger] results_done(u, s, i, results), post)
}

/// При фактах pre инструкция прочтёт те самые операнды.
pub open spec fn reads_right(pre: Seq<Fact>, i: Ins) -> bool {
    forall|u: Unknown, s: Meaning, t: Code|
        #[trigger] holds(u, s.values, t.places, pre) ==> #[trigger] meant_operands(s, i) == #[trigger] found_operands(u, t, i)
}

/// Проводит факты через инструкцию. None — операнды на местах, иначе номер неверного.
pub fn step(facts: &mut Vec<Fact>, i: &Ins) -> (wrong: Option<usize>)
    ensures
        carries(old(facts)@, final(facts)@, *i),
        wrong is None ==> reads_right(old(facts)@, *i),
{
    let ghost pre = facts@;
    copy_all(facts, &i.copies);
    let ghost early = facts@;
    let wrong_early = wrong_use(facts, &i.uses, false);
    break_all(facts, i);
    let ghost late = facts@;
    let wrong_late = wrong_use(facts, &i.uses, true);
    store(facts, &i.defs);
    proof {
        assert forall|u: Unknown, values: Values, s: Code, results: Seq<Bytes>| #[trigger] holds(u, values, s.places, pre) implies
            holds(u, define(values, i.defs@, results, i.defs@.len()), #[trigger] results_done(u, s, *i, results), facts@) by {
            assert(holds(u, values, ready(u, s, *i), early));
            assert(holds(u, values, broken(u, s, *i), late));
        }
        if wrong_early is None && wrong_late is None {
            assert forall|u: Unknown, s: Meaning, t: Code| #[trigger] holds(u, s.values, t.places, pre) implies
                #[trigger] meant_operands(s, *i) == #[trigger] found_operands(u, t, *i) by {
                assert(holds(u, s.values, ready(u, t, *i), early));
                assert(holds(u, s.values, broken(u, t, *i), late));
                assert forall|k: int| 0 <= k < i.uses@.len() implies #[trigger] meant_operands(s, *i)[k] == found_operands(u, t, *i)[k] by {
                    let x = i.uses@[k];
                    if x.late {
                        follows_is_true(u, s.values, broken(u, t, *i), late, x.place, x.width, Arg::Value(x.value));
                    } else {
                        follows_is_true(u, s.values, ready(u, t, *i), early, x.place, x.width, Arg::Value(x.value));
                    }
                }
                assert(meant_operands(s, *i) =~= found_operands(u, t, *i));
            }
        }
    }
    match wrong_early {
        Some(k) => Some(k),
        None => wrong_late,
    }
}

/// Факты сразу после входа через корень.
pub fn enter_root(defs: &Vec<Def>) -> (facts: Vec<Fact>)
    ensures stores(Seq::empty(), facts@, defs@, defs@.len()),
{
    let mut facts: Vec<Fact> = Vec::new();
    assert(facts@ =~= Seq::empty());
    store(&mut facts, defs);
    facts
}

// ---------- Переходы ----------

/// Чем было значение what до входа в блок с этими Phi.
pub open spec fn origin(phis: Seq<Phi>, arg: int, what: Arg, n: nat) -> Arg
    decreases n,
{
    if n == 0 {
        what
    } else if what == Arg::Value(phis[n - 1].value) {
        phis[n - 1].args@[arg]
    } else {
        origin(phis, arg, what, (n - 1) as nat)
    }
}

proof fn origin_is_right(u: Unknown, old: Values, phis: Seq<Phi>, arg: int, what: Arg, n: nat)
    ensures arg_bytes(u, enter(u, old, phis, arg, n), what) == arg_bytes(u, old, origin(phis, arg, what, n)),
    decreases n,
{
    if n > 0 {
        origin_is_right(u, old, phis, arg, what, (n - 1) as nat);
    }
}

pub open spec fn edge_carries(exit: Seq<Fact>, claims: Seq<Fact>, phis: Seq<Phi>, arg: int) -> bool {
    forall|k: int| 0 <= k < claims.len() ==> follows(exit, (#[trigger] claims[k]).place, claims[k].width, origin(phis, arg, claims[k].what, phis.len()))
}

fn origin_of(phis: &Vec<Phi>, arg: usize, what: Arg) -> (r: Arg)
    requires forall|k: int| 0 <= k < phis@.len() ==> arg < (#[trigger] phis@[k]).args@.len(),
    ensures r == origin(phis@, arg as int, what, phis@.len()),
{
    let mut n = phis.len();
    while n > 0
        invariant
            n <= phis@.len(),
            forall|k: int| 0 <= k < phis@.len() ==> arg < (#[trigger] phis@[k]).args@.len(),
            origin(phis@, arg as int, what, phis@.len()) == origin(phis@, arg as int, what, n as nat),
        decreases n,
    {
        if same(what, Arg::Value(phis[n - 1].value)) {
            return phis[n - 1].args[arg];
        }
        n -= 1;
    }
    what
}

/// Номер первого обещания, которое не следует из фактов на выходе.
fn wrong_claim(exit: &Vec<Fact>, claims: &Vec<Fact>, phis: &Vec<Phi>, arg: usize) -> (r: Option<usize>)
    ensures
        r is None ==> edge_carries(exit@, claims@, phis@, arg as int),
{
    let mut p: usize = 0;
    while p < phis.len()
        invariant
            0 <= p <= phis@.len(),
            forall|k: int| 0 <= k < p ==> arg < (#[trigger] phis@[k]).args@.len(),
        decreases phis@.len() - p,
    {
        if arg >= phis[p].args.len() {
            return Some(usize::MAX);
        }
        p += 1;
    }
    let mut k: usize = 0;
    while k < claims.len()
        invariant
            0 <= k <= claims@.len(),
            forall|j: int| 0 <= j < phis@.len() ==> arg < (#[trigger] phis@[j]).args@.len(),
            forall|j: int| 0 <= j < k ==> follows(exit@, (#[trigger] claims@[j]).place, claims@[j].width, origin(phis@, arg as int, claims@[j].what, phis@.len())),
        decreases claims@.len() - k,
    {
        let c = claims[k];
        if !find(exit, c.place, c.width, origin_of(phis, arg, c.what)) {
            return Some(k);
        }
        k += 1;
    }
    None
}

// ---------- Метод ----------

/// Факты перед каждой инструкцией каждого блока и после последней.
pub type Notes = Seq<Seq<Seq<Fact>>>;

pub open spec fn root_fits(m: Method, notes: Notes, k: int) -> bool {
    let r = m.roots@[k];
    r.block < m.blocks@.len() && exists|f: Seq<Fact>| #[trigger] stores(Seq::empty(), f, r.defs@, r.defs@.len()) && edge_carries(f, notes[r.block as int][0], Seq::empty(), 0)
}

pub open spec fn edge_fits(m: Method, notes: Notes, b: int, k: int) -> bool {
    let e = m.blocks@[b].next@[k];
    e.to < m.blocks@.len() && edge_carries(notes[b][m.blocks@[b].code@.len() as int], notes[e.to as int][0], m.blocks@[e.to as int].phis@, e.arg as int)
}

pub open spec fn code_fits(b: Block, notes: Seq<Seq<Fact>>) -> bool {
    &&& b.code@.len() > 0
    &&& notes.len() == b.code@.len() + 1
    &&& forall|i: int| 0 <= i < b.code@.len() ==> reads_right(#[trigger] notes[i], b.code@[i])
    &&& forall|i: int| 0 <= i < b.code@.len() ==> carries(#[trigger] notes[i], notes[i + 1], b.code@[i])
}

pub open spec fn fits(m: Method, notes: Notes) -> bool {
    &&& m.roots@.len() > 0
    &&& notes.len() == m.blocks@.len()
    &&& forall|b: int| 0 <= b < m.blocks@.len() ==> code_fits(#[trigger] m.blocks@[b], notes[b])
    &&& forall|b: int, k: int| 0 <= b < m.blocks@.len() && 0 <= k < m.blocks@[b].next@.len() ==> #[trigger] edge_fits(m, notes, b, k)
    &&& forall|k: int| 0 <= k < m.roots@.len() ==> #[trigger] root_fits(m, notes, k)
}

fn check_block(m: &Method, claims: &Vec<Vec<Fact>>, b: usize) -> (r: Result<Ghost<Seq<Seq<Fact>>>, Refusal>)
    requires
        b < m.blocks@.len(),
        claims@.len() == m.blocks@.len(),
    ensures
        r matches Ok(notes) ==> {
            &&& code_fits(m.blocks@[b as int], notes@)
            &&& notes@[0] == claims@[b as int]@
            &&& forall|k: int| 0 <= k < m.blocks@[b as int].next@.len() ==> {
                let e = #[trigger] m.blocks@[b as int].next@[k];
                e.to < m.blocks@.len() && edge_carries(notes@[m.blocks@[b as int].code@.len() as int], claims@[e.to as int]@, m.blocks@[e.to as int].phis@, e.arg as int)
            }
        },
{
    let block = &m.blocks[b];
    if block.code.len() == 0 {
        return Err(Refusal::Shape { block: b });
    }
    let mut facts: Vec<Fact> = Vec::new();
    let from = &claims[b];
    let mut k: usize = 0;
    while k < from.len()
        invariant
            0 <= k <= from@.len(),
            facts@ == from@.subrange(0, k as int),
        decreases from@.len() - k,
    {
        facts.push(from[k]);
        k += 1;
        assert(facts@ =~= from@.subrange(0, k as int));
    }
    assert(facts@ =~= from@);
    let ghost mut notes: Seq<Seq<Fact>> = seq![facts@];
    let mut i: usize = 0;
    while i < block.code.len()
        invariant
            0 <= i <= block.code@.len(),
            notes.len() == i + 1,
            notes[0] == from@,
            notes[i as int] == facts@,
            forall|j: int| 0 <= j < i ==> reads_right(#[trigger] notes[j], block.code@[j]),
            forall|j: int| 0 <= j < i ==> carries(#[trigger] notes[j], notes[j + 1], block.code@[j]),
        decreases block.code@.len() - i,
    {
        let ghost before = notes;
        if let Some(operand) = step(&mut facts, &block.code[i]) {
            return Err(Refusal::Operand { block: b, index: i, operand });
        }
        proof {
            notes = notes.push(facts@);
            assert forall|j: int| 0 <= j < i + 1 implies reads_right(#[trigger] notes[j], block.code@[j]) by {
                assert(notes[j] == before[j]);
            }
            assert forall|j: int| 0 <= j < i + 1 implies carries(#[trigger] notes[j], notes[j + 1], block.code@[j]) by {
                assert(notes[j] == before[j]);
                if j < i {
                    assert(notes[j + 1] == before[j + 1]);
                }
            }
        }
        i += 1;
    }
    let mut e: usize = 0;
    while e < block.next.len()
        invariant
            0 <= e <= block.next@.len(),
            block == m.blocks@[b as int],
            claims@.len() == m.blocks@.len(),
            forall|k: int| 0 <= k < e ==> {
                let x = #[trigger] block.next@[k];
                x.to < m.blocks@.len() && edge_carries(facts@, claims@[x.to as int]@, m.blocks@[x.to as int].phis@, x.arg as int)
            },
        decreases block.next@.len() - e,
    {
        let x = block.next[e];
        let to = x.to as usize;
        if to >= m.blocks.len() {
            return Err(Refusal::Shape { block: b });
        }
        if let Some(claim) = wrong_claim(&facts, &claims[to], &m.blocks[to].phis, x.arg as usize) {
            return Err(Refusal::Edge { block: b, edge: e, claim });
        }
        e += 1;
    }
    Ok(Ghost(notes))
}

/// The checker. `claims` are the facts at the entry of each block; they come from code that nobody has to
/// trust: wrong claims can only make the checker refuse.
pub fn check(m: &Method, claims: &Vec<Vec<Fact>>) -> (r: Result<(), Refusal>)
    ensures
        r is Ok ==> faithful(*m),
{
    if m.roots.len() == 0 || claims.len() != m.blocks.len() {
        return Err(Refusal::Shape { block: 0 });
    }
    let ghost mut notes: Notes = Seq::empty();
    let mut b: usize = 0;
    while b < m.blocks.len()
        invariant
            0 <= b <= m.blocks@.len(),
            claims@.len() == m.blocks@.len(),
            notes.len() == b,
            forall|j: int| 0 <= j < b ==> code_fits(#[trigger] m.blocks@[j], notes[j]) && notes[j][0] == claims@[j]@,
            forall|j: int, k: int| 0 <= j < b && 0 <= k < m.blocks@[j].next@.len() ==> {
                let e = #[trigger] m.blocks@[j].next@[k];
                e.to < m.blocks@.len() && edge_carries(notes[j][m.blocks@[j].code@.len() as int], claims@[e.to as int]@, m.blocks@[e.to as int].phis@, e.arg as int)
            },
        decreases m.blocks@.len() - b,
    {
        match check_block(m, claims, b) {
            Ok(_n) => {
                proof {
                    let before = notes;
                    notes = notes.push(_n@);
                    assert(forall|j: int| 0 <= j < b ==> notes[j] == before[j]);
                    assert(notes[b as int] == _n@);
                }
            }
            Err(refusal) => return Err(refusal),
        }
        b += 1;
    }
    let mut k: usize = 0;
    let none: Vec<Phi> = Vec::new();
    proof {
        assert forall|j: int| 0 <= j < m.blocks@.len() implies (#[trigger] notes[j])[0] == claims@[j]@ by {
            assert(code_fits(m.blocks@[j], notes[j]));
        }
    }
    while k < m.roots.len()
        invariant
            0 <= k <= m.roots@.len(),
            claims@.len() == m.blocks@.len(),
            notes.len() == m.blocks@.len(),
            none@.len() == 0,
            forall|j: int| 0 <= j < m.blocks@.len() ==> (#[trigger] notes[j])[0] == claims@[j]@,
            forall|j: int| 0 <= j < k ==> #[trigger] root_fits(*m, notes, j),
        decreases m.roots@.len() - k,
    {
        let r = &m.roots[k];
        let to = r.block as usize;
        if to >= m.blocks.len() {
            return Err(Refusal::Shape { block: to });
        }
        let facts = enter_root(&r.defs);
        if let Some(claim) = wrong_claim(&facts, &claims[to], &none, 0) {
            return Err(Refusal::Root { root: k, claim });
        }
        assert(none@ =~= Seq::empty());
        assert(notes[to as int][0] == claims@[to as int]@);
        assert(root_fits(*m, notes, k as int));
        k += 1;
    }
    proof {
        assert forall|j: int, k: int| 0 <= j < m.blocks@.len() && 0 <= k < m.blocks@[j].next@.len() implies #[trigger] edge_fits(*m, notes, j, k) by {
            let e = m.blocks@[j].next@[k];
            assert(notes[e.to as int][0] == claims@[e.to as int]@);
        }
        assert(fits(*m, notes));
        assert forall|u: Unknown, values: Values, world: World, n: nat| agree_after(u, *m, values, world, n) by {
            stays(u, *m, notes, values, world, n);
        }
    }
    Ok(())
}

// ---------- Индукция по шагам ----------

/// Обе машины стоят в одном месте, и факты перед инструкцией верны.
pub open spec fn together(u: Unknown, m: Method, notes: Notes, s: Meaning, t: Code) -> bool {
    &&& s.position == t.position
    &&& !s.position.done ==> running(m, s.position) && holds(u, s.values, t.places, notes[s.position.block][s.position.index])
}

proof fn edge_holds(u: Unknown, old: Values, places: Bytes, exit: Seq<Fact>, claims: Seq<Fact>, phis: Seq<Phi>, arg: int)
    requires
        holds(u, old, places, exit),
        edge_carries(exit, claims, phis, arg),
    ensures
        holds(u, enter(u, old, phis, arg, phis.len()), places, claims),
{
    let new = enter(u, old, phis, arg, phis.len());
    assert forall|k: int| 0 <= k < claims.len() implies fact_holds(u, new, places, #[trigger] claims[k]) by {
        let c = claims[k];
        let what = origin(phis, arg, c.what, phis.len());
        follows_is_true(u, old, places, exit, c.place, c.width, what);
        origin_is_right(u, old, phis, arg, c.what, phis.len());
    }
}

proof fn root_holds(u: Unknown, m: Method, notes: Notes, k: int, values: Values, now: int, world: World)
    requires
        fits(m, notes),
        0 <= k < m.roots@.len(),
    ensures
        holds(u, enter_root_meaning(u, m, k, values, world), enter_root_code(u, m, k, now, world), notes[m.roots@[k].block as int][0]),
        0 <= m.roots@[k].block < m.blocks@.len(),
        m.blocks@[m.roots@[k].block as int].code@.len() > 0,
{
    assert(root_fits(m, notes, k));
    let r = m.roots@[k];
    let f = choose|f: Seq<Fact>| #[trigger] stores(Seq::empty(), f, r.defs@, r.defs@.len()) && edge_carries(f, notes[r.block as int][0], Seq::empty(), 0);
    let junk = |a: int| (u.junk)(now, a);
    assert(holds(u, values, junk, Seq::empty()));
    let new = enter_root_meaning(u, m, k, values, world);
    let places = enter_root_code(u, m, k, now, world);
    assert(places == stored(u, junk, now + 1, r.defs@, (u.deliver)(k, world), r.defs@.len()));
    assert(holds(u, new, places, f));
    edge_holds(u, new, places, f, notes[r.block as int][0], Seq::empty(), 0);
    assert(code_fits(m.blocks@[r.block as int], notes[r.block as int]));
}

proof fn one_step(u: Unknown, m: Method, notes: Notes, s: Meaning, t: Code)
    requires
        fits(m, notes),
        together(u, m, notes, s, t),
    ensures
        together(u, m, notes, step_meaning(u, m, s), step_code(u, m, t)),
{
    let p = s.position;
    if !running(m, p) {
        return;
    }
    let b = m.blocks@[p.block];
    let i = ins_at(m, p);
    assert(code_fits(b, notes[p.block]));
    let pre = notes[p.block][p.index];
    assert(reads_right(pre, i));
    assert(meant_operands(s, i) == found_operands(u, t, i));
    let out = (u.act)(p.block, p.index, meant_operands(s, i), p.world);
    let after = define(s.values, i.defs@, out.results, i.defs@.len());
    let places = results_done(u, t, i, out.results);
    assert(carries(pre, notes[p.block][p.index + 1], i));
    assert(holds(u, after, places, notes[p.block][p.index + 1]));
    match out.go {
        Go::Root(k) if 0 <= k < m.roots@.len() => {
            root_holds(u, m, notes, k, after, t.now + i.copies@.len() + 2 + 1, out.world);
        }
        Go::Edge(k) if p.index == b.code@.len() - 1 && 0 <= k < b.next@.len() => {
            assert(edge_fits(m, notes, p.block, k));
            let e = b.next@[k];
            edge_holds(u, after, places, notes[p.block][p.index + 1], notes[e.to as int][0], m.blocks@[e.to as int].phis@, e.arg as int);
            assert(code_fits(m.blocks@[e.to as int], notes[e.to as int]));
        }
        _ => {}
    }
}

proof fn stays(u: Unknown, m: Method, notes: Notes, values: Values, world: World, n: nat)
    requires fits(m, notes),
    ensures
        together(u, m, notes, meaning_after(u, m, values, world, n), code_after(u, m, world, n)),
        agree_after(u, m, values, world, n),
    decreases n,
{
    if n == 0 {
        root_holds(u, m, notes, 0, values, 0, world);
    } else {
        stays(u, m, notes, values, world, (n - 1) as nat);
        one_step(u, m, notes, meaning_after(u, m, values, world, (n - 1) as nat), code_after(u, m, world, (n - 1) as nat));
    }
    let s = meaning_after(u, m, values, world, n);
    let t = code_after(u, m, world, n);
    if running(m, s.position) {
        assert(code_fits(m.blocks@[s.position.block], notes[s.position.block]));
        assert(reads_right(notes[s.position.block][s.position.index], ins_at(m, s.position)));
    }
}

} // verus!
