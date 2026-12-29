//! Подсказка для проверки: где разрезать циклы и как в разрезах связаны обе стороны. Обычный код, ему никто не верит:
//! ошибка здесь может только не дать принять верный метод. Связь угадывается по прогонам обоих исполнителей на
//! пробных входах, а потом ослабляется, пока не перестанет нарушаться.
use crate::check::*;
use crate::facts::*;
use crate::il::*;
use crate::run::*;
use crate::sym_il::*;
use crate::sym_x64::*;
use crate::term::*;
use crate::theorem::accept;
use crate::word::*;
use crate::x64::*;
use std::collections::{BTreeMap, BTreeSet};

/// Приговор методу.
#[derive(Debug, Clone, PartialEq)]
pub enum Verdict {
    /// Доказано: машинный код делает то же, что IL.
    Accepted,
    /// Метод вне описанного подмножества: назван первый незнакомый шаг.
    Refused(String),
    /// Прогон нашёл вход, на котором ответы разные.
    Wrong(String),
    /// Ответ верен, только если вызывающий расширил короткие аргументы до 32 битов, а по правилу RyuJIT он не обязан.
    /// Это показали прогоны, а не доказательство.
    Extended,
    /// Доказать не удалось, но и вход с разными ответами не найден.
    Unproven(String),
}

const TOP_AT: u64 = 0x7fff_0000_1008;

pub fn show(t: &Term) -> String {
    match t {
        Term::C(c) => if *c > 0xffff { format!("{c:#x}") } else { c.to_string() },
        Term::V(v) if *v >= ENTRY => format!("entry{}", v - ENTRY),
        Term::V(v) => format!("v{v}"),
        Term::Sum(k, a, r) => {
            let a = if *k == 1 { show(a) } else { format!("{}*{}", *k as i64, show(a)) };
            match &**r { Term::C(0) => a, r => format!("({a} + {})", show(r)) }
        },
        Term::U(op, s, a) => format!("{op:?}{s}({})", show(a)),
        Term::B(op, s, a, b) => format!("{op:?}{s}({}, {})", show(a), show(b)),
    }
}

// ---------- Что вне подмножества ----------

/// Все инструкции метода, до которых можно дойти, или первая незнакомая.
fn il_walk(m: &Method) -> Result<BTreeMap<u64, IlDecoded>, String> {
    let (mut seen, mut todo) = (BTreeMap::new(), vec![0u64]);
    while let Some(pc) = todo.pop() {
        if seen.contains_key(&pc) { continue; }
        let d = il_decode(&m.code, pc).ok_or_else(|| {
            let at = pc as usize;
            match m.code.get(at) { Some(0xfe) => format!("IL fe{:02x}", m.code.get(at + 1).unwrap_or(&0)), Some(op) => format!("IL {op:02x}"), None => "IL ends".into() }
        })?;
        seen.insert(pc, d);
        match d.ins {
            Il::Ret => {},
            Il::Br { to } => todo.push(to),
            Il::BrIf { to, .. } | Il::BrCmp { to, .. } => { todo.push(to); todo.push(d.next); },
            _ => todo.push(d.next),
        }
    }
    Ok(seen)
}

fn mc_walk(code: &Code) -> Result<BTreeMap<u64, Decoded>, String> {
    let (mut seen, mut todo) = (BTreeMap::new(), vec![0u64]);
    while let Some(pc) = todo.pop() {
        if seen.contains_key(&pc) { continue; }
        let d = decode(&code.bytes, pc).ok_or_else(|| format!("x64 {}", code.bytes.iter().skip(pc as usize).take(3).map(|b| format!("{b:02x}")).collect::<String>()))?;
        seen.insert(pc, d);
        match d.ins {
            Ins::Ret => {},
            Ins::Call { rel } => if helper_at_x(&code.helpers, rel).is_none() { return Err("x64 call".into()) },
            Ins::Jmp { to } => todo.push(to),
            Ins::Jcc { to, .. } => { todo.push(to); todo.push(d.next); },
            _ => todo.push(d.next),
        }
    }
    Ok(seen)
}

