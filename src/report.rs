//! Вывод проверки: диагностики в формате компилятора, пути от текущей папки, сначала ошибки, не длиннее предела.

use std::collections::HashSet;
use std::path::{Path, PathBuf};

use serde::Serialize;

/// Сколько диагностик показывать без `--limit`.
pub const LIMIT: usize = 30;

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Severity {
    Error,
    Warning,
}

#[derive(Clone, Debug, PartialEq, Eq, Hash, Serialize)]
pub struct Diagnostic {
    pub severity: Severity,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub line: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub column: Option<u32>,
    /// У Kotlin кодов нет.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub code: String,
    pub message: String,
    /// Проект, который называет MSBuild в конце своих сообщений.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub project: Option<String>,
}

impl Diagnostic {
    /// Разбирает строку `файл(строка,столбец): error КОД: текст`, в том числе без файла и в виде MSBuild.
    pub fn parse(text: &str) -> Option<Self> {
        let (at, severity, after) = [("error ", Severity::Error), ("warning ", Severity::Warning)]
            .into_iter()
            .filter_map(|(word, severity)| {
                if text.starts_with(word) {
                    return Some((0, severity, word.len()));
                }
                let mark = format!(": {word}");
                text.find(&mark).map(|at| (at, severity, at + mark.len()))
            })
            .min_by_key(|found| found.0)?;
        let (code, message) = text[after..].split_once(':')?;
        if code.is_empty() || code.contains(' ') {
            return None;
        }
        let (mut message, mut project) = (message.trim(), None);
        if let Some((head, tail)) = message.rsplit_once(" [")
            && let Some(name) = tail.strip_suffix(']')
            && name.contains("proj")
        {
            (message, project) = (head.trim_end(), Some(name.to_owned()));
        }
        let origin = text[..at].trim();
        let (file, line, column) = location(origin);
        Some(Self {
            severity,
            // `CSC` и `MSBUILD` называют программу, а не файл.
            file: Some(file)
                .filter(|f| !matches!(*f, "" | "CSC" | "MSBUILD"))
                .map(str::to_owned),
            line,
            column,
            code: code.to_owned(),
            message: message.to_owned(),
            project,
        })
    }

    /// Ошибка говорит о невосстановленных пакетах, а не о коде.
    pub fn not_restored(&self) -> bool {
        self.severity == Severity::Error
            && (self.code.starts_with("NU")
                || matches!(self.code.as_str(), "NETSDK1004" | "NETSDK1064")
                || self.code == "CS0006" && self.message.to_lowercase().contains("nuget"))
    }

    /// Сообщил анализатор, а не компилятор или MSBuild: у тех свои приставки кодов, а у Kotlin кодов нет.
    fn by_analyzer(&self) -> bool {
        !self.code.is_empty()
            && !["CS", "NU", "MSB", "NETSDK"].iter().any(|prefix| {
                self.code.strip_prefix(prefix).is_some_and(|number| {
                    !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit())
                })
            })
    }

    fn render(&self) -> String {
        let mut text = String::new();
        if let Some(file) = &self.file {
            text.push_str(file);
            if let Some(line) = self.line {
                text.push_str(&format!("({line},{})", self.column.unwrap_or(1)));
            }
            text.push_str(": ");
        }
        let severity = match self.severity {
            Severity::Error => "error",
            Severity::Warning => "warning",
        };
        let space = if self.code.is_empty() { "" } else { " " };
        text.push_str(&format!("{severity}{space}{}: {}", self.code, self.message));
        if let (None, Some(project)) = (&self.file, &self.project) {
            text.push_str(&format!(" [{project}]"));
        }
        text
    }
}

fn location(origin: &str) -> (&str, Option<u32>, Option<u32>) {
    let parsed = origin.strip_suffix(')').and_then(|inner| {
        let (file, position) = inner.rsplit_once('(')?;
        let mut numbers = position.split(',').map(|n| n.trim().parse::<u32>().ok());
        let line = numbers.next()??;
        Some((file, Some(line), numbers.next().flatten()))
    });
    parsed.unwrap_or((origin, None, None))
}

/// Заменяет в тексте пути внутри worktree на пути от текущей папки. Пути вне worktree остаются полными.
pub fn relative(text: &str, cwd: &Path, root: &Path) -> String {
    let mut result = text.to_owned();
    let below_root = cwd.starts_with(root);
    for (up, directory) in cwd.ancestors().enumerate() {
        if directory.parent().is_none() || up > 0 && !(below_root && directory.starts_with(root)) {
            break;
        }
        let prefix = format!("{}{}", directory.display(), std::path::MAIN_SEPARATOR);
        let replacement = "../".repeat(up);
        result = replace_paths(&result, &prefix, &replacement);
    }
    result
}

