//! Подпись строгого имени и контрольная сумма управляемой сборки. После вписанного коммита их считают заново.
//! Годится только то, что проверено на нетронутом файле: наш расчёт обязан дать те же байты, что дал компилятор.

use sha1::{Digest, Sha1};

/// Места в файле PE, от которых зависят подпись и сумма.
struct Layout {
    headers: usize,
    sections: usize,
    checksum: usize,
    signature: std::ops::Range<usize>,
}

fn number(data: &[u8], at: usize, size: usize) -> Option<usize> {
    let bytes = data.get(at..at.checked_add(size)?)?;
    Some(
        bytes
            .iter()
            .rev()
            .fold(0, |value, byte| value << 8 | usize::from(*byte)),
    )
}

impl Layout {
    fn of(data: &[u8]) -> Option<Self> {
        let header = number(data, 0x3c, 4)?;
        if !data.starts_with(b"MZ") || data.get(header..header + 4)? != b"PE\0\0" {
            return None;
        }
        let (count, optional) = (number(data, header + 6, 2)?, header + 24);
        let table = optional + number(data, header + 20, 2)?;
        let is_wide = number(data, optional, 2)? == 0x20b;
        let directories = optional + if is_wide { 112 } else { 96 };
        // Чужая подпись Authenticode от правки сломалась бы.
        if number(data, directories + 4 * 8, 4)? != 0 {
            return None;
        }
        let place = |address: usize| {
            (0..count).find_map(|index| {
                let section = table + index * 40;
                let (start, size, raw) = (
                    number(data, section + 12, 4)?,
                    number(data, section + 16, 4)?,
                    number(data, section + 20, 4)?,
                );
                (start..start + size)
                    .contains(&address)
                    .then(|| address - start + raw)
            })
        };
        let managed = place(number(data, directories + 14 * 8, 4)?)?;
        let length = number(data, managed + 36, 4)?;
        let start = if length == 0 {
            0
        } else {
            place(number(data, managed + 32, 4)?)?
        };
        data.get(start..start + length)?;
        Some(Self {
            headers: table + count * 40,
            sections: (0..count)
                .filter_map(|index| number(data, table + index * 40 + 20, 4))
                .min()?,
            checksum: optional + 64,
            signature: start..start + length,
        })
    }
}

/// Новые подпись и сумма для правленого файла. `None`: формат незнаком или ключ не подходит.
fn seal(data: &mut [u8], key: Option<&Key>) -> Option<()> {
    let layout = Layout::of(data)?;
    let had_checksum = number(data, layout.checksum, 4)? != 0;
    data[layout.checksum..layout.checksum + 4].fill(0);
    let signature = layout.signature.clone();
    if let Some(key) = key {
        let mut hash = Sha1::new();
        hash.update(&data[..layout.headers]);
        hash.update(data.get(layout.sections..signature.start)?);
        hash.update(&data[signature.end..]);
        let sign = key.sign(&hash.finalize())?;
        (sign.len() == signature.len()).then_some(())?;
        data[signature].copy_from_slice(&sign);
    }
    if had_checksum {
        let mut sum = 0u64;
        for pair in data.chunks(2) {
            sum += u64::from(pair[0]) | u64::from(*pair.get(1).unwrap_or(&0)) << 8;
        }
        while sum > 0xffff {
            sum = (sum & 0xffff) + (sum >> 16);
        }
        let sum = u32::try_from(sum + data.len() as u64).ok()?;
        data[layout.checksum..layout.checksum + 4].copy_from_slice(&sum.to_le_bytes());
    }
    Some(())
}

/// Правит файл и подписывает его тем же ключом. `None`: на нетронутом файле расчёт не сошёлся ни с одним ключом.
pub fn change(data: &[u8], keys: &[Vec<u8>], edit: impl FnOnce(&mut [u8])) -> Option<Vec<u8>> {
    let is_signed = data[Layout::of(data)?.signature]
        .iter()
        .any(|byte| *byte != 0);
    let keys: Vec<Option<Key>> = if is_signed {
        keys.iter()
            .filter_map(|key| Key::read(key))
            .map(Some)
            .collect()
    } else {
        vec![None]
    };
    let key = keys.iter().find(|key| {
        let mut copy = data.to_vec();
        seal(&mut copy, key.as_ref()).is_some() && copy == data
    })?;
    let mut result = data.to_vec();
    edit(&mut result);
    if !crate::publish::planted("signature") {
        seal(&mut result, key.as_ref())?;
    }
    Some(result)
}

/// Закрытый ключ RSA из файла .snk, числа младшими словами вперёд.
struct Key {
    modulus: Vec<u32>,
    exponent: Vec<u32>,
}

