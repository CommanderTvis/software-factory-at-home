//! Поставщики учётных данных: отдельные программы, у которых NuGet спрашивает пароль, когда источник просит войти.
//!
//! Ищутся там же, где их ищет NuGet, и разговор тот же: JSON по строке на сообщение, протокол 2.0.0.
//! Ответ поставщика никуда не пишется, и в сообщения об ошибках его текст не попадает.

use super::config::Credentials;
use serde_json::{Value, json};
use std::io::{BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::Mutex;
use std::sync::mpsc::{Receiver, RecvTimeoutError, channel};
use std::time::{Duration, Instant};

const PROTOCOL: &str = "2.0.0";
const CLIENT: &str = "7.0.0";
const TIMEOUT: Duration = Duration::from_secs(30);
const FAREWELL: Duration = Duration::from_secs(2);

/// NuGet держит включённым одного поставщика за раз: они пишут в общий кэш входа.
static ONE: Mutex<()> = Mutex::new(());

#[derive(Debug, PartialEq)]
struct Plugin {
    path: PathBuf,
    /// Обычную сборку запускает `dotnet`, инструмент .NET запускается сам.
    needs_host: bool,
}

fn variable(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|it| !it.is_empty())
}

fn seconds(name: &str) -> Duration {
    let value = variable(name).and_then(|it| it.parse().ok());
    value
        .filter(|it| *it > 0)
        .map_or(TIMEOUT, Duration::from_secs)
}

fn is_tool(path: &Path) -> bool {
    let name = path
        .file_name()
        .and_then(|it| it.to_str())
        .unwrap_or_default();
    if !name.starts_with("nuget-plugin-") {
        return false;
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::metadata(path).is_ok_and(|it| it.is_file() && it.permissions().mode() & 0o111 != 0)
    }
    #[cfg(not(unix))]
    {
        let extension = path
            .extension()
            .and_then(|it| it.to_str())
            .unwrap_or_default();
        extension.eq_ignore_ascii_case("exe") || extension.eq_ignore_ascii_case("bat")
    }
}

fn children(folder: &Path) -> Vec<PathBuf> {
    let entries = std::fs::read_dir(folder).into_iter().flatten().flatten();
    entries.map(|it| it.path()).collect()
}

fn tools(folder: &Path) -> impl Iterator<Item = Plugin> {
    let found = children(folder).into_iter().filter(|it| is_tool(it));
    found.map(|path| Plugin {
        path,
        needs_host: false,
    })
}

fn split(paths: &str) -> impl Iterator<Item = PathBuf> {
    std::env::split_paths(paths).filter(|it| !it.as_os_str().is_empty())
}

/// Порядок NuGet: `NUGET_NETCORE_PLUGIN_PATHS`, иначе `NUGET_PLUGIN_PATHS`, иначе папка пользователя и `PATH`.
fn discover(core: Option<&str>, any: Option<&str>, home: Option<&Path>, path: &str) -> Vec<Plugin> {
    let hosted = |path| Plugin {
        path,
        needs_host: true,
    };
    if let Some(paths) = core {
        return split(paths).map(hosted).collect();
    }
    let mut found = Vec::new();
    if let Some(paths) = any {
        for path in split(paths) {
            if path.is_dir() {
                found.extend(tools(&path));
            } else if path.is_file() {
                let needs_host = !is_tool(&path);
                found.push(Plugin { path, needs_host });
            }
        }
        return found;
    }
    if let Some(home) = home {
        for folder in children(&home.join(".nuget/plugins/netcore")) {
            let mut name = folder.file_name().unwrap_or_default().to_os_string();
            name.push(".dll");
            let path = folder.join(name);
            if path.is_file() {
                found.push(hosted(path));
            }
        }
    }
    for folder in split(path) {
        found.extend(tools(&folder));
    }
    found
}

/// Спрашивает поставщиков по очереди. `None` — ни один не знает этого источника.
pub fn ask(source: &str, is_retry: bool) -> Result<Option<Credentials>, String> {
    let plugins = discover(
        variable("NUGET_NETCORE_PLUGIN_PATHS").as_deref(),
        variable("NUGET_PLUGIN_PATHS").as_deref(),
        std::env::home_dir().as_deref(),
        &variable("PATH").unwrap_or_default(),
    );
    let _one = ONE.lock().unwrap_or_else(|it| it.into_inner());
    for plugin in plugins {
        let answer = Conversation::start(&plugin).and_then(|mut it| it.ask(source, is_retry));
        let answer = answer
            .map_err(|error| format!("credential provider {}: {error}", plugin.path.display()))?;
        if answer.is_some() {
            return Ok(answer);
        }
    }
    Ok(None)
}

struct Conversation {
    child: Option<Child>,
    input: Option<ChildStdin>,
    lines: Receiver<Value>,
    count: usize,
}

