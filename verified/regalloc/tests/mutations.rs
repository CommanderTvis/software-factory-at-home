// Порча настоящих распределений по одному месту. Принятая порча обязана быть безвредной: ни один прогон обеих машин её не видит.
mod run;

use std::collections::BTreeMap;

use verified_regalloc::{text, theorem::*, verify};

fn sample() -> Vec<text::Record> {
    text::read(include_str!("data/sample.ra")).map(Result::unwrap).collect()
}

fn copy_ins(i: &Ins) -> Ins {
    Ins { copies: i.copies.clone(), uses: i.uses.clone(), destroys: i.destroys.clone(), defs: i.defs.clone() }
}

fn copy_method(m: &Method) -> Method {
    Method {
        blocks: m
            .blocks
            .iter()
            .map(|b| Block { phis: b.phis.iter().map(|p| Phi { value: p.value, args: p.args.clone() }).collect(), code: b.code.iter().map(copy_ins).collect(), next: b.next.clone() })
            .collect(),
        roots: m.roots.iter().map(|r| Root { block: r.block, defs: r.defs.clone() }).collect(),
    }
}

/// Другое место того же рода, которое встречается в методе.
fn other(places: &[u32], place: u32) -> Option<u32> {
    let kind = |p: u32| (p >= 1024) as u8 + (p >= FRAME) as u8;
    let same: Vec<u32> = places.iter().copied().filter(|&p| kind(p) == kind(place)).collect();
    let at = same.iter().position(|&p| p == place)?;
    (same.len() > 1).then(|| same[(at + 1) % same.len()])
}

/// Все порчи метода: вид и испорченный метод.
fn mutants(m: &Method, mut visit: impl FnMut(&'static str, Method)) {
    let mut places: Vec<u32> = m.blocks.iter().flat_map(|b| &b.code).flat_map(|i| i.defs.iter().map(|d| d.place).chain(i.copies.iter().map(|c| c.to))).filter(|&p| p != NOWHERE).collect();
    places.sort_unstable();
    places.dedup();
    for (b, block) in m.blocks.iter().enumerate() {
        for (n, i) in block.code.iter().enumerate() {
            let mut change = |kind, f: &mut dyn FnMut(&mut Ins)| {
                let mut bad = copy_method(m);
                f(&mut bad.blocks[b].code[n]);
                visit(kind, bad);
            };
            for (k, c) in i.copies.iter().enumerate() {
                change("копия выброшена", &mut |i| _ = i.copies.remove(k));
                if c.width > 4 {
                    change("копия вдвое уже", &mut |i| i.copies[k].width /= 2);
                }
                if let Some(p) = other(&places, c.to) {
                    change("копия не туда", &mut |i| i.copies[k].to = p);
                }
                match c.from {
                    Source::Place(p) => {
                        if let Some(p) = other(&places, p) {
                            change("копия не оттуда", &mut |i| i.copies[k].from = Source::Place(p));
                        }
                    }
                    Source::Constant(v) => change("другая константа", &mut |i| i.copies[k].from = Source::Constant(v ^ 1)),
                }
                if k > 0 {
                    change("копии переставлены", &mut |i| i.copies.swap(k - 1, k));
                }
            }
            for (k, u) in i.uses.iter().enumerate() {
                if let Some(p) = other(&places, u.place) {
                    change("операнд не там", &mut |i| i.uses[k].place = p);
                }
                if !u.late {
                    change("операнд поздний", &mut |i| i.uses[k].late = true);
                }
            }
            for (k, d) in i.defs.iter().enumerate() {
                if let Some(p) = other(&places, d.place) {
                    change("результат не туда", &mut |i| i.defs[k].place = p);
                }
            }
            for &p in &places {
                change("ещё одно место испорчено", &mut |i| i.destroys.push(Span { from: p, to: p + 4 }));
            }
        }
        for (n, phi) in block.phis.iter().enumerate() {
            for k in 0..phi.args.len() {
                let mut bad = copy_method(m);
                let arg = &mut bad.blocks[b].phis[n].args[k];
                *arg = match *arg {
                    Arg::Value(v) => Arg::Constant(v),
                    Arg::Constant(c) => Arg::Constant(c ^ 1),
                };
                visit("другой аргумент Phi", bad);
            }
        }
    }
}

#[test]
fn sample_is_accepted() {
    for r in sample() {
        assert_eq!(verify(&r.method), Ok(()), "{}", r.name);
        assert!((0..50).all(|seed| !run::differs(&r.method, seed, 300)), "{}", r.name);
    }
}

#[test]
fn accepted_mutants_are_harmless() {
    // Вид порчи: всего, отвергнуто, из них виден прогон с другим операндом.
    let mut table: BTreeMap<&str, [usize; 3]> = BTreeMap::new();
    for r in sample() {
        mutants(&r.method, |kind, bad| {
            let row = table.entry(kind).or_default();
            row[0] += 1;
            let refused = verify(&bad).is_err();
            let seen = (0..if refused { 40 } else { 60 }).any(|seed| run::differs(&bad, seed, 300));
            assert!(refused || !seen, "{kind}: принята, хотя видна, {}", r.name);
            row[1] += refused as usize;
            row[2] += (refused && seen) as usize;
        });
    }
    println!("порча | всего | отвергнуто | из них показаны прогоном | принято");
    for (kind, [all, refused, seen]) in &table {
        println!("{kind} | {all} | {refused} | {seen} | {}", all - refused);
        assert!(*refused > 0, "{kind}: ни одна порча не отвергнута");
    }
}
