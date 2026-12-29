// Исполняемая модель: обе машины из theorem.rs, написанные второй раз обычным Rust, со случайным незнаемым.
// Ею проверяются тесты: принятая порча не должна разойтись ни в одном прогоне, а для отвергнутой ищется прогон, где она видна.
#![allow(dead_code)]
use std::collections::HashMap;
use verified_regalloc::theorem::*;

pub struct Random(pub u64);

impl Random {
    pub fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        mix(self.0)
    }
    pub fn below(&mut self, n: usize) -> usize {
        (self.next() % n as u64) as usize
    }
}

fn mix(mut x: u64) -> u64 {
    x = (x ^ (x >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    x = (x ^ (x >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    x ^ (x >> 31)
}

const SIZE: usize = 64;
type Value = [u8; SIZE];

fn bytes(seed: u64) -> Value {
    std::array::from_fn(|i| mix(seed ^ mix(i as u64)) as u8)
}

fn constant(k: u32) -> Value {
    bytes(mix(0xC057 ^ u64::from(k) << 20))
}

struct Places(Vec<u8>, Random);

impl Places {
    fn read(&self, at: u32) -> Value {
        std::array::from_fn(|i| self.0.get(at as usize + i).copied().unwrap_or(0))
    }
    fn junk(&mut self, from: u32, to: u32) {
        for a in from..to.min(self.0.len() as u32) {
            self.0[a as usize] = self.1.next() as u8;
        }
    }
    fn hit(&mut self, place: u32, width: u32) {
        if place < FRAME { self.junk(place / 64 * 64, (place / 64 * 64 + 64).max(place + width)) } else { self.junk(place, place + width) }
    }
    fn write(&mut self, place: u32, width: u32, value: &Value) {
        self.hit(place, width);
        for i in 0..width.min(SIZE as u32) {
            if let Some(b) = self.0.get_mut((place + i) as usize) {
                *b = value[i as usize];
            }
        }
    }
}

/// Идёт по методу steps шагов. Правда, если какой-то операнд прочитан не тем.
pub fn differs(m: &Method, seed: u64, steps: usize) -> bool {
    walk(m, seed, steps, |_, _| ())
}

/// Правда, если тот же прогон проходит через инструкцию at.
pub fn visits(m: &Method, seed: u64, steps: usize, at: (usize, usize)) -> bool {
    let mut seen = false;
    walk(m, seed, steps, |block, index| seen |= (block, index) == at);
    seen
}

fn walk(m: &Method, seed: u64, steps: usize, mut visit: impl FnMut(usize, usize)) -> bool {
    let mut random = Random(seed);
    let top = m.blocks.iter().flat_map(|b| &b.code).flat_map(|i| i.copies.iter().map(|c| c.to + c.width).chain(i.defs.iter().filter(|d| d.place != NOWHERE).map(|d| d.place + d.width))).max().unwrap_or(0).max(FRAME);
    let mut places = Places(vec![0; top as usize + SIZE], Random(!seed));
    let mut values: HashMap<u32, Value> = HashMap::new();
    let mut world = random.next();
    let enter = |root: &Root, world: u64, values: &mut HashMap<u32, Value>, places: &mut Places| {
        places.junk(0, u32::MAX);
        for (n, d) in root.defs.iter().enumerate() {
            let v = bytes(mix(world ^ n as u64));
            values.insert(d.value, v);
            if d.place != NOWHERE {
                places.write(d.place, d.width, &v);
            }
        }
        root.block as usize
    };
    let mut block = enter(&m.roots[0], world, &mut values, &mut places);
    let mut index = 0;
    for _ in 0..steps {
        visit(block, index);
        let i = &m.blocks[block].code[index];
        for c in &i.copies {
            let data = match c.from {
                Source::Place(p) => places.read(p),
                Source::Constant(k) => constant(k),
            };
            places.write(c.to, c.width, &data);
        }
        let mut found: Vec<Value> = i.uses.iter().map(|u| places.read(u.place)).collect();
        for s in &i.destroys {
            places.junk(s.from, s.to);
        }
        for d in i.defs.iter().filter(|d| d.place != NOWHERE) {
            places.hit(d.place, d.width);
        }
        let mut all = mix(world ^ (block as u64) << 32 ^ index as u64);
        for (u, f) in i.uses.iter().zip(&mut found) {
            if u.late {
                *f = places.read(u.place);
            }
            let Some(meant) = values.get(&u.value) else { return true };
            let width = u.width as usize;
            if meant[..width] != f[..width] {
                return true;
            }
            for b in &meant[..width] {
                all = mix(all ^ u64::from(*b));
            }
        }
        for (n, d) in i.defs.iter().enumerate() {
            let v = bytes(mix(all ^ n as u64));
            values.insert(d.value, v);
            if d.place != NOWHERE {
                places.write(d.place, d.width, &v);
            }
        }
        world = mix(all ^ 0x77);
        if m.roots.len() > 1 && random.below(24) == 0 {
            let k = 1 + random.below(m.roots.len() - 1);
            block = enter(&m.roots[k], world, &mut values, &mut places);
            index = 0;
            continue;
        }
        index += 1;
        if index < m.blocks[block].code.len() {
            continue;
        }
        let next = &m.blocks[block].next;
        if next.is_empty() {
            return false;
        }
        let e = next[random.below(next.len())];
        let to = &m.blocks[e.to as usize];
        let taken: Vec<(u32, Option<Value>)> = to
            .phis
            .iter()
            .map(|p| {
                (p.value, match p.args[e.arg as usize] {
                    Arg::Value(v) => values.get(&v).copied(),
                    Arg::Constant(k) => Some(constant(k)),
                })
            })
            .collect();
        for (v, data) in taken {
            match data {
                Some(data) => values.insert(v, data),
                None => values.remove(&v),
            };
        }
        block = e.to as usize;
        index = 0;
    }
    false
}
