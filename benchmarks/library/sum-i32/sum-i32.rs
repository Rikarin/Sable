// Port of sum-i32.sb, with Rust's iterators; overflow-checks on, as built.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn main() {
    let xs: Vec<i32> = (0..100_000).map(|i| i % 17 - 8).collect();

    bench::run(|| {
        let mut total: i64 = 0;
        for _ in 0..1000 {
            total += black_box(&xs).iter().sum::<i32>() as i64;
        }
        format!("{total}")
    });
}