/// Заменяет начало пути, только если перед ним не продолжается другой путь.
fn replace_paths(text: &str, prefix: &str, replacement: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find(prefix) {
        result.push_str(&rest[..at]);
        let starts = result
            .chars()
            .next_back()
            .is_none_or(|c| " \t'\"([:=".contains(c));
        result.push_str(if starts { replacement } else { prefix });
        rest = &rest[at + prefix.len()..];
    }
    result.push_str(rest);
    result
}

#[derive(Default)]
pub struct Report {
    diagnostics: Vec<Diagnostic>,
    seen: HashSet<Diagnostic>,
    /// Строки воркера, которые не являются диагностиками.
    pub notes: Vec<String>,
    /// Диагностики вне путей, которыми сужена проверка: ошибки и предупреждения.
    pub outside: (usize, usize),
}

impl Report {
    /// Добавляет вывод одной проверки. `only` сужает показ до названных файлов и папок.
    pub fn add(&mut self, output: &str, only: &[PathBuf], cwd: &Path, root: &Path) {
        for text in output.lines().filter(|line| !line.trim().is_empty()) {
            match Diagnostic::parse(text) {
                Some(diagnostic) => self.push(diagnostic, only, cwd, root),
                None => self.notes.push(relative(text.trim_end(), cwd, root)),
            }
        }
    }

    pub fn push(&mut self, mut diagnostic: Diagnostic, only: &[PathBuf], cwd: &Path, root: &Path) {
        let outside = !only.is_empty()
            && diagnostic
                .file
                .as_ref()
                .is_some_and(|file| !only.iter().any(|path| Path::new(file).starts_with(path)));
        diagnostic.file = diagnostic.file.map(|file| relative(&file, cwd, root));
        diagnostic.project = diagnostic.project.map(|path| relative(&path, cwd, root));
        diagnostic.message = relative(&diagnostic.message, cwd, root);
        if !self.seen.insert(diagnostic.clone()) {
            return;
        }
        if outside {
            match diagnostic.severity {
                Severity::Error => self.outside.0 += 1,
                Severity::Warning => self.outside.1 += 1,
            }
        } else {
            self.diagnostics.push(diagnostic);
        }
    }

    /// Сначала ошибки, среди них сначала ошибки компилятора: без них код не соберётся, и сообщения анализаторов не должны вытеснить
    /// их за предел вывода. Затем по файлам и строкам.
    pub fn sort(&mut self) {
        self.diagnostics.sort_by(|a, b| {
            (a.severity, a.by_analyzer(), &a.file, a.line, a.column).cmp(&(
                b.severity,
                b.by_analyzer(),
                &b.file,
                b.line,
                b.column,
            ))
        });
    }

    /// Ошибки и предупреждения, включая скрытые сужением.
    pub fn counts(&self) -> (usize, usize) {
        let errors = self
            .diagnostics
            .iter()
            .filter(|d| d.severity == Severity::Error)
            .count();
        (
            errors + self.outside.0,
            self.diagnostics.len() - errors + self.outside.1,
        )
    }

    pub fn has_code_errors(&self) -> bool {
        self.outside.0 > 0
            || self
                .diagnostics
                .iter()
                .any(|d| d.severity == Severity::Error && !d.not_restored())
    }

    pub fn not_restored(&self) -> bool {
        self.diagnostics.iter().any(Diagnostic::not_restored)
    }

    /// Первые `limit` диагностик и число остальных. Ноль снимает предел.
    pub fn first(&self, limit: usize) -> (&[Diagnostic], usize) {
        let shown = if limit == 0 {
            self.diagnostics.len()
        } else {
            limit.min(self.diagnostics.len())
        };
        (&self.diagnostics[..shown], self.diagnostics.len() - shown)
    }

