//! Запись об одном успешном вызове rustc: из чего он сделан и что другие крейты могут о нём знать. Лежит в папке единицы cargo,
//! рядом с out. По ней решается, верен ли прошлый ответ в этом worktree.
use std::collections::BTreeMap;
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

use sha2::{Digest, Sha256};

/// Меняется вместе со смыслом полей: старые записи тогда не читаются.
const VERSION: &str = "3";
/// Чем в записи заменена папка workspace.
pub const HERE: &str = "\u{1}";
/// Где в заголовке rmeta лежит хеш крейта: сигнатура, положение корня, положение нехешируемой части.
const CRATE_HASH: std::ops::Range<usize> = 24..40;

#[derive(Default)]
pub struct Record {
    pub compiler: String,
    pub arguments: String,
    pub environment: String,
    /// Папка workspace, в которой крейт скомпилирован.
    pub place: String,
    /// В результат попал путь этой папки: в другой папке он неверен.
    pub located: bool,
    /// Компилятор ничего не сообщил. Ответ с сообщениями не повторяется: в них места в исходниках.
    pub clean: bool,
    /// Всё, что rustc сообщил cargo: готовые файлы и предупреждения.
    pub notices: Vec<String>,
    /// Ширина терминала: от неё зависит вид предупреждений.
    pub width: String,
    /// Исходники загруженных крейтов workspace: предупреждение может показать строку оттуда.
    pub below: String,
    /// Хеш интерфейса. Пуст, если крейт собран с генерацией кода.
    pub interface: String,
    /// Исходники и другие прочитанные файлы: путь и хеш.
    pub files: BTreeMap<String, String>,
    /// Переменные окружения, которые прочитал код, со значениями.
    pub variables: Vec<(String, Option<String>)>,
    /// Загруженные крейты: путь, чем он был для нас, хеш крейта в заголовке.
    pub crates: Vec<(String, String, String)>,
    /// Хеши исходников в порядке таблицы rmeta: места в них другие крейты записывают по номеру файла. Пуст, если порядок неясен.
    pub sources: Vec<String>,
    /// Места в чужих исходниках, на которые ссылается наш rmeta, — раскрытые макросы: крейт, номер файла и хеш.
    pub places: Vec<(String, usize, String)>,
    /// Крейты, на раскрытия макросов внутри которых ссылается наш rmeta. Их номера сдвигает любая правка.
    pub expansions: Vec<String>,
    /// Все файлы пакета: компилятор и макросы могли искать и те, которых тогда не было.
    pub package: String,
    /// Папка пакета, и учтено ли содержимое её файлов: оно важно, если крейт раскрывает процедурные макросы.
    pub manifest: String,
    pub macros: bool,
    /// Что прочли макросы, не сказав компилятору: см. observe.rs.
    pub observed: Vec<String>,
}

impl Record {
    pub fn path(out: &Path) -> PathBuf {
        out.with_file_name("sfah.unit")
    }

    /// Поля через табуляцию. Строка с табуляцией или переводом строки внутри не записывается совсем: см. save.
    pub fn save(&self, out: &Path) -> std::io::Result<()> {
        let mut lines = vec![
            vec!["version".into(), VERSION.into()],
            vec!["compiler".into(), self.compiler.clone()],
            vec!["arguments".into(), self.arguments.clone()],
            vec!["environment".into(), self.environment.clone()],
            vec!["place".into(), self.place.clone()],
            vec!["located".into(), self.located.to_string()],
            vec!["clean".into(), self.clean.to_string()],
            vec!["width".into(), self.width.clone()],
            vec!["below".into(), self.below.clone()],
            vec!["interface".into(), self.interface.clone()],
            vec!["package".into(), self.package.clone()],
            vec!["manifest".into(), self.manifest.clone()],
            vec!["macros".into(), self.macros.to_string()],
        ];
        lines.extend(self.notices.iter().map(|n| vec!["notice".into(), n.clone()]));
        lines.extend(self.files.iter().map(|(p, h)| vec!["file".into(), p.clone(), h.clone()]));
        lines.extend(self.variables.iter().map(|(name, value)| match value {
            Some(value) => vec!["set".into(), name.clone(), value.clone()],
            None => vec!["unset".into(), name.clone()],
        }));
        lines.extend(self.crates.iter().map(|(p, i, h)| vec!["crate".into(), p.clone(), i.clone(), h.clone()]));
        lines.extend(self.sources.iter().map(|h| vec!["source".into(), h.clone()]));
        lines.extend(self.places.iter().map(|(p, n, h)| vec!["place in".into(), p.clone(), n.to_string(), h.clone()]));
        lines.extend(self.expansions.iter().map(|p| vec!["expansion".into(), p.clone()]));
        lines.extend(self.observed.iter().map(|line| std::iter::once("observed").chain(line.split('\t')).map(String::from).collect()));
        if lines.iter().flatten().any(|field| field.contains(['\t', '\n'])) {
            return Err(std::io::Error::other("в записи табуляция или перевод строки"));
        }
        let text: String = lines.iter().map(|fields| fields.join("\t") + "\n").collect();
        write_new(&Self::path(out), format!("{text}end\t{}\n", hash(text.as_bytes())).as_bytes())
    }

