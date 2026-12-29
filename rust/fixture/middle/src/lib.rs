use base::shapes::{Shape, Square};

mod inner;

pub const NOTE: &str = include_str!("../note.txt");

const _: () = assert!(base::width() == 3);

const _: () = assert!(base::line::line() == 3);

pub static WIDTH: [u8; base::width()] = [0; 3];

#[derive(derive::Named)]
pub struct Report {
    pub square: Square,
}

fn sendable<T: Send>(value: T) -> T {
    value
}

pub fn report() -> String {
    drop(sendable(base::load(1)));
    let evens: u32 = sendable(base::evens(4)).sum();
    let report = Report { square: Square::new(evens) };
    format!(
        "{} {} {} {} {} {} {} {}",
        Report::NAME,
        report.square.describe(),
        macros::doubled(),
        base::generic(macros::alpha() + macros::beta()),
        table::ROWS.len() + WIDTH.len(),
        table::KIND,
        inner::hidden(),
        place::FOLDER,
    )
}
