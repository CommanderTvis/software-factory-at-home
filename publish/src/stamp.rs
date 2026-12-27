//! Штамп: свойство команды, в котором дата или коммит. Каждый день и каждый коммит он новый, и без особого обращения с ним ни одна
//! публикация не нашлась бы в хранилище.

use std::collections::BTreeSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use memchr::memmem;

use crate::publish::facts::places;
use crate::publish::hashes::{self, hash_file, hex, text_hash};
use crate::publish::planted;
use crate::publish::store::{Record, Stamp, Store};
use crate::publish::strongname;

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
pub fn outside_of_stamps(data: &[u8], text: &str, values: &[&str]) -> bool {
    let inside: Vec<std::ops::Range<usize>> = values
        .iter()
        .flat_map(|value| {
            let length = value.len();
            memmem::find_iter(data, value.as_bytes())
                .map(move |at| at..at + length)
                .chain(memmem::find_iter(data, &wide(value)).map(move |at| at..at + 2 * length))
                .collect::<Vec<_>>()
        })
        .collect();
    places(data, text)
        .iter()
        .any(|at| !inside.iter().any(|range| range.contains(at)))
}

/// Почему новое значение нельзя вписать в готовые файлы. Можно только тогда, когда свойство целиком уходит в атрибут сборки:
/// `projects` — тексты проектов рабочей копии строчными буквами, `imports` — прочитанное сборкой снаружи, из SDK и пакетов.
pub fn refusal(
    stamps: &[Stamp],
    projects: &str,
    imports: &BTreeSet<PathBuf>,
    root: &Path,
    sdk: &Path,
) -> io::Result<String> {
    for stamp in stamps {
        let name = stamp.name.to_lowercase();
        if let Some(place) = other_use(projects, &name).filter(|_| !planted("stamp-use")) {
            return Ok(format!("a project uses it in `{place}`"));
        }
        // Сам SDK делает из InformationalVersion только атрибут, а в машинную программу другого пути у неё нет.
        let is_known = name == "informationalversion";
        for import in imports
            .iter()
            .filter(|path| !path.starts_with(root) && !(is_known && path.starts_with(sdk)))
        {
            let Ok(data) = fs::read(import) else {
                return Ok(format!("{} cannot be read", import.display()));
            };
            if String::from_utf8_lossy(&data)
                .to_lowercase()
                .contains(&name)
            {
                return Ok(format!("{} uses it", import.display()));
            }
        }
    }
    Ok(String::new())
}

/// Первое место, где свойство не определяется, не сравнивается с пустотой и не становится значением атрибута.
pub fn other_use(text: &str, name: &str) -> Option<String> {
    words(text, name)
        .into_iter()
        .find(|(at, end)| !is_harmless(text, *at, *end))
        .map(|(at, end)| line_of(text, at, end))
}

/// Где имя стоит целым словом.
pub fn words(text: &str, name: &str) -> Vec<(usize, usize)> {
    let is_word = |byte: Option<&u8>| {
        byte.is_some_and(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'-'))
    };
    let bytes = text.as_bytes();
    text.match_indices(name)
        .map(|(at, _)| (at, at + name.len()))
        .filter(|(at, end)| !(*at > 0 && is_word(bytes.get(at - 1)) || is_word(bytes.get(*end))))
        .collect()
}

/// Строка файла вокруг этого места, для объяснения.
pub fn line_of(text: &str, at: usize, end: usize) -> String {
    let line = text[..at].rfind('\n').map_or(0, |start| start + 1);
    let rest = text[end..].find('\n').map_or(text.len(), |stop| end + stop);
    text[line..rest].trim().chars().take(120).collect()
}

pub fn is_harmless(text: &str, at: usize, end: usize) -> bool {
    let (before, after) = (&text[..at], &text[end..]);
    // Само определение: <Имя ...> и </Имя>.
    if before.ends_with('<') || before.ends_with("</") {
        return true;
    }
    let Some(open) = before.rfind('<') else {
        return false;
    };
    // Комментарий ничего не вычисляет.
    if let Some(comment) = before.rfind("<!--")
        && !before[comment..].contains("-->")
    {
        return true;
    }
    let tag: String = before[open + 1..]
        .chars()
        .take_while(|c| c.is_ascii_alphanumeric())
        .collect();
    let is_plain = before.ends_with("$(") && after.starts_with(')');
    // Внутри функции, как в Copy('$(Имя)').Replace(...), в атрибут уходит уже не само значение.
    let is_whole = is_plain && !before.ends_with("'$(");
    if before[open..].contains('>') {
        // Содержимое элемента: <InformationalVersion>1.0+$(Имя)</InformationalVersion>.
        return is_whole && tag == "informationalversion";
    }
    // Значение атрибута: что стоит перед его открывающей кавычкой.
    let quote = before[open..].rfind('"').map(|place| open + place);
    let Some(quote) = quote else {
        return false;
    };
    let attribute = before[..quote]
        .trim_end()
        .trim_end_matches('=')
        .trim_end()
        .rsplit(|c: char| !c.is_ascii_alphanumeric())
        .next()
        .unwrap_or("");
    match attribute {
        "condition" => {
            is_plain && before.ends_with("'$(") && {
                let rest = after[1..].strip_prefix('\'').map(str::trim_start);
                rest.and_then(|rest| rest.strip_prefix("==").or_else(|| rest.strip_prefix("!=")))
                    .is_some_and(|rest| rest.trim_start().starts_with("''"))
            }
        }
        "removeproperties" => true,
        "include" => tag == "assemblymetadata",
        "value" => is_whole && tag == "assemblymetadata",
        _ => false,
    }
}

