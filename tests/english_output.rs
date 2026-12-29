//! Проверяет, что в код, чей вывод доходит до пользователя, не попали русские строки.
//! Комментарии, тесты, записи в `~/.sfah/logs` и служебные метки в `sfah.targets` не проверяются.

use std::fs;
use std::path::{Path, PathBuf};

fn root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

fn has_cyrillic(text: &str) -> bool {
    text.chars().any(|c| matches!(c, '\u{0400}'..='\u{04FF}'))
}

/// Файлы с одним из перечисленных расширений под папкой, в устойчивом порядке.
fn walk(directory: &Path, extensions: &[&str], out: &mut Vec<PathBuf>) {
    let Ok(entries) = fs::read_dir(directory) else {
        return;
    };
    let mut entries: Vec<_> = entries.flatten().map(|e| e.path()).collect();
    entries.sort();
    for path in entries {
        if path.is_dir() {
            let name = path.file_name().and_then(|n| n.to_str()).unwrap_or("");
            if matches!(name, "bin" | "obj" | "target" | ".git") {
                continue;
            }
            walk(&path, extensions, out);
        } else if path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| extensions.contains(&e))
        {
            out.push(path);
        }
    }
}

/// Строковые литералы с номерами строк, без комментариев и блоков `#[cfg(test)]` в Rust.
fn string_literals(source: &str, ext: &str) -> Vec<(usize, String, String)> {
    let bytes = source.as_bytes();
    let len = bytes.len();
    let mut i = 0;
    let mut line = 1usize;
    let mut results = Vec::new();
    let lines: Vec<&str> = source.lines().collect();

    while i < len {
        // В Rust тесты живут в конце файла после `#[cfg(test)]`.
        if ext == "rs" && source[i..].starts_with("#[cfg(test)]") {
            let line_start = source[..i].rfind('\n').map_or(0, |at| at + 1);
            if source[line_start..i].trim().is_empty() {
                break;
            }
        }
        // Однострочный комментарий.
        if bytes[i] == b'/' && i + 1 < len && bytes[i + 1] == b'/' {
            while i < len && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        }
        // Блочный комментарий (вложенный в Rust).
        if bytes[i] == b'/' && i + 1 < len && bytes[i + 1] == b'*' {
            i += 2;
            let mut depth = 1usize;
            while i < len && depth > 0 {
                if bytes[i] == b'\n' {
                    line += 1;
                    i += 1;
                } else if ext == "rs" && bytes[i] == b'/' && i + 1 < len && bytes[i + 1] == b'*' {
                    depth += 1;
                    i += 2;
                } else if bytes[i] == b'*' && i + 1 < len && bytes[i + 1] == b'/' {
                    depth -= 1;
                    i += 2;
                } else {
                    i += 1;
                }
            }
            continue;
        }
        // Сырой строковый литерал Rust: r"...", r#"..."#, br#"..."#.
        if ext == "rs"
            && (bytes[i] == b'r' || (bytes[i] == b'b' && i + 1 < len && bytes[i + 1] == b'r'))
        {
            let prev_ident =
                i > 0 && (bytes[i - 1].is_ascii_alphanumeric() || bytes[i - 1] == b'_');
            if !prev_ident {
                let mut j = i + if bytes[i] == b'b' { 2 } else { 1 };
                let mut hashes = 0usize;
                while j < len && bytes[j] == b'#' {
                    hashes += 1;
                    j += 1;
                }
                if j < len && bytes[j] == b'"' {
                    let start_line = line;
                    j += 1;
                    let content_start = j;
                    while j < len {
                        if bytes[j] == b'\n' {
                            line += 1;
                        }
                        if bytes[j] == b'"' {
                            let mut k = j + 1;
                            let mut matched = 0usize;
                            while matched < hashes && k < len && bytes[k] == b'#' {
                                matched += 1;
                                k += 1;
                            }
                            if matched == hashes {
                                let literal = source[content_start..j].to_owned();
                                let ctx =
                                    lines.get(start_line - 1).copied().unwrap_or("").to_owned();
                                results.push((start_line, literal, ctx));
                                j = k;
                                break;
                            }
                        }
                        j += 1;
                    }
                    i = j;
                    continue;
                }
            }
        }
        // Символьный литерал, чтобы `'"'` не открывал строку.
        if bytes[i] == b'\'' {
            if ext == "rs" {
                // В Rust `'` может быть временем жизни `'a`, а символьный литерал всегда закрывается `'` на той же строке.
                if i + 2 < len && bytes[i + 1] == b'\\' {
                    let mut j = i + 2;
                    while j < len && bytes[j] != b'\'' && bytes[j] != b'\n' && j - i < 12 {
                        j += 1;
                    }
                    if j < len && bytes[j] == b'\'' {
                        i = j + 1;
                        continue;
                    }
                } else if let Some(ch) = source[i + 1..].chars().next() {
                    let next = i + 1 + ch.len_utf8();
                    if next < len && bytes[next] == b'\'' {
                        i = next + 1;
                        continue;
                    }
                }
            } else {
                i += 1;
                while i < len && bytes[i] != b'\'' && bytes[i] != b'\n' {
                    if bytes[i] == b'\\' && i + 1 < len {
                        i += 2;
                    } else {
                        i += 1;
                    }
                }
                if i < len && bytes[i] == b'\'' {
                    i += 1;
                }
                continue;
            }
        }
        // C# интерполированная или дословная строка: $"...", $@"...", @$"...", @"...".
        if ext == "cs"
            && ((bytes[i] == b'$' && i + 1 < len && bytes[i + 1] == b'"')
                || (bytes[i] == b'@' && i + 1 < len && bytes[i + 1] == b'"')
                || (bytes[i] == b'$'
                    && i + 2 < len
                    && bytes[i + 1] == b'@'
                    && bytes[i + 2] == b'"')
                || (bytes[i] == b'@'
                    && i + 2 < len
                    && bytes[i + 1] == b'$'
                    && bytes[i + 2] == b'"'))
        {
            let interpolated = bytes[i] == b'$' || bytes[i + 1] == b'$';
            let verbatim = bytes[i] == b'@' || bytes[i + 1] == b'@';
            i += if interpolated && verbatim { 3 } else { 2 };
            scan_cs_string(
                source,
                &lines,
                &mut i,
                &mut line,
                interpolated,
                verbatim,
                &mut results,
            );
            continue;
        }
        // Многострочная сырая строка C# / Java: """...""".
        if (ext == "cs" || ext == "java")
            && bytes[i] == b'"'
            && i + 2 < len
            && bytes[i + 1] == b'"'
            && bytes[i + 2] == b'"'
        {
            let start_line = line;
            let mut quotes = 0usize;
            while i + quotes < len && bytes[i + quotes] == b'"' {
                quotes += 1;
            }
            i += quotes;
            let content_start = i;
            while i < len {
                if bytes[i] == b'\n' {
                    line += 1;
                }
                if bytes[i] == b'"' {
                    let mut count = 0usize;
                    while i + count < len && bytes[i + count] == b'"' {
                        count += 1;
                    }
                    if count >= quotes {
                        let literal = source[content_start..i].to_owned();
                        let ctx = lines.get(start_line - 1).copied().unwrap_or("").to_owned();
                        results.push((start_line, literal, ctx));
                        i += count;
                        break;
                    }
                    i += count;
                    continue;
                }
                i += 1;
            }
            continue;
        }
        // Обычная строка `"..."`.
        if bytes[i] == b'"' {
            if ext == "cs" {
                i += 1;
                scan_cs_string(
                    source,
                    &lines,
                    &mut i,
                    &mut line,
                    false,
                    false,
                    &mut results,
                );
                continue;
            }
            let start_line = line;
            i += 1;
            let content_start = i;
            while i < len {
                if bytes[i] == b'\n' {
                    line += 1;
                }
                if bytes[i] == b'\\' && i + 1 < len {
                    i += 2;
                    continue;
                }
                if bytes[i] == b'"' {
                    let literal = source[content_start..i].to_owned();
                    let ctx = lines.get(start_line - 1).copied().unwrap_or("").to_owned();
                    results.push((start_line, literal, ctx));
                    i += 1;
                    break;
                }
                i += 1;
            }
            continue;
        }
        if bytes[i] == b'\n' {
            line += 1;
        }
        i += 1;
    }
    results
}

