//! Кадры, которыми обмениваются CLI, демон и воркеры: длина (4 байта, little-endian) и JSON.

use std::collections::BTreeMap;
use std::io::{self, Read, Write};

use serde::{Deserialize, Serialize};

const MAX_LENGTH: u64 = 256 * 1024 * 1024;

/// Предел для запроса. Аргументы csc почти всегда приходят файлом ответов, а длинную команду не пропустит и сама ОС.
pub const MAX_REQUEST: u64 = 16 * 1024 * 1024;

/// Воркер, который должен выполнить запрос. Команду знает адаптер языка в CLI, демон только запускает её.
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WorkerSpec {
    /// Одинаковый идентификатор означает один и тот же процесс.
    pub id: String,
    pub program: String,
    pub args: Vec<String>,
}

/// Запрос к демону. Поля компиляции демон передаёт воркеру без изменений.
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Request {
    pub op: String,
    /// Номер, по которому демон отменяет начатый запрос: `op: "cancel"` с тем же номером.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub worker: Option<WorkerSpec>,
    pub args: Vec<String>,
    pub cwd: String,
    pub root: String,
    pub no_cache: bool,
    pub verbose: bool,
    pub temp_dir: String,
    pub lib_dir: Option<String>,
    pub target: String,
    pub configuration: String,
    /// Окружение клиента, если от него зависит ответ: у воркера оно от того, кто запустил демон.
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub env: BTreeMap<String, String>,
    /// Первые ошибки важнее полного списка.
    pub hasty: bool,
    /// Для `build`: свойства проекта, окружение того, кто просит, и программа, которую цели вызовут вместо `csc`.
    pub properties: BTreeMap<String, String>,
    pub environment: BTreeMap<String, String>,
    pub compiler: String,
    pub no_restore: bool,
    /// Подробность вывода `dotnet build`, `minimal` или `quiet`, и нужен ли в конце итог. Пусто: такой вывод не нужен.
    pub verbosity: String,
    pub summary: bool,
}

/// Чего ждёт запрос. Демон повторяет это, пока ответа нет: клиент видит, что демон жив,
/// а демон по неудачной записи узнаёт, что клиента больше нет.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Stage {
    Queued,
    Starting,
    Running,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Response {
    /// Задано у промежуточных кадров. Ответ — первый кадр без этого поля.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stage: Option<Stage>,
    pub exit_code: i32,
    pub output: String,
    /// Запрос не выполнен. Подмена компилятора в этом случае запускает стоковый.
    pub error: Option<String>,
    pub from_cache: bool,
    pub cache_mismatch: bool,
    /// Компилятор отказал, не назвав причины. Бывает, когда испорчено состояние самого процесса.
    pub unexplained: bool,
    /// Это только первые ошибки, в других файлах могут быть ещё.
    pub incomplete: bool,
    pub projects: u32,
    pub cached_projects: u32,
    pub milliseconds: f64,
    /// Движок сборки отказался, и собирать должен стоковый MSBuild.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub refusal: Option<String>,
    /// Вывод сборки целиком, как у команды `dotnet`, если его просили.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub console: String,
    /// Что сделал движок сборки и почему.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub work: String,
    /// Проекты, на которых упал помощник воркера. Сам воркер при этом жив.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub lost: Vec<String>,
    /// Проекты, которые MSBuild не смог подготовить, и зависящие от них.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub skipped: Vec<SkippedProject>,
    /// MSBuild не смог подготовить часть или все проекты.
    pub prepare_failed: bool,
    /// Сообщения об ошибках MSBuild, не отнесённые к одному проекту.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub prepare_errors: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stats: Option<Stats>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub daemon: Option<DaemonStatus>,
}

/// Проект, который не удалось проверить из-за ошибки подготовки в MSBuild.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SkippedProject {
    pub project: String,
    pub reason: String,
}

