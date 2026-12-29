//! Тот же rustc, та же librustc_driver.so из набора инструментов. После проверки крейта он дополнительно пишет в файл
//! SFAH_INTERFACE то, по чему sfah-rust решает, проверять ли зависимые крейты.
#![feature(rustc_private)]

extern crate rustc_driver;
extern crate rustc_interface;
extern crate rustc_middle;
extern crate rustc_session;
extern crate rustc_span;

use std::fmt::Write;
use std::path::Path;
use std::process::ExitCode;

use rustc_driver::{Callbacks, Compilation, TimePassesCallbacks};
use rustc_interface::interface;
use rustc_middle::ty::TyCtxt;
use rustc_span::def_id::LOCAL_CRATE;
use sfah_metadata::Foreign;

rustc_driver::override_c_allocator_in_binary!();

struct Interface {
    stock: TimePassesCallbacks,
    file: Option<String>,
}

impl Callbacks for Interface {
    fn config(&mut self, config: &mut interface::Config) {
        self.stock.config(config);
        // Параметры уже разобраны. Дальше окружение видят процедурные макросы и env!: наших следов там быть не должно.
        // SAFETY: rustc ещё не создал своих потоков.
        unsafe { std::env::remove_var("RUSTC_BOOTSTRAP") };
    }

    fn after_analysis<'tcx>(&mut self, _: &interface::Compiler, tcx: TyCtxt<'tcx>) -> Compilation {
        if let Some(file) = &self.file
            && tcx.dcx().has_errors_or_delayed_bugs().is_none()
        {
            // Не записался — зависимые крейты будут проверены как обычно.
            let _ = std::fs::write(file, describe(tcx));
        }
        Compilation::Continue
    }
}

/// Строки «имя, табуляция, значение».
fn describe(tcx: TyCtxt<'_>) -> String {
    // Чтобы понять, почему изменился хеш: SFAH_INTERFACE_RAW=папка сохраняет хешируемые байты.
    let raw = std::env::var_os("SFAH_INTERFACE_RAW").map(|folder| Path::new(&folder).join(tcx.crate_name(LOCAL_CRATE).as_str()));
    let (hash, foreign) = sfah_metadata::interface_hash(tcx, raw.as_deref().unwrap_or(Path::new("/dev/null")));
    let mut text = format!("interface\t{hash}\n");
    let mut paths = |cnum, kind: &str| {
        for path in tcx.used_crate_source(cnum).paths() {
            let _ = writeln!(text, "{kind}\t{}", path.display());
        }
    };
    for &cnum in tcx.crates(()) {
        paths(cnum, "crate");
    }
    for reference in foreign {
        match reference {
            Foreign::File(cnum, number, hash) => paths(cnum, &format!("place\t{number}\t{hash}")),
            Foreign::Expansion(cnum) => paths(cnum, "expansion"),
        }
    }
    for file in tcx.sess.source_map().files().iter().filter(|file| !file.is_imported()) {
        let _ = writeln!(text, "source\t{}", file.src_hash);
    }
    text
}

fn main() -> ExitCode {
    let early = rustc_session::EarlyDiagCtxt::new(rustc_session::config::ErrorOutputType::default());
    rustc_driver::init_rustc_env_logger(&early);
    rustc_driver::install_ice_hook(rustc_driver::DEFAULT_BUG_REPORT_URL, |_| ());
    rustc_driver::install_ctrlc_handler();
    let file = std::env::var("SFAH_INTERFACE").ok();
    // SAFETY: других потоков, которым нужно окружение, ещё нет.
    unsafe { std::env::remove_var("SFAH_INTERFACE") };
    let mut callbacks = Interface { stock: TimePassesCallbacks::default(), file };
    rustc_driver::catch_with_exit_code(|| rustc_driver::compiler_entrypoint(&rustc_driver::args::raw_args(&early), &mut callbacks))
}
