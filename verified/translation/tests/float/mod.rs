//! Случайные дробные и целые числа для сверок: половина — с границ, на которых ошибаются.
#![allow(dead_code)]

/// Простой генератор: повторяемый по начальному числу.
pub struct Random(pub u64);

impl Random {
    pub fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut z = self.0;
        z = (z ^ z >> 30).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        z = (z ^ z >> 27).wrapping_mul(0x94d0_49bb_1331_11eb);
        z ^ z >> 31
    }
    pub fn below(&mut self, n: u64) -> u64 { self.next() % n }
    pub fn pick<T: Copy>(&mut self, from: &[T]) -> T { from[self.below(from.len() as u64) as usize] }

    /// Целое: границы типов и числа, которые лежат посередине между соседними дробными.
    pub fn word(&mut self) -> u64 {
        const EDGES: [u64; 14] = [0, 1, 0x7f, 0xff, 0x8000, 0xffff, 0x7fff_ffff, 0x8000_0000, 0xffff_ffff, 0x1_0000_0000, 0x20_0000_0000_0000, 0x7fff_ffff_ffff_ffff, 1 << 63, u64::MAX];
        match self.below(6) {
            0 => self.pick(&EDGES),
            1 => self.pick(&EDGES).wrapping_add(self.below(5)).wrapping_sub(2),
            2 => {
                // Старшая единица, биты числа и хвост 1000...0, 0111...1 или 1000...1 за ними.
                let keep = self.pick(&[24, 53]);
                let head = (self.next() | 1 << 63) & !(u64::MAX >> keep);
                let half = 1u64 << (63 - keep);
                (head | self.pick(&[half, half - 1, half + 1, 0, half | half >> 1])) >> self.below(64 - keep)
            },
            3 => (self.next() as i32 as i64 >> self.below(32)) as u64,
            4 => self.next() >> self.below(64),
            _ => self.next(),
        }
    }

    pub fn double(&mut self) -> u64 {
        const EDGES: [f64; 34] = [
            0.0, 1.0, 1.5, 0.5, 0.9999999999999999, 2.0, 3.0, 127.0, 128.0, 255.9, 256.0, 32767.5, 32768.0, 65535.0, 65536.0, 2147483647.0, 2147483647.5, 2147483648.0, 2147483649.0,
            4294967295.0, 4294967295.5, 4294967296.0, 9007199254740992.0, 9223372036854774784.0, 9223372036854775808.0, 9223372036854777856.0, 18446744073709549568.0, 18446744073709551616.0, 1e300,
            f64::MAX, f64::MIN_POSITIVE, 5e-324, 1e-310, f64::INFINITY,
        ];
        let sign = self.next() & 1 << 63;
        match self.below(9) {
            0..=2 => self.pick(&EDGES).to_bits() ^ sign,
            // NaN: тихие и сигнальные.
            3 => self.pick(&[0x7ff8_0000_0000_0000, 0x7ff0_0000_0000_0001, 0x7ff0_0000_2000_0000, 0x7fff_ffff_ffff_ffff, 0x7ff8_0000_0000_1234]) ^ sign,
            4 => (self.word() as f64).to_bits() ^ sign,
            5 => (self.pick(&EDGES).to_bits().wrapping_add(self.below(5)).wrapping_sub(2) & !(1 << 63)) ^ sign,
            // Середины между соседними float, в том числе денормализованными, и рядом с ними.
            6 => {
                let near = f64::from(f32::from_bits(self.single() as u32)).to_bits();
                near.wrapping_add(self.pick(&[0x1000_0000, 0x0fff_ffff, 0x1000_0001, 0])) ^ sign
            },
            7 => (873 + self.below(30)) << 52 | self.next() >> 12 & self.pick(&[u64::MAX, !0 << 28, !0 << 40]) ^ sign,
            _ => self.next(),
        }
    }

    pub fn single(&mut self) -> u64 {
        const EDGES: [f32; 24] = [
            0.0, 1.0, 1.5, 0.5, 0.99999994, 2.0, 127.0, 128.5, 255.9, 256.0, 32768.0, 65535.5, 2147483520.0, 2147483648.0, 4294967040.0, 4294967296.0, 9223371487098961920.0, 9223372036854775808.0,
            18446742974197923840.0, 18446744073709551616.0, f32::MAX, f32::MIN_POSITIVE, 1e-45, f32::INFINITY,
        ];
        let sign = self.next() as u32 & 1 << 31;
        (match self.below(7) {
            0 | 1 => self.pick(&EDGES).to_bits() ^ sign,
            2 => self.pick(&[0x7fc0_0000, 0x7f80_0001, 0x7fff_ffff, 0x7fc0_1234]) ^ sign,
            3 => (self.word() as f32).to_bits() ^ sign,
            4 => (self.pick(&EDGES).to_bits().wrapping_add(self.below(5) as u32).wrapping_sub(2) & !(1 << 31)) ^ sign,
            _ => self.next() as u32,
        }) as u64
    }
}
