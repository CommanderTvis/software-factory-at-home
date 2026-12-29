// Почему принята порча из direct/compiler/Jit/Planter.cs: harmless чистая.ra испорченная.ra журнал-порчи.tsv
// Причину даёт сама доказанная проверка: в чистом методе испорченная копия заменяется мусором, который метод не знает.
//   не читается      и с мусором метод принят: до следующей записи в это место никто не смотрит
//   было и так       мусор отвергнут, а без копии метод принят: значение там уже лежит
//   хватает байтов   нужна, но читают только те байты, которые остались
//   пришло иначе     испорченная пересылка или её соседи взяли то же значение из другого места
// Кроме того, исполняемая модель гоняет испорченный метод: операнды не должны разойтись, а прогоны — дойти до места порчи.
#[path = "../tests/run/mod.rs"]
mod run;

use std::collections::{BTreeMap, HashMap, HashSet};
use verified_regalloc::{text, theorem::*, verify};

type Key = (bool, u32, u32, u32);

fn key(c: &Copy) -> Key {
    match c.from {
        Source::Place(p) => (true, p, c.to, c.width),
        Source::Constant(k) => (false, k, c.to, c.width),
    }
}

fn read(file: &str) -> String {
    std::fs::read_to_string(file).unwrap_or_else(|e| panic!("{file}: {e}"))
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let [clean, spoiled, log] = &args[..] else { panic!("нужно: harmless чистая.ra испорченная.ra журнал.tsv") };
    let (clean, spoiled, log) = (read(clean), read(spoiled), read(log));
    // Имена повторяются: такие пары неоднозначны и пропускаются со счётом.
    let mut planted: HashMap<&str, &str> = HashMap::new();
    let mut twice: HashSet<&str> = HashSet::new();
    for line in log.lines() {
        let (name, rest) = line.split_once('\t').expect("имя и порча");
        if planted.insert(name, rest).is_some() {
            twice.insert(name);
        }
    }
    let mut originals: HashMap<String, text::Record> = HashMap::new();
    for r in text::read(&clean).map(Result::unwrap) {
        if let Some((name, _)) = planted.get_key_value(r.name.as_str())
            && originals.insert(r.name.clone(), r).is_some()
        {
            twice.insert(name);
        }
    }
    let (mut accepted, mut skipped, mut reached, mut runs) = (0, 0, 0, 0);
    let mut table: BTreeMap<(String, String), usize> = BTreeMap::new();
    for bad in text::read(&spoiled).map(Result::unwrap) {
        let Some(what) = planted.get(bad.name.as_str()) else { continue };
        if verify(&bad.method).is_err() {
            continue;
        }
        let Some(good) = originals.get_mut(&bad.name).filter(|_| !twice.contains(bad.name.as_str())) else {
            skipped += 1;
            continue;
        };
        accepted += 1;
        // Первая инструкция, перед которой копии другие.
        let place = good.method.blocks.iter().zip(&bad.method.blocks).enumerate().find_map(|(b, (x, y))| {
            x.code.iter().zip(&y.code).position(|(x, y)| x.copies.iter().map(key).ne(y.copies.iter().map(key))).map(|i| (b, i))
        });
        let ty = what.split(' ').nth(2).unwrap_or("?").to_string();
        let Some((b, i)) = place else {
            println!("запись та же: {}: {what}", bad.name);
            *table.entry((ty, "запись та же".into())).or_default() += 1;
            continue;
        };
        let kept: HashSet<Key> = bad.method.blocks[b].code[i].copies.iter().map(key).collect();
        let before: Vec<Copy> = good.method.blocks[b].code[i].copies.clone();
        let lost: Vec<usize> = (0..before.len()).filter(|&k| !kept.contains(&key(&before[k]))).collect();
        let mut junk = before.clone();
        for &k in &lost {
            junk[k].from = Source::Constant(u32::MAX);
        }
        good.method.blocks[b].code[i].copies = junk;
        let unread = verify(&good.method).is_ok();
        good.method.blocks[b].code[i].copies = (0..before.len()).filter(|k| !lost.contains(k)).map(|k| before[k]).collect();
        let there = verify(&good.method).is_ok();
        let narrower = lost.iter().any(|&k| bad.method.blocks[b].code[i].copies.iter().any(|c| c.from == before[k].from && c.to == before[k].to && c.width < before[k].width));
        good.method.blocks[b].code[i].copies = before;
        let why = if unread { "не читается" } else if there { "было и так" } else if narrower { "хватает байтов" } else { "пришло иначе" };
        let mut seen = false;
        for seed in 0..200 {
            runs += 1;
            assert!(!run::differs(&bad.method, seed, 400), "{}: принят, но прогон {seed} расходится", bad.name);
            seen |= run::visits(&bad.method, seed, 400, (b, i));
        }
        reached += seen as usize;
        println!("{why}{}: {}: {what}", if seen { "" } else { ", прогоны не дошли" }, bad.name);
        *table.entry((ty, why.into())).or_default() += 1;
    }
    println!("принято {accepted}, из них прогоны дошли до порчи у {reached}; прогонов {runs}, расхождений нет; повторённых имён пропущено {skipped}");
    for ((ty, why), n) in table {
        println!("{ty}\t{why}\t{n}");
    }
}
