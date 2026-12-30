//! Именованный канал напрямую через Windows: interprocess не умеет ограничивать на нём ожидание.
//! Имена каналов общие для всех пользователей машины, поэтому канал создаётся с правами только для своего пользователя,
//! а клиент сначала узнаёт, кому канал принадлежит, и лишь потом что-то в него пишет.

use std::ffi::c_void;
use std::io::{self, Read, Write};
use std::mem::{replace, size_of, zeroed};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{
    ERROR_BROKEN_PIPE, ERROR_IO_PENDING, ERROR_NO_DATA, ERROR_OPERATION_ABORTED, ERROR_PIPE_BUSY,
    ERROR_PIPE_CONNECTED, ERROR_PIPE_NOT_CONNECTED, GENERIC_READ, GENERIC_WRITE, HANDLE,
    INVALID_HANDLE_VALUE, LocalFree, WAIT_OBJECT_0,
};
use windows_sys::Win32::Security::Authorization::{
    ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW, GetSecurityInfo,
    SDDL_REVISION_1, SE_KERNEL_OBJECT,
};
use windows_sys::Win32::Security::{
    EqualSid, GetTokenInformation, OWNER_SECURITY_INFORMATION, PSID, SECURITY_ATTRIBUTES,
    TOKEN_INFORMATION_CLASS, TOKEN_QUERY, TokenOwner, TokenUser,
};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, OPEN_EXISTING,
    PIPE_ACCESS_DUPLEX, ReadFile, SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT, WriteFile,
};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows_sys::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS,
    PIPE_TYPE_BYTE, PIPE_UNLIMITED_INSTANCES, PIPE_WAIT, WaitNamedPipeW,
};
use windows_sys::Win32::System::Threading::{
    CreateEventW, GetCurrentProcess, INFINITE, OpenProcessToken, WaitForSingleObject,
};

/// Буфер канала и наибольшая запись за раз: предел ожидания относится к каждой такой части.
const BUFFER: u32 = 64 * 1024;

pub struct Stream {
    pipe: OwnedHandle,
    /// Конец текущей операции. Операции одного соединения не пересекаются, поэтому событие одно.
    finished: OwnedHandle,
    read_limit: u32,
    write_limit: u32,
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

fn path(endpoint: &str) -> Vec<u16> {
    wide(&format!(r"\\.\pipe\{endpoint}"))
}

/// Ноль и `INFINITE` Windows понимает по-своему, обычный предел ими стать не должен.
fn milliseconds(limit: Duration) -> u32 {
    u32::try_from(limit.as_nanos().div_ceil(1_000_000))
        .unwrap_or(u32::MAX)
        .clamp(1, INFINITE - 1)
}

fn is(error: &io::Error, codes: &[u32]) -> bool {
    error
        .raw_os_error()
        .is_some_and(|code| codes.contains(&code.cast_unsigned()))
}

fn owned(handle: HANDLE) -> io::Result<OwnedHandle> {
    if handle.is_null() || handle == INVALID_HANDLE_VALUE {
        return Err(io::Error::last_os_error());
    }
    // SAFETY: дескриптор только что создан и больше никому не принадлежит.
    Ok(unsafe { OwnedHandle::from_raw_handle(handle) })
}

/// Соединяется с каналом своего пользователя. Чужой канал — ошибка `PermissionDenied`.
pub fn connect(endpoint: &str, timeout: Duration) -> io::Result<Stream> {
    let path = path(endpoint);
    let started = Instant::now();
    loop {
        // SAFETY: строка оканчивается нулём и живёт до конца вызова.
        let pipe = owned(unsafe {
            CreateFileW(
                path.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                null(),
                OPEN_EXISTING,
                // Хозяин чужого канала узнает, кто к нему обратился, но действовать от его имени не сможет.
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                null_mut(),
            )
        });
        match pipe {
            Ok(pipe) => {
                check_owner(&pipe)?;
                return Stream::new(pipe);
            }
            Err(error) if !is(&error, &[ERROR_PIPE_BUSY]) => return Err(error),
            Err(_) => {}
        }
        let left = timeout.saturating_sub(started.elapsed());
        if left.is_zero() {
            return Err(io::ErrorKind::TimedOut.into());
        }
        // SAFETY: то же, что выше.
        if unsafe { WaitNamedPipeW(path.as_ptr(), milliseconds(left)) } == 0 {
            return Err(io::Error::last_os_error());
        }
    }
}

impl Stream {
    fn new(pipe: OwnedHandle) -> io::Result<Self> {
        Ok(Self {
            pipe,
            // SAFETY: все указатели пустые.
            finished: owned(unsafe { CreateEventW(null(), 1, 0, null()) })?,
            read_limit: INFINITE,
            write_limit: INFINITE,
        })
    }

