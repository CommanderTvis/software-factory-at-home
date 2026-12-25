use std::fs::{self, Permissions};
use std::io::{self, Read, Write};
use std::os::unix::fs::PermissionsExt;
use std::time::Duration;

use interprocess::ConnectWaitMode;
use interprocess::local_socket::traits::{Listener as _, Stream as _};
use interprocess::local_socket::{
    self, ConnectOptions, GenericFilePath, ListenerOptions, Name, ToFsName,
};

pub struct Stream(local_socket::Stream);

fn name(endpoint: &str) -> io::Result<Name<'_>> {
    endpoint.to_fs_name::<GenericFilePath>()
}

pub fn connect(endpoint: &str, timeout: Duration) -> io::Result<Stream> {
    ConnectOptions::new()
        .name(name(endpoint)?)
        .wait_mode(ConnectWaitMode::Timeout(timeout))
        .connect_sync()
        .map(Stream)
}

impl Stream {
    /// Сколько ждать очередных данных.
    pub fn limit_reads(&mut self, timeout: Duration) {
        let _ = self.0.set_recv_timeout(Some(timeout));
    }

    /// Сколько ждать, пока собеседник освободит место для очередных данных.
    pub fn limit_writes(&mut self, timeout: Duration) {
        let _ = self.0.set_send_timeout(Some(timeout));
    }
}

impl Read for Stream {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.0.read(buffer)
    }
}

impl Write for Stream {
    fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
        self.0.write(buffer)
    }

    fn flush(&mut self) -> io::Result<()> {
        self.0.flush()
    }
}

pub struct Listener(local_socket::Listener);

impl Listener {
    /// Сокет доступен только пользователю.
    pub fn bind(endpoint: &str) -> io::Result<Self> {
        let listener = ListenerOptions::new().name(name(endpoint)?).create_sync()?;
        fs::set_permissions(endpoint, Permissions::from_mode(0o600))?;
        Ok(Self(listener))
    }

    pub fn accept(&mut self) -> io::Result<Stream> {
        self.0.accept().map(Stream)
    }
}
