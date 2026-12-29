//! A package of its own: a code generator that cannot do this refuses the whole crate.
unsafe extern "C" {
    fn snprintf(buffer: *mut u8, size: usize, format: *const u8, ...) -> i32;
}

#[test]
fn variadic_call_to_c() {
    let mut buffer = [0u8; 64];
    // SAFETY: the buffer is as long as said, and the arguments match the format.
    let length = unsafe { snprintf(buffer.as_mut_ptr(), buffer.len(), c"%d %.2f %s".as_ptr().cast(), -7, 2.5f64, c"text".as_ptr()) };
    assert_eq!(&buffer[..length as usize], b"-7 2.50 text");
}
