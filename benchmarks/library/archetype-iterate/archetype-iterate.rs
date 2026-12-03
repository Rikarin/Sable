// Port of archetype-iterate.sb: Rust has no entity component system, so the
// layout the .NET port has, Vixen's chunks: 16 KB of bytes a chunk, the
// entity column first and then one column a component, each aligned, and
// the system's loop over slices cast from the bytes. The case is the entity
// count compare.py passes.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

#[derive(Clone, Copy)]
#[repr(C)]
struct Position {
    x: f32,
    y: f32,
    z: f32,
}

#[derive(Clone, Copy)]
#[repr(C)]
struct Velocity {
    x: f32,
    y: f32,
    z: f32,
}

#[derive(Clone, Copy)]
#[repr(C)]
struct Health {
    value: i32,
}

const BUDGET: usize = 16 * 1024;
const SIZES: [usize; 4] = [8, 12, 12, 4];
const ALIGNMENTS: [usize; 4] = [8, 4, 4, 4];

// A chunk's bytes, as u64s so the first column is aligned for its ids.
struct Chunk {
    words: Vec<u64>,
    count: usize,
}

impl Chunk {
    fn column<T>(&mut self, offset: usize) -> *mut T {
        unsafe { (self.words.as_mut_ptr() as *mut u8).add(offset) as *mut T }
    }
}

fn main() {
    let count: usize = bench::case().parse().unwrap_or(10_000);
    let stride: usize = SIZES.iter().sum();
    let slack: usize = ALIGNMENTS.iter().map(|a| a - 1).sum();
    let capacity = ((BUDGET - slack) / stride).max(1);
    let mut offsets = [0usize; 4];
    let mut offset = 0;
    for c in 0..4 {
        offset = (offset + ALIGNMENTS[c] - 1) & !(ALIGNMENTS[c] - 1);
        offsets[c] = offset;
        offset += SIZES[c] * capacity;
    }

    let mut chunks: Vec<Chunk> = Vec::new();
    for i in 0..count {
        if chunks.last().map_or(true, |c| c.count == capacity) {
            chunks.push(Chunk { words: vec![0; offset.div_ceil(8)], count: 0 });
        }

        let chunk = chunks.last_mut().unwrap();
        let row = chunk.count;
        chunk.count += 1;
        unsafe {
            *chunk.column::<u64>(offsets[0]).add(row) = i as u64;
            *chunk.column::<Position>(offsets[1]).add(row) = Position { x: 0.0, y: 0.0, z: 0.0 };
            *chunk.column::<Velocity>(offsets[2]).add(row) = Velocity { x: 1.0, y: 0.0, z: 0.0 };
            *chunk.column::<Health>(offsets[3]).add(row) = Health { value: (i % 100) as i32 };
        }
    }

    bench::run(|| {
        for _ in 0..32 {
            for chunk in black_box(&mut chunks).iter_mut() {
                let n = chunk.count;
                let positions = unsafe { std::slice::from_raw_parts_mut(chunk.column::<Position>(offsets[1]), n) };
                let velocities = unsafe { std::slice::from_raw_parts(chunk.column::<Velocity>(offsets[2]), n) };
                for (p, v) in positions.iter_mut().zip(velocities) {
                    p.x = p.x * 0.5 + v.x;
                }
            }
        }

        let mut total = 0.0f64;
        for chunk in chunks.iter_mut() {
            let n = chunk.count;
            let positions = unsafe { std::slice::from_raw_parts(chunk.column::<Position>(offsets[1]), n) };
            for p in positions {
                total += p.x as f64;
            }
        }

        format!("{}", total as i64)
    });
}