    /// Сколько ждать очередных данных.
    pub fn limit_reads(&mut self, timeout: Duration) {
        self.read_limit = milliseconds(timeout);
    }

    /// Сколько ждать, пока собеседник освободит место для очередных данных.
    pub fn limit_writes(&mut self, timeout: Duration) {
        self.write_limit = milliseconds(timeout);
    }

    /// Начинает операцию и ждёт её конца не дольше `limit`.
    fn transfer(
        &self,
        limit: u32,
        start: impl FnOnce(HANDLE, *mut OVERLAPPED) -> i32,
    ) -> io::Result<usize> {
        let (pipe, finished) = (self.pipe.as_raw_handle(), self.finished.as_raw_handle());
        // SAFETY: `overlapped` и буфер операции живут до её конца: и удачной, и отменённой операции функция дожидается.
        unsafe {
            let mut overlapped: OVERLAPPED = zeroed();
            overlapped.hEvent = finished;
            let overlapped = &raw mut overlapped;
            let mut late = false;
            if start(pipe, overlapped) == 0 {
                let error = io::Error::last_os_error();
                if !is(&error, &[ERROR_IO_PENDING]) {
                    return Err(error);
                }
                if WaitForSingleObject(finished, limit) != WAIT_OBJECT_0 {
                    late = true;
                    CancelIoEx(pipe, overlapped);
                }
            }
            let mut count = 0;
            if GetOverlappedResult(pipe, overlapped, &raw mut count, 1) != 0 {
                return Ok(count as usize);
            }
            let error = io::Error::last_os_error();
            Err(if late && is(&error, &[ERROR_OPERATION_ABORTED]) {
                io::ErrorKind::TimedOut.into()
            } else {
                error
            })
        }
    }
}

impl Read for Stream {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        if buffer.is_empty() {
            return Ok(0);
        }
        let length = u32::try_from(buffer.len()).unwrap_or(u32::MAX);
        let result = self.transfer(self.read_limit, |pipe, overlapped| {
            // SAFETY: длина не больше длины буфера, остальное обещает `transfer`.
            unsafe { ReadFile(pipe, buffer.as_mut_ptr(), length, null_mut(), overlapped) }
        });
        match result {
            // Собеседник закрыл канал: у сокета это конец данных.
            Err(error) if is(&error, &[ERROR_BROKEN_PIPE, ERROR_PIPE_NOT_CONNECTED]) => Ok(0),
            result => result,
        }
    }
}

impl Write for Stream {
    fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
        // Пустая запись дошла бы до собеседника как конец данных.
        if buffer.is_empty() {
            return Ok(0);
        }
        let length = u32::try_from(buffer.len()).map_or(BUFFER, |length| length.min(BUFFER));
        self.transfer(self.write_limit, |pipe, overlapped| {
            // SAFETY: длина не больше длины буфера, остальное обещает `transfer`.
            unsafe { WriteFile(pipe, buffer.as_ptr(), length, null_mut(), overlapped) }
        })
        .map_err(|error| {
            if is(&error, &[ERROR_PIPE_NOT_CONNECTED]) {
                io::ErrorKind::BrokenPipe.into()
            } else {
                error
            }
        })
    }

    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

