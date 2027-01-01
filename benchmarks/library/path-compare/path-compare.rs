// Port of path-compare.sb.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::collections::hash_map::DefaultHasher;
use std::hash::{Hash, Hasher};
use std::path::{Path, PathBuf};

fn paths(end: &str) -> Vec<PathBuf> {
    (0..1000)
        .map(|i| PathBuf::from(format!("/home/ana/project/src/module {}/notes {i}.txt{end}", i % 10)))
        .collect()
}

fn hash(path: &Path) -> u64 {
    let mut hasher = DefaultHasher::new();
    path.hash(&mut hasher);
    hasher.finish()
}

fn main() {
    let first = paths("");
    let same = paths("");
    let other = paths("/");
    let inside = Path::new("/home/ana/project/src/module 3");
    bench::run(|| {
        let mut equal = 0;
        let mut before = 0;
        let mut within = 0;
        for i in 0..1000 {
            equal += i32::from(first[i] == same[i]);
            equal += i32::from(first[i] == other[i]);
            equal += i32::from(i > 0 && first[i] == first[i - 1]);
            before += i32::from(i > 0 && first[i - 1] < first[i]);
            within += i32::from(first[i].starts_with(inside));
            equal += i32::from(hash(&first[i]) == hash(&other[i]));
        }
        format!("{equal} {before} {within}")
    });
}
