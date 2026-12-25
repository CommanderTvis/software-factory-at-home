//! Кадры, которыми обмениваются CLI, демон и воркеры: длина (4 байта, little-endian) и JSON.

use std::io::{self, Read, Write};

use serde::{Deserialize, Serialize};

const MAX_LENGTH: usize = 256 * 1024 * 1024;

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
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Response {
    pub exit_code: i32,
    pub output: String,
    /// Запрос не выполнен. Подмена компилятора в этом случае запускает стоковый.
    pub error: Option<String>,
    pub from_cache: bool,
    pub cache_mismatch: bool,
    pub projects: u32,
    pub cached_projects: u32,
    pub milliseconds: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stats: Option<Stats>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub daemon: Option<DaemonStatus>,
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
    pub managed_bytes: u64,
    pub working_set_bytes: u64,
    pub tree_hits: u64,
    pub tree_misses: u64,
    pub metadata_hits: u64,
    pub metadata_misses: u64,
    pub result_hits: u64,
    pub result_misses: u64,
    pub mismatches: u64,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DaemonStatus {
    pub pid: u32,
    pub memory_budget: u64,
    pub workers: Vec<WorkerStatus>,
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
    let mut header = [0; 4];
    stream.read_exact(&mut header)?;
    let length = u32::from_le_bytes(header) as usize;
    if length > MAX_LENGTH {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            format!("длина кадра {length}"),
        ));
    }
    let mut body = vec![0; length];
    stream.read_exact(&mut body)?;
    Ok(serde_json::from_slice(&body)?)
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
    }
}
