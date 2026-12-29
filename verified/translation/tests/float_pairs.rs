//! Настоящий код прямого компилятора для методов с дробными числами: каждый метод выполняется дважды на одних и тех же случайных
//! входах, определением IL и определением x64, и кончаться они обязаны одинаково. Это не доказательство, а проверка, что описаны
//! все инструкции, которые компилятор выпускает, и что оба определения говорят об одном.
//! Программу пишет tests/float_corpus.cs. FLOAT_PAIRS=файл — свежие пары вместо записанных.

mod float;
#[path = "float/methods.rs"]
mod methods;

use float::Random;
use methods::*;
use std::collections::BTreeMap;
use verified_translation::float::{FloatOp, arithmetic};
use verified_translation::il::*;
use verified_translation::il_float::*;
use verified_translation::run::{CpuX, StepX, execute_x, word_of_x};
use verified_translation::text::hex;
use verified_translation::x64::*;
use verified_translation::x64_float::*;

/// Помощник среды, который отвечает числом: перевод с проверкой или остаток.
#[derive(Copy, Clone, Debug)]
enum Helper { ToInt(Num), Rem(u8) }

struct Emitted { code: Code, data: Vec<Datum>, calls: Vec<(u64, Helper)> }

/// Поле перемещений: `место:O`, `место:D`, `место:=байты константы`, `место:?имя`.
fn emitted(code: &str, relocations: &str) -> Result<Emitted, String> {
    let mut e = Emitted { code: Code { bytes: hex(code).ok_or("код")?, helpers: vec![] }, data: vec![], calls: vec![] };
    for one in relocations.split(',').filter(|r| !r.is_empty()) {
        let (at, target) = one.split_once(':').ok_or("перемещение")?;
        let rel: u64 = at.parse().map_err(|_| "место")?;
        if let Some(bytes) = target.strip_prefix('=') {
            let bytes = hex(bytes).ok_or("константа")?;
            let mut low = [0u8; 8];
            for (to, from) in low.iter_mut().zip(&bytes) { *to = *from; }
            e.data.push(Datum { rel, low: u64::from_le_bytes(low), len: bytes.len() as u8 });
            continue;
        }
        let helper = match target {
            "O" => { e.code.helpers.push((rel, Exn::Overflow)); continue },
            "D" => { e.code.helpers.push((rel, Exn::DivideByZero)); continue },
            t if t.contains("Dbl2IntOvf") || t.contains("ConvertToInt32Checked") => Helper::ToInt(Num::I4),
            t if t.contains("Dbl2UIntOvf") || t.contains("ConvertToUInt32Checked") => Helper::ToInt(Num::U4),
            t if t.contains("Dbl2LngOvf") || t.contains("ConvertToInt64Checked") => Helper::ToInt(Num::I8),
            t if t.contains("Dbl2ULngOvf") || t.contains("ConvertToUInt64Checked") => Helper::ToInt(Num::U8),
            t if t.ends_with(" fmodf") => Helper::Rem(4),
            t if t.ends_with(" fmod") => Helper::Rem(8),
            t => return Err(format!("цель {t}")),
        };
        e.calls.push((rel, helper));
    }
    Ok(e)
}

enum End { Return(CpuX, Vec<u64>), Throw(Exn) }

fn machine(e: &Emitted, mut s: CpuX, mut x: Vec<u64>, r: &mut Random, ran: &mut BTreeMap<String, u64>) -> Result<End, String> {
    for _ in 0..200_000 {
        let pc = s.pc;
        let silent = || format!("модель молчит о {:02x?}", &e.code.bytes[pc as usize..e.code.bytes.len().min(pc as usize + 10)]);
        if let Some(d) = decode(&e.code.bytes, pc) {
            if let Ins::Call { rel } = d.ins {
                if let Some((_, helper)) = e.calls.iter().find(|c| c.0 == rel) {
                    *ran.entry(format!("{helper:?}")).or_default() += 1;
                    if s.reg(RSP) % 16 != 0 { return Err("стек не выровнен".into()); }
                    let mut y: Vec<u64> = (0..16).map(|_| r.double()).collect();
                    let mut t = s.at(d.next);
                    let mut answer = r.next();
                    match *helper {
                        Helper::Rem(size) => y[0] = arithmetic(FloatOp::Rem, size, x[0], x[1]) | if size == 4 { r.next() << 32 } else { 0 },
                        Helper::ToInt(to) => match float_to_int_checked(to, FloatVal::F8(x[0])) { Ok(Val::I4(w)) => answer = w as u64 | answer << 32, Ok(Val::I8(w)) => answer = w, Err(e) => return Ok(End::Throw(e)) },
                    }
                    // Вызов портит всё, что бережёт вызывающий.
                    for k in [1, 2, 6, 7, 8, 9, 10, 11] { t.regs[k] = r.next(); }
                    t.regs[0] = answer;
                    t.flags = no_flags();
                    (s, x) = (t.settle(), y);
                    continue;
                }
            }
            match execute_x(&e.code, s.at(d.next), d.ins) {
                StepX::Next(t) => s = t,
                StepX::Return(t) => return Ok(End::Return(t, x)),
                StepX::Throw(e) => return Ok(End::Throw(e)),
                StepX::Stuck => return Err(silent()),
            }
        } else if let Some(d) = float_decode(&e.code.bytes, pc) {
            let name = format!("{:?}", d.ins);
            *ran.entry(name.split(" {").next().unwrap().to_string()).or_default() += 1;
            let (t, y) = float_execute_x(&e.data, s.at(d.next), x, d.ins).ok_or_else(silent)?;
            (s, x) = (t.settle(), y);
        } else {
            return Err(silent());
        }
    }
    Err("не кончился".into())
}

