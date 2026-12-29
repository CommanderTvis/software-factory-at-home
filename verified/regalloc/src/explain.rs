// Причина отказа словами. На ответ проверяющего не влияет.
use crate::check::{Fact, Refusal, step};
use crate::text::Record;
use crate::theorem::*;

pub fn place(p: u32) -> String {
    const GENERAL: [&str; 16] = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];
    match p {
        NOWHERE => "нигде".into(),
        p if p >= FRAME => format!("кадр+{}", p - FRAME),
        p if p % 64 != 0 => format!("байт {p}"),
        p if p < 1024 => GENERAL[(p / 64) as usize].into(),
        p => format!("xmm{}", (p - 1024) / 64),
    }
}

fn what(a: Arg) -> String {
    match a {
        Arg::Value(v) => format!("#{v}"),
        Arg::Constant(k) => format!("константа #{k}"),
    }
}

pub fn explain(r: &Record, claims: &[Vec<Fact>], refusal: Refusal) -> String {
    match refusal {
        Refusal::Shape { block } => format!("неверная запись блока {block}"),
        Refusal::Root { root, claim } => format!("вход {root} не даёт обещанного факта {claim}"),
        Refusal::Edge { block, edge, claim } => format!("переход {edge} из блока {block} не даёт обещанного факта {claim}"),
        Refusal::Operand { block, index, operand } => {
            let code = &r.method.blocks[block].code;
            let mut facts = claims[block].clone();
            for i in &code[..index] {
                step(&mut facts, i);
            }
            // Копии и порча самой инструкции: то же самое без операндов и результатов.
            let i = &code[index];
            let u = i.uses[operand];
            let mut copies = Ins { copies: i.copies.clone(), uses: vec![], destroys: vec![], defs: vec![] };
            if u.late {
                copies.destroys = i.destroys.clone();
                copies.defs = i.defs.iter().map(|d| Def { value: u32::MAX, ..*d }).collect();
            }
            step(&mut facts, &copies);
            let there: Vec<String> = facts.iter().filter(|f| f.place == u.place && f.what != Arg::Value(u32::MAX)).map(|f| format!("{} ({} байт)", what(f.what), f.width)).collect();
            format!(
                "блок {block}, инструкция {index} {}: {}операнд #{} ({} байт) ждут в {}, там {}",
                r.labels[block][index],
                if u.late { "поздний " } else { "" },
                u.value,
                u.width,
                place(u.place),
                if there.is_empty() { "ничего известного".into() } else { there.join(", ") }
            )
        }
    }
}
