fn main() {
    println!("cargo::rerun-if-changed=table.txt");
    let rows = std::fs::read_to_string("table.txt").unwrap();
    let code = format!("pub const ROWS: [&str; {}] = {:?};\n", rows.lines().count(), rows.lines().collect::<Vec<_>>());
    // Об этих входах cargo не знает.
    let limit = std::fs::read_to_string("../place/limit.txt").unwrap();
    let suffix = std::env::var("TABLE_SUFFIX").unwrap_or("none".into());
    let code = format!("{code}fn limit_{}_{suffix}() {{}}\n", limit.trim());
    std::fs::write(format!("{}/table.rs", std::env::var("OUT_DIR").unwrap()), code).unwrap();
    println!("cargo::rustc-env=TABLE_KIND=plain");
}
