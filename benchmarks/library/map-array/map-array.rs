// Port of map-array.sb: iter().map().collect(); overflow-checks on, as built.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn main() {
    let values: Vec<i64> = (0..16384i64).map(|i| i * 7919 % 4001 - 2000).collect();

    bench::run(|| {
        let mut total: i64 = 0;
        for round in 0..2000usize {
            let mapped: Vec<i64> = black_box(&values).iter().map(|v| v * 2 + 1).collect();
            total += mapped[round % mapped.len()] + mapped.len() as i64;
        }
        format!("{total}")
    });
}