pub struct Listener {
    path: Vec<u16>,
    rights: Local,
    /// Экземпляр канала, к которому подключится следующий клиент.
    waiting: Stream,
}

impl Listener {
    /// Создаёт канал, доступный только пользователю. Если канал с таким именем уже кто-то создал, это ошибка.
    pub fn bind(endpoint: &str) -> io::Result<Self> {
        let (path, rights) = (path(endpoint), only_user()?);
        let waiting = instance(&path, &rights, FILE_FLAG_FIRST_PIPE_INSTANCE)?;
        Ok(Self {
            path,
            rights,
            waiting,
        })
    }

    pub fn accept(&mut self) -> io::Result<Stream> {
        let connected = self.waiting.transfer(INFINITE, |pipe, overlapped| {
            // SAFETY: всё нужное обещает `transfer`.
            unsafe { ConnectNamedPipe(pipe, overlapped) }
        });
        if let Err(error) = connected
            // Клиент успел подключиться раньше этого вызова, а возможно, и уйти.
            && !is(&error, &[ERROR_PIPE_CONNECTED, ERROR_NO_DATA])
        {
            return Err(error);
        }
        // Следующий экземпляр появляется раньше, чем закроется этот: без экземпляров канала не существует.
        let next = instance(&self.path, &self.rights, 0)?;
        Ok(replace(&mut self.waiting, next))
    }
}

fn instance(path: &[u16], rights: &Local, flags: u32) -> io::Result<Stream> {
    let attributes = SECURITY_ATTRIBUTES {
        nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: rights.0,
        bInheritHandle: 0,
    };
    // SAFETY: строка оканчивается нулём, `attributes` и описание прав живут до конца вызова.
    let pipe = owned(unsafe {
        CreateNamedPipeW(
            path.as_ptr(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | flags,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
            PIPE_UNLIMITED_INSTANCES,
            BUFFER,
            BUFFER,
            0,
            &raw const attributes,
        )
    })?;
    Stream::new(pipe)
}

/// Память, которую выделила Windows и должен освободить получатель.
struct Local(*mut c_void);

impl Drop for Local {
    fn drop(&mut self) {
        // SAFETY: указатель получен от функции, которая велит освобождать его так.
        unsafe { LocalFree(self.0) };
    }
}

/// Чьим именем работает процесс: SID из его токена. Он лежит в том же буфере, что и указатель на него,
/// поэтому буфер в куче: при перемещении `Identity` адрес не меняется.
struct Identity(Box<[u64; 32]>);

impl Identity {
    fn read(class: TOKEN_INFORMATION_CLASS) -> io::Result<Self> {
        let mut buffer = Box::new([0_u64; 32]);
        let mut token = null_mut();
        // SAFETY: псевдодескриптор процесса закрывать не нужно, токен закроет `owned`.
        if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &raw mut token) } == 0 {
            return Err(io::Error::last_os_error());
        }
        let token = owned(token)?;
        let mut length = 0;
        // SAFETY: буфер выровнен под указатель, его размер передан.
        let read = unsafe {
            GetTokenInformation(
                token.as_raw_handle(),
                class,
                buffer.as_mut_ptr().cast(),
                size_of::<[u64; 32]>() as u32,
                &raw mut length,
            )
        };
        if read == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(Self(buffer))
    }

    fn sid(&self) -> PSID {
        // SAFETY: и `TOKEN_USER`, и `TOKEN_OWNER` начинаются с указателя на SID.
        unsafe { self.0.as_ptr().cast::<PSID>().read() }
    }
}