/// Разбирает строковый литерал C#, включая вложенные выражения внутри `$"...{...}..."`.
fn scan_cs_string(
    source: &str,
    lines: &[&str],
    i: &mut usize,
    line: &mut usize,
    interpolated: bool,
    verbatim: bool,
    results: &mut Vec<(usize, String, String)>,
) {
    let bytes = source.as_bytes();
    let len = bytes.len();
    let start_line = *line;
    let mut part = String::new();
    let flush = |part: &mut String, results: &mut Vec<(usize, String, String)>| {
        if !part.is_empty() {
            let ctx = lines.get(start_line - 1).copied().unwrap_or("").to_owned();
            results.push((start_line, std::mem::take(part), ctx));
        }
    };
    while *i < len {
        if bytes[*i] == b'\n' {
            *line += 1;
        }
        if verbatim {
            if bytes[*i] == b'"' {
                if *i + 1 < len && bytes[*i + 1] == b'"' {
                    part.push('"');
                    *i += 2;
                    continue;
                }
                *i += 1;
                flush(&mut part, results);
                return;
            }
        } else {
            if bytes[*i] == b'\\' && *i + 1 < len {
                *i += 2;
                continue;
            }
            if bytes[*i] == b'"' {
                *i += 1;
                flush(&mut part, results);
                return;
            }
        }
        if interpolated && bytes[*i] == b'{' {
            if *i + 1 < len && bytes[*i + 1] == b'{' {
                *i += 2;
                continue;
            }
            flush(&mut part, results);
            *i += 1;
            let mut depth = 1usize;
            while *i < len && depth > 0 {
                if bytes[*i] == b'\n' {
                    *line += 1;
                }
                if bytes[*i] == b'{' {
                    depth += 1;
                    *i += 1;
                } else if bytes[*i] == b'}' {
                    depth -= 1;
                    *i += 1;
                } else if bytes[*i] == b'\'' {
                    *i += 1;
                    while *i < len && bytes[*i] != b'\'' && bytes[*i] != b'\n' {
                        if bytes[*i] == b'\\' && *i + 1 < len {
                            *i += 2;
                        } else {
                            *i += 1;
                        }
                    }
                    if *i < len && bytes[*i] == b'\'' {
                        *i += 1;
                    }
                } else if (bytes[*i] == b'$' && *i + 1 < len && bytes[*i + 1] == b'"')
                    || (bytes[*i] == b'@' && *i + 1 < len && bytes[*i + 1] == b'"')
                    || (bytes[*i] == b'$'
                        && *i + 2 < len
                        && bytes[*i + 1] == b'@'
                        && bytes[*i + 2] == b'"')
                    || (bytes[*i] == b'@'
                        && *i + 2 < len
                        && bytes[*i + 1] == b'$'
                        && bytes[*i + 2] == b'"')
                {
                    let inner_interp = bytes[*i] == b'$' || bytes[*i + 1] == b'$';
                    let inner_verb = bytes[*i] == b'@' || bytes[*i + 1] == b'@';
                    *i += if inner_interp && inner_verb { 3 } else { 2 };
                    scan_cs_string(source, lines, i, line, inner_interp, inner_verb, results);
                } else if bytes[*i] == b'"' {
                    *i += 1;
                    scan_cs_string(source, lines, i, line, false, false, results);
                } else {
                    *i += 1;
                }
            }
            continue;
        }
        let ch = source[*i..].chars().next().unwrap();
        part.push(ch);
        *i += ch.len_utf8();
    }
    flush(&mut part, results);
}

