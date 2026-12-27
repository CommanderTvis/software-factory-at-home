//! Новый коммит без правок. Сборка спрашивает git и пишет ответ в атрибут сборки: код от него не зависит, и вместо сборки
//! те же вопросы задаются снова, а новые ответы вписываются на место старых.

use std::collections::BTreeSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::publish::facts::{Facts, is_link_package};
use crate::publish::planted;
use crate::publish::stamp;
use crate::publish::tree::{self, Tree, git, is_rule};

/// Вопрос к git и то, что проект сделал с ответом.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
pub struct Question {
    /// Папка от корня рабочей копии.
    pub folder: String,
    pub arguments: Vec<String>,
    pub steps: Vec<Step>,
    /// Что из этого вышло у сборки.
    pub value: String,
    /// В значении есть начало коммита, поэтому в готовых файлах его ни с чем не спутать.
    pub is_unique: bool,
}

/// Функции строк, которыми проекты поправляют ответ.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
pub enum Step {
    Replace(String, String),
    Trim,
    Lower,
    Upper,
    Substring(usize, Option<usize>),
}

const HEAD: &[&str] = &["rev-parse", "HEAD"];

impl Question {
    fn ask(
        root: &Path,
        folder: String,
        arguments: Vec<String>,
        steps: Vec<Step>,
    ) -> io::Result<Self> {
        let mut result = Self {
            folder,
            arguments,
            steps,
            value: String::new(),
            is_unique: false,
        };
        result.value = result.answer(root)?;
        let head = say(&root.join(&result.folder), HEAD)?;
        // Проект мог поправить и сам коммит: в значении ищется то, во что превратилось его начало.
        let mut mark = head.get(..7).unwrap_or_default().to_owned();
        for step in &result.steps {
            mark = match step {
                Step::Replace(from, to) => mark.replace(from, to),
                Step::Lower => mark.to_ascii_lowercase(),
                Step::Upper => mark.to_ascii_uppercase(),
                Step::Trim | Step::Substring(..) => mark,
            };
        }
        result.is_unique = mark.len() >= 7 && result.value.contains(&mark);
        Ok(result)
    }

    /// Ответ сейчас.
    pub fn answer(&self, root: &Path) -> io::Result<String> {
        let arguments: Vec<&str> = self.arguments.iter().map(String::as_str).collect();
        let mut text = say(&root.join(&self.folder), &arguments)?;
        for step in &self.steps {
            text = match step {
                Step::Replace(from, to) => text.replace(from, to),
                Step::Trim => text.trim().to_owned(),
                Step::Lower => text.to_ascii_lowercase(),
                Step::Upper => text.to_ascii_uppercase(),
                Step::Substring(start, length) => {
                    let end = length.map_or(text.len(), |length| start + length);
                    text.get(*start..end)
                        .ok_or_else(|| io::Error::other("the answer of git is too short"))?
                        .to_owned()
                }
            };
        }
        Ok(text)
    }
}

fn say(folder: &Path, arguments: &[&str]) -> io::Result<String> {
    let text = String::from_utf8(git(folder, arguments)?).map_err(io::Error::other)?;
    let text = text.trim_end_matches(['\r', '\n']);
    if text.is_empty() || !text.is_ascii() || text.contains('\n') {
        return Err(io::Error::other(format!(
            "git {} gave no single line",
            arguments.join(" ")
        )));
    }
    Ok(text.to_owned())
}

/// Теперешние ответы на все вопросы по порядку, либо отказ: сменившийся ответ не вписать.
pub fn answers(questions: &[Question], root: &Path) -> io::Result<Vec<String>> {
    questions
        .iter()
        .map(|question| {
            let new = question.answer(root)?;
            if new != question.value && (!question.is_unique || new.len() != question.value.len()) {
                return Err(io::Error::other(format!(
                    "`git {}` now gives {new}, which does not fit in place of {}",
                    question.arguments.join(" "),
                    question.value
                )));
            }
            Ok(new)
        })
        .collect()
}

