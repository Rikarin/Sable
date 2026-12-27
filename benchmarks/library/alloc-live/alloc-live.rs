// Port of alloc-live.sb: threads that each build 32 MB of boxed values and
// keep them until they are done, all of one size or each those of another.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;
use std::thread;

const SIZES: [usize; 8] = [12, 16, 24, 32, 48, 64, 96, 128];

struct Block {
    words: Vec<u64>,
}

fn main() {
    // '"sizes", 8', its outer quotes gone.
    let case = bench::case();
    let apart = case.starts_with("sizes");
    let threads: usize = case.rsplit(' ').next().and_then(|count| count.parse().ok()).unwrap_or(8);
    bench::run(|| {
        let total: usize = thread::scope(|scope| {
            let running: Vec<_> = (0..threads)
                .map(|t| {
                    scope.spawn(move || {
                        let words = if apart { SIZES[t % 8] } else { 32 };
                        let live: Vec<Box<Block>> = (0..(32 << 20) / (words * 8))
                            .map(|_| black_box(Box::new(Block { words: vec![1; words] })))
                            .collect();
                        live.len() * live[0].words.len()
                    })
                })
                .collect();
            running.into_iter().map(|thread| thread.join().unwrap()).sum()
        });
        format!("{total}")
    });
}
