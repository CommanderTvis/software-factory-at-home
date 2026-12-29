use proc_macro::{TokenStream, TokenTree};

/// `const NAME: &str` with the name of the type.
#[proc_macro_derive(Named)]
pub fn named(input: TokenStream) -> TokenStream {
    let mut after = false;
    for token in input {
        if let TokenTree::Ident(word) = token {
            let word = word.to_string();
            if after {
                return format!("impl {word} {{ pub const NAME: &'static str = \"{word}\"; }}").parse().unwrap();
            }
            after = word == "struct";
        }
    }
    TokenStream::new()
}

/// One function for each line of a file the compiler is not told about.
#[proc_macro]
pub fn functions(_: TokenStream) -> TokenStream {
    let folder = std::env::var("CARGO_MANIFEST_DIR").unwrap();
    let names = std::fs::read_to_string(format!("{folder}/functions.txt")).unwrap();
    let functions: String = names.lines().map(|name| format!("pub fn {name}() -> u32 {{ {} }}\n", name.len())).collect();
    // Файл другого пакета и переменная: о них не знает никто.
    let word = std::fs::read_to_string(format!("{folder}/../place/word.txt")).unwrap();
    let suffix = std::env::var("MACRO_SUFFIX").unwrap_or("none".into());
    format!("{functions}pub const WORD: &str = \"{} {suffix}\";\n", word.trim()).parse().unwrap()
}
