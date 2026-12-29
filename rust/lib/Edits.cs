// Правки для проверки прототипа на rust/fixture. Каждая рассчитана на одну ошибку, которую мог бы сделать кеш.

/// <summary>Изменение одного файла: замена <c>From</c> на <c>To</c>, новый файл без <c>From</c>, удаление без <c>To</c>.</summary>
internal sealed record Change(string File, string? From, string? To)
{
    public void Apply(string root)
    {
        var path = Path.Combine(root, File);
        if (To is null)
            System.IO.File.Delete(path);
        else if (From is null)
            System.IO.File.WriteAllText(path, To);
        else
            System.IO.File.WriteAllText(path, Replace(File, System.IO.File.ReadAllText(path), From, To));
    }

    public static string Replace(string file, string text, string from, string to) =>
        text.Split(from).Length == 2 ? text.Replace(from, to) : throw new Refusal($"{file}: место для правки не найдено или не одно: {from}");
}

/// <param name="Changes">Что меняется в исходниках.</param>
/// <param name="Cut">Правка не видна снаружи крейта: зависимый крейт middle не должен проверяться заново.</param>
/// <param name="FreshOnly">Сток в той же папке такую правку не замечает, поэтому она проверяется только в новом worktree.</param>
/// <param name="Arguments">Дополнительные параметры cargo.</param>
/// <param name="Flags">RUSTFLAGS.</param>
/// <param name="Variable">Имя и значение переменной окружения через знак равенства.</param>
/// <param name="Observed">Чтение никто не объявил, его видит только наблюдатель. Без него (macOS) правка не проверяется.</param>
internal sealed record Scenario(string Name, Change[] Changes, bool Cut = false, bool FreshOnly = false, string[]? Arguments = null, string? Flags = null, string? Program = null, string? Variable = null, bool Observed = false)
{
    private const string Base = "base/src/lib.rs", Shapes = "base/src/shapes.rs", Middle = "middle/src/lib.rs", Inner = "middle/src/inner.rs";