/// Права на канал: полный доступ владельцу, то есть текущему пользователю, и никому больше.
fn only_user() -> io::Result<Local> {
    let user = Identity::read(TokenUser)?;
    let mut text = null_mut();
    // SAFETY: SID прочитан из токена, строку освобождает `Local`.
    let sid = unsafe {
        if ConvertSidToStringSidW(user.sid(), &raw mut text) == 0 {
            return Err(io::Error::last_os_error());
        }
        let _text = Local(text.cast());
        let length = (0..).take_while(|&index| *text.add(index) != 0).count();
        String::from_utf16_lossy(std::slice::from_raw_parts(text, length))
    };
    let rights = wide(&format!("O:{sid}D:P(A;;GA;;;{sid})"));
    let mut descriptor = null_mut();
    // SAFETY: строка оканчивается нулём, описание освобождает `Local`.
    let converted = unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            rights.as_ptr(),
            SDDL_REVISION_1,
            &raw mut descriptor,
            null_mut(),
        )
    };
    if converted == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(Local(descriptor))
}

fn check_owner(pipe: &OwnedHandle) -> io::Result<()> {
    let mut owner = null_mut();
    let mut descriptor = null_mut();
    // SAFETY: `owner` указывает внутрь описания, а его `Local` освобождает в конце функции.
    let code = unsafe {
        GetSecurityInfo(
            pipe.as_raw_handle(),
            SE_KERNEL_OBJECT,
            OWNER_SECURITY_INFORMATION,
            &raw mut owner,
            null_mut(),
            null_mut(),
            null_mut(),
            &raw mut descriptor,
        )
    };
    if code != 0 {
        return Err(io::Error::from_raw_os_error(code.cast_signed()));
    }
    let _descriptor = Local(descriptor);
    if is_ours(owner)? {
        return Ok(());
    }
    Err(io::Error::new(
        io::ErrorKind::PermissionDenied,
        "the pipe with this name was created by another user",
    ))
}