/// Все вопросы этой сборки, либо отказ: ответ мог попасть не только в атрибут.
pub fn questions(
    facts: &Facts,
    tree: &Tree,
    root: &Path,
    sdk: &Path,
) -> io::Result<Result<Vec<Question>, String>> {
    let mut texts = Vec::new();
    for name in tree
        .entries
        .iter()
        .map(|entry| &entry.name)
        .chain(tree.ignored.keys())
        .filter(|name| is_rule(name))
    {
        let path = root.join(name);
        if path.is_file() {
            texts.push((
                name.clone(),
                String::from_utf8_lossy(&fs::read(path)?).into_owned(),
            ));
        }
    }
    let mut result = Vec::new();
    // Коммит, который SDK сам приписывает к InformationalVersion, в подмодуле свой.
    for folder in tree::trees(root)? {
        let folder = tree::name_from(root, &folder);
        let head = HEAD.iter().map(|word| (*word).to_owned()).collect();
        result.push(Question::ask(root, folder, head, Vec::new())?);
    }
    let mut properties = BTreeSet::new();
    for line in facts.git_lines() {
        let Some(arguments) = known(line) else {
            return Ok(Err(format!("`{line}` is not a question that we know")));
        };
        let mut is_found = false;
        for (name, text) in &texts {
            for exec in execs(text).filter(|exec| exec.command == Some(line.trim())) {
                is_found = true;
                // Рабочая папка команды — папка проекта, а у файлов .props и .targets она неизвестна.
                if !name.ends_with("proj") {
                    return Ok(Err(format!("{name} runs git for other projects")));
                }
                let Some(property) = exec.property else {
                    return Ok(Err(format!("{name} takes more from git than one property")));
                };
                let folder = Path::new(name).parent().unwrap_or(Path::new(""));
                properties.insert(property.to_owned());
                for (_, text) in &texts {
                    match uses(text, property) {
                        Ok(uses) => {
                            for steps in uses {
                                result.push(Question::ask(
                                    root,
                                    folder.to_string_lossy().into_owned(),
                                    arguments.clone(),
                                    steps,
                                )?);
                            }
                        }
                        Err(place) => {
                            return Ok(Err(format!("a project uses the answer in `{place}`")));
                        }
                    }
                }
            }
        }
        if !is_found {
            return Ok(Err(format!("no project contains `{line}` as it was run")));
        }
    }
    for name in [
        "sourcerevisionid",
        "repositorycommit",
        "informationalversion",
    ] {
        if let Some(place) = stamp::other_use(&tree.text, name).filter(|_| !planted("commit-use")) {
            return Ok(Err(format!("a project uses the commit id in `{place}`")));
        }
    }
    // Определение SourceRevisionId в проекте безвредно для разбора, но тогда в нём не то, что спросил бы SDK.
    if tree.text.contains("<sourcerevisionid") {
        return Ok(Err("a project defines SourceRevisionId".into()));
    }
    for import in facts.imports.iter().filter(|path| !path.starts_with(root)) {
        let text = String::from_utf8_lossy(&fs::read(import)?).to_lowercase();
        let is_ours = import.starts_with(sdk) || is_link_package(import);
        if let Some(name) = properties
            .iter()
            .map(|name| name.to_lowercase())
            .chain((!is_ours).then(|| "sourcerevisionid".to_owned()))
            .chain((!is_ours).then(|| "informationalversion".to_owned()))
            .find(|name| !stamp::words(&text, name).is_empty())
        {
            return Ok(Err(format!("{} uses {name}", import.display())));
        }
    }
    result.dedup();
    Ok(Ok(result))
}

/// Слова команды, если это вопрос только о коммите и метках, без оболочки.
fn known(line: &str) -> Option<Vec<String>> {
    let line = line.trim();
    if !line
        .bytes()
        .all(|byte| byte.is_ascii_alphanumeric() || b" -=.".contains(&byte))
    {
        return None;
    }
    let words: Vec<&str> = line.split_whitespace().collect();
    let has_number = |word: &str, name: &str| {
        word.strip_prefix(name)
            .is_some_and(|rest| rest.parse::<u8>().is_ok())
    };
    let is_known = match words.get(..2)? {
        ["git", "describe"] => words[2..].iter().all(|word| {
            [
                "--tags",
                "--always",
                "--long",
                "--dirty",
                "--first-parent",
                "HEAD",
            ]
            .contains(word)
                || has_number(word, "--abbrev=")
        }),
        ["git", "rev-parse"] => {
            words.contains(&"HEAD")
                && words[2..].iter().all(|word| {
                    ["--short", "--verify", "HEAD"].contains(word) || has_number(word, "--short=")
                })
        }
        _ => false,
    };
    is_known.then(|| words[1..].iter().map(|word| (*word).to_owned()).collect())
}

struct Exec<'a> {
    command: Option<&'a str>,
    /// Свойство с ответом. `None`: задача отдаёт что-то ещё или устроена незнакомо.
    property: Option<&'a str>,
}