/// Строка идёт только в журнал (`~/.sfah/logs`) или является неизменяемой меткой файла `sfah.targets`.
fn is_internal_only(rel: &str, line_text: &str) -> bool {
    // Журнал демона (`~/.sfah/logs/daemon.log`) ведётся на русском, как и задумано.
    if rel == "src/daemon.rs" {
        return true;
    }
    // Метки в пользовательском `sfah.targets`: менять их нельзя, иначе старые подключения перестанут узнаваться.
    if rel == "src/link.rs"
        && (line_text.contains("const OURS:") || line_text.contains("const LIST:"))
    {
        return true;
    }
    // Журнал воркера (`~/.sfah/logs/worker-*.log`): stderr и причины непереносимости, попадающие только в stderr.
    if rel.starts_with("worker/src/")
        && (line_text.contains("Console.Error.WriteLine")
            || line_text.contains("NotMovableException")
            || rel == "worker/src/Relocation/Relocator.cs"
                && (line_text.contains("const string Reason") || line_text.contains("reason = ")))
    {
        return true;
    }
    false
}

#[test]
fn no_russian_strings_reach_user_output() {
    let root = root();
    let targets = [
        ("src", &["rs"][..]),
        ("publish/src", &["rs"][..]),
        ("worker/src", &["cs"][..]),
        ("kotlin/worker/src", &["java"][..]),
        ("engine/host/src", &["cs"][..]),
    ];

    let mut violations = Vec::new();
    for (dir, exts) in targets {
        let mut files = Vec::new();
        walk(&root.join(dir), exts, &mut files);
        for file in files {
            let rel = file
                .strip_prefix(&root)
                .unwrap()
                .to_string_lossy()
                .replace('\\', "/");
            let ext = file.extension().and_then(|e| e.to_str()).unwrap_or("");
            let source = fs::read_to_string(&file).unwrap();
            for (line_no, literal, ctx) in string_literals(&source, ext) {
                if has_cyrillic(&literal) && !is_internal_only(&rel, &ctx) {
                    violations.push(format!("{rel}:{line_no}: {literal:?}"));
                }
            }
        }
    }
    assert!(
        violations.is_empty(),
        "Russian strings that may reach user output ({}):\n{}",
        violations.len(),
        violations.join("\n")
    );
}

#[test]
fn skill_does_not_claim_notes_are_in_russian() {
    let skill =
        fs::read_to_string(root().join("skills/software-factory-at-home/SKILL.md")).unwrap();
    assert!(
        !skill.contains("still in Russian"),
        "SKILL.md still mentions Russian worker notes"
    );
}
