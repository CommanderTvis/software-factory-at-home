// Маленькие методы, написанные руками: верные принимаются, для каждого вида ошибки есть отвергнутый.
mod run;

use verified_regalloc::{check::Refusal, text, verify};

fn refusal(code: &str) -> Option<Refusal> {
    let text = format!("method m\n{}end\n", code.trim().lines().map(|l| format!("{}\n", l.trim())).collect::<String>());
    let r = text::read(&text).next().unwrap().unwrap();
    let answer = verify(&r.method);
    if answer.is_ok() {
        assert!((0..500).all(|seed| !run::differs(&r.method, seed, 200)), "принят, но расходится");
    }
    answer.err()
}

fn good(code: &str) {
    assert_eq!(refusal(code), None);
}

fn wrong_operand(code: &str, at: (usize, usize, usize)) {
    assert_eq!(refusal(code), Some(Refusal::Operand { block: at.0, index: at.1, operand: at.2 }));
}

// rax 0, rcx 64, rdx 128, rbx 192, rsi 384, rdi 448; кадр с 2048.
const STRAIGHT: &str = "
    root 0 1@448:8 2@384:4
    block
    i !704-768 <1@448:8 <2@384:4 >3@0:8
    c 0 2048 8
    c 448 192 8
    i !0-192 !384-768 #вызов
    c 2048 128 8
    i <3@128:8 <1@192:8
";

#[test]
fn straight_code() {
    good(STRAIGHT);
}

#[test]
fn dropped_copy() {
    wrong_operand(&STRAIGHT.replace("c 0 2048 8\n", ""), (0, 2, 0));
    wrong_operand(&STRAIGHT.replace("c 2048 128 8\n", ""), (0, 2, 0));
}

#[test]
fn wrong_place() {
    wrong_operand(&STRAIGHT.replace("c 448 192 8", "c 384 192 8"), (0, 2, 1));
    wrong_operand(&STRAIGHT.replace("<1@192:8", "<1@448:8"), (0, 2, 1));
}

#[test]
fn clobber_moved_to_live_register() {
    wrong_operand(&STRAIGHT.replace("!0-192", "!0-256"), (0, 2, 1));
}