fn execs(text: &str) -> impl Iterator<Item = Exec<'_>> {
    let lower = text.to_ascii_lowercase();
    let starts: Vec<usize> = lower.match_indices("<exec").map(|(at, _)| at).collect();
    starts.into_iter().map(move |at| {
        let nothing = Exec {
            command: None,
            property: None,
        };
        let Some((attributes, rest)) = attributes(&text[at + 5..]) else {
            return nothing;
        };
        let value = |attributes: &[(&str, &'_ str)], name: &str| {
            attributes
                .iter()
                .position(|(one, _)| one.eq_ignore_ascii_case(name))
        };
        let command = value(&attributes, "Command").map(|at| attributes[at].1);
        let is_plain = attributes.iter().all(|(name, _)| {
            [
                "command",
                "consoletomsbuild",
                "ignoreexitcode",
                "continueonerror",
                "condition",
                "echooff",
                "standardoutputimportance",
                "standarderrorimportance",
            ]
            .contains(&name.to_ascii_lowercase().as_str())
        });
        let property = (|| {
            let inside = &rest[..rest.to_ascii_lowercase().find("</exec")?];
            let inside = inside.trim();
            let body = inside
                .get(..7)
                .filter(|tag| tag.eq_ignore_ascii_case("<Output"))?;
            let (attributes, rest) = self::attributes(&inside[body.len()..])?;
            let parameter = attributes[value(&attributes, "TaskParameter")?].1;
            (is_plain
                && rest.trim().is_empty()
                && attributes.len() == 2
                && parameter.eq_ignore_ascii_case("ConsoleOutput"))
            .then_some(attributes[value(&attributes, "PropertyName")?].1)
        })();
        Exec { command, property }
    })
}

type Attributes<'a> = Vec<(&'a str, &'a str)>;

/// Атрибуты тега до его конца и текст после него.
fn attributes(text: &str) -> Option<(Attributes<'_>, &str)> {
    let mut result = Vec::new();
    let mut rest = text;
    loop {
        rest = rest.trim_start();
        if let Some(after) = rest.strip_prefix("/>").or_else(|| rest.strip_prefix('>')) {
            return Some((result, after));
        }
        let (name, after) = rest.split_once('=')?;
        let after = after.trim_start();
        let quote = after.chars().next().filter(|c| matches!(c, '"' | '\''))?;
        let (value, after) = after[1..].split_once(quote)?;
        result.push((name.trim(), value));
        rest = after;
    }
}

/// Что проекты делают со свойством. Отказ с этим местом, если не только пишут его в атрибут сборки.
fn uses(text: &str, property: &str) -> Result<Vec<Vec<Step>>, String> {
    let lower = text.to_ascii_lowercase();
    let name = property.to_ascii_lowercase();
    let mut result = Vec::new();
    for (at, end) in stamp::words(&lower, &name) {
        let refusal = || stamp::line_of(text, at, end);
        let (before, after) = (&lower[..at], &lower[end..]);
        if before.ends_with("propertyname=\"") && after.starts_with('"') {
            continue;
        }
        // Выражение целиком: от последнего `$(` вне скобок до парной скобки.
        let open = before.rfind('"').map_or(0, |quote| quote + 1);
        let steps = before[open..].find("$(").and_then(|start| {
            let close = after.find('"')?;
            expression(&text[open + start..end + close], property)
        });
        let is_value = before[..open].ends_with("value=\"") && {
            let tag = before.rfind('<').unwrap_or(0);
            before[tag..].starts_with("<assemblymetadata")
        };
        if let (true, Some(steps)) = (is_value, steps) {
            result.push(steps);
        } else if stamp::is_harmless(&lower, at, end) {
            if before.ends_with("$(") && !lower[..at].trim_end_matches("$(").ends_with('\'') {
                result.push(Vec::new());
            }
        } else if !planted("commit-use") {
            return Err(refusal());
        }
    }
    Ok(result)
}

