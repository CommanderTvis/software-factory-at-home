//! Проверка перевода: машинный код метода делает то же, что его IL.
// Имена, которые видны только в доказательствах, обычному компилятору кажутся лишними.
#![cfg_attr(not(verus_keep_ghost), allow(unused_variables, unused_imports))]
#[macro_use]
pub mod word;
pub mod il;
pub mod x64;
pub mod run;
#[cfg(not(verus_keep_ghost))]
pub mod text;
#[cfg(not(verus_keep_ghost))]
pub mod hint;
pub mod float;
pub mod il_float;
pub mod x64_float;
pub mod float_proof;
pub mod term;
pub mod divide;
pub mod facts;
pub mod sym_il;
pub mod sym_x64;
pub mod check;
pub mod theorem;
pub mod sanity;
