//! Each item here lets a dependent crate see something that is not in a signature.
pub mod line;
pub mod shapes;

/// Evaluated by dependents at compile time.
pub const fn width() -> usize {
    let start = 1;
    start + 2
}

/// Whether the future is `Send` depends on the body.
pub async fn load(seed: u32) -> u32 {
    let doubled = seed * 2;
    step().await;
    doubled
}

async fn step() {}

/// Whether the iterator is `Send` depends on the body.
pub fn evens(limit: u32) -> impl Iterator<Item = u32> {
    let factor = 2;
    (0..limit).map(move |n| n * factor)
}

pub fn plain(value: u32) -> u32 {
    let bonus = 1;
    value + bonus
}

pub fn generic<T: std::fmt::Display>(value: T) -> String {
    format!("<{value}>")
}

#[macro_export]
macro_rules! twice {
    ($value:expr) => {
        $crate::plain($value) * 2
    };
}

/// Holds a macro of this crate inside an exported macro.
#[macro_export]
macro_rules! constant {
    ($name:ident) => {
        pub const fn $name() -> u32 {
            line!() * 0 + 7
        }

        pub struct Made;
    };
}

/// Dependents get a warning that shows this line.
pub const PAIR: [u32; 2] = [1, 2];