/// `$(X)`, `$(X.Trim())` или `$([System.String]::Copy('$(X)').Replace('a', 'b'))`, до конца выражения.
fn expression(text: &str, property: &str) -> Option<Vec<Step>> {
    let inside = text.strip_prefix("$(")?;
    let mut rest = if let Some(rest) = inside.strip_prefix("[System.String]::Copy('$(") {
        rest.strip_prefix(property)?.strip_prefix(")')")?
    } else {
        inside.strip_prefix(property)?
    };
    let mut steps = Vec::new();
    while let Some(call) = rest.strip_prefix('.') {
        let (name, after) = call.split_once('(')?;
        let (arguments, after) = after.split_once(')')?;
        let words: Vec<&str> = if arguments.trim().is_empty() {
            Vec::new()
        } else {
            arguments.split(',').map(str::trim).collect()
        };
        let quoted = |word: &str| {
            let word = word.strip_prefix('\'')?.strip_suffix('\'')?;
            word.bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || b"-_.+ ".contains(&byte))
                .then(|| word.to_owned())
        };
        steps.push(match (name, words.as_slice()) {
            ("Trim", []) => Step::Trim,
            ("ToLower" | "ToLowerInvariant", []) => Step::Lower,
            ("ToUpper" | "ToUpperInvariant", []) => Step::Upper,
            ("Replace", [from, to]) => {
                Step::Replace(quoted(from).filter(|from| !from.is_empty())?, quoted(to)?)
            }
            ("Substring", [start]) => Step::Substring(start.parse().ok()?, None),
            ("Substring", [start, length]) => {
                Step::Substring(start.parse().ok()?, Some(length.parse().ok()?))
            }
            _ => return None,
        });
        rest = after;
    }
    // После выражения допустим только простой текст.
    let tail = rest.strip_prefix(')')?;
    (!tail.contains(['$', '@', '%', '&'])).then_some(steps)
}

/// Файлы ключей, которыми подписаны сборки: от корня рабочей копии или полный путь.
pub fn keys(facts: &Facts, root: &Path) -> Vec<String> {
    let names: BTreeSet<PathBuf> = facts
        .key_files()
        .into_iter()
        .flat_map(|name| {
            facts
                .projects
                .iter()
                .filter_map(|project| project.parent())
                .map(|folder| crate::publish::command::normal(&folder.join(&name)))
                .collect::<Vec<_>>()
        })
        .filter(|path| path.is_file())
        .collect();
    names
        .iter()
        .map(|path| tree::name_from(root, path))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    const TARGET: &str = r#"<Exec Command="git describe --abbrev=8 --dirty" ConsoleToMsBuild="True" IgnoreExitCode="true">
      <Output PropertyName="Friendly" TaskParameter="ConsoleOutput" />
    </Exec>"#;

    #[test]
    fn an_answer_that_becomes_an_attribute_is_followed() {
        let text = format!(
            r#"{TARGET}<AssemblyMetadata Include="Friendly" Value="$([System.String]::Copy('$(Friendly)').Replace('g', '').Trim())" />"#
        );
        let exec = execs(&text).next().unwrap();
        assert_eq!(
            (exec.command, exec.property),
            (Some("git describe --abbrev=8 --dirty"), Some("Friendly"))
        );
        assert_eq!(
            uses(&text, "Friendly"),
            Ok(vec![vec![
                Step::Replace("g".into(), String::new()),
                Step::Trim
            ]])
        );
        assert_eq!(
            uses(
                r#"<InformationalVersion>1.0-$(Friendly)</InformationalVersion>"#,
                "Friendly"
            ),
            Ok(vec![vec![]])
        );
    }

    #[test]
    fn any_other_use_is_refused() {
        for text in [
            r#"<DefineConstants>$(Friendly)</DefineConstants>"#,
            r#"<Exec Command="./make $(Friendly)" />"#,
            r#"<AssemblyMetadata Include="A" Value="$(Friendly.Length)" />"#,
            r#"<P Condition="$(Friendly.Contains('dirty'))">1</P>"#,
            r#"<InformationalVersion>$([System.String]::Copy('$(Friendly)').Trim())</InformationalVersion>"#,
        ] {
            assert!(uses(text, "Friendly").is_err(), "{text}");
        }
    }

    #[test]
    fn only_simple_questions_are_known() {
        for line in [
            "git describe --abbrev=8 --dirty",
            "git rev-parse --short HEAD",
        ] {
            assert!(known(line).is_some(), "{line}");
        }
        for line in [
            "git describe --all",
            "git rev-parse --abbrev-ref HEAD",
            "git log -1 --format=%cd",
            "git describe | tr a b",
            "git describe > version.txt",
            "git status",
        ] {
            assert!(known(line).is_none(), "{line}");
        }
    }

    #[test]
    fn a_task_that_gives_more_is_refused() {
        for text in [
            TARGET.replace("ConsoleOutput", "ExitCode"),
            TARGET.replace("PropertyName", "ItemName"),
            TARGET.replace("IgnoreExitCode", "WorkingDirectory"),
        ] {
            assert!(execs(&text).next().unwrap().property.is_none(), "{text}");
        }
    }
}
