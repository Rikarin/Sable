// Port of dot-f64.sb: the same loop, in order, with Rust's iterators.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn dot(a: &[f64], b: &[f64]) -> f64 {
    a.iter().zip(b).map(|(x, y)| x * y).sum()
}

fn main() {
    let xs: Vec<f64> = (0..16384).map(|i| (i % 17) as f64 * 0.5).collect();
    let ys: Vec<f64> = (0..16384).map(|i| (i % 13) as f64 * 0.25).collect();

    bench::run(|| {
        let mut total = 0.0;
        for _ in 0..2000 {
            total += dot(black_box(&xs), &ys);
        }
        format!("{}", total as i64)
    });
}
