//! Разбор вызова `dotnet restore` и `dotnet publish`. Берутся только вызовы, смысл которых ясен целиком, остальное уходит настоящему dotnet.

use std::path::{Path, PathBuf};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Verb {
    Restore,
    Publish,
}

impl Verb {
    pub fn name(self) -> &'static str {
        match self {
            Self::Restore => "restore",
            Self::Publish => "publish",
        }
    }
}

#[derive(Debug)]
pub struct Order {
    pub verb: Verb,
    /// Всё, что пользователь написал после команды.
    pub args: Vec<String>,
    /// Папка из `-o`, полным путём.
    pub output: Option<PathBuf>,
    pub no_restore: bool,
    pub properties: Vec<(String, String)>,
}

/// С этими ключами вызов делает не то, что обычно, или пишет ещё что-то: такие вызовы не запоминаются.
const FOREIGN: &[&str] = &[
    "bl",
    "binarylogger",
    "l",
    "logger",
    "dl",
    "distributedlogger",
    "fl",
    "filelogger",
    "flp",
    "t",
    "target",
    "getproperty",
    "getitem",
    "gettargetresult",
    "no-build",
    "pp",
    "preprocess",
    "ts",
    "targets",
    "h",
    "help",
    "?",
    "version",
    "force",
    "f!",
    "force-evaluate",
    "no-cache",
    "no-http-cache",
    "interactive",
    "ignore-failed-sources",
    "outputresultscache",
    "orc",
    "inputresultscaches",
    "irc",
    "use-current-runtime",
    "ucr",
    "artifacts-path",
    "disable-build-servers",
    "check",
    "question",
    "q!",
    "profileevaluation",
    "graph!",
    "isolate",
];

/// У этих ключей значение стоит отдельным словом.
const WITH_VALUE: &[&str] = &[
    "o",
    "output",
    "c",
    "configuration",
    "r",
    "runtime",
    "f",
    "framework",
    "v",
    "verbosity",
    "a",
    "arch",
    "os",
    "s",
    "source",
    "configfile",
    "packages",
    "manifest",
    "version-suffix",
    "lock-file-path",
    "p",
    "property",
];

impl Order {
    /// `None`: команда не наша или в ней есть что-то незнакомое.
    pub fn parse(args: &[String], current: &Path) -> Option<Self> {
        let verb = match args.first()?.as_str() {
            "restore" => Verb::Restore,
            "publish" => Verb::Publish,
            _ => return None,
        };
        let args = args[1..].to_vec();
        let mut order = Self {
            verb,
            output: None,
            no_restore: false,
            properties: Vec::new(),
            args: args.clone(),
        };
        let mut words = args.iter();
        while let Some(word) = words.next() {
            if word == "--" || word.starts_with('@') {
                return None;
            }
            let Some(option) = option_of(word) else {
                continue;
            };
            let (name, mut value) = match option.split_once([':', '=']) {
                Some((name, value)) => (name.to_ascii_lowercase(), Some(value.to_owned())),
                None => (option.to_ascii_lowercase(), None),
            };
            if FOREIGN.contains(&name.as_str()) {
                return None;
            }
            if value.is_none() && WITH_VALUE.contains(&name.as_str()) {
                value = Some(words.next()?.clone());
            }
            match name.as_str() {
                "o" | "output" => order.output = Some(physical(&normal(&current.join(value?)))),
                "no-restore" => order.no_restore = true,
                "p" | "property" => {
                    // Точка с запятой разделяет несколько свойств в одном ключе. Внутри значения она бывает только экранированной.
                    for pair in value?.split(';').filter(|pair| !pair.is_empty()) {
                        let (name, value) = pair.split_once('=')?;
                        order.properties.push((name.to_owned(), value.to_owned()));
                    }
                }
                _ => {}
            }
        }
        Some(order)
    }
}

/// Имя ключа без черт. `/папка` на Unix — это путь.
fn option_of(word: &str) -> Option<&str> {
    word.strip_prefix("--")
        .or_else(|| word.strip_prefix('-'))
        .or_else(|| {
            if cfg!(windows) {
                word.strip_prefix('/')
            } else {
                None
            }
        })
        .filter(|name| !name.is_empty())
}

/// Убирает `.`, `..` и черту на конце по тексту.
pub fn normal(path: &Path) -> PathBuf {
    let mut result = PathBuf::new();
    for part in path.components() {
        match part {
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                result.pop();
            }
            part => result.push(part),
        }
    }
    result
}

/// Тот же путь, но папки над последним именем названы по-настоящему. Корень репозитория уже такой, а пользователь на macOS
/// пишет `/var/…` или `/tmp/…`, и это ссылки в `/private`: иначе свой же результат выглядел бы новым исходником.
/// Папок может ещё не быть, тогда разрешается ближайшая существующая.
pub fn physical(path: &Path) -> PathBuf {
    // На Windows canonicalize даёт путь вида \\?\, который с остальными не сравнить.
    if cfg!(windows) {
        return path.to_path_buf();
    }
    path.ancestors()
        .skip(1)
        .find_map(|above| {
            let real = above.canonicalize().ok()?;
            Some(real.join(path.strip_prefix(above).ok()?))
        })
        .unwrap_or_else(|| path.to_path_buf())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(unix)]
    #[test]
    fn the_output_is_named_by_its_real_folder() {
        let folder = tempfile::tempdir().unwrap();
        let real = folder.path().canonicalize().unwrap().join("real");
        std::fs::create_dir(&real).unwrap();
        let link = folder.path().join("link");
        std::os::unix::fs::symlink(&real, &link).unwrap();
        let words = ["publish", "-o", link.join("new/out").to_str().unwrap()].map(str::to_owned);
        let order = Order::parse(&words, Path::new("/")).unwrap();
        assert_eq!(order.output, Some(real.join("new/out")));
        // Последнее имя остаётся как есть, даже если само оно ссылка.
        assert_eq!(physical(&link), real.with_file_name("link"));
    }

    fn parse(line: &str) -> Option<Order> {
        let words: Vec<String> = line.split(' ').map(str::to_owned).collect();
        Order::parse(&words, Path::new("/w"))
    }

    #[test]
    fn understands_the_usual_call() {
        let order =
            parse("publish src/App -c Release -r linux-x64 --no-restore -p:A=1;B=2 -p C=3 -o out/")
                .unwrap();
        assert_eq!(order.output.as_deref(), Some(Path::new("/w/out")));
        assert!(order.no_restore);
        assert_eq!(
            order.properties,
            [("A", "1"), ("B", "2"), ("C", "3")].map(|(a, b)| (a.to_owned(), b.to_owned()))
        );
    }

    #[test]
    fn leaves_the_rest_to_dotnet() {
        for line in [
            "build",
            "publish --no-build",
            "publish -t:Other",
            "publish @file",
            "restore --force",
            "publish -bl",
            "publish -o",
        ] {
            assert!(parse(line).is_none(), "{line}");
        }
    }
}
