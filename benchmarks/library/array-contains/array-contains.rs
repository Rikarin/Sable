// Port of array-contains.sb, with slice::contains.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

fn main() {
    let mut values: Vec<i64> = (0..65536i64).map(|i| i % 97).collect();
    values[65530] = 999;

    bench::run(|| {
        let mut total: i64 = 0;
        for round in 0..1000i64 {
            let array = black_box(&values);
            total += if array.contains(&999) { round } else { 0 };
            total += if array.contains(&-1) { 1 } else { 0 };
        }
        format!("{total}")
    });
}
