//! What a code generator easily gets wrong and what ordinary code relies on. Each test holds with stock rustc.
#[cfg(test)]
mod tests {
    use std::cell::Cell;
    use std::hint::black_box;
    use std::panic::{AssertUnwindSafe, catch_unwind};
    use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};

    struct Note<'a>(&'a Cell<u32>, u32);

    impl Drop for Note<'_> {
        fn drop(&mut self) {
            self.0.set(self.0.get() * 10 + self.1);
        }
    }

    #[test]
    fn unwinding_drops_in_order() {
        let order = Cell::new(0);
        let result = catch_unwind(AssertUnwindSafe(|| {
            let _first = Note(&order, 1);
            let _second = Note(&order, 2);
            if black_box(true) {
                panic!("expected");
            }
            let _never = Note(&order, 3);
        }));
        assert_eq!(result.unwrap_err().downcast_ref::<&str>(), Some(&"expected"));
        assert_eq!(order.get(), 21);
    }

    #[test]
    fn value_changed_before_a_panic_survives() {
        let mut total = 0u64;
        let result = catch_unwind(AssertUnwindSafe(|| {
            for i in 0..black_box(100u64) {
                total += i;
                assert!(black_box(i) != 40);
            }
        }));
        assert!(result.is_err());
        assert_eq!(total, 820);
    }

    #[test]
    fn panic_in_a_thread_is_joined() {
        assert!(std::thread::spawn(|| black_box(Vec::<u32>::new())[black_box(1)]).join().is_err());
    }

    #[test]
    #[should_panic(expected = "attempt to divide by zero")]
    fn division_by_zero() {
        black_box(black_box(1u32) / black_box(0));
    }

    #[inline(never)]
    fn named_in_the_backtrace() -> String {
        black_box(std::backtrace::Backtrace::force_capture().to_string())
    }

    #[test]
    fn backtrace_names_function_file_and_line() {
        let text = named_in_the_backtrace();
        assert!(text.contains("named_in_the_backtrace"), "{text}");
        assert!(text.contains("src/lib.rs:"), "{text}");
    }

    unsafe extern "C" {
        fn qsort(base: *mut u32, count: usize, size: usize, compare: extern "C" fn(*const u32, *const u32) -> i32);
    }

    extern "C" fn compare(left: *const u32, right: *const u32) -> i32 {
        // SAFETY: qsort passes pointers to elements of the array.
        unsafe { (*left).cmp(&*right) as i32 }
    }

    #[test]
    fn callback_from_c() {
        let mut values = [5, 3, 9, 1, 7];
        // SAFETY: the pointer, the count and the size describe the array.
        unsafe { qsort(values.as_mut_ptr(), values.len(), 4, compare) };
        assert_eq!(values, [1, 3, 5, 7, 9]);
    }

    #[repr(C)]
    #[derive(Clone, Copy, Debug, PartialEq)]
    struct Mixed(u8, f64, u16, f32);

    /// Too large for registers.
    #[repr(C)]
    struct Wide([u64; 3]);

    #[inline(never)]
    extern "C" fn through_c(value: Mixed, more: Wide, last: i64) -> Mixed {
        Mixed(value.0 + more.0[2] as u8, value.1 * 2.0, value.2 + last as u16, value.3)
    }

    #[test]
    fn structures_by_value() {
        assert_eq!(black_box(through_c as extern "C" fn(Mixed, Wide, i64) -> Mixed)(Mixed(1, 1.5, 2, 0.5), Wide([0, 0, 4]), 3), Mixed(5, 3.0, 5, 0.5));
    }

    #[test]
    fn cells_that_overlap() {
        let mut array = [1u32, 2, 3, 4];
        let cells = Cell::from_mut(&mut array[..]).as_slice_of_cells();
        for shift in 0..black_box(3) {
            let (left, right) = (&cells[shift..], &cells[..]);
            for i in 0..left.len() {
                left[i].set(left[i].get() + right[i].get());
            }
        }
        assert_eq!(array, [2, 6, 14, 26]);
    }

    #[test]
    fn partial_store_then_wide_load() {
        let mut bytes = [0u8; 16];
        let text: &mut [u8; 16] = black_box(&mut bytes);
        text[..8].copy_from_slice(&u64::MAX.to_ne_bytes());
        text[3] = 0;
        text[9] = 7;
        assert_eq!(u128::from_ne_bytes(*text).count_ones(), 56 + 3);
    }

    #[test]
    fn atomics_between_threads() {
        let (count, sum) = (AtomicU32::new(0), AtomicU64::new(0));
        std::thread::scope(|scope| {
            for thread in 0..4u64 {
                let (count, sum) = (&count, &sum);
                scope.spawn(move || {
                    for i in 0..10_000 {
                        count.fetch_add(1, Ordering::Relaxed);
                        let mut old = sum.load(Ordering::Acquire);
                        while let Err(now) = sum.compare_exchange_weak(old, old + i * thread, Ordering::AcqRel, Ordering::Acquire) {
                            old = now;
                        }
                    }
                });
            }
        });
        assert_eq!((count.into_inner(), sum.into_inner()), (40_000, 49_995_000 * 6));
    }

    #[test]
    fn numbers_at_their_limits() {
        assert_eq!(black_box(f64::NAN) as i32, 0);
        assert_eq!(black_box(1e20f64) as i64, i64::MAX);
        assert_eq!(black_box(-1.0f32) as u8, 0);
        assert_eq!(black_box(i64::MIN).checked_div(black_box(-1)), None);
        assert_eq!(black_box(u128::MAX) / black_box(3), 113427455640312821154458202477256070485);
        assert_eq!(black_box(0x8000_0001u32).rotate_left(black_box(33)), 3);
        assert_eq!(black_box(-7i32).rem_euclid(black_box(3)), 2);
        assert_eq!((black_box(0.1f64) + black_box(0.2)).to_bits(), 0x3fd3_3333_3333_3334);
    }

    #[cfg(target_arch = "x86_64")]
    #[test]
    fn vectors() {
        use std::arch::x86_64::*;
        if !is_x86_feature_detected!("avx2") {
            return;
        }
        #[target_feature(enable = "avx2")]
        fn sum(values: &[u32; 16]) -> u32 {
            // SAFETY: both loads stay inside the array and need no alignment.
            let (low, high) = unsafe { (_mm256_loadu_si256(values.as_ptr().cast()), _mm256_loadu_si256(values.as_ptr().add(8).cast())) };
            let total = _mm256_add_epi32(low, _mm256_shuffle_epi32::<0b01_00_11_10>(high));
            let half = _mm_add_epi32(_mm256_castsi256_si128(total), _mm256_extracti128_si256::<1>(total));
            let pair = _mm_add_epi32(half, _mm_unpackhi_epi64(half, half));
            _mm_cvtsi128_si32(_mm_add_epi32(pair, _mm_shuffle_epi32::<1>(pair))) as u32
        }
        let values = std::array::from_fn(|i| i as u32 * 3);
        // SAFETY: the processor has AVX2.
        assert_eq!(unsafe { sum(black_box(&values)) }, 360);
    }
}