/// 32 бита от 64-битного значения. Для 32-битного такая копия верна.
#[test]
fn narrow_copy() {
    wrong_operand(&STRAIGHT.replace("c 0 2048 8", "c 0 2048 4"), (0, 2, 0));
    wrong_operand(&STRAIGHT.replace("c 2048 128 8", "c 2048 128 4"), (0, 2, 0));
    good("
        root 0 1@448:4
        block
        c 448 2048 4
        i !0-192 !384-768
        c 2048 0 4
        i <1@0:4
    ");
    // Старшая половина 32-битного значения неизвестна, даже если скопированы все восемь байтов.
    wrong_operand("
        root 0 1@448:4
        block
        c 448 0 8
        i <1@0:8
    ", (0, 0, 0));
}

#[test]
fn swap_through_spare_register() {
    let swap = "
        root 0 1@0:8 2@64:8
        block
        c 0 704 8
        c 64 0 8
        c 704 64 8
        i <1@64:8 <2@0:8
    ";
    good(swap);
    wrong_operand(&swap.replace("c 0 704 8\n", "").replace("c 704 64 8", "c 0 64 8"), (0, 0, 0));
}

/// Поздний операнд читают, когда испорченное уже испорчено, а результат уже начат.
#[test]
fn late_operand() {
    good("root 0 1@0:8 2@64:8\nblock\ni <1@0:8 ~2@64:8 !0-64 !128-192 >3@0:8\n");
    good("root 0 1@0:8 2@128:8\nblock\ni <1@0:8 <2@128:8 !0-64 !128-192 >3@0:8\n");
    wrong_operand("root 0 1@0:8 2@128:8\nblock\ni <1@0:8 ~2@128:8 !0-64 !128-192 >3@0:8\n", (0, 0, 1));
    wrong_operand("root 0 1@0:8 2@64:8\nblock\ni <1@0:8 ~2@64:8 >3@64:8\n", (0, 0, 1));
}

#[test]
fn two_results() {
    let call = "root 0\nblock\ni !0-192 >1@0:8 >2@128:4\ni <1@0:8 <2@128:4\n";
    good(call);
    wrong_operand(&call.replace(">2@128:4", ">2@0:4"), (0, 1, 0));
    wrong_operand(&call.replace(">2@128:4", ">2@-:4"), (0, 1, 1));
}

const LOOP: &str = "
    root 0 1@448:8
    block
    c 448 192 8
    c c9 0 4
    i
    next 1/0
    block
    phi 2 c9 4
    phi 3 1 3
    i <2@0:4 >5@64:4
    next 2/0
    next 3/0
    block
    i <2@0:4 <3@192:8 >4@0:4
    next 1/1
    block
    i <3@192:8 <2@0:4
";

/// Аргумент Phi бывает константой, бывает уже на месте.
#[test]
fn phi() {
    good(LOOP);
}

#[test]
fn wrong_phi_argument() {
    wrong_operand(&LOOP.replace("phi 2 c9 4", "phi 2 c9 5"), (1, 0, 0));
    wrong_operand(&LOOP.replace("phi 2 c9 4", "phi 2 c8 4"), (1, 0, 0));
    wrong_operand(&LOOP.replace("phi 3 1 3", "phi 3 1 4"), (2, 0, 1));
}

#[test]
fn missing_or_wrong_constant() {
    wrong_operand(&LOOP.replace("c c9 0 4\n", ""), (1, 0, 0));
    wrong_operand(&LOOP.replace("c c9 0 4", "c c7 0 4"), (1, 0, 0));
}

/// Регистр хранит значение прошлого витка: определение то же, а значение уже новое.
#[test]
fn value_of_the_previous_turn() {
    wrong_operand("
        root 0 1@448:8
        block
        i >7@192:8
        next 1/0
        block
        i >2@0:8
        c 0 192 8
        i
        i >2@0:8
        i <2@192:8
        next 1/0
    ", (1, 3, 0));
}

#[test]
fn both_ways_must_agree() {
    let join = "
        root 0 1@448:8
        block
        i
        next 1/0
        next 2/0
        block
        c 448 0 8
        i
        next 3/0
        block
        c 448 0 8
        i
        next 3/1
        block
        i <1@0:8
    ";
    good(join);
    wrong_operand(&join.replacen("c 448 0 8\n", "", 1), (3, 0, 0));
}

/// В обработчик не переходит ничего, кроме исключения в rdi.
#[test]
fn handler() {
    let code = "
        root 0 1@448:8
        root 1 9@448:8
        block
        c 448 2048 8
        i
        block
        i <9@448:8
    ";
    good(code);
    wrong_operand(&code.replace("<9@448:8", "<1@2048:8"), (1, 0, 0));
    wrong_operand(&code.replace("root 1 9@448:8", "root 1"), (1, 0, 0));
}

/// Места в кадре длиннее слова задевают соседей.
#[test]
fn overlapping_slots() {
    let code = "
        root 0 1@1024:16 2@0:8
        block
        c 0 2064 8
        c 1024 2048 16
        i <2@2064:8 <1@2048:16
    ";
    good(code);
    wrong_operand(&code.replace("2064", "2056"), (0, 0, 0));
}

#[test]
fn malformed() {
    assert_eq!(refusal("block\ni\n"), Some(Refusal::Shape { block: 0 }));
    assert_eq!(refusal("root 0\nblock\n"), Some(Refusal::Shape { block: 0 }));
    assert_eq!(refusal("root 0\nblock\ni\nnext 7/0\n"), Some(Refusal::Shape { block: 0 }));
    // У Phi нет аргумента для этого входа.
    assert!(matches!(refusal("root 0\nblock\ni\nnext 1/1\nblock\nphi 1 c1\ni\n"), Some(Refusal::Edge { .. })));
    for bad in ["method m\nend", "method m\nblock\nc 1 2 3\nend", "method m\nblock\ni ?1\nend", "x", "method m\nroot 0", "method m\nblock\ni <1@-1:8\nend"] {
        let one = text::read(bad).next().unwrap();
        assert!(one.is_err() || bad == "method m\nend", "{bad}");
    }
}

#[test]
fn vector_cycle_after_the_fix() {
    for r in text::read(include_str!("data/vector-cycle-fixed.ra")).map(Result::unwrap) {
        assert_eq!(verify(&r.method), Ok(()), "{}", r.name);
        assert!((0..500).all(|seed| !run::differs(&r.method, seed, 400)), "{}", r.name);
    }
}

/// Ошибка прямого компилятора, найденная этой проверкой: кольцо векторных Phi с пересылкой из кадра в кадр.
/// Shuffle держит в xmm15 разорванное кольцо и через него же пересылает из кадра в кадр. Файл выписан из компилятора.
#[test]
fn vector_cycle_through_the_frame() {
    let records: Vec<_> = text::read(include_str!("data/vector-cycle.ra")).map(Result::unwrap).collect();
    assert_eq!(records.len(), 4);
    for r in records {
        assert!(verify(&r.method).is_err(), "{}", r.name);
        assert!((0..2000).any(|seed| run::differs(&r.method, seed, 400)), "{}", r.name);
    }
}