impl Response {
    pub fn failure(error: impl Into<String>) -> Self {
        Self {
            exit_code: 1,
            error: Some(error.into()),
            ..Self::default()
        }
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Stats {
    /// Занятые ядра вместе с MSBuild и стоковым `csc`.
    pub busy_cores: f64,
    /// Сколько проектов ждёт ядер.
    pub waiting_projects: u64,
    pub managed_bytes: u64,
    pub working_set_bytes: u64,
    pub tree_hits: u64,
    pub tree_misses: u64,
    pub metadata_hits: u64,
    pub metadata_misses: u64,
    pub result_hits: u64,
    pub result_misses: u64,
    pub mismatches: u64,
    pub roots: u64,
    pub root_users: u64,
    pub root_checks: u64,
    pub full_checks: BTreeMap<String, u64>,
    /// Воркер скомпилирован заранее и работает без JIT.
    pub is_native: bool,
    /// Компиляции, которые такой воркер отдал помощнику со средой выполнения, по причинам.
    pub helped: BTreeMap<String, u64>,
    /// Движок сборки скомпилирован заранее.
    pub is_engine_native: bool,
    /// Для чего ему понадобилась среда выполнения.
    pub engine_helped: BTreeMap<String, u64>,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DaemonStatus {
    pub pid: u32,
    pub uptime_seconds: u64,
    pub memory_budget: u64,
    /// Память всех воркеров по последнему замеру.
    pub memory_used: u64,
    /// Давление памяти в системе: `normal`, `warning` или `critical`. Меняется только на macOS.
    pub memory_pressure: String,
    /// Память выше бюджета или давление критическое: новые запросы ждут завершения начатых.
    pub over_budget: bool,
    /// Сколько фоновых компиляций идёт одновременно.
    pub slots: usize,
    pub running: usize,
    pub queued: usize,
    pub queued_checks: usize,
    pub workers: Vec<WorkerStatus>,
    pub worktrees: Vec<WorktreeStatus>,
}

/// Работа одного worktree с момента запуска демона.
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct WorktreeStatus {
    pub root: String,
    pub running: usize,
    pub queued: usize,
    pub requests: u64,
    pub projects: u64,
    pub cached_projects: u64,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct WorkerStatus {
    pub id: String,
    pub pid: u32,
    pub active: usize,
    pub stats: Stats,
}

pub fn write<T: Serialize>(stream: &mut impl Write, message: &T) -> io::Result<()> {
    let body = serde_json::to_vec(message)?;
    let length = u32::try_from(body.len()).map_err(|_| io::ErrorKind::InvalidInput)?;
    // Одна запись: заголовок отдельно от тела дал бы лишнее переключение контекста.
    let mut frame = Vec::with_capacity(body.len() + 4);
    frame.extend_from_slice(&length.to_le_bytes());
    frame.extend_from_slice(&body);
    stream.write_all(&frame)?;
    stream.flush()
}

pub fn read<T: for<'a> Deserialize<'a>>(stream: &mut impl Read) -> io::Result<T> {
    read_limited(stream, MAX_LENGTH)
}

pub fn read_limited<T: for<'a> Deserialize<'a>>(
    stream: &mut impl Read,
    limit: u64,
) -> io::Result<T> {
    let mut header = [0; 4];
    stream.read_exact(&mut header)?;
    let length = u64::from(u32::from_le_bytes(header));
    if length > limit {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("frame length {length}"),
        ));
    }
    // Память выделяется по мере чтения: одному заголовку с большой длиной верить нельзя.
    let mut body = Vec::new();
    if stream.take(length).read_to_end(&mut body)? as u64 != length {
        return Err(io::ErrorKind::UnexpectedEof.into());
    }
    // Свой вид ошибки: serde сообщает о неполном JSON так же, как система об оборванном соединении.
    serde_json::from_slice(&body).map_err(|error| io::Error::new(io::ErrorKind::InvalidData, error))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_round_trips() {
        let request = Request {
            op: "compile".into(),
            args: vec!["/out:приложение.dll".into()],
            ..Request::default()
        };
        let mut buffer = Vec::new();
        write(&mut buffer, &request).unwrap();
        let back: Request = read(&mut buffer.as_slice()).unwrap();
        assert_eq!((back.op, back.args), (request.op, request.args));
    }

    #[test]
    fn rejects_oversized_and_truncated_frames() {
        assert!(read::<Request>(&mut u32::MAX.to_le_bytes().as_slice()).is_err());
        assert!(read::<Request>(&mut [5, 0, 0, 0, b'{'].as_slice()).is_err());
        let request = [&2_u32.to_le_bytes()[..], b"{}"].concat();
        assert!(read_limited::<Request>(&mut request.as_slice(), 2).is_ok());
        assert!(read_limited::<Request>(&mut request.as_slice(), 1).is_err());
    }
}
