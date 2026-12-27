// Port of zip-sequences.sb, with Rust's iterators.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn main() {
    let xs: Vec<i64> = (0..1_000_000i64).map(|i| i % 1000).collect();
    let ys: Vec<i64> = (0..1_000_000i64).map(|i| i % 777).collect();
    bench::run(|| {
        let mut pairs: i64 = 0;
        let mut threes: i64 = 0;
        let mut chained: i64 = 0;
        for _ in 0..5 {
            for (x, y) in black_box(&xs).iter().zip(&ys) {
                pairs += x * y;
            }

            for ((x, y), z) in black_box(&xs).iter().zip(&ys).zip(&xs) {
                threes += x * y + z;
            }

            for x in black_box(&xs).iter().chain(&ys) {
                chained += x;
            }
        }

        let two: Vec<(i64, i64)> = xs.iter().copied().zip(ys.iter().copied()).collect();
        let three: Vec<((i64, i64), i64)> = xs.iter().copied().zip(ys.iter().copied()).zip(xs.iter().copied()).collect();
        let both: Vec<i64> = xs.iter().chain(&ys).copied().collect();
        let kept = black_box(&two).len() + black_box(&three).len() + black_box(&both).len();
        format!("{pairs} {threes} {chained} {kept}")
    });
}