impl Drop for Conversation {
    /// Закрытый вход и `Close` велят поставщику выйти; кто не вышел сам, того останавливаем, но ждать его здесь незачем.
    fn drop(&mut self) {
        let _ = self.send("Request", "Close", None, None);
        self.input = None;
        if let Some(mut child) = self.child.take() {
            std::thread::spawn(move || {
                let end = Instant::now() + FAREWELL;
                while Instant::now() < end {
                    if !matches!(child.try_wait(), Ok(None)) {
                        return;
                    }
                    std::thread::sleep(Duration::from_millis(20));
                }
                let _ = child.kill();
                let _ = child.wait();
            });
        }
    }
}

fn is_success(payload: &Value) -> bool {
    payload["ResponseCode"] == "Success"
}

impl Conversation {
    fn start(plugin: &Plugin) -> Result<Self, String> {
        let mut command = if plugin.needs_host {
            let host = variable("DOTNET_HOST_PATH").unwrap_or_else(|| "dotnet".to_string());
            let mut command = Command::new(host);
            command.arg(&plugin.path);
            command
        } else {
            Command::new(&plugin.path)
        };
        command
            .arg("-Plugin")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped());
        let mut child = command.spawn().map_err(|error| error.to_string())?;
        let input = child.stdin.take();
        let output = child.stdout.take().ok_or("no output")?;
        let (sender, lines) = channel();
        std::thread::spawn(move || {
            // Непонятная строка обрывает разговор: молча пропустить её нельзя, показать тоже.
            for line in BufReader::new(output).lines() {
                let Ok(line) = line else { return };
                let Ok(message) = serde_json::from_str(line.trim_start_matches('\u{feff}')) else {
                    return;
                };
                if sender.send(message).is_err() {
                    return;
                }
            }
        });
        let mut conversation = Self {
            child: Some(child),
            input,
            lines,
            count: 0,
        };
        conversation.shake_hands()?;
        Ok(conversation)
    }

    /// `id` — на какой запрос это ответ; у запроса номер новый. Возвращает номер.
    fn send(
        &mut self,
        kind: &str,
        method: &str,
        id: Option<&str>,
        payload: Option<Value>,
    ) -> Result<String, String> {
        self.count += 1;
        let id = id.map_or_else(
            || {
                let process = std::process::id();
                format!("{process:08x}-0000-4000-8000-{:012x}", self.count)
            },
            str::to_string,
        );
        let mut message = json!({ "RequestId": id, "Type": kind, "Method": method });
        if let Some(payload) = payload {
            message["Payload"] = payload;
        }
        let input = self.input.as_mut().ok_or("conversation ended")?;
        let written = writeln!(input, "{message}").and_then(|()| input.flush());
        written.map_err(|_| "not listening".to_string())?;
        Ok(id)
    }

    /// Следующее сообщение, на которое должен смотреть вызвавший: запросы поставщика обслуживаются здесь.
    fn next(&mut self, end: Instant) -> Result<Value, String> {
        let left = end.saturating_duration_since(Instant::now());
        let message = match self.lines.recv_timeout(left) {
            Ok(message) => message,
            Err(RecvTimeoutError::Timeout) => return Err("timed out".to_string()),
            Err(RecvTimeoutError::Disconnected) => return Err("closed connection".to_string()),
        };
        if message["Type"] == "Request" && message["Method"] == "Log" {
            let id = message["RequestId"].as_str().unwrap_or_default();
            let success = json!({ "ResponseCode": "Success" });
            self.send("Response", "Log", Some(id), Some(success))?;
        }
        Ok(message)
    }

    /// Обе стороны здороваются сами и отвечают на приветствие другой.
    fn shake_hands(&mut self) -> Result<(), String> {
        let end = Instant::now() + seconds("NUGET_PLUGIN_HANDSHAKE_TIMEOUT_IN_SECONDS");
        let greeting = json!({ "ProtocolVersion": PROTOCOL, "MinimumProtocolVersion": "1.0.0" });
        let id = self.send("Request", "Handshake", None, Some(greeting))?;
        let (mut is_answered, mut has_greeted) = (false, false);
        while !(is_answered && has_greeted) {
            let message = self.next(end)?;
            if message["Method"] != "Handshake" {
                continue;
            }
            // Версия 1.0.0 не умеет отвечать без адреса источника, и NuGet с ней пароль не получает.
            if message["Type"] == "Request" {
                let is_known = message["Payload"]["ProtocolVersion"] == PROTOCOL;
                let answer = if is_known {
                    json!({ "ResponseCode": "Success", "ProtocolVersion": PROTOCOL })
                } else {
                    json!({ "ResponseCode": "Error" })
                };
                let other = message["RequestId"]
                    .as_str()
                    .unwrap_or_default()
                    .to_string();
                self.send("Response", "Handshake", Some(&other), Some(answer))?;
                if !is_known {
                    return Err("unsupported protocol version".to_string());
                }
                has_greeted = true;
            } else if message["RequestId"] == id.as_str() {
                let payload = &message["Payload"];
                if !is_success(payload) || payload["ProtocolVersion"] != PROTOCOL {
                    return Err("unsupported protocol version".to_string());
                }
                is_answered = true;
            }
        }
        Ok(())
    }

    fn request(&mut self, method: &str, payload: Value) -> Result<Value, String> {
        let patience = seconds("NUGET_PLUGIN_REQUEST_TIMEOUT_IN_SECONDS");
        let id = self.send("Request", method, None, Some(payload))?;
        let mut end = Instant::now() + patience;
        loop {
            let mut message = self.next(end)?;
            if message["RequestId"] != id.as_str() {
                continue;
            }
            match message["Type"].as_str() {
                Some("Response") => return Ok(message["Payload"].take()),
                Some("Progress") => end = Instant::now() + patience,
                _ => return Err(format!("refused {method}")),
            }
        }
    }

    fn ask(&mut self, source: &str, is_retry: bool) -> Result<Option<Credentials>, String> {
        let process = json!({ "ProcessId": std::process::id() });
        self.request("MonitorNuGetProcessExit", process)?;
        let patience = seconds("NUGET_PLUGIN_REQUEST_TIMEOUT_IN_SECONDS").as_secs();
        let (hours, minutes) = (patience / 3600, patience / 60 % 60);
        let hello = json!({
            "ClientVersion": CLIENT,
            "Culture": "en-US",
            "RequestTimeout": format!("{hours:02}:{minutes:02}:{:02}", patience % 60),
        });
        if !is_success(&self.request("Initialize", hello)?) {
            return Err("failed to start".to_string());
        }
        let claims = self.request("GetOperationClaims", json!({}))?;
        let mut claims = claims["Claims"].as_array().into_iter().flatten();
        if !claims.any(|it| it == "Authentication") {
            return Ok(None);
        }
        self.request("SetLogLevel", json!({ "LogLevel": "Minimal" }))?;
        let question = json!({
            "Uri": source,
            "IsRetry": is_retry,
            "IsNonInteractive": true,
            "CanShowDialog": true,
        });
        let answer = self.request("GetAuthenticationCredentials", question)?;
        credentials(&answer)
    }
}