    /// None — записи нет, она другой версии или повреждена.
    pub fn load(out: &Path) -> Option<Record> {
        let text = fs::read_to_string(Self::path(out)).ok()?;
        let (body, end) = text.strip_suffix('\n')?.rsplit_once('\n')?;
        let body = format!("{body}\n");
        if end.strip_prefix("end\t")? != hash(body.as_bytes()) {
            return None;
        }
        let mut record = Record::default();
        let mut version = "";
        for line in body.lines() {
            let fields: Vec<&str> = line.split('\t').collect();
            match fields[..] {
                ["version", value] => version = value,
                ["compiler", value] => record.compiler = value.into(),
                ["arguments", value] => record.arguments = value.into(),
                ["environment", value] => record.environment = value.into(),
                ["place", value] => record.place = value.into(),
                ["located", value] => record.located = value != "false",
                ["clean", value] => record.clean = value == "true",
                ["width", value] => record.width = value.into(),
                ["below", value] => record.below = value.into(),
                ["interface", value] => record.interface = value.into(),
                ["notice", value] => record.notices.push(value.into()),
                ["file", path, hash] => _ = record.files.insert(path.into(), hash.into()),
                ["set", name, value] => record.variables.push((name.into(), Some(value.into()))),
                ["unset", name] => record.variables.push((name.into(), None)),
                ["crate", path, identity, hash] => record.crates.push((path.into(), identity.into(), hash.into())),
                ["source", hash] => record.sources.push(hash.into()),
                ["place in", path, number, hash] => record.places.push((path.into(), number.parse().ok()?, hash.into())),
                ["expansion", path] => record.expansions.push(path.into()),
                ["observed", kind, name, state] => record.observed.push([kind, name, state].join("\t")),
                ["package", value] => record.package = value.into(),
                ["manifest", value] => record.manifest = value.into(),
                ["macros", value] => record.macros = value != "false",
                _ => return None,
            }
        }
        (version == VERSION).then_some(record)
    }

    pub fn files_same(&self, place: &str) -> bool {
        self.files.iter().all(|(path, old)| hash_file(&there(path, place)).is_ok_and(|now| now == *old))
    }
}

/// Заменяет папку workspace на HERE, если за ней не продолжается имя: /a/repo не должно задеть /a/repo-2.
pub fn here(text: &str, place: &str) -> String {
    swap(text, place, HERE)
}

fn swap(text: &str, from: &str, to: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find(from) {
        let after = &rest[at + from.len()..];
        let whole = !after.starts_with(|c: char| c.is_alphanumeric() || matches!(c, '-' | '_' | '.'));
        result.push_str(&rest[..at]);
        result.push_str(if whole { to } else { from });
        rest = after;
    }
    result + rest
}

/// Обратная замена. Относительный путь rustc считал от папки workspace.
pub fn there(text: &str, place: &str) -> PathBuf {
    Path::new(place).join(text.replace(HERE, place))
}

pub fn contains(bytes: &[u8], text: &str) -> bool {
    memchr::memmem::find(bytes, text.as_bytes()).is_some()
}

/// Хеш имён файлов пакета, а с contents и содержимого: процедурный макрос может прочесть любой, не сказав компилятору.
/// Вложенные пакеты, target и .git не в счёт.
pub fn package(folder: &Path, contents: bool) -> std::io::Result<String> {
    let mut all = Sha256::new();
    for path in package_files(folder)? {
        all.update(path.strip_prefix(folder).unwrap_or(&path).as_os_str().as_encoded_bytes());
        all.update([0]);
        if contents && path.is_file() {
            all.update(Sha256::digest(fs::read(&path)?));
        }
    }
    Ok(hex(&all.finalize()))
}

