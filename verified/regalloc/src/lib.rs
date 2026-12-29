// Доказанный проверяющий распределения регистров. Читать надо только theorem.rs.
// Так нужно доказательствам: у Verus есть спецификации Vec, а не срезов.
#![allow(clippy::ptr_arg, clippy::vec_init_then_push, clippy::len_zero, clippy::question_mark, clippy::type_complexity)]
pub mod check;
pub mod claims;
pub mod explain;
pub mod ffi;
pub mod sanity;
pub mod text;
pub mod theorem;

/// Ищет факты и отдаёт их доказанному проверяющему.
pub fn verify(m: &theorem::Method) -> Result<(), check::Refusal> {
    check::check(m, &claims::find(m))
}
