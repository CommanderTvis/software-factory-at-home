//! translation il <файл>            — повторить ответы среды .NET исполнителем определения IL
//! translation check [-v] <файл>... — проверить пары «IL и машинный код», которые записал прямой компилятор
//! translation verdicts <файл>       — то же, строка на метод: приговор, причина, есть ли цикл
use verified_translation::text;

fn run() -> i32 {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.iter().map(String::as_str).collect::<Vec<_>>()[..] {
        ["il", file] => text::replay(file),
        ["check", "-v", ref files @ ..] if !files.is_empty() => text::check(files, true),
        ["verdicts", file] => text::verdicts(file),
        ["check", ref files @ ..] if !files.is_empty() => text::check(files, false),
        _ => {
            eprintln!("usage: translation il <file> | translation check [-v] <file>... | translation verdicts <file>");
            2
        }
    }
}

fn main() {
    // Обход рекурсивный: длинному методу нужен большой стек.
    let thread = std::thread::Builder::new().stack_size(2 << 30).spawn(run).expect("no thread");
    std::process::exit(thread.join().unwrap_or(3));
}
