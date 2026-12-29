// verified-regalloc файл...   проверяет записи распределения регистров и называет отвергнутые методы.
use std::process::ExitCode;
use std::time::{Duration, Instant};

use verified_regalloc::{check, claims, explain, text};

fn main() -> ExitCode {
    let files: Vec<String> = std::env::args().skip(1).collect();
    if files.is_empty() {
        eprintln!("нужно: verified-regalloc файл...");
        return ExitCode::from(2);
    }
    let (mut methods, mut refused, mut instructions, mut copies) = (0u64, 0u64, 0u64, 0u64);
    let (mut search, mut proof, mut slowest) = (Duration::ZERO, Duration::ZERO, (Duration::ZERO, String::new()));
    for file in &files {
        let content = match std::fs::read_to_string(file) {
            Ok(content) => content,
            Err(e) => {
                eprintln!("{file}: {e}");
                return ExitCode::from(2);
            }
        };
        for record in text::read(&content) {
            methods += 1;
            let r = match record {
                Ok(r) => r,
                Err(e) => {
                    println!("ОТВЕРГНУТ {e}");
                    refused += 1;
                    continue;
                }
            };
            for i in r.method.blocks.iter().flat_map(|b| &b.code) {
                instructions += 1;
                copies += i.copies.len() as u64;
            }
            let start = Instant::now();
            let found = claims::find(&r.method);
            let middle = Instant::now();
            let answer = check::check(&r.method, &found);
            let end = Instant::now();
            search += middle - start;
            proof += end - middle;
            if end - start > slowest.0 {
                slowest = (end - start, r.name.clone());
            }
            if let Err(refusal) = answer {
                refused += 1;
                println!("ОТВЕРГНУТ {}: {}", r.name, explain::explain(&r, &found, refusal));
            }
        }
    }
    println!("методов {methods}, отвергнуто {refused}; инструкций {instructions}, копий {copies}; поиск фактов {:.3} с, доказанная проверка {:.3} с", search.as_secs_f64(), proof.as_secs_f64());
    println!("дольше всего {:.3} с: {}", slowest.0.as_secs_f64(), slowest.1);
    if refused == 0 { ExitCode::SUCCESS } else { ExitCode::FAILURE }
}
