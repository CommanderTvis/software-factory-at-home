//! Проверка целиком на маленьких методах, написанных руками: верное принимается, испорченное — никогда.
use verified_translation::hint::{judge, Verdict};
use verified_translation::text::pair;

/// Пробелы в байтах — для чтения.
fn verdict(line: &str) -> Verdict {
    let line = line.replace(' ', "");
    // Обход рекурсивный, потоку теста стека мало.
    std::thread::Builder::new().stack_size(512 << 20).spawn(move || { let (m, code) = pair(&line).unwrap(); judge(&m, &code, 1) }).unwrap().join().unwrap()
}

fn accepted(line: &str) { assert_eq!(verdict(line), Verdict::Accepted, "{line}"); }

/// Ответ отличается, и прогон это показывает.
fn wrong(line: &str) { assert!(matches!(verdict(line), Verdict::Wrong(_)), "{line}: {:?}", verdict(line)); }

#[test]
fn sum() {
    accepted("I4,I4||1|I4|02 03 58 2a|8d0437 c3||");
    accepted("I8,I8||1|I8|02 03 58 2a|488d0437 c3||");
    // Сложены только 32 бита из 64.
    wrong("I8,I8||1|I8|02 03 58 2a|8d0437 c3||");
}

#[test]
fn order_of_operands() {
    accepted("I4,I4||1|I4|02 03 59 2a|89f8 29f0 c3||");
    wrong("I4,I4||1|I4|02 03 59 2a|89f0 29f8 c3||");
}

/// short с мусором в старших битах: без movsx ответ верен, только если вызывающий расширил аргумент.
#[test]
fn short_argument() {
    accepted("I2||1|I4|02 2a|0fbfc7 c3||");
    assert_eq!(verdict("I2||1|I4|02 2a|89f8 c3||"), Verdict::Extended);
    wrong("I2||1|I4|02 2a|0fb7c7 c3||");
}

/// this не разыменован: ссылка — просто число. Рядом с int32 адрес складывается с расширенным знаком.
#[test]
fn addresses() {
    accepted("R,I4||1|I4|03 2a|89f0 c3||");
    accepted("R||1|I4|02 14 fe01 2a|33c0 4885ff 0f94c0 c3||");
    wrong("R||1|I4|02 14 fe01 2a|33c0 85ff 0f94c0 c3||");
    accepted("N,I4||1|N|02 03 58 2a|4863c6 4803c7 c3||");
    wrong("N,I4||1|N|02 03 58 2a|8bc6 4803c7 c3||");
    accepted("N,I4||1|N|02 03 d3 58 2a|4863c6 4803c7 c3||");
}

/// a < b ? 1 : 0 со знаком и без.
#[test]
fn comparison() {
    accepted("I4,I4||1|U1|02 03 fe04 2a|39f7 0f9cc0 0fb6c0 c3||");
    wrong("I4,I4||1|U1|02 03 fe04 2a|39f7 0f92c0 0fb6c0 c3||");
    // Без movzx старшие байты rax прежние.
    wrong("I4,I4||1|U1|02 03 fe04 2a|39f7 0f9cc0 c3||");
}

/// if (a >= b) return a; return b; и та же запись через cmov.
#[test]
fn branches() {
    accepted("I4,I4||1|I4|02 03 32 02 02 2a 03 2a|39f7 7c03 89f8 c3 89f0 c3||");
    accepted("I4,I4||1|I4|02 03 32 02 02 2a 03 2a|39f7 89f0 0f4dc7 c3||");
    wrong("I4,I4||1|I4|02 03 32 02 02 2a 03 2a|39f7 89f0 0f4cc7 c3||");
}

/// Деление с проверкой нуля: исключение в той же точке. Сдвиг вместо деления на -1 не годится.
#[test]
fn division() {
    accepted("I4,I4||1|I4|02 03 5b 2a|89f8 99 f7fe c3||");
    // Без cdq у процессора другое делимое: определение молчит, и метод не принят.
    assert!(!matches!(verdict("I4,I4||1|I4|02 03 5b 2a|89f8 f7fe c3||"), Verdict::Accepted));
    // Беззнаковое деление вместо знакового.
    assert!(!matches!(verdict("I4,I4||1|I4|02 03 5b 2a|89f8 31d2 f7f6 c3||"), Verdict::Accepted));
}

/// checked(a + b): jo на вызов помощника.
#[test]
fn overflow() {
    accepted("I4,I4||1|I4|02 03 d6 2a|50 89f8 01f0 7002 59 c3 e800000000 cc|10:O|");
    // jb проверяет перенос, а нужно переполнение.
    wrong("I4,I4||1|I4|02 03 d6 2a|50 89f8 01f0 7202 59 c3 e800000000 cc|10:O|");
    // Проверки нет совсем.
    wrong("I4,I4||1|I4|02 03 d6 2a|89f8 01f0 c3||");
}

/// Сохраняемый регистр нужно вернуть.
#[test]
fn saved_registers() {
    accepted("I4||1|I4|02 2a|53 89fb 89d8 5b c3||");
    wrong("I4||1|I4|02 2a|89fb 89d8 c3||");
}

/// s = 0; for (i = 0; i < n; i++) s += i; return s;
const LOOP: &str = "I4|I4,I4|1|I4|16 0a 16 0b 2b 08 06 07 58 0a 07 17 58 0b 07 02 32 f4 06 2a|";

#[test]
fn loops() {
    accepted(&format!("{LOOP}31c0 31c9 85ff 7e08 01c8 ffc1 39f9 7cf8 c3||"));
    // i <= n.
    wrong(&format!("{LOOP}31c0 31c9 85ff 7e08 01c8 ffc1 39f9 7ef8 c3||"));
    // Счётчик не растёт: код крутится вечно там, где IL кончается.
    wrong(&format!("{LOOP}31c0 31c9 85ff 7e09 01c8 0f1f00 39f9 7cf7 c3||"));
}

/// Вечный цикл IL ничего не обещает: теорема о нём молчит. Проверка его просто не берёт.
#[test]
fn endless() {
    assert!(!matches!(verdict("|||-|2b fe|c3||"), Verdict::Accepted));
}

#[test]
fn outside() {
    // call.
    assert!(matches!(verdict("I4||1|I4|02 28 01000006 2a|e800000000 c3|1:O|"), Verdict::Refused(_)));
    // Чужое перемещение.
    assert!(pair("I4||1|I4|022a|89f8c3|1:?|").is_err());
    // adc.
    assert!(matches!(verdict("I4||1|I4|02 2a|11f8 c3||"), Verdict::Refused(_)));
}