pub fn package_files(folder: &Path) -> std::io::Result<Vec<PathBuf>> {
    let mut found = Vec::new();
    let mut folders = vec![folder.to_path_buf()];
    while let Some(next) = folders.pop() {
        for entry in fs::read_dir(&next)? {
            let entry = entry?;
            let path = entry.path();
            if entry.file_type()?.is_dir() {
                let skipped = ["target", ".git", "node_modules"].iter().any(|name| entry.file_name() == *name);
                if !skipped && !path.join("Cargo.toml").exists() {
                    folders.push(path);
                }
            } else if entry.file_name() != ".git" {
                // .git в worktree — файл с путём.
                found.push(path);
            }
        }
    }
    found.sort();
    Ok(found)
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

pub fn hash(bytes: &[u8]) -> String {
    hex(&Sha256::digest(bytes))
}

pub fn hash_file(path: &Path) -> std::io::Result<String> {
    fs::read(path).map(|bytes| hash(&bytes))
}

/// Хеш файла результата. С инкрементальным состоянием rustc даёт объектам в библиотеке случайное слово: имя.кусок.СЛОВО.rcgu.o,
/// новое при каждом запуске, и две равные сборки дают разные файлы. Слово есть только в таблице имён архива и в lib.rmeta-link,
/// в программу оно не попадает. Только там оно и заменяется, всё остальное входит в хеш как есть.
fn hash_result(path: &Path) -> std::io::Result<String> {
    let mut bytes = fs::read(path)?;
    if path.extension().is_some_and(|end| end == "rlib") {
        forget_words(&mut bytes);
    }
    Ok(hash(&bytes))
}

/// None — это не архив или он устроен иначе. Тогда хеш берётся от того, что есть, и худшее — лишняя работа.
fn forget_words(bytes: &mut [u8]) -> Option<()> {
    const HEAD: usize = 60;
    let mut at = bytes.starts_with(b"!<arch>\n").then_some(8)?;
    let mut table = 0..0;
    while at + HEAD <= bytes.len() {
        let name = std::str::from_utf8(&bytes[at..at + 16]).ok()?.trim_end().to_string();
        let size: usize = std::str::from_utf8(&bytes[at + 48..at + 58]).ok()?.trim_end().parse().ok()?;
        let body = at + HEAD..(at + HEAD).checked_add(size).filter(|end| *end <= bytes.len())?;
        let long = name.strip_prefix('/').and_then(|offset| offset.parse::<usize>().ok()).and_then(|offset| bytes.get(table.clone())?.get(offset..));
        if name == "//" {
            table = body.clone();
        }
        if name == "//" || name == "lib.rmeta-link/" || long.is_some_and(|text| text.starts_with(b"lib.rmeta-link/")) {
            let ends: Vec<usize> = memchr::memmem::find_iter(&bytes[body.clone()], b".rcgu.o").map(|end| body.start + end).collect();
            for end in ends {
                let start = bytes[body.start..end].iter().rposition(|byte| !byte.is_ascii_alphanumeric())? + body.start;
                if bytes[start] == b'.' {
                    bytes[start + 1..end].fill(b'0');
                }
            }
        }
        at = body.end + size % 2;
    }
    Some(())
}

/// Хеш крейта из заголовка rmeta.
pub fn crate_hash(rmeta: &Path) -> Option<[u8; 16]> {
    let mut header = [0; CRATE_HASH.end];
    fs::File::open(rmeta).ok()?.read_exact(&mut header).ok()?;
    header.starts_with(b"rust\0\0\0").then(|| header[CRATE_HASH].try_into().unwrap())
}

/// Порядок исходников в таблице rmeta. Записи таблицы идут подряд, и в каждой есть хеш файла, поэтому порядок виден по местам хешей.
/// Хеш, которого нет, не попал в таблицу; встреченный дважды оставляет порядок неясным.
pub fn source_order(rmeta: &[u8], hashes: &[String]) -> Option<Vec<String>> {
    let mut found = Vec::new();
    for text in hashes {
        let (_, digits) = text.split_once('=')?;
        let bytes: Vec<u8> = (0..digits.len()).step_by(2).map(|i| u8::from_str_radix(digits.get(i..i + 2)?, 16).ok()).collect::<Option<_>>()?;
        let mut at = memchr::memmem::find_iter(rmeta, &bytes);
        match (at.next(), at.next()) {
            (Some(at), None) => found.push((at, text.clone())),
            (None, _) => {}
            _ => return None,
        }
    }
    found.sort();
    Some(found.into_iter().map(|(_, text)| text).collect())
}

/// Чем загруженный крейт является для зависимого. У крейта workspace, проверенного без генерации кода, это его интерфейс,
/// у остальных крейтов workspace — содержимое файла, у внешних — сам файл. Время файла сохраняется при переносе target.
pub fn identity(path: &Path) -> Option<String> {
    if let Some(record) = path.parent().and_then(Record::load)
        && !record.interface.is_empty()
    {
        return Some(record.interface);
    }
    content(path)
}

/// Содержимое файла, если его записала эта программа и файл с тех пор не менялся, иначе размер и время.
pub fn content(path: &Path) -> Option<String> {
    let now = stamp(path)?;
    let name = path.file_name()?.to_str()?;
    let known = path.parent().map(read_list).unwrap_or_default().into_iter().find(|(file, was, _)| file == name && *was == now);
    Some(known.map(|(.., hash)| hash).unwrap_or(now))
}

pub fn stamp(path: &Path) -> Option<String> {
    let data = fs::metadata(path).ok()?;
    let time = data.modified().ok()?.duration_since(std::time::UNIX_EPOCH).ok()?;
    Some(format!("{}@{}", data.len(), time.as_nanos()))
}

/// Список файлов результата рядом с out: имя, размер и время, хеш содержимого.
pub fn list(out: &Path) -> PathBuf {
    out.with_file_name("sfah.files")
}

pub fn read_list(out: &Path) -> Vec<(String, String, String)> {
    let text = fs::read_to_string(list(out)).unwrap_or_default();
    text.lines().filter_map(|line| line.split('\t').map(String::from).collect::<Vec<_>>().try_into().ok().map(|[name, stamp, hash]: [String; 3]| (name, stamp, hash))).collect()
}

/// Файлы результата, если все на месте и не менялись.
pub fn outputs(out: &Path) -> Option<Vec<(String, String, String)>> {
    let files = read_list(out);
    (!files.is_empty() && files.iter().all(|(name, was, _)| stamp(&out.join(name)).as_ref() == Some(was))).then_some(files)
}

/// known — уже известные хеши: у скопированного файла другое только время.
pub fn write_outputs(out: &Path, names: &[String], known: &[(String, String, String)]) -> std::io::Result<()> {
    let mut text = String::new();
    for name in names {
        let path = out.join(name);
        let stamp = stamp(&path).ok_or(std::io::Error::other("нет файла результата"))?;
        let hash = match known.iter().find(|(file, ..)| file == name) {
            Some((.., hash)) => hash.clone(),
            None => format!("={}", hash_result(&path)?),
        };
        if name.contains(['\t', '\n']) {
            return Err(std::io::Error::other("в имени файла табуляция или перевод строки"));
        }
        text += &format!("{name}\t{stamp}\t{hash}\n");
    }
    write_new(&list(out), text.as_bytes())
}

/// Время, каким файловая система помечает файлы. Linux берёт его из грубых часов, они отстают от точных до 4 мс. С точным временем
/// правка сразу после запуска казалась бы сделанной до него, а поставленный на место файл — новее всего, что записано следом.
pub fn clock() -> std::time::SystemTime {
    #[cfg(target_os = "linux")]
    {
        let mut now = libc::timespec { tv_sec: 0, tv_nsec: 0 };
        // SAFETY: указатель ведёт на структуру на стеке, вызов её только заполняет.
        if unsafe { libc::clock_gettime(libc::CLOCK_REALTIME_COARSE, &mut now) } == 0 {
            return std::time::UNIX_EPOCH + std::time::Duration::new(now.tv_sec as u64, now.tv_nsec as u32);
        }
    }
    std::time::SystemTime::now()
}

/// Деление этих часов, которое наступило уже после вызова. Всё, что записано до вызова, помечено более ранним временем, всё, что после
/// возврата, — не более ранним. Ждать надо от точного времени: файлу, время которого недавно спрашивали, ядро (с 6.13) ставит точное,
/// и оно бывает новее деления, о котором грубые часы сообщат следом.
pub fn next_tick() -> std::time::SystemTime {
    let before = std::time::SystemTime::now();
    loop {
        let now = clock();
        if now > before {
            return now;
        }
        std::thread::sleep(std::time::Duration::from_micros(500));
    }
}

/// Новый файл вместо старого, а не запись в старый: на него может вести жёсткая ссылка из другого worktree.
pub fn write_new(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let temporary = path.with_extension(format!("sfah-{}", std::process::id()));
    fs::write(&temporary, bytes)?;
    fs::rename(&temporary, path)
}
