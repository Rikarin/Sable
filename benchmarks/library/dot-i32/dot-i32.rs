// Port of dot-i32.sb, with Rust's iterators; overflow-checks on, as built.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn dot(a: &[i32], b: &[i32]) -> i32 {
    a.iter().zip(b).map(|(x, y)| x * y).sum()
}

fn main() {
    let xs: Vec<i32> = (0..16384).map(|i| i % 17 - 8).collect();
    let ys: Vec<i32> = (0..16384).map(|i| i % 13 - 5).collect();

    bench::run(|| {
        let mut total: i64 = 0;
        for _ in 0..4000 {
            total += dot(black_box(&xs), &ys) as i64;
        }
        format!("{total}")
    });
}