/// Лежит ли значение в готовом файле, либо отказ. Править можно машинную программу и сборку с ресурсами: кода в ней нет.
pub fn stamped(values: &[&str], name: &str, data: &[u8], keys: &[Vec<u8>]) -> Result<bool, String> {
    let mut found = false;
    for value in values {
        let (is_plain, is_wide) = (
            memmem::find(data, value.as_bytes()).is_some(),
            memmem::find(data, &wide(value)).is_some(),
        );
        if !is_plain && !is_wide {
            continue;
        }
        found = true;
        if is_resources(name) {
            if strongname::change(data, keys, |_| {}).is_none() {
                return Err(format!("{name} contains it and cannot be signed again"));
            }
        } else if is_wide {
            return Err(format!("{name} contains it as a string of the program"));
        } else if !is_native(data) {
            return Err(format!("{name} contains it and is not a native program"));
        }
    }
    Ok(found)
}

/// Место одного из значений в файле.
pub struct Place {
    pub at: usize,
    /// Номер значения.
    pub value: usize,
    is_wide: bool,
}

/// Где лежат значения. Короткое внутри длинного отдельным местом не считается: начало коммита есть и в полном коммите.
pub fn find(data: &[u8], values: &[&str]) -> Vec<Place> {
    let mut all: Vec<(usize, usize, Place)> = Vec::new();
    for (value, text) in values.iter().enumerate() {
        for (is_wide, bytes) in [(false, text.as_bytes().to_vec()), (true, wide(text))] {
            all.extend(
                memmem::find_iter(data, &bytes)
                    .map(|at| (at, at + bytes.len(), Place { at, value, is_wide })),
            );
        }
    }
    all.sort_by_key(|(start, end, _)| (*start, std::cmp::Reverse(*end)));
    let mut last = 0;
    all.into_iter()
        .filter_map(|(_, end, place)| {
            (end > last || planted("nested")).then(|| {
                last = last.max(end);
                place
            })
        })
        .collect()
}

