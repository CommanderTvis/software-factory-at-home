//! Разбор строк, которыми обмениваются тесты: метод и его ответы. Обычный код, в доказательство не входит.
use crate::il::*;
use crate::run::*;
use crate::x64::Code;
use std::collections::BTreeMap;

pub fn ty(text: &str) -> Option<Ty> {
    Some(match text { "I1" => Ty::I1, "U1" => Ty::U1, "I2" => Ty::I2, "U2" => Ty::U2, "I4" => Ty::I4, "I8" => Ty::I8, "N" | "R" | "M" => Ty::N, _ => return None })
}

fn types(text: &str) -> Option<Vec<Ty>> { text.split(',').filter(|t| !t.is_empty()).map(ty).collect() }

pub fn hex(text: &str) -> Option<Vec<u8>> {
    if text.len() % 2 != 0 { return None; }
    (0..text.len() / 2).map(|i| u8::from_str_radix(text.get(2 * i..2 * i + 2)?, 16).ok()).collect()
}

/// `типы аргументов|типы переменных|обнулены ли|ответ|байты IL`. Ответ `-` — void.
pub fn method(fields: &[&str]) -> Option<Method> {
    Some(Method { args: types(fields[0])?, locals: types(fields[1])?, zeroed: fields[2].starts_with('1'), ret: if fields[3] == "-" { None } else { Some(ty(fields[3])?) }, code: hex(fields[4])? })
}

pub fn value(ty: Ty, v: i64) -> Val { if ty == Ty::I8 || ty == Ty::N { Val::I8(v as u64) } else { Val::I4(v as i32 as u32) } }

pub fn enter(m: &Method, args: &[i64]) -> IlX {
    IlX { pc: 0, args: m.args.iter().zip(args).map(|(ty, v)| value(*ty, *v)).collect(), locals: m.locals.iter().map(|ty| value(*ty, 0)).collect(), stack: vec![] }
}

/// Ответ метода или None, если шагов не хватило либо определение молчит.
pub fn il_run(m: &Method, args: &[i64], steps: usize, ran: &mut BTreeMap<String, u64>) -> Option<Outcome> {
    let mut s = enter(m, args);
    for _ in 0..steps {
        if let Some(d) = il_decode(&m.code, s.pc) {
            let name = format!("{:?}", d.ins);
            let name = match d.ins { Il::Bin(_) | Il::Shift(_) | Il::Conv(_) | Il::Cmp(_) => name, _ => name.split(['(', ' ']).next().unwrap().to_string() };
            *ran.entry(name).or_default() += 1;
        }
        match il_step_x(m, s) { IlStepX::Next(t) => s = t, IlStepX::Done(o) => return Some(o), IlStepX::Stuck => return None }
    }
    None
}

pub fn replay(file: &str) -> i32 {
    let text = match std::fs::read_to_string(file) { Ok(text) => text, Err(e) => { eprintln!("cannot read {file}: {e}"); return 2 } };
    let (mut methods, mut calls, mut wrong, mut thrown) = (0u64, 0u64, 0u64, 0u64);
    let mut ran = BTreeMap::new();
    for line in text.lines() {
        let fields: Vec<&str> = line.split('|').collect();
        let m = method(&fields).expect("bad method line");
        methods += 1;
        for case in fields[5].split(';').filter(|c| !c.is_empty()) {
            let (input, answer) = case.split_once('=').expect("bad case");
            let args: Vec<i64> = input.split(',').filter(|a| !a.is_empty()).map(|a| a.parse().unwrap()).collect();
            let expected = match answer {
                "D" => Outcome::Throw(Exn::DivideByZero),
                "O" => Outcome::Throw(Exn::Overflow),
                v => Outcome::Return(Some(value(m.ret.unwrap(), v.parse().unwrap()))),
            };
            let got = il_run(&m, &args, 1_000_000, &mut ran);
            calls += 1;
            thrown += matches!(expected, Outcome::Throw(_)) as u64;
            if got != Some(expected) {
                wrong += 1;
                if wrong <= 10 { println!("DIFFERS: {} on {input}: runtime {expected:?}, definition {got:?}", fields[..5].join("|")); }
            }
        }
    }
    println!("il: {methods} methods, {calls} calls, {thrown} exceptions, {wrong} differences");
    println!("{ran:?}");
    (wrong != 0) as i32
}

