//! Сверка определения IL для дробных чисел со средой .NET: повторяет ответы, которые записал tests/float_runtime.cs.
//! Без FLOAT_ANSWERS берётся небольшой записанный набор; FLOAT_ANSWERS=файл — свежий.

#[path = "float/methods.rs"]
mod methods;

use methods::*;
use std::collections::BTreeMap;
use verified_translation::il::Exn;
use verified_translation::il_float::float_agrees;

#[test]
fn as_the_runtime_answers() {
    let file = std::env::var("FLOAT_ANSWERS").unwrap_or(concat!(env!("CARGO_MANIFEST_DIR"), "/tests/data/float.answers").into());
    let text = std::fs::read_to_string(&file).expect(&file);
    let mut ran = BTreeMap::<String, u64>::new();
    let (mut methods, mut calls, mut thrown, mut loose) = (0u64, 0u64, 0u64, 0u64);
    for line in text.lines() {
        let fields: Vec<&str> = line.split('|').collect();
        let m = method(&fields).expect(line);
        methods += 1;
        for case in fields[5].split(';').filter(|c| !c.is_empty()) {
            let (input, answer) = case.split_once('=').unwrap();
            let args: Vec<Any> = input.split(',').zip(&m.args).map(|(a, k)| value(*k, u64::from_str_radix(a, 16).unwrap())).collect();
            let got = run(&m, &args, 100_000, &mut |name| *ran.entry(name).or_default() += 1).unwrap_or_else(|| panic!("определение молчит: {} на {input}", fields[..5].join("|")));
            let same = match (&got, answer) {
                (Err(e), "O") => { thrown += 1; *e == Exn::Overflow },
                (Err(e), "D") => { thrown += 1; *e == Exn::DivideByZero },
                (_, "O" | "D") | (Err(_), _) => false,
                (Ok(Any::Float(v)), bits) => { let w = u64::from_str_radix(bits, 16).unwrap(); loose += (value(m.ret, w) != Any::Float(*v)) as u64; float_agrees(*v, w) },
                (Ok(v), bits) => *v == value(m.ret, u64::from_str_radix(bits, 16).unwrap()),
            };
            assert!(same, "{} на {input}: среда {answer}, определение {got:?}", fields[..5].join("|"));
            calls += 1;
        }
    }
    println!("среда согласна: {methods} методов, {calls} вызовов, исключений {thrown}, вычисленных NaN {loose}");
    println!("{ran:?}");
}