#[test]
fn code_of_the_direct_compiler() {
    let file = std::env::var("FLOAT_PAIRS").unwrap_or(concat!(env!("CARGO_MANIFEST_DIR"), "/tests/data/float.pairs").into());
    let text = std::fs::read_to_string(&file).expect(&file);
    let inputs = std::env::var("CASES").ok().and_then(|n| n.parse().ok()).unwrap_or(300);
    let mut r = Random(std::env::var("SEED").ok().and_then(|n| n.parse().ok()).unwrap_or(1));
    let (mut ran, mut outside) = (BTreeMap::<String, u64>::new(), BTreeMap::<String, u64>::new());
    let (mut methods, mut runs, mut thrown, mut endless) = (0u64, 0u64, 0u64, 0u64);
    for line in text.lines() {
        let fields: Vec<&str> = line.split('|').collect();
        let name = fields[7];
        let Some(m) = method(&fields) else { *outside.entry("тип или обработчик".into()).or_default() += 1; continue };
        let e = match emitted(fields[5], fields[6]) { Ok(e) => e, Err(why) => { *outside.entry(why).or_default() += 1; continue } };
        methods += 1;
        for _ in 0..inputs {
            let args: Vec<Any> = m.args.iter().map(|k| value(*k, match k { Kind::Float(4) => r.single(), Kind::Float(_) => r.double(), Kind::Int(_) => if r.below(3) == 0 { r.below(20) } else { r.word() } })).collect();
            let Some(expected) = run(&m, &args, 20_000, &mut |_| {}) else { endless += 1; continue };
            let mut regs = [0u64; 16];
            for v in &mut regs { *v = r.next(); }
            let mut x: Vec<u64> = (0..16).map(|_| r.double()).collect();
            let top = 0x7fff_0000_1008;
            regs[4] = top;
            let (mut ints, mut floats) = (0, 0);
            for a in &args {
                match a {
                    Any::Int(v) => { let k = [7, 6, 2, 1, 8, 9][ints]; ints += 1; let w = word_of_x(*v); regs[k] = if let Val::I4(_) = v { w | r.next() << 32 } else { w }; },
                    Any::Float(v) => { x[floats] = if float_size(*v) == 4 { float_bits(*v) | r.next() << 32 } else { float_bits(*v) }; floats += 1; },
                }
            }
            let flags = Flags { cf: None, pf: None, zf: None, sf: None, of: None };
            let start = CpuX { pc: 0, regs, flags, top, frame: vec![Word::Empty; FRAME_WORDS] };
            let end = match machine(&e, start, x, &mut r, &mut ran) { Ok(end) => end, Err(why) => panic!("{name}: {why}") };
            let same = match (&expected, &end) {
                (Err(a), End::Throw(b)) => { thrown += 1; a == b },
                (Ok(v), End::Return(s, x)) => {
                    s.reg(RSP) == top + 8 && [3, 5, 12, 13, 14, 15].iter().all(|k| s.regs[*k] == regs[*k]) && match v {
                        Any::Float(v) => float_agrees(*v, x[0]),
                        Any::Int(v @ Val::I4(_)) => s.regs[0] as u32 as u64 == word_of_x(*v),
                        Any::Int(v) => s.regs[0] == word_of_x(*v),
                    }
                },
                _ => false,
            };
            let got = match &end { End::Return(s, x) => format!("rax {:x} xmm0 {:x}", s.regs[0], x[0]), End::Throw(e) => format!("{e:?}") };
            assert!(same, "{name} на {args:x?}: IL {expected:x?}, код {got}\n{line}");
            runs += 1;
        }
    }
    println!("код согласен с IL: методов {methods}, запусков {runs}, исключений {thrown}, без конца {endless}; вне описания {outside:?}");
    println!("{ran:?}");
    assert!(methods > 0 && outside.is_empty());
}
