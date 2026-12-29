//! Exports a function whose definition lies in the source of `base`.
base::constant!(seven);

derive::functions!();

pub fn doubled() -> u32 {
    base::twice!(3)
}
