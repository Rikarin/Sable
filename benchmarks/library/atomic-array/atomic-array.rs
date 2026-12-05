// Port of atomic-array.sb: std has no pool, so a scoped thread a core, each
// a share of the triangles; AtomicI32's fetch_min and fetch_max.
#[path = "../../support/rust/bench.rs"]
mod bench;

use std::sync::atomic::{AtomicI32, Ordering::Relaxed};
use std::thread;

fn main() {
    bench::run(|| {
        const CELLS: usize = 1 << 20;
        const TRIANGLES: usize = 200_000;
        let owner: Vec<AtomicI32> = (0..CELLS).map(|_| AtomicI32::new(i32::MAX)).collect();
        let other: Vec<AtomicI32> = (0..CELLS).map(|_| AtomicI32::new(-1)).collect();
        let threads = thread::available_parallelism().unwrap().get();
        thread::scope(|scope| {
            for part in 0..threads {
                let (owner, other) = (&owner, &other);
                scope.spawn(move || {
                    for t in TRIANGLES * part / threads..TRIANGLES * (part + 1) / threads {
                        let first = (t * 7919) & (CELLS - 1);
                        let end = (first + 1 + t % 37).min(CELLS);
                        for texel in first..end {
                            owner[texel].fetch_min(t as i32, Relaxed);
                            other[texel].fetch_max(t as i32, Relaxed);
                        }
                    }
                });
            }
        });
        let mut sum = 0i64;
        for i in 0..CELLS {
            let least = owner[i].load(Relaxed);
            sum += (if least == i32::MAX { 0 } else { least as i64 }) + other[i].load(Relaxed) as i64;
        }
        format!("{sum}")
    });
}