    public static readonly Scenario[] All =
    [
        new("nothing", []),
        new("body of a function", [new(Base, "let bonus = 1;", "let bonus = 2;")], Cut: true),
        new("body of a generic function", [new(Base, "format!(\"<{value}>\")", "format!(\"[{value}]\")")], Cut: true),
        new("body of a trait method", [new(Shapes, "self.side * self.side", "self.side + self.side")], Cut: true),
        new("body of an async function", [new(Base, "let doubled = seed * 2;", "let doubled = seed * 3;")], Cut: true),
        new("body in a crate in the middle", [new(Inner, "let value = 5;", "let value = 6;")]),
        new("body in a program", [new("top/src/main.rs", "println!(\"{}\", top::text());", "println!(\"{}!\", top::text());")]),
        new("comment that moves lines", [new(Base, "/// Evaluated by dependents", "// One more line.\n/// Evaluated by dependents")]),
        new("error that points into a moved macro", [new(Base, "pub fn plain(", "// One more line.\npub fn plain("), new("top/src/lib.rs", "macros::seven()", "macros::Made == macros::Made")]),
        new("const fn that a dependent evaluates", [new(Base, "start + 2", "start + 3")]),
        new("line that a const fn returns", [new("base/src/line.rs", "pub const fn line", "\npub const fn line")]),
        new("macro in a body", [new(Base, "let bonus = 1;", "println!(\"{value}\");\n    let bonus = 1;")], Cut: true),
        new("macro in an async body", [new(Base, "step().await;\n    doubled", "println!(\"{doubled}\");\n    step().await;\n    doubled")]),
        new("closure in a body", [new(Base, "let bonus = 1;", "let bonus = (|| 1)();")]),
        new("item in a body", [new(Base, "let bonus = 1;", "impl shapes::Shape for u8 {\n        fn area(&self) -> u32 {\n            0\n        }\n    }\n    let bonus = 1;")]),
        new("future holds more", [new(Base, "step().await;\n    doubled", "let kept = [doubled; 100];\n    step().await;\n    kept[0]")]),
        new("derive removed that a dependent uses", [new(Shapes, "#[derive(Debug, Clone)]\npub struct Square", "#[derive(Debug)]\npub struct Square"), new(Middle, "square: Square::new(evens)", "square: Square::new(evens).clone()")]),
        new("Drop appears", [new(Shapes, "impl Shape for Square", "impl Drop for Square {\n    fn drop(&mut self) {}\n}\n\nimpl Shape for Square"), new(Middle, "let report = Report", "let Square { side, .. } = Square::new(1);\n    drop(side);\n    let report = Report")]),
        new("implementation added that a dependent has too", [new(Shapes, "impl Shape for Square", "impl Shape for u16 {\n    fn area(&self) -> u32 {\n        0\n    }\n}\n\nimpl Shape for Square"), new("top/src/lib.rs", "pub fn text()", "pub trait Local {}\nimpl<T: base::shapes::Shape> Local for T {}\nimpl Local for u16 {}\n\npub fn text()")]),
        new("future stops being Send", [new(Base, "step().await;\n    doubled", "let kept = std::rc::Rc::new(doubled);\n    step().await;\n    *kept")]),
        new("iterator stops being Send", [new(Base, "let factor = 2;\n    (0..limit).map(move |n| n * factor)", "let factor = std::rc::Rc::new(2);\n    (0..limit).map(move |n| n * *factor)")]),
        new("private field of a public type", [new(Shapes, "struct Hidden(u8);", "struct Hidden(u16);"), new(Shapes, "self.hidden.0", "self.hidden.0 as u8")]),
        new("private field stops being Send", [new(Shapes, "struct Hidden(u8);", "struct Hidden(std::rc::Rc<u8>);"), new(Shapes, "Hidden(1)", "Hidden(std::rc::Rc::new(1))"), new(Shapes, "self.hidden.0", "*self.hidden.0"), new(Middle, "pub fn report() -> String {", "pub fn report() -> String {\n    drop(sendable(Square::new(1)));")]),
        new("signature", [new(Base, "pub fn plain(value: u32) -> u32 {\n    let bonus = 1;", "pub fn plain(value: u32) -> u64 {\n    let value = u64::from(value);\n    let bonus = 1;")]),
        new("signature that breaks a dependent", [new(Base, "pub fn evens(limit: u32)", "pub fn evens(limit: u32, _more: u32)")]),
        new("new function", [new(Base, "pub fn plain(", "pub fn added() {}\n\npub fn plain(")]),
        new("function removed", [new(Base, "pub fn generic<T: std::fmt::Display>(value: T) -> String {\n    format!(\"<{value}>\")\n}\n", "")]),
        new("trait method removed", [new(Shapes, "\n    fn describe(&self) -> String {\n        format!(\"area {}\", self.area())\n    }\n", "")]),
        new("function deprecated", [new(Base, "pub fn plain(", "#[deprecated]\npub fn plain(")]),
        new("exported macro", [new(Base, "$crate::plain($value) * 2", "$crate::plain($value) * 3")]),
        new("exported macro does not compile where it is used", [new(Base, "$crate::plain($value) * 2", "$crate::plain($value) * \"\"")]),
        new("error in a body", [new(Base, "let bonus = 1;", "let bonus = \"\";")]),
        new("error in a dependent", [new(Middle, "sendable(base::evens(4)).sum()", "sendable(base::evens(\"\")).sum()")]),
        new("new warning", [new(Inner, "let value = 5;", "let value = 5;\n    let left = 1;")]),
        new("warning fixed", [new("table/src/lib.rs", "\nfn unused() {}\n", "")]),
        new("new file", [new("middle/src/extra.rs", null, "pub fn extra() -> u32 {\n    1\n}\n"), new(Middle, "mod inner;", "mod extra;\nmod inner;"), new(Middle, "inner::hidden(),", "inner::hidden() + extra::extra(),")]),
        new("new file that makes a module ambiguous", [new("middle/src/inner/mod.rs", null, "pub fn hidden() -> u32 {\n    1\n}\n")], FreshOnly: true),
        new("file deleted", [new(Inner, "", null)]),
        new("file moved", [new(Inner, "", null), new("middle/src/inner/mod.rs", null, "pub fn hidden() -> u32 {\n    let value = 5;\n    value\n}\n")]),
        new("module renamed", [new(Inner, "", null), new("middle/src/outer.rs", null, "pub fn hidden() -> u32 {\n    5\n}\n"), new(Middle, "mod inner;", "mod outer;"), new(Middle, "inner::hidden()", "outer::hidden()")]),
        new("file from include_str", [new("middle/note.txt", "a note", "another note")]),
        new("file read by a procedural macro", [new("macros/functions.txt", "alpha\nbeta", "alpha\nbetas")], FreshOnly: true),
        new("file of another package read by a procedural macro", [new("place/word.txt", "red", "blue")], FreshOnly: true, Observed: true),
        new("variable read by a procedural macro", [], FreshOnly: true, Observed: true, Variable: "MACRO_SUFFIX=other"),
        new("file that build.rs did not declare", [new("place/limit.txt", "ten", "twenty")], FreshOnly: true, Observed: true),
        new("variable that build.rs did not declare", [], FreshOnly: true, Observed: true, Variable: "TABLE_SUFFIX=other"),
        new("procedural macro", [new("derive/src/lib.rs", "name.len()", "name.len() + 1")]),
        new("procedural macro described with a macro of another crate", [new("derive/src/lib.rs", "/// `const NAME: &str` with the name of the type.\n", "#[doc = concat!(\"The name\", \" of the type.\")]\n")]),
        new("procedural macro stops compiling its users", [new("derive/src/lib.rs", "pub fn {name}() -> u32", "pub fn {name}() -> u8"), new("derive/src/lib.rs", "name.len()", "name.len() + 300")]),
        // Программа без place: всё, что она берёт из других крейтов, в разных папках одинаково.
        new("macro writes the folder of a program", [new("derive/src/lib.rs", "/// One function for each", "#[proc_macro]\npub fn folder(_: TokenStream) -> TokenStream {\n    format!(\"{:?}\", std::env::var(\"CARGO_MANIFEST_DIR\").unwrap()).parse().unwrap()\n}\n\n/// One function for each"),
            new("macros/src/main.rs", null, "fn main() {\n    println!(\"{} {}\", derive::folder!(), macros::doubled());\n}\n")], Program: "macros"),
        new("input of build.rs", [new("table/table.txt", "two", "two\nthree")]),
        new("variable from build.rs", [new("table/build.rs", "TABLE_KIND=plain", "TABLE_KIND=other")]),
        new("dependency removed", [new("middle/Cargo.toml", "place = { path = \"../place\" }\n", ""), new("Cargo.lock", " \"place\",\n", "")]),
        new("dependency added", [new("top/Cargo.toml", "middle = { path = \"../middle\" }\n", "middle = { path = \"../middle\" }\nplace = { path = \"../place\" }\n"), new("Cargo.lock", " \"macros\",\n \"middle\",\n", " \"macros\",\n \"middle\",\n \"place\",\n"), new("top/src/lib.rs", "square.secret())", "square.secret() as usize + place::LENGTH - place::LENGTH)")]),
        new("edition", [new("Cargo.toml", "edition = \"2024\"", "edition = \"2021\"")]),
        new("feature", [new(Base, "pub fn plain(", "#[cfg(feature = \"extra\")]\npub fn only_extra() -> Missing {}\n\npub fn plain(")], Arguments: ["--features", "base/extra"]),
        new("tests too", [new(Base, "let bonus = 1;", "let bonus = 2;")], Cut: true, Arguments: ["--all-targets"]),
        new("RUSTFLAGS", [], Flags: "-Dwarnings"),
        new("release", [], Arguments: ["--release"]),
    ];
}

