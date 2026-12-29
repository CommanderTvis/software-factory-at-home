//! Порча настоящего кода прямого компилятора: по одному изменению в каждой инструкции. Принятый испорченный метод
//! обязан и вправду отвечать как IL: это проверяют прогоны на других входах, чем у самой проверки.
use verified_translation::hint::{agrees, judge, Verdict};
use verified_translation::text::pair;
use verified_translation::x64::{Code, decode};

/// Виды порчи: что сделать с байтами инструкции. None — к этой инструкции не относится.
fn spoil(kind: usize, b: &[u8]) -> Option<Vec<u8>> {
    let mut r = b.to_vec();
    let rex = (b[0] & 0xf0 == 0x40) as usize;
    let op = *b.get(rex)?;
    match kind {
        // Другое условие: соседнее, то есть обратное, и со знаком вместо беззнакового.
        0 | 1 if op & 0xf0 == 0x70 => r[rex] ^= if kind == 0 { 1 } else { 0x0e },
        0 | 1 if op == 0x0f && matches!(b.get(rex + 1)? & 0xf0, 0x80 | 0x90 | 0x40) => r[rex + 1] ^= if kind == 0 { 1 } else { 0x0e },
        // 32 бита вместо 64.
        2 if rex == 1 && b[0] & 8 != 0 => r[0] &= !8,
        // Операнды вычитания, сравнения и пересылки переставлены.
        3 if matches!(op, 0x29 | 0x2b | 0x39 | 0x3b | 0x89 | 0x8b) => r[rex] ^= 2,
        // Сложение вместо вычитания и наоборот.
        4 if matches!(op, 0x01 | 0x03 | 0x29 | 0x2b) => r[rex] ^= 0x28,
        // Другой регистр.
        5 if matches!(op, 0x01 | 0x03 | 0x29 | 0x2b | 0x31 | 0x33 | 0x39 | 0x3b | 0x89 | 0x8b | 0x85) => r[rex + 1] ^= 0x08,
        // Инструкции нет.
        6 if !matches!(op, 0xc3 | 0xe8 | 0xe9 | 0xeb) => r = vec![0x90; b.len()],
        // Константа больше на единицу.
        7 if matches!(op, 0x83 | 0xc1 | 0x6b) => { let n = r.len() - 1; r[n] ^= 1 },
        7 if matches!(op, 0x81 | 0x69 | 0xb8..=0xbf) => { let n = r.len() - 4; r[n] ^= 1 },
        _ => return None,
    }
    (r != b).then_some(r)
}

const NAMES: [&str; 8] = ["opposite condition", "other condition", "32 instead of 64 bits", "swapped operands", "add for sub", "other register", "missing instruction", "constant off by one"];

fn run() {
    let (mut good, mut bad) = (0, [[0u32; 3]; 8]);
    for line in include_str!("data/direct.pairs").lines().take(160) {
        let Ok((m, code)) = pair(line) else { continue };
        if judge(&m, &code, 1) != Verdict::Accepted { continue; }
        good += 1;
        let mut at = 0;
        while at < code.bytes.len() {
            let Some(d) = decode(&code.bytes, at as u64) else { break };
            let end = d.next as usize;
            for kind in 0..8 {
                let Some(new) = spoil(kind, &code.bytes[at..end]) else { continue };
                let mut bytes = code.bytes.clone();
                bytes.splice(at..end, new);
                let spoiled = Code { bytes, helpers: code.helpers.clone() };
                match judge(&m, &spoiled, 1) {
                    Verdict::Accepted => {
                        assert!(agrees(&m, &spoiled, 77, 3000), "accepted, but wrong: {} at {at:#x} of {line}", NAMES[kind]);
                        bad[kind][0] += 1;
                    },
                    Verdict::Wrong(_) => bad[kind][1] += 1,
                    _ => bad[kind][2] += 1,
                }
            }
            at = end;
        }
    }
    println!("{good} good methods");
    for (name, [harmless, wrong, refused]) in NAMES.iter().zip(bad) { println!("{name}: accepted and harmless {harmless}, shown wrong {wrong}, refused {refused}"); }
    assert!(good > 100 && bad.iter().all(|b| b[1] > 0));
}

#[test]
fn spoiled_code() { std::thread::Builder::new().stack_size(1 << 30).spawn(run).unwrap().join().unwrap() }
