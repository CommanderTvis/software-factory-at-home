//! Канал между CLI, демоном и воркерами: Unix-сокет на macOS и Linux, именованный канал на Windows.
//! Интерфейс и пределы ожидания у обоих одинаковы.

#[cfg(unix)]
#[path = "channel/unix.rs"]
mod system;
#[cfg(windows)]
#[path = "channel/windows.rs"]
mod system;

pub use system::{Listener, Stream, connect};