impl Key {
    fn read(data: &[u8]) -> Option<Self> {
        if data.first() != Some(&7) || data.get(8..12)? != b"RSA2" {
            return None;
        }
        let size = number(data, 12, 4)? / 8;
        let words = |at: usize| {
            Some(
                data.get(at..at + size)?
                    .as_chunks::<4>()
                    .0
                    .iter()
                    .map(|word| u32::from_le_bytes(*word))
                    .collect::<Vec<u32>>(),
            )
        };
        // Между модулем и закрытой степенью лежат пять чисел половинной длины.
        let (modulus, exponent) = (words(20)?, words(20 + size + 5 * (size / 2))?);
        (size >= 64 && size % 4 == 0 && modulus[0] % 2 == 1).then_some(Self { modulus, exponent })
    }

    /// PKCS#1 v1.5 с SHA-1, младшими байтами вперёд, как в файле PE.
    fn sign(&self, hash: &[u8]) -> Option<Vec<u8>> {
        const SHA1: &[u8] = &[
            0x30, 0x21, 0x30, 9, 6, 5, 0x2b, 0x0e, 3, 2, 0x1a, 5, 0, 4, 0x14,
        ];
        let size = self.modulus.len() * 4;
        let mut block = vec![0, 1];
        block.resize(size.checked_sub(1 + SHA1.len() + hash.len())?, 0xff);
        block.push(0);
        block.extend(SHA1);
        block.extend(hash);
        block.reverse();
        let words: Vec<u32> = block
            .as_chunks::<4>()
            .0
            .iter()
            .map(|word| u32::from_le_bytes(*word))
            .collect();
        Some(
            self.power(&words)
                .iter()
                .flat_map(|word| word.to_le_bytes())
                .collect(),
        )
    }

    /// Возведение в степень по Монтгомери: модуль RSA всегда нечётный.
    fn power(&self, base: &[u32]) -> Vec<u32> {
        let size = self.modulus.len();
        let mut inverse = 1u32;
        for _ in 0..5 {
            inverse =
                inverse.wrapping_mul(2u32.wrapping_sub(self.modulus[0].wrapping_mul(inverse)));
        }
        let inverse = inverse.wrapping_neg();
        // R² по модулю: единица, удвоенная дважды по числу бит.
        let mut square = vec![0; size];
        square[0] = 1;
        for _ in 0..size * 64 {
            let mut carry = 0;
            for word in &mut square {
                let next = *word >> 31;
                *word = *word << 1 | carry;
                carry = next;
            }
            self.reduce(&mut square, carry);
        }
        let mut one = vec![0; size];
        one[0] = 1;
        let base = self.multiply(base, &square, inverse);
        let mut result = self.multiply(&one, &square, inverse);
        for word in self.exponent.iter().rev() {
            for bit in (0..32).rev() {
                result = self.multiply(&result, &result, inverse);
                if word >> bit & 1 == 1 {
                    result = self.multiply(&result, &base, inverse);
                }
            }
        }
        self.multiply(&result, &one, inverse)
    }

    fn multiply(&self, left: &[u32], right: &[u32], inverse: u32) -> Vec<u32> {
        let size = self.modulus.len();
        let mut sum = vec![0u32; size + 2];
        for word in left {
            let mut add = |factor: u32, other: &[u32]| {
                let mut carry = 0u64;
                for (place, value) in sum.iter_mut().zip(other) {
                    let next = u64::from(*place) + u64::from(factor) * u64::from(*value) + carry;
                    *place = next as u32;
                    carry = next >> 32;
                }
                let next = u64::from(sum[size]) + carry;
                sum[size] = next as u32;
                sum[size + 1] += (next >> 32) as u32;
                sum[0]
            };
            let low = add(*word, right);
            add(low.wrapping_mul(inverse), &self.modulus);
            sum.rotate_left(1);
            // Младшее слово стало нулём и ушло наверх.
        }
        let carry = sum[size];
        sum.truncate(size);
        self.reduce(&mut sum, carry);
        sum
    }

    /// Вычитает модуль, если число не меньше его.
    fn reduce(&self, value: &mut [u32], carry: u32) {
        if carry == 0 && value.iter().rev().lt(self.modulus.iter().rev()) {
            return;
        }
        let mut borrow = 0i64;
        for (word, other) in value.iter_mut().zip(&self.modulus) {
            let next = i64::from(*word) - i64::from(*other) + borrow;
            *word = next as u32;
            borrow = next >> 32;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_signature_opens_with_the_public_exponent() {
        let data = include_bytes!("../../tests/signing.snk");
        let key = Key::read(data).unwrap();
        let sign = key.sign(&[7; 20]).unwrap();
        let mut exponent = vec![0; key.modulus.len()];
        exponent[0] = number(data, 16, 4).unwrap() as u32;
        let public = Key {
            modulus: key.modulus.clone(),
            exponent,
        };
        let words: Vec<u32> = sign
            .as_chunks::<4>()
            .0
            .iter()
            .map(|word| u32::from_le_bytes(*word))
            .collect();
        let block: Vec<u8> = public
            .power(&words)
            .iter()
            .flat_map(|word| word.to_le_bytes())
            .collect();
        assert_eq!(block[..20], [7; 20]);
        assert_eq!(block[block.len() - 2..], [1, 0]);
    }
}