/// <summary>Ошибки, нарочно внесённые в прототип: проверка обязана найти каждую.</summary>
/// <param name="Off">Часть прототипа, которая сама закрыла бы эту ошибку: без неё проверка смотрит именно на испорченное место.</param>
internal sealed record Bug(string Name, string File, string From, string To, string? Off = null)
{
    private const string Front = "driver/front/src/", Encoder = ".rustc/current/rustc_metadata/src/rmeta/encoder.rs";

    public static readonly Bug[] All =
    [
        new("changed interface is ignored", Front + "compile.rs", "if record::identity(&file).as_ref() != Some(identity) {", "if record::identity(&file).is_none() {"),
        new("new worktree trusts results without comparing sources", Front + "seed.rs", "record::hash_file(&file).is_ok_and(|now| now == *old)", "(record::hash_file(&file).is_ok_and(|now| now == *old) || true)"),
        new("results that were not proven are left to file times", Front + "seed.rs", "Some(_) => forget(&to(unit)),", "Some(_) => Ok(()),"),
        new("folder in the result is ignored", Front + "seed.rs", "let elsewhere = self.old != self.place;", "let elsewhere = false;"),
        new("folder written by the program itself is taken for a library's", Front + "compile.rs", "    missing.is_empty()\n}", "    missing.is_empty() || call.links\n}"),
        new("another result of a dependency is ignored in a build", Front + "compile.rs", ".find(|one| !old.crates.contains(one) || !now.crates.contains(one))", ".find(|one| one.0.is_empty())"),
        new("stored result is taken for other sources", Front + "compile.rs", "if !old.files_same(&call.place) {", "if old.files.is_empty() {"),
        new("old warnings are repeated after a change", Front + "compile.rs", "if !old.clean && (", "if !old.clean && call.name.is_empty() && ("),
        new("files the compiler did not mention are ignored", Front + "record.rs", "Ok(hex(&all.finalize()))", "Ok(\"same\".into())", Off: "observe"),
        new("macros from a changed crate are ignored", Front + "compile.rs", "if !places_same(&file, path, &old.places, &old.expansions) {", "if !places_same(&file, path, &old.places, &old.expansions) && path.is_empty() {"),
        new("undeclared files are ignored", Front + "observe.rs", "_ => state(kind, name, place) == was,", "_ => true,"),
        new("undeclared variables are ignored", Front + "observe.rs", "\"variable\" => value(std::env::var(name).ok(), place) == was,", "\"variable\" => true,"),
        new("undeclared inputs of a macro are ignored when a target is copied", Front + "seed.rs", "observe::differs(record.observed", "observe::differs(record.observed[..0]"),
        new("the interface of a macro crate is asked for", Front + "compile.rs", ".filter(|_| check && !provider)", ".filter(|_| check && (!provider || !args.is_empty()))"),
        new("positions seen by a const fn are not in the interface", Encoder, "self.exact_spans = may_observe_position(tcx, body);", "self.exact_spans = false;"),
        new("types held by a future are not in the interface", Encoder, "    let mut layout = layout.clone();\n", "    let mut layout = layout.clone();\n    layout.field_tys.truncate(0);\n"),
    ];
}