// ---------- Прогоны ----------

fn constants(m: &Method) -> Vec<i64> {
    // Число с нулевой младшей половиной отличает 64-битную проверку от 32-битной.
    let half = m.args.iter().any(|ty| matches!(ty, Ty::I8 | Ty::N)).then_some(0x1_0000_0000);
    il_walk(m).map_or(vec![], |il| il.values().filter_map(|d| match d.ins { Il::Const(Val::I4(v)) => Some(v as i32 as i64), Il::Const(Val::I8(v)) => Some(v as i64), _ => None }).chain(half).collect())
}

#[derive(Clone)]
struct IlSeen { args: Vec<Val>, locals: Vec<Val>, stack: Vec<Val> }

#[derive(Clone)]
struct McSeen { regs: Vec<u64>, frame: Vec<Word>, entry: Vec<u64> }

/// Один вход: где и с чем побывали обе стороны.
struct Run { il: BTreeMap<u64, Vec<IlSeen>>, mc: BTreeMap<u64, Vec<McSeen>> }

/// Второе поле — константы метода: на них и рядом с ними ответы меняются.
pub struct Random(pub u64, pub Vec<i64>);
impl Random {
    pub fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let z = (self.0 ^ (self.0 >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        let z = (z ^ (z >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        z ^ (z >> 31)
    }
    fn input(&mut self, small: bool) -> i64 {
        const EDGES: [i64; 22] = [0, 1, -1, 2, -2, 3, 5, 7, 10, 31, 32, 63, 64, 127, 128, 255, 256, 0x7fff_ffff, -0x8000_0000, 0xffff_ffff, i64::MAX, i64::MIN];
        match self.next() % 4 {
            _ if !self.1.is_empty() && self.next() % 3 == 0 => { let k = self.next() as usize % self.1.len(); self.1[k].wrapping_add((self.next() % 3) as i64 - 1) },
            _ if small => (self.next() % 40) as i64 - 4,
            0 => self.next() as i64,
            1 => self.next() as i32 as i64,
            2 => EDGES[(self.next() % 22) as usize],
            _ => (self.next() % 200) as i64 - 50,
        }
    }
}

enum Finish { Same, Differs(String), Unknown }

fn trace(m: &Method, code: &Code, il_at: &BTreeSet<u64>, mc_at: &BTreeSet<u64>, random: &mut Random, small: bool, extended: bool) -> (Run, Finish) {
    let mut run = Run { il: BTreeMap::new(), mc: BTreeMap::new() };
    let inputs: Vec<i64> = m.args.iter().map(|_| random.input(small)).collect();
    let args: Vec<Val> = m.args.iter().zip(&inputs).map(|(ty, v)| narrow_x(*ty, crate::text::value(*ty, *v)).unwrap()).collect();
    let mut s = IlX { pc: 0, args: args.clone(), locals: m.locals.iter().map(|ty| crate::text::value(*ty, 0)).collect(), stack: vec![] };
    let mut outcome = None;
    for _ in 0..20_000 {
        if il_at.contains(&s.pc) { run.il.entry(s.pc).or_default().push(IlSeen { args: s.args.clone(), locals: s.locals.clone(), stack: s.stack.clone() }); }
        match il_step_x(m, s) { IlStepX::Next(t) => s = t, IlStepX::Done(o) => { outcome = Some(o); break }, IlStepX::Stuck => break }
    }
    let Some(outcome) = outcome else { return (run, Finish::Unknown) };
    let mut regs: [u64; 16] = std::array::from_fn(|_| random.next());
    regs[RSP as usize] = TOP_AT;
    // Биты выше объявленного типа — мусор. extended — короткие аргументы расширены до 32 битов.
    for (i, v) in args.iter().enumerate() {
        let r = [7, 6, 2, 1, 8, 9][i];
        let size = match m.args[i] { Ty::I1 | Ty::U1 | Ty::I2 | Ty::U2 if extended => 4, Ty::I1 | Ty::U1 => 1, Ty::I2 | Ty::U2 => 2, Ty::I4 => 4, Ty::I8 | Ty::N => 8 };
        regs[r] = put_low(size, regs[r], word_of_x(*v));
    }
    let entry = regs.to_vec();
    let mut c = CpuX { pc: 0, regs, flags: no_flags(), top: TOP_AT, frame: vec![Word::Empty; FRAME_WORDS] };
    let input = || format!("({})", inputs.iter().map(|v| v.to_string()).collect::<Vec<_>>().join(", "));
    for _ in 0..200_000 {
        if mc_at.contains(&c.pc) {
            let depth = ((TOP_AT - c.regs[4]) / 8) as usize;
            run.mc.entry(c.pc).or_default().push(McSeen { regs: c.regs.to_vec(), frame: c.frame[..depth.min(FRAME_WORDS)].to_vec(), entry: entry.clone() });
        }
        match step_x(code, c) {
            StepX::Next(d) => c = d,
            StepX::Return(d) => {
                let same = match outcome { Outcome::Return(Some(v)) => trunc(size_of_x(v), d.regs[0]) == word_of_x(v), Outcome::Return(None) => true, _ => false };
                let kept = [3, 5, 12, 13, 14, 15].iter().all(|r| d.regs[*r] == entry[*r]) && d.regs[4] == TOP_AT + 8;
                return (run, if same && kept { Finish::Same } else { Finish::Differs(format!("{}: IL {outcome:?}, code returns {:#x}{}", input(), d.regs[0], if kept { "" } else { " and spoils registers" })) });
            },
            StepX::Throw(e) => return (run, if outcome == Outcome::Throw(e) { Finish::Same } else { Finish::Differs(format!("{}: IL {outcome:?}, code throws {e:?}", input())) }),
            StepX::Stuck => return (run, Finish::Unknown),
        }
    }
    (run, Finish::Differs(format!("{}: IL {outcome:?}, code does not end in 200000 steps", input())))
}

// ---------- Догадки ----------

/// Чем может быть регистр или слово кадра, от сильного к слабому.
#[derive(Clone, Copy, PartialEq, Debug)]
enum Shape { Entry(u32), /// Младшая половина регистра на входе.
    EntryLow(u32), Below(u64), Const(u64), Same(usize, u64), Trunc(u8), Sext(u8), Free, /// Только младшие 4 байта, или ничего.
    Low, Nothing }

/// Чем может быть значение IL: младшая часть места плюс число, число, ничем из найденного.
#[derive(Clone, Copy, PartialEq, Debug)]
enum Source { Place(usize, u64), Const(u64), Dead }

/// Места процессора: 0-15 регистры, дальше слова кадра. Переменная места носит его номер.
struct Guess { il_pc: u64, mc_pc: u64, /// В машинном коде цикла нет: процессор стоит, пока IL ходит кругами.
    still: bool, /// Регистры на входе.
    first: Vec<T>, places: Vec<Vec<Shape>>, wides: Vec<bool>, counts: (usize, usize), sources: Vec<Vec<Source>>, /// Неотрицательные значения IL.
    signs: Vec<usize> }

fn word_at(s: &McSeen, place: usize) -> Word { if place < 16 { Word::Full(s.regs[place]) } else { s.frame.get(place - 16).copied().unwrap_or(Word::Empty) } }

fn full(s: &McSeen, place: usize) -> Option<u64> { match word_at(s, place) { Word::Full(v) => Some(v), _ => None } }

fn low(s: &McSeen, place: usize) -> Option<u64> { match word_at(s, place) { Word::Full(v) | Word::Low(v) => Some(v & 0xffff_ffff), _ => None } }

/// Общий ответ всех наблюдений.
fn common<X: PartialEq>(mut values: impl Iterator<Item = Option<X>>) -> Option<X> {
    let first = values.next()??;
    values.all(|v| v.as_ref() == Some(&first)).then_some(first)
}

fn guess(first: &[T], il_pc: u64, mc_pc: u64, pairs: &[(IlSeen, McSeen)]) -> Option<Guess> {
    let places = 16 + pairs[0].1.frame.len();
    if pairs.iter().any(|p| p.1.frame.len() + 16 != places) { return None; }
    let mut shapes = vec![];
    for p in 0..places {
        let mut list = vec![];
        let of = |f: &dyn Fn(&McSeen, u64) -> bool| pairs.iter().all(|(_, s)| full(s, p).is_some_and(|v| f(s, v)));
        for r in 0..16 { if r != RSP as usize && of(&|s, v| s.entry[r] == v) { list.push(Shape::Entry(r as u32)); } }
        for r in 0..16 { if r != RSP as usize && of(&|s, v| s.entry[r] & 0xffff_ffff == v) { list.push(Shape::EntryLow(r as u32)); } }
        if let Some(d) = common(pairs.iter().map(|(_, s)| full(s, p).map(|v| TOP_AT.wrapping_sub(v)))) { if d <= 4096 { list.push(Shape::Below(d)); } }
        if let Some(c) = common(pairs.iter().map(|(_, s)| full(s, p))) { list.push(Shape::Const(c)); }
        for q in 0..p {
            if let Some(d) = common(pairs.iter().map(|(_, s)| Some(full(s, p)?.wrapping_sub(full(s, q)?)))) { if d as i64 <= 64 && d as i64 >= -64 { list.push(Shape::Same(q, d)); } }
        }
        for size in [1u8, 2, 4] { if of(&|_, v| trunc(size, v) == v) { list.push(Shape::Trunc(size)); } }
        if of(&|_, v| sext(4, v) == v) { list.push(Shape::Sext(4)); }
        if of(&|_, _| true) { list.push(Shape::Free); }
        if p >= 16 { if pairs.iter().all(|(_, s)| low(s, p).is_some()) { list.push(Shape::Low); } list.push(Shape::Nothing); }
        shapes.push(list);
    }
    let all = |s: &IlSeen| -> Vec<Val> { s.args.iter().chain(&s.locals).chain(&s.stack).copied().collect() };
    let counts = (pairs[0].0.args.len(), pairs[0].0.locals.len());
    let wides: Vec<bool> = all(&pairs[0].0).iter().map(|v| size_of_x(*v) == 8).collect();
    let columns: Vec<Vec<u64>> = (0..wides.len()).map(|i| pairs.iter().map(|(s, _)| word_of_x(all(s)[i])).collect()).collect();
    let mut sources = vec![];
    for (column, wide) in columns.iter().zip(&wides) {
        let mut list = vec![];
        let shift = |p: usize| common(column.iter().zip(pairs).map(|(v, (_, s))| if *wide { Some(v.wrapping_sub(full(s, p)?)) } else { Some(v.wrapping_sub(low(s, p)?) & 0xffff_ffff) }));
        for p in 0..places { if p != RSP as usize && shift(p) == Some(0) { list.push(Source::Place(p, 0)); } }
        if column.iter().all(|v| *v == column[0]) { list.push(Source::Const(column[0])); }
        for p in 0..places { if p != RSP as usize { if let Some(d) = shift(p) { if d != 0 { list.push(Source::Place(p, d)); } } } }
        list.push(Source::Dead);
        sources.push(list);
    }
    let signs = (0..wides.len()).filter(|i| !wides[*i] && columns[*i].iter().all(|v| *v < 0x8000_0000)).collect();
    Some(Guess { il_pc, mc_pc, still: false, first: first.to_vec(), places: shapes, wides, counts, sources, signs })
}

fn place_term(g: &Guess, p: usize) -> T {
    let own = var(p as u32);
    match g.places[p][0] {
        Shape::Entry(r) => g.first[r as usize].clone(),
        Shape::EntryLow(r) => mk_trunc(4, &g.first[r as usize]),
        Shape::Below(d) => mk_sub(&var(TOP), &con(d)),
        Shape::Const(c) => con(c),
        Shape::Same(q, d) => { let t = place_term(g, q); mk_add(&t, &con(d)) },
        Shape::Trunc(size) => mk_trunc(size, &own),
        Shape::Sext(size) => mk_sext(size, &own),
        _ => own,
    }
}

const DEAD: u32 = 800;

impl Guess {
    fn cut(&self) -> Cut {
        let regs = (0..16).map(|p| place_term(self, p)).collect();
        let frame = (16..self.places.len()).map(|p| match self.places[p][0] { Shape::Nothing => SWord::Unknown, Shape::Low => SWord::Low(place_term(self, p)), _ => SWord::Full(place_term(self, p)) }).collect();
        let value = |i: usize| -> SVal {
            let t = match self.sources[i][0] {
                Source::Place(p, d) => { let t = place_term(self, p); mk_add(&t, &con(d)) },
                Source::Const(c) => con(c),
                Source::Dead => var(DEAD + i as u32),
            };
            SVal { wide: self.wides[i], t: if self.wides[i] { t } else { mk_trunc(4, &t) } }
        };
        let (a, l) = self.counts;
        let il = SymIl { pc: self.il_pc, args: (0..a).map(value).collect(), locals: (a..a + l).map(value).collect(), stack: (a + l..self.wides.len()).map(value).collect() };
        let mut facts = vec![];
        for i in &self.signs {
            let v = value(*i);
            let cond = mk_lt_s(4, &v.t, &con(0));
            if constant(&cond).is_none() { facts.push(Fact { cond, yes: false }); }
        }
        Cut { il, mc: SymCpu { pc: self.mc_pc, regs, flags: SFlags::Unknown, frame }, facts }
    }
}

/// Что не сошлось при входе в разрез.
#[derive(Debug, Clone, PartialEq)]
enum Broken { Place(usize, usize), Source(usize, usize), Sign(usize), Other(String) }

struct Probe<'a> { m: &'a Method, code: &'a Code, cuts: &'a Vec<Cut>, /// Разрезы, где процессор стоит.
    still: Vec<bool>, fuel: usize, broken: Vec<Broken>, /// Шагов процессора с начала куска. С входа в метод счёт начинается с единицы: разрез может стоять прямо там.
    steps: usize, /// Адреса на текущем пути: в третий раз по одному месту значит, что разрез не там.
    path: Vec<u64> }

impl Probe<'_> {
    fn stop(&mut self, why: String) { self.broken.push(Broken::Other(why)); }

    fn il(&mut self, facts: &Vec<Fact>, il: SymIl, mc: SymCpu, moved: bool) {
        if self.fuel == 0 { return self.stop("too many paths".into()); }
        if self.broken.iter().any(|b| matches!(b, Broken::Other(_))) { return; }
        self.fuel -= 1;
        if moved && self.cuts.iter().any(|c| c.il.pc == il.pc) { return self.mc(&Goal::State(il), facts, mc); }
        let at = il.pc;
        match sym_il_step(self.m, facts, &il) {
            IlSym::Next(t) => self.il(facts, t, mc, true),
            IlSym::Split(c) => {
                self.il(&assume_fact(facts, &c, true), il.copy(at), mc.copy(mc.pc), moved);
                self.il(&assume_fact(facts, &c, false), il, mc, moved);
            },
            IlSym::Return(x) => self.mc(&Goal::Value(x), facts, mc),
            IlSym::Throw(e) => self.mc(&Goal::Throw(e), facts, mc),
            IlSym::Fail => self.stop(format!("IL at {at}")),
        }
    }

    fn mc(&mut self, g: &Goal, facts: &Vec<Fact>, mc: SymCpu) {
        if self.fuel == 0 { return self.stop("too many paths".into()); }
        if self.broken.iter().any(|b| matches!(b, Broken::Other(_))) { return; }
        self.fuel -= 1;
        if let Goal::State(il) = g {
            if let Some(j) = self.cuts.iter().position(|c| c.il.pc == il.pc && c.mc.pc == mc.pc).filter(|j| self.steps > 0 || self.still[*j]) { return self.enter(j, facts, il, &mc); }
        }
        let at = mc.pc;
        let known = || facts.iter().map(|f| format!("{}{}", if f.yes { "" } else { "not " }, show(&f.cond))).collect::<Vec<_>>().join("; ");
        match sym_step(self.code, facts, &mc) {
            McSym::Next(t) => {
                if self.path.iter().filter(|p| **p == at).count() >= 2 { return self.stop("out of step".into()); }
                self.steps += 1; self.path.push(at);
                self.mc(g, facts, t);
                self.steps -= 1; self.path.pop();
            },
            McSym::Split(c) => {
                self.mc(g, &assume_fact(facts, &c, true), mc.copy(at));
                self.mc(g, &assume_fact(facts, &c, false), mc);
            },
            McSym::Return(t) => match g {
                Goal::Value(x) => if !returned(x, facts, &t) { self.stop(format!("returns {}, IL {} when {}", show(&t.reg(RAX)), x.as_ref().map(|x| show(&x.t)).unwrap_or_default(), known())) },
                Goal::Throw(e) => self.stop(format!("returns, IL throws {e:?} when {}", known())),
                Goal::State(s) => self.stop(format!("returns, IL is at {} when {}", s.pc, known())),
            },
            McSym::Throw(e) => if !matches!(g, Goal::Throw(f) if *f == e) { self.stop(format!("throws {e:?}, IL does not, when {}", known())) },
            McSym::Fail => self.stop(format!("code at {at:#x}: {:?}", decode(&self.code.bytes, at).map(|d| d.ins))),
        }
    }

    fn enter(&mut self, j: usize, facts: &Vec<Fact>, il: &SymIl, mc: &SymCpu) {
        let cut = &self.cuts[j];
        let map = find_map(cut, il, mc);
        let before = self.broken.len();
        for r in 0..16 { if !equal(&cut.mc.regs[r], &map, facts, &mc.regs[r]) { self.broken.push(Broken::Place(j, r)); } }
        for (i, w) in cut.mc.frame.iter().enumerate() {
            let ok = match (w, mc.frame.get(i)) {
                (SWord::Unknown, _) => true,
                (SWord::Full(x), Some(SWord::Full(y))) => equal(x, &map, facts, y),
                (SWord::Low(x), Some(SWord::Full(y) | SWord::Low(y))) => equal(&mk_trunc(4, x), &map, facts, &mk_trunc(4, y)),
                _ => false,
            };
            if !ok { self.broken.push(Broken::Place(j, 16 + i)); }
        }
        if cut.mc.frame.len() > mc.frame.len() { for i in mc.frame.len()..cut.mc.frame.len() { self.broken.push(Broken::Place(j, 16 + i)); } }
        // Пока не верны места, о значениях IL судить рано.
        if self.broken.len() != before { return; }
        let pairs = cut.il.args.iter().chain(&cut.il.locals).chain(&cut.il.stack).zip(il.args.iter().chain(&il.locals).chain(&il.stack));
        for (i, (p, a)) in pairs.enumerate() {
            let ok = if p.wide { equal(&p.t, &map, facts, &a.t) } else { equal(&mk_trunc(4, &p.t), &map, facts, &mk_trunc(4, &a.t)) };
            if !ok { if std::env::var_os("TRANSLATION_DEBUG").is_some() { eprintln!("source {i}: {} vs {} map {:?}; regs {:?}", show(&p.t), show(&a.t), map[..16].iter().map(|t| show(t)).collect::<Vec<_>>(), mc.regs.iter().map(|t| show(t)).collect::<Vec<_>>()); } self.broken.push(Broken::Source(j, i)); }
        }
        if self.broken.len() != before { return; }
        if !enter(cut, facts, il, mc) { self.broken.push(if cut.facts.is_empty() { Broken::Other("cut".into()) } else { Broken::Sign(j) }); }
    }
}

/// Ослабляет догадки, пока обход не пройдёт. Ответ — разрезы или то, на чём всё остановилось.
fn weaken(m: &Method, code: &Code, mut guesses: Vec<Guess>) -> Result<Vec<Cut>, String> {
    let mut trouble = String::new();
    for _ in 0..200 {
        let cuts: Vec<Cut> = guesses.iter().map(Guess::cut).collect();
        let mut probe = Probe { m, code, cuts: &cuts, still: guesses.iter().map(|g| g.still).collect(), fuel: 60_000, broken: vec![], steps: 1, path: vec![] };
        let Some(il) = first_il(m) else { return Err("arguments".into()) };
        probe.il(&vec![], il, first_mc(m), false);
        for cut in &cuts { probe.steps = 0; probe.il(&cut.facts, cut.il.copy(cut.il.pc), cut.mc.copy(cut.mc.pc), false); }
        if probe.broken.is_empty() { return Ok(cuts); }
        if std::env::var_os("TRANSLATION_DEBUG").is_some() { eprintln!("{:?}", probe.broken); for g in &guesses { eprintln!("  il {} mc {:#x} places {:?} sources {:?} signs {:?}", g.il_pc, g.mc_pc, g.places.iter().map(|p| p[0]).collect::<Vec<_>>(), g.sources.iter().map(|p| p[0]).collect::<Vec<_>>(), g.signs); } }
        if probe.broken.iter().any(|b| matches!(b, Broken::Other(why) if why == "too many paths")) { return Err("too many paths".into()); }
        let mut progress = false;
        let mut done = BTreeSet::new();
        for b in &probe.broken {
            match b {
                Broken::Place(j, p) => if done.insert((*j, *p, 0)) && guesses[*j].places[*p].len() > 1 { guesses[*j].places[*p].remove(0); progress = true; },
                Broken::Source(j, i) => if done.insert((*j, *i, 1)) && guesses[*j].sources[*i].len() > 1 { guesses[*j].sources[*i].remove(0); progress = true; },
                Broken::Sign(j) => if done.insert((*j, 0, 2)) && !guesses[*j].signs.is_empty() { guesses[*j].signs.pop(); progress = true; },
                Broken::Other(why) => trouble = why.clone(),
            }
        }
        if !progress { break; }
    }
    Err(if trouble.is_empty() { "no relation".into() } else { trouble })
}

/// Проверяет метод: сначала подмножество, потом прогоны, потом доказательство.
pub fn judge(m: &Method, code: &Code, seed: u64) -> Verdict {
    if m.args.len() > 6 { return Verdict::Refused("more than 6 arguments".into()); }
    let il = match il_walk(m) { Ok(il) => il, Err(why) => return Verdict::Refused(why) };
    let mc = match mc_walk(code) { Ok(mc) => mc, Err(why) => return Verdict::Refused(why) };
    let heads: BTreeSet<u64> = il.iter().filter_map(|(pc, d)| match d.ins { Il::Br { to } | Il::BrIf { to, .. } | Il::BrCmp { to, .. } if to <= *pc => Some(to), _ => None }).collect();
    let mut targets: BTreeSet<u64> = BTreeSet::new();
    if !heads.is_empty() {
        for d in mc.values() { match d.ins { Ins::Jmp { to } => { targets.insert(to); }, Ins::Jcc { to, .. } => { targets.insert(to); targets.insert(d.next); }, _ => {} } }
    }
    let places: BTreeSet<u64> = if heads.is_empty() { BTreeSet::new() } else { mc.keys().copied().collect() };
    let short = m.args.iter().any(|ty| !matches!(ty, Ty::I4 | Ty::I8 | Ty::N));
    let mut random = Random(seed, constants(m));
    let mut runs = vec![];
    for k in 0..if heads.is_empty() { 60 } else { 120 } {
        let (run, end) = trace(m, code, &heads, &places, &mut random, k % 3 != 0, false);
        match end { Finish::Differs(why) => return if short && answers(m, code, 99, 1000, true) { Verdict::Extended } else { Verdict::Wrong(why) }, Finish::Same => runs.push(run), Finish::Unknown => {} }
    }
    // Места процессора, где он бывает столько же раз, сколько IL в начале цикла.
    let mut options: Vec<Vec<Guess>> = vec![];
    for head in &heads {
        let mut list = vec![];
        for at in &targets {
            let counts = |r: &Run| (r.il.get(head).map_or(0, Vec::len), r.mc.get(at).map_or(0, Vec::len));
            if runs.iter().any(|r| { let (a, b) = counts(r); a != b }) { continue; }
            let pairs: Vec<(IlSeen, McSeen)> = runs.iter().filter(|r| counts(r).0 > 0).flat_map(|r| r.il[head].iter().cloned().zip(r.mc[at].iter().cloned()).take(40)).collect();
            if pairs.is_empty() || pairs.iter().any(|p| p.0.stack.len() != pairs[0].0.stack.len()) { continue; }
            if let Some(g) = guess(&first_mc(m).regs, *head, *at, &pairs) { list.push(g); }
        }
        if list.is_empty() {
            // Цикл без следа: любое место, где процессор был один раз, пока IL ходил кругами.
            for at in mc.keys() {
                if runs.iter().any(|r| r.il.contains_key(head) && r.mc.get(at).map_or(0, Vec::len) != 1) { continue; }
                let pairs: Vec<(IlSeen, McSeen)> = runs.iter().filter(|r| r.il.contains_key(head)).flat_map(|r| r.il[head].iter().take(40).map(|s| (s.clone(), r.mc[at][0].clone()))).collect();
                if pairs.is_empty() || pairs.iter().any(|p| p.0.stack.len() != pairs[0].0.stack.len()) { continue; }
                if let Some(mut g) = guess(&first_mc(m).regs, *head, *at, &pairs) { g.still = true; list.push(g); }
            }
        }
        // Лучше то место, где нашлось больше значений IL.
        list.sort_by_key(|g| g.sources.iter().filter(|s| s[0] == Source::Dead).count());
        if list.is_empty() { return Verdict::Unproven(format!("no place for the loop at IL {head}")); }
        list.truncate(4);
        options.push(list);
    }
    let mut trouble = String::new();
    for pick in 0..4usize.pow(options.len().min(2) as u32) {
        let (a, b) = (pick % 4, pick / 4);
        let index = |k: usize| if k == 0 { a } else if k == 1 { b } else { 0 };
        if options.iter().enumerate().any(|(k, o)| index(k) >= o.len()) { continue; }
        let guesses = options.iter().enumerate().map(|(k, o)| { let g = &o[index(k)]; Guess { il_pc: g.il_pc, mc_pc: g.mc_pc, still: g.still, first: g.first.clone(), places: g.places.clone(), wides: g.wides.clone(), counts: g.counts, sources: g.sources.clone(), signs: g.signs.clone() } }).collect();
        match weaken(m, code, guesses) {
            // Принимает только доказанная проверка.
            Ok(cuts) => if accept(m, code, &cuts) { return Verdict::Accepted } else { trouble = "the checker said no".into() },
            Err(why) => if trouble.is_empty() { trouble = why },
        }
    }
    Verdict::Unproven(trouble)
}

pub fn has_loop(m: &Method) -> bool {
    il_walk(m).is_ok_and(|il| il.iter().any(|(pc, d)| matches!(d.ins, Il::Br { to } | Il::BrIf { to, .. } | Il::BrCmp { to, .. } if to <= *pc)))
}

/// Отвечает ли код как IL на count случайных входах. Для тестов: прогоны, а не доказательство.
pub fn agrees(m: &Method, code: &Code, seed: u64, count: usize) -> bool { answers(m, code, seed, count, false) }

fn answers(m: &Method, code: &Code, seed: u64, count: usize, extended: bool) -> bool {
    let mut random = Random(seed, constants(m));
    let none = BTreeSet::new();
    (0..count).all(|k| !matches!(trace(m, code, &none, &none, &mut random, k % 3 == 0, extended).1, Finish::Differs(_)))
}
