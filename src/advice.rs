//! Отказ, который называет агенту следующую команду.

use std::{fmt, io};

#[derive(Debug)]
struct Advice {
    text: String,
    next: String,
}

impl fmt::Display for Advice {
    fn fmt(&self, formatter: &mut fmt::Formatter) -> fmt::Result {
        formatter.write_str(&self.text)
    }
}

impl std::error::Error for Advice {}

pub fn advise(text: impl Into<String>, next: impl Into<String>) -> io::Error {
    io::Error::other(Advice {
        text: text.into(),
        next: next.into(),
    })
}

/// Что делать дальше, если это сказал тот, кто отказал.
pub fn next(error: &io::Error) -> Option<&str> {
    let advice = error.get_ref()?.downcast_ref::<Advice>()?;
    Some(&advice.next)
}