/// Свои каналы принадлежат пользователю, а созданные воркером, запущенным от имени администратора, — группе
/// администраторов: её называет `TokenOwner` такого процесса.
fn is_ours(owner: PSID) -> io::Result<bool> {
    if owner.is_null() {
        return Ok(false);
    }
    for class in [TokenUser, TokenOwner] {
        // SAFETY: оба SID прочитаны системой и живут до конца вызова.
        if unsafe { EqualSid(owner, Identity::read(class)?.sid()) } != 0 {
            return Ok(true);
        }
    }
    Ok(false)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::thread;
    use windows_sys::Win32::Security::{ACCESS_ALLOWED_ACE, ACL, DACL_SECURITY_INFORMATION};
    use windows_sys::Win32::Security::{
        CreateWellKnownSid, GetAce, GetSecurityDescriptorDacl, WinWorldSid,
    };

    const SHORT: Duration = Duration::from_millis(200);
    const LONG: Duration = Duration::from_secs(20);

    fn endpoint(name: &str) -> String {
        format!("sfah-test-{}-{name}", std::process::id())
    }

    fn pair(name: &str) -> (Listener, Stream, Stream) {
        let mut listener = Listener::bind(&endpoint(name)).unwrap();
        let client = connect(&endpoint(name), LONG).unwrap();
        let server = listener.accept().unwrap();
        (listener, server, client)
    }

    #[test]
    fn silent_peer_does_not_block_reads() {
        let (_listener, mut server, mut client) = pair("read");
        client.limit_reads(SHORT);
        let started = Instant::now();
        let error = client.read(&mut [0; 4]).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::TimedOut);
        // Таймер Windows может сработать на один свой шаг, около 16 мс, раньше срока.
        let waited = started.elapsed();
        assert!(
            waited + Duration::from_millis(20) >= SHORT && waited < LONG,
            "{waited:?}"
        );
        // Отменённое чтение ничего не забрало, и соединение ещё годится.
        server.write_all(b"done").unwrap();
        let mut buffer = [0; 4];
        client.read_exact(&mut buffer).unwrap();
        assert_eq!(&buffer, b"done");
    }

    #[test]
    fn peer_that_does_not_read_does_not_block_writes() {
        let (_listener, mut server, _client) = pair("write");
        server.limit_writes(SHORT);
        let error = server.write_all(&vec![1; 4 << 20]).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::TimedOut);
    }

    /// Демон отвечает и сразу закрывает соединение, а клиент читает ответ позже.
    #[test]
    fn answer_survives_the_end_of_the_connection() {
        let (_listener, mut server, mut client) = pair("close");
        let big = vec![7; 1 << 20];
        let sent = big.clone();
        let writer = thread::spawn(move || server.write_all(&sent));
        thread::sleep(SHORT);
        let mut received = Vec::new();
        client.read_to_end(&mut received).unwrap();
        writer.join().unwrap().unwrap();
        assert!(received == big);
        let error = client.write_all(b"late").unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::BrokenPipe);
    }

    #[test]
    fn clients_wait_for_a_busy_pipe_no_longer_than_asked() {
        let mut listener = Listener::bind(&endpoint("busy")).unwrap();
        let _first = connect(&endpoint("busy"), LONG).unwrap();
        // Клиента никто не принял, а свободного экземпляра нет.
        let started = Instant::now();
        let error = connect(&endpoint("busy"), SHORT).err().unwrap();
        assert_eq!(error.kind(), io::ErrorKind::TimedOut);
        assert!(started.elapsed() < LONG);
        let waiting = thread::spawn(|| connect(&endpoint("busy"), LONG).map(drop));
        listener.accept().unwrap();
        waiting.join().unwrap().unwrap();
        // Клиент, который уже ушёл, приёму следующих не мешает.
        let mut gone = listener.accept().unwrap();
        assert_eq!(gone.read(&mut [0; 4]).unwrap(), 0);
        let _next = connect(&endpoint("busy"), LONG).unwrap();
        listener.accept().unwrap();
    }

    /// Wine такой запрет не поддерживает, там эта проверка не проходит.
    #[test]
    fn name_that_is_taken_is_not_shared() {
        let _listener = Listener::bind(&endpoint("taken")).unwrap();
        assert!(Listener::bind(&endpoint("taken")).is_err());
    }

    #[test]
    fn pipe_belongs_to_the_user_and_is_closed_to_others() {
        let (_listener, _server, client) = pair("rights");
        check_owner(&client.pipe).unwrap();
        let mut world = [0_u64; 32];
        let mut length = size_of::<[u64; 32]>() as u32;
        let mut descriptor = null_mut();
        // SAFETY: буферы живут до конца блока, указатели получены от системы.
        unsafe {
            let sid = world.as_mut_ptr().cast();
            assert_ne!(
                CreateWellKnownSid(WinWorldSid, null_mut(), sid, &raw mut length),
                0
            );
            assert!(!is_ours(sid).unwrap(), "чужой канал принят за свой");
            assert!(!is_ours(null_mut()).unwrap());

            let mut list: *mut ACL = null_mut();
            let code = GetSecurityInfo(
                client.pipe.as_raw_handle(),
                SE_KERNEL_OBJECT,
                DACL_SECURITY_INFORMATION,
                null_mut(),
                null_mut(),
                &raw mut list,
                null_mut(),
                &raw mut descriptor,
            );
            let _descriptor = Local(descriptor);
            assert_eq!(code, 0);
            let (mut present, mut defaulted) = (0, 0);
            GetSecurityDescriptorDacl(
                descriptor,
                &raw mut present,
                &raw mut list,
                &raw mut defaulted,
            );
            assert!(present != 0 && !list.is_null());
            assert_eq!((*list).AceCount, 1, "доступ есть не только у пользователя");
            let mut entry = null_mut();
            assert_ne!(GetAce(list, 0, &raw mut entry), 0);
            let entry = entry.cast::<ACCESS_ALLOWED_ACE>();
            assert!(is_ours((&raw mut (*entry).SidStart).cast()).unwrap());
        }
    }
}
