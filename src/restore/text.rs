//! Сравнение строк по правилам .NET: порядок файлов и записей в результатах NuGet зависит от него до байта.

use std::cmp::Ordering;

/// `StringComparer.OrdinalIgnoreCase`: сравниваются прописные буквы, поэтому `_` стоит после букв, а не перед ними.
pub fn cmp_ignore_case(a: &str, b: &str) -> Ordering {
    if a.is_ascii() && b.is_ascii() {
        return a
            .bytes()
            .map(|byte| byte.to_ascii_uppercase())
            .cmp(b.bytes().map(|byte| byte.to_ascii_uppercase()));
    }
    a.chars().map(upper).cmp(b.chars().map(upper))
}

pub fn eq_ignore_case(a: &str, b: &str) -> bool {
    a.eq_ignore_ascii_case(b)
        || (!(a.is_ascii() && b.is_ascii()) && cmp_ignore_case(a, b) == Ordering::Equal)
}

/// `StringComparer.Ordinal` сравнивает кодовые единицы UTF-16. От порядка UTF-8 он отличается только для символов вне основной плоскости.
pub fn cmp_ordinal(a: &str, b: &str) -> Ordering {
    if a.is_ascii() || b.is_ascii() {
        return a.cmp(b);
    }
    a.encode_utf16().cmp(b.encode_utf16())
}

/// Ключ словаря, в котором NuGet не различает регистр.
pub fn key(text: &str) -> String {
    if text.is_ascii() {
        text.to_ascii_lowercase()
    } else {
        text.chars().map(upper).collect::<String>().to_lowercase()
    }
}

pub fn starts_with_ignore_case(text: &str, prefix: &str) -> bool {
    text.len() >= prefix.len()
        && text.is_char_boundary(prefix.len())
        && eq_ignore_case(&text[..prefix.len()], prefix)
}

pub fn ends_with_ignore_case(text: &str, suffix: &str) -> bool {
    text.len() >= suffix.len()
        && text.is_char_boundary(text.len() - suffix.len())
        && eq_ignore_case(&text[text.len() - suffix.len()..], suffix)
}

pub fn upper(letter: char) -> char {
    let mut letters = letter.to_uppercase();
    match (letters.next(), letters.next()) {
        (Some(single), None) => single,
        _ => letter,
    }
}

/// `List<string>.Sort()` без сравнивателя: порядок культуры. Для ASCII он такой: знаки, цифры, буквы;
/// регистр решает только при равенстве, строчная раньше прописной. В режиме без ICU порядок обычный, по кодам.
pub fn cmp_culture(a: &str, b: &str) -> Ordering {
    if invariant_globalization() {
        return cmp_ordinal(a, b);
    }
    // Дефис и апостроф ICU в .NET не пропускает: правило CompareOptions.None использует обычную таблицу.
    let weights = |text: &str| text.chars().map(weight).collect::<Vec<_>>();
    weights(a).cmp(&weights(b)).then_with(|| {
        let cases = |text: &str| {
            text.chars()
                .map(|letter| letter.is_uppercase())
                .collect::<Vec<_>>()
        };
        cases(a).cmp(&cases(b))
    })
}

/// Порядок знаков в корневой таблице DUCET/CLDR.
fn weight(letter: char) -> (u8, u32) {
    const PUNCTUATION: &str = "_-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$";
    if letter.is_ascii_whitespace() {
        return (0, letter as u32);
    }
    if let Some(index) = PUNCTUATION.find(letter) {
        return (1, index as u32);
    }
    if letter.is_ascii_digit() {
        return (2, letter as u32);
    }
    (
        3,
        letter.to_lowercase().next().map_or(0, |lower| lower as u32),
    )
}

fn invariant_globalization() -> bool {
    use std::sync::OnceLock;
    static INVARIANT: OnceLock<bool> = OnceLock::new();
    *INVARIANT.get_or_init(|| {
        std::env::var("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT")
            .is_ok_and(|value| value == "1" || value.eq_ignore_ascii_case("true"))
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn underscore_follows_letters_when_case_is_ignored() {
        assert_eq!(cmp_ignore_case("a_b", "aab"), Ordering::Greater);
        assert_eq!(cmp_ignore_case("Abc", "aBC"), Ordering::Equal);
    }

    #[test]
    fn culture_order_puts_lowercase_first() {
        assert_eq!(cmp_culture("a", "A"), Ordering::Less);
        assert_eq!(cmp_culture("A", "b"), Ordering::Less);
        assert_eq!(cmp_culture(".pdb", ".xml"), Ordering::Less);
        assert_eq!(cmp_culture(".a", "1"), Ordering::Less);
    }
}
