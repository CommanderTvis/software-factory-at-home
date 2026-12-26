//! Штамп: свойство команды, в котором дата или коммит. Каждый день и каждый коммит он новый, и без особого обращения с ним ни одна
//! публикация не нашлась бы в хранилище.

use std::io;
use std::path::Path;

use crate::publish::facts::places;
use crate::publish::hashes::Hashes;
use crate::publish::store::{Record, Stamp, Store};

/// Свойства со значением, похожим на дату или содержащим начало текущего коммита.
pub fn among(properties: &[(String, String)], head: &str) -> Vec<Stamp> {
    properties
        .iter()
        .filter(|(_, value)| has_date(value) || head.len() >= 7 && value.contains(&head[..7]))
        .map(|(name, value)| Stamp {
            name: name.clone(),
            value: value.clone(),
        })
        .collect()
}

/// `2026-12-26`, `2026.12.26` или `20261226`.
fn has_date(value: &str) -> bool {
    let bytes = value.as_bytes();
    (0..bytes.len()).any(|at| {
        let number = |from: usize, length: usize| {
            let part = bytes.get(at + from..at + from + length)?;
            part.iter().all(u8::is_ascii_digit).then(|| {
                part.iter()
                    .fold(0, |value, digit| value * 10 + u32::from(digit - b'0'))
            })
        };
        let gap = usize::from(
            bytes
                .get(at + 4)
                .is_some_and(|c| matches!(c, b'-' | b'.' | b'_')),
        );
        matches!(
            (number(0, 4), number(4 + gap, 2), number(6 + 2 * gap, 2)),
            (Some(2000..=2199), Some(1..=12), Some(1..=31))
        )
    })
}

/// Есть ли текст где-то ещё, кроме самих штампов.
pub fn outside_of_stamps(data: &[u8], text: &str, stamps: &[Stamp]) -> bool {
    let inside: Vec<std::ops::Range<usize>> = stamps
        .iter()
        .flat_map(|stamp| {
            places(data, &stamp.value)
                .into_iter()
                .map(|at| at..at + 2 * stamp.value.len())
        })
        .collect();
    places(data, text)
        .iter()
        .any(|at| !inside.iter().any(|range| range.contains(at)))
}

pub fn refusal(
    _stamps: &[Stamp],
    _record: &Record,
    _text: &str,
    _base: &Path,
    _root: &Path,
) -> String {
    String::new()
}

pub fn apply(
    _store: &Store,
    _record: &Record,
    _stamps: &[Stamp],
    _hashes: &mut Hashes,
) -> io::Result<Record> {
    Err(io::Error::other("not written yet"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dates_and_commits_are_stamps() {
        let names = |value: &str| among(&[("V".into(), value.into())], "0123456789abcdef").len();
        assert_eq!(
            [
                names("2026-12-26+x"),
                names("20261226"),
                names("v-0123456"),
                names("Speed"),
                names("20269999")
            ],
            [1, 1, 1, 0, 0]
        );
    }
}