fn wide(text: &str) -> Vec<u8> {
    text.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

/// Сборка с переводами: в ней только данные, а версия записана и атрибутом, и в сведениях для Windows.
fn is_resources(name: &str) -> bool {
    name.ends_with(".resources.dll")
}

/// ELF или Mach-O.
fn is_native(data: &[u8]) -> bool {
    data.starts_with(b"\x7fELF") || data.starts_with(&[0xcf, 0xfa, 0xed, 0xfe])
}

/// Вписывает новые значения той же длины в копии готовых файлов. Код от них не зависит, поэтому меняется только сама строка.
/// Идентификаторы сборки (MVID, build-id) остаются от той сборки, которая дала код и отладочные сведения: по ним их и находят.
pub fn apply(
    store: &Store,
    record: &Record,
    changes: &[(String, String)],
    root: &Path,
    scratch: &Path,
) -> io::Result<Record> {
    if changes.iter().any(|(old, new)| old.len() != new.len()) {
        return Err(io::Error::other("it has another length"));
    }
    if changes.iter().enumerate().any(|(at, (old, new))| {
        changes[..at]
            .iter()
            .any(|(other, value)| old == other && new != value)
    }) {
        return Err(io::Error::other(
            "two values were equal, and now they are not",
        ));
    }
    if changes.iter().all(|(old, new)| old == new) {
        return Ok(record.clone());
    }
    let olds: Vec<&str> = changes.iter().map(|(old, _)| old.as_str()).collect();
    let keys: Vec<Vec<u8>> = record
        .keys
        .iter()
        .map(|name| fs::read(root.join(name)))
        .collect::<io::Result<_>>()?;
    let mut result = record.clone();
    for file in &mut result.files {
        if !record.stamped.contains(&file.name) {
            continue;
        }
        let data = fs::read(store.blob(&file.hash))?;
        if text_hash(&data) != file.hash {
            return Err(io::Error::other(format!(
                "the stored copy of {} is damaged",
                file.name
            )));
        }
        // Сначала все места по старым данным: новое значение одного штампа не должно сойти за старое другого.
        let places: Vec<(usize, Vec<u8>)> = find(&data, &olds)
            .into_iter()
            .map(|place| {
                let new = &changes[place.value].1;
                let bytes = if place.is_wide {
                    wide(new)
                } else {
                    new.as_bytes().to_vec()
                };
                (place.at, bytes)
            })
            .collect();
        if places.is_empty() || planted("stamp-old") {
            continue;
        }
        let edit = |data: &mut [u8]| {
            for (at, value) in &places {
                data[*at..at + value.len()].copy_from_slice(value);
            }
        };
        let data = if is_resources(&file.name) {
            strongname::change(&data, &keys, edit)
                .ok_or_else(|| io::Error::other(format!("{} cannot be signed", file.name)))?
        } else {
            let mut data = data;
            edit(&mut data);
            data
        };
        fs::create_dir_all(scratch)?;
        let copy = scratch.join(format!("{}.stamp", std::process::id()));
        fs::write(&copy, &data)?;
        let hash = sign(&copy, &data).and_then(|()| {
            let hash = hex(&hash_file(&copy)?);
            store.put(&copy, &hash)?;
            Ok(hash)
        });
        let _ = fs::remove_file(&copy);
        file.hash = hash?;
        file.modified = hashes::now();
    }
    Ok(result)
}

/// Подпись Mach-O считается по содержимому: с прежней изменённая программа на Mac не запустится.
fn sign(file: &Path, data: &[u8]) -> io::Result<()> {
    if !cfg!(target_os = "macos") || !data.starts_with(&[0xcf, 0xfa, 0xed, 0xfe]) {
        return Ok(());
    }
    let status = std::process::Command::new("/usr/bin/codesign")
        .args(["--force", "--sign", "-"])
        .arg(file)
        .stderr(std::process::Stdio::null())
        .status()?;
    if status.success() {
        Ok(())
    } else {
        Err(io::Error::other("codesign refused the changed program"))
    }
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

    #[test]
    fn only_the_value_of_an_attribute_is_harmless() {
        let is_free = |text: &str| other_use(&text.to_lowercase(), "stamp").is_none();
        for text in [
            r#"<Stamp Condition="'$(Stamp)' == ''">dev</Stamp>"#,
            r#"<AssemblyMetadata Include="Stamp" Value="$(Stamp)" />"#,
            r#"<InformationalVersion>1.0+$(Stamp)</InformationalVersion>"#,
            r#"<MSBuild Projects="x" RemoveProperties="A;Stamp;B" />"#,
            "<!-- Stamp is a date -->",
            "<VersionStampX>1</VersionStampX>",
        ] {
            assert!(is_free(text), "{text}");
        }
        for text in [
            "<DefineConstants>$(Stamp)</DefineConstants>",
            "<Version>1.0.$(Stamp)</Version>",
            r#"<CompilerVisibleProperty Include="Stamp" />"#,
            r#"<Exec Command="./make $(Stamp)" />"#,
            r#"<AssemblyMetadata Include="A" Value="$(Stamp.Substring(4))" />"#,
            r#"<AssemblyMetadata Include="A" Value="$([System.String]::Copy('$(Stamp)').Replace('-', ''))" />"#,
            r#"<InformationalVersion>$([System.String]::Copy('$(Stamp)').Trim())</InformationalVersion>"#,
            r#"<P Condition="'$(Stamp)' == '2026-01-01'">1</P>"#,
            r#"<P Condition="$(Stamp.StartsWith('2026'))">1</P>"#,
        ] {
            assert!(!is_free(text), "{text}");
        }
    }

    #[test]
    fn the_longest_value_owns_its_place() {
        let values = ["0123456", "1.0+0123456789", "456789"];
        let found: Vec<(usize, usize)> = find(b"..1.0+0123456789..0123456..", &values)
            .iter()
            .map(|place| (place.at, place.value))
            .collect();
        assert_eq!(found, [(2, 1), (18, 0)]);
    }

    #[test]
    fn a_stamp_is_changed_only_in_native_programs() {
        let stamped = |data: &[u8]| super::stamped(&["2026-12-26"], "a", data, &[]);
        assert_eq!(stamped(b"\x7fELF 2026-12-26"), Ok(true));
        assert_eq!(stamped(b"\x7fELF 2026"), Ok(false));
        assert!(stamped(b"MZ 2026-12-26").is_err());
        let wide: Vec<u8> = b"\x7fELF"
            .iter()
            .copied()
            .chain("2026-12-26".encode_utf16().flat_map(u16::to_le_bytes))
            .collect();
        assert!(stamped(&wide).is_err());
    }
}
