// Port of mutex-threads.sb: threads and std's Mutex.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::sync::Mutex;
use std::thread;

fn main() {
    let threads: i64 = bench::case().parse().unwrap_or(8);
    let each = 1_000_000 / threads;
    bench::run(|| {
        let count = Mutex::new(0i64);
        thread::scope(|scope| {
            for _ in 0..threads {
                scope.spawn(|| {
                    for _ in 0..each {
                        *count.lock().unwrap() += 1;
                    }
                });
            }
        });
        let total = *count.lock().unwrap();
        format!("{total}")
    });
}
