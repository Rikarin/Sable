// Port of sorted-build.sb.

use std::collections::{BTreeMap, BTreeSet};

#[path = "../../support/rust/bench.rs"]
mod bench;

fn main() {
    let pairs: Vec<(i64, i64)> = (0..200_000).map(|i| (i * 3, i)).collect();
    let keys: Vec<i64> = (0..200_000).map(|i| i * 3).collect();
    bench::run(|| {
        let mut low: BTreeMap<i64, i64> = pairs.iter().copied().collect();
        let set: BTreeSet<i64> = keys.iter().copied().collect();
        let whole = low.len();
        let high = low.split_off(&keys[keys.len() / 2]);
        let taken: Vec<i64> = high.keys().copied().collect();
        format!("{} {} {} {} {}", whole, set.len(), low.len(), high.len(), taken[taken.len() - 1])
    });
}