/// `типы аргументов|типы переменных|обнулены ли|ответ|байты IL|байты кода|место:цель перемещения,...|имя|признаки`.
pub fn pair(line: &str) -> Result<(Method, Code), String> {
    let fields: Vec<&str> = line.split('|').collect();
    if fields.len() < 7 { return Err("bad line".into()); }
    if fields[2].contains('e') { return Err("exception handlers".into()); }
    if let Some(name) = fields[0].split(',').chain(fields[1].split(',')).chain([fields[3]]).find(|t| !t.is_empty() && *t != "-" && ty(t).is_none()) { return Err(format!("type {name}")); }
    let m = method(&fields).ok_or("bad method")?;
    let mut helpers = vec![];
    for one in fields[6].split(',').filter(|h| !h.is_empty()) {
        let (at, name) = one.split_once(':').ok_or("bad helper")?;
        // Другое перемещение меняет байты кода после проверки: такой метод не берётся весь.
        helpers.push((at.parse().map_err(|_| "bad helper")?, match name { "O" => Exn::Overflow, "D" => Exn::DivideByZero, _ => return Err("relocation".into()) }));
    }
    Ok((m, Code { bytes: hex(fields[5]).ok_or("bad code")?, helpers }))
}

/// Приговор каждому методу файла. Ответ 1, если есть метод с неверным кодом.
pub fn check(files: &[&str], verbose: bool) -> i32 {
    let (mut accepted, mut loops, mut wrong, mut extended, mut unproven, mut refused) = (0, 0, 0, 0, 0, BTreeMap::<String, u64>::new());
    let start = std::time::Instant::now();
    let mut seen = std::collections::HashSet::new();
    for file in files {
        let text = match std::fs::read_to_string(file) { Ok(text) => text, Err(e) => { eprintln!("cannot read {file}: {e}"); return 2 } };
        for line in text.lines() {
            let name = line.split('|').nth(7).unwrap_or("");
            if !seen.insert(line.to_string()) { continue; }
            let (m, code) = match pair(line) { Ok(pair) => pair, Err(why) => { *refused.entry(why).or_default() += 1; continue } };
            match crate::hint::judge(&m, &code, 1) {
                crate::hint::Verdict::Accepted => { accepted += 1; loops += crate::hint::has_loop(&m) as u64; if verbose { println!("accepted: {name}"); } },
                crate::hint::Verdict::Refused(why) => *refused.entry(why).or_default() += 1,
                crate::hint::Verdict::Wrong(why) => { wrong += 1; println!("WRONG: {name}: {why}"); },
                crate::hint::Verdict::Extended => { extended += 1; println!("relies on extended arguments: {name}"); },
                crate::hint::Verdict::Unproven(why) => { unproven += 1; println!("not proven: {name}: {why}"); },
            }
        }
    }
    println!("accepted {accepted} ({loops} with loops), wrong {wrong}, relying on extended arguments {extended}, not proven {unproven}, outside the subset {}, {:.1} s", refused.values().sum::<u64>(), start.elapsed().as_secs_f64());
    let mut why: Vec<_> = refused.into_iter().collect();
    why.sort_by_key(|w| std::cmp::Reverse(w.1));
    println!("outside: {}", why.iter().take(if verbose { 1000 } else { 12 }).map(|(w, n)| format!("{w} {n}")).collect::<Vec<_>>().join(", "));
    (wrong != 0) as i32
}

/// Приговор каждой строке файла, по порядку: для verified/translation/share.
pub fn verdicts(file: &str) -> i32 {
    let text = match std::fs::read_to_string(file) { Ok(text) => text, Err(e) => { eprintln!("cannot read {file}: {e}"); return 2 } };
    for line in text.lines() {
        let (verdict, why, looped) = match pair(line) {
            Err(why) => ("outside", why, false),
            Ok((m, code)) => match crate::hint::judge(&m, &code, 1) {
                crate::hint::Verdict::Accepted => ("accepted", String::new(), crate::hint::has_loop(&m)),
                crate::hint::Verdict::Refused(why) => ("outside", why, false),
                crate::hint::Verdict::Wrong(why) => ("wrong", why, false),
                crate::hint::Verdict::Extended => ("extended", String::new(), false),
                crate::hint::Verdict::Unproven(why) => ("unproven", why, false),
            },
        };
        println!("{verdict}\t{why}\t{}", looped as u8);
    }
    0
}
