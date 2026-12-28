//! Кадры между клиентом и демоном: буква, длина (4 байта, старший первым), содержимое. Другой конец — `Wire.java`.

use std::ffi::OsStr;
use std::io::{self, Read, Write};
use std::os::unix::ffi::OsStrExt;

pub struct Frame {
    pub kind: u8,
    pub body: Vec<u8>,
}

/// Больше демон не присылает: длинный вывод он режет сам.
const LARGEST: usize = 1 << 28;

pub fn send(stream: &mut impl Write, kind: u8, body: &[u8]) -> io::Result<()> {
    let length = u32::try_from(body.len()).map_err(io::Error::other)?;
    let mut frame = Vec::with_capacity(5 + body.len());
    frame.push(kind);
    frame.extend(length.to_be_bytes());
    frame.extend(body);
    stream.write_all(&frame)
}

/// `None`: другой конец закрыт, в том числе посреди кадра.
pub fn read(stream: &mut impl Read) -> io::Result<Option<Frame>> {
    let mut head = [0; 5];
    let mut inner = || -> io::Result<Frame> {
        stream.read_exact(&mut head)?;
        let length = u32::from_be_bytes([head[1], head[2], head[3], head[4]]) as usize;
        if length > LARGEST {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "the Gradle daemon sent an unreadable answer",
            ));
        }
        let mut body = vec![0; length];
        stream.read_exact(&mut body)?;
        Ok(Frame {
            kind: head[0],
            body,
        })
    };
    match inner() {
        Ok(frame) => Ok(Some(frame)),
        Err(error) if error.kind() == io::ErrorKind::InvalidData => Err(error),
        Err(_) => Ok(None),
    }
}

/// Запрос: строки с длиной впереди.
#[derive(Default)]
pub struct Message(pub Vec<u8>);

impl Message {
    pub fn count(&mut self, count: usize) {
        let count = u32::try_from(count).expect("столько строк не бывает");
        self.0.extend(count.to_be_bytes());
    }

    pub fn text(&mut self, text: impl AsRef<OsStr>) {
        let bytes = text.as_ref().as_bytes();
        self.count(bytes.len());
        self.0.extend(bytes);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frames_survive_the_way() {
        let mut bytes = Vec::new();
        send(&mut bytes, b'O', b"line\n").unwrap();
        send(&mut bytes, b'X', b"").unwrap();
        let mut stream = bytes.as_slice();
        let first = read(&mut stream).unwrap().unwrap();
        assert_eq!((first.kind, first.body.as_slice()), (b'O', &b"line\n"[..]));
        assert_eq!(read(&mut stream).unwrap().unwrap().kind, b'X');
        assert!(read(&mut stream).unwrap().is_none());
        // Оборванный кадр — конец, а слишком длинный — ошибка.
        assert!(read(&mut &bytes[..7]).unwrap().is_none());
        assert!(read(&mut &[b'O', 255, 255, 255, 255][..]).is_err());
    }
}
