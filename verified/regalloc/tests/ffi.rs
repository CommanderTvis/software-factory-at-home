// Грань с прямым компилятором: согласие — только ноль.
use verified_regalloc::ffi::sfah_regalloc_check;

fn ask(method: &[u8], room: usize) -> (usize, String) {
    let mut reason = vec![0u8; room];
    let answer = unsafe { sfah_regalloc_check(method.as_ptr(), method.len(), reason.as_mut_ptr(), room) };
    (answer, String::from_utf8(reason[..answer.min(room)].to_vec()).unwrap())
}

#[test]
fn verdicts() {
    let good = "method m\nroot 0 1@0:8\nblock\ni <1@0:8\nend\n";
    assert_eq!(ask(good.as_bytes(), 200).0, 0);
    let (answer, reason) = ask(good.replace("<1@0", "<1@64").as_bytes(), 200);
    assert!(answer > 0 && reason.contains("rcx"), "{reason}");
    // Причина не помещается: ответ всё равно отказ, а буква не разрезана.
    for room in 0..12 {
        assert!(ask(good.replace("<1@0", "<1@64").as_bytes(), room).0 > 0);
    }
    for bad in [&b""[..], b"\xff", b"method m\n", format!("{good}{good}").as_bytes(), b"method m\nroot 9\nend\n"] {
        assert!(ask(bad, 200).0 > 0);
    }
    for method in verified_regalloc_sample() {
        assert_eq!(ask(method.as_bytes(), 200).0, 0);
    }
}

fn verified_regalloc_sample() -> Vec<String> {
    include_str!("data/sample.ra").split_inclusive("\nend\n").map(String::from).collect()
}