fn credentials(answer: &Value) -> Result<Option<Credentials>, String> {
    let text = |name: &str| answer[name].as_str().unwrap_or_default().to_string();
    let (user, password) = (text("Username"), text("Password"));
    let is_empty = user.trim().is_empty() && password.trim().is_empty();
    let kinds = answer["AuthenticationTypes"].as_array();
    if !is_success(answer) || is_empty || kinds.is_some_and(Vec::is_empty) {
        return Ok(None);
    }
    let is_basic = |kind: &Value| {
        kind.as_str()
            .is_some_and(|it| it.eq_ignore_ascii_case("basic"))
    };
    if kinds.is_some_and(|kinds| !kinds.iter().any(is_basic)) {
        return Err("authentication is not basic".to_string());
    }
    Ok(Some(Credentials { user, password }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plugins_are_found_where_nuget_looks() {
        let root = std::env::temp_dir().join(format!("sfah-plugins-{}", std::process::id()));
        let own = root.join(".nuget/plugins/netcore/Feed");
        std::fs::create_dir_all(&own).unwrap();
        std::fs::create_dir_all(root.join(".nuget/plugins/netcore/Empty")).unwrap();
        std::fs::write(own.join("Feed.dll"), "").unwrap();
        let found = discover(None, None, Some(&root), "");
        let expected = Plugin {
            path: own.join("Feed.dll"),
            needs_host: true,
        };
        assert_eq!(found, [expected]);
        // Переменная отменяет папку пользователя.
        let found = discover(Some("/a.dll"), Some("/b"), Some(&root), "");
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].path, Path::new("/a.dll"));
        assert!(discover(None, Some("/nowhere"), Some(&root), "").is_empty());
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn answers_are_read_as_nuget_reads_them() {
        let ask = |answer: Value| credentials(&answer);
        let full = json!({ "ResponseCode": "Success", "Username": "u", "Password": "p" });
        assert_eq!(ask(full).unwrap().unwrap().password, "p");
        assert!(
            ask(json!({ "ResponseCode": "NotFound" }))
                .unwrap()
                .is_none()
        );
        let none = json!({ "ResponseCode": "Success", "Username": "u", "AuthenticationTypes": [] });
        assert!(ask(none).unwrap().is_none());
        let ntlm = json!({ "ResponseCode": "Success", "Username": "u", "Password": "p", "AuthenticationTypes": ["ntlm"] });
        assert!(ask(ntlm).is_err());
    }
}