    pub fn text(&self, limit: usize) -> String {
        let (shown, omitted) = self.first(limit);
        let mut text = String::new();
        for diagnostic in shown {
            text.push_str(&diagnostic.render());
            text.push('\n');
        }
        if omitted > 0 {
            let errors = self.diagnostics[shown.len()..]
                .iter()
                .filter(|d| d.severity == Severity::Error)
                .count();
            text.push_str(&format!(
                "not shown: {errors} errors, {} warnings; all: sfah check --limit 0\n",
                omitted - errors
            ));
        }
        let notes = if limit == 0 {
            self.notes.len()
        } else {
            limit.min(self.notes.len())
        };
        for note in &self.notes[..notes] {
            text.push_str(note);
            text.push('\n');
        }
        if notes < self.notes.len() {
            text.push_str(&format!("lines not shown: {}\n", self.notes.len() - notes));
        }
        if self.outside != (0, 0) {
            text.push_str(&format!(
                "outside the named paths: {} errors, {} warnings; to see them: sfah check without paths\n",
                self.outside.0, self.outside.1
            ));
        }
        text
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Разделители путей такие, как у этой системы.
    fn native(text: &str) -> String {
        text.replace('/', std::path::MAIN_SEPARATOR_STR)
    }

    #[test]
    fn parses_compiler_and_msbuild_lines() {
        let csc = Diagnostic::parse("/a (b)/P.cs(1,32): error CS0117: нет error X: тут").unwrap();
        assert_eq!(csc.file.as_deref(), Some("/a (b)/P.cs"));
        assert_eq!((csc.line, csc.column), (Some(1), Some(32)));
        assert_eq!(
            (csc.code.as_str(), csc.severity),
            ("CS0117", Severity::Error)
        );
        assert_eq!(csc.message, "нет error X: тут");

        let msbuild =
            Diagnostic::parse("/a/A.csproj : error NU1101: нет пакета [/a/A.csproj]").unwrap();
        assert_eq!(msbuild.project.as_deref(), Some("/a/A.csproj"));
        assert!(msbuild.not_restored() && msbuild.line.is_none());

        let bare = Diagnostic::parse("error CS5001: нет Main").unwrap();
        assert!(bare.file.is_none());
        assert!(Diagnostic::parse("App: пропущен, ошибки в проекте Core").is_none());
    }

    #[test]
    fn paths_are_relative_to_the_current_directory() {
        let (cwd, root) = (native("/w/tree/src/app"), native("/w/tree"));
        let (cwd, root) = (Path::new(&cwd), Path::new(&root));
        let text = native(
            "/w/tree/src/app/A.cs /w/tree/src/B.cs '/w/tree/C.cs' /w/other/D.cs /x/w/tree/E.cs",
        );
        assert_eq!(
            relative(&text, cwd, root),
            "A.cs ../B.cs '../../C.cs' ".to_owned() + &native("/w/other/D.cs /x/w/tree/E.cs")
        );
        assert_eq!(
            relative(&native("/w/tree/src/A.cs"), root, root),
            native("src/A.cs")
        );
    }

    #[test]
    fn errors_come_first_and_the_rest_is_counted() {
        let mut report = Report::default();
        let output = "/r/a.cs(1,1): warning CS1: w\n/r/b.cs(2,1): error CS2: e\n/r/b.cs(2,1): error CS2: e\n/r/a.cs(3,1): error CS3: e\n";
        let root = native("/r");
        report.add(&native(output), &[], Path::new(&root), Path::new(&root));
        report.sort();
        assert_eq!(report.counts(), (2, 1));
        assert_eq!(
            report.text(1),
            "a.cs(3,1): error CS3: e\nnot shown: 1 errors, 1 warnings; all: sfah check --limit 0\n"
        );
    }

    #[test]
    fn compiler_errors_come_before_those_of_analyzers() {
        let mut report = Report::default();
        let output = "/r/a.cs(1,1): error CA1822: a\n/r/a.cs(2,1): error CSHARP1: a\n/r/b.cs(1,1): warning CS1: w\n/r/z.cs(1,1): error CS0103: e\n";
        report.add(output, &[], Path::new("/r"), Path::new("/r"));
        report.sort();
        let codes: Vec<_> = report.first(0).0.iter().map(|d| d.code.as_str()).collect();
        assert_eq!(codes, ["CS0103", "CA1822", "CSHARP1", "CS1"]);
    }

    #[test]
    fn narrowing_counts_what_it_hides() {
        let mut report = Report::default();
        let output = "/r/a.cs(1,1): error CS1: e\n/r/b.cs(1,1): error CS1: e\n";
        report.add(
            output,
            &["/r/a.cs".into()],
            Path::new("/r"),
            Path::new("/r"),
        );
        assert_eq!((report.counts(), report.outside), ((2, 0), (1, 0)));
        assert!(report.has_code_errors());
    }
}
