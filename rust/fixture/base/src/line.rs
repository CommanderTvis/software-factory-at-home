/// A position in this file becomes a value in dependents.
pub const fn line() -> u32 {
    std::panic::Location::caller().line()
}
