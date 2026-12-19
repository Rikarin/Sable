// Port of alloc-threads.sb: threads making boxed values a thousand at a time
// and letting them go.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;
use std::thread;

struct Node {
    value: i64,
}

fn main() {
    let threads: i64 = bench::case().parse().unwrap_or(8);
    let each = 2_000_000 / threads;
    bench::run(|| {
        let total: i64 = thread::scope(|scope| {
            let running: Vec<_> = (0..threads)
                .map(|_| {
                    scope.spawn(|| {
                        let mut sum = 0i64;
                        let mut made = 0;
                        while made < each {
                            let nodes: Vec<Box<Node>> = (0..1000).map(|i| black_box(Box::new(Node { value: i }))).collect();
                            sum += nodes[999].value;
                            made += 1000;
                        }
                        sum
                    })
                })
                .collect();
            running.into_iter().map(|thread| thread.join().unwrap()).sum()
        });
        format!("{total}")
    });
}
