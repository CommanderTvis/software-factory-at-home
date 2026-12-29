// Недоверенная часть: ищет факты на входе в каждый блок. Ошибка здесь может только отвергнуть верный метод.
use crate::check::{Fact, enter_root, step};
use crate::theorem::*;
use std::collections::{BTreeSet, HashMap};

fn key(f: &Fact) -> (u32, u8, u32) {
    match f.what {
        Arg::Value(v) => (f.place, 0, v),
        Arg::Constant(k) => (f.place, 1, k),
    }
}

/// По порядку и без повторов: из двух фактов об одном остаётся более широкий.
fn tidy(facts: &mut Vec<Fact>) {
    facts.sort_unstable_by_key(|f| (key(f), u32::MAX - f.width));
    facts.dedup_by_key(|f| key(f));
}

/// Факты на входе в блок по фактам на выходе предшественника.
fn along(exit: &[Fact], phis: &[Phi], arg: usize) -> Vec<Fact> {
    let mut taken: HashMap<Arg2, Vec<u32>> = HashMap::new();
    let mut renewed = std::collections::HashSet::new();
    for phi in phis {
        renewed.insert(phi.value);
        if let Some(a) = phi.args.get(arg) {
            taken.entry(pack(*a)).or_default().push(phi.value);
        }
    }
    let mut out = Vec::with_capacity(exit.len());
    for f in exit {
        if !matches!(f.what, Arg::Value(v) if renewed.contains(&v)) {
            out.push(*f);
        }
        for &v in taken.get(&pack(f.what)).into_iter().flatten() {
            out.push(Fact { what: Arg::Value(v), ..*f });
        }
    }
    tidy(&mut out);
    out
}

type Arg2 = (bool, u32);

fn pack(a: Arg) -> Arg2 {
    match a {
        Arg::Value(v) => (false, v),
        Arg::Constant(k) => (true, k),
    }
}

/// Оставляет в have то, что есть и в new. Правда, если стало меньше.
fn meet(have: &mut Vec<Fact>, new: &[Fact]) -> bool {
    let mut changed = false;
    let mut at = 0;
    have.retain_mut(|f| {
        while at < new.len() && key(&new[at]) < key(f) {
            at += 1;
        }
        if at == new.len() || key(&new[at]) != key(f) {
            changed = true;
            return false;
        }
        if new[at].width < f.width {
            f.width = new[at].width;
            changed = true;
        }
        true
    });
    changed
}

/// Номера блоков в обратном порядке завершения обхода.
fn order(m: &Method) -> Vec<usize> {
    let mut place = vec![usize::MAX; m.blocks.len()];
    let mut seen = vec![false; m.blocks.len()];
    let mut post = Vec::new();
    for root in &m.roots {
        let mut stack = vec![(root.block as usize, 0)];
        if seen.get(root.block as usize) != Some(&false) {
            continue;
        }
        seen[root.block as usize] = true;
        while let Some((b, k)) = stack.pop() {
            if let Some(e) = m.blocks[b].next.get(k) {
                stack.push((b, k + 1));
                let to = e.to as usize;
                if seen.get(to) == Some(&false) {
                    seen[to] = true;
                    stack.push((to, 0));
                }
            } else {
                post.push(b);
            }
        }
    }
    for (n, b) in post.iter().rev().enumerate() {
        place[*b] = n;
    }
    place
}

pub fn find(m: &Method) -> Vec<Vec<Fact>> {
    let place = order(m);
    let mut entry: Vec<Option<Vec<Fact>>> = m.blocks.iter().map(|_| None).collect();
    let mut work = BTreeSet::new();
    let arrive = |to: usize, facts: Vec<Fact>, work: &mut BTreeSet<(usize, usize)>, entry: &mut Vec<Option<Vec<Fact>>>| {
        let changed = match entry.get_mut(to) {
            None => return,
            Some(Some(have)) => meet(have, &facts),
            Some(none) => {
                *none = Some(facts);
                true
            }
        };
        if changed {
            work.insert((place[to], to));
        }
    };
    for root in &m.roots {
        let mut facts = enter_root(&root.defs);
        tidy(&mut facts);
        arrive(root.block as usize, facts, &mut work, &mut entry);
    }
    while let Some((_, b)) = work.pop_first() {
        let mut facts = entry[b].clone().unwrap_or_default();
        for i in &m.blocks[b].code {
            step(&mut facts, i);
        }
        for e in &m.blocks[b].next {
            if let Some(to) = m.blocks.get(e.to as usize) {
                arrive(e.to as usize, along(&facts, &to.phis, e.arg as usize), &mut work, &mut entry);
            }
        }
    }
    entry.into_iter().map(Option::unwrap_or_default).collect()
}
