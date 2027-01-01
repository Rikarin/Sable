// Port of text-builder.sb, with String.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::fmt::Write;

fn main() {
    if bench::case() == "reserved" {
        let line = "x".repeat(300);
        bench::run(|| {
            let mut builder = String::with_capacity(400000);
            for _ in 0..1000 {
                builder.push_str(std::hint::black_box(&line));
                builder.push('\n');
            }
            std::hint::black_box(&builder).len().to_string()
        });
        return;
    }

    bench::run(|| {
        let mut builder = String::new();
        for i in 0..1000000 {
            builder.push_str("item ");
            write!(builder, "{i}").unwrap();
            builder.push(';');
            if i % 10 == 0 {
                builder.push('\n');
            }
        }
        let built = builder.clone();

        for _ in 0..20 {
            builder.insert_str(builder.len() / 2, "<>");
        }
        builder.drain(..5);
        let edited = builder.replace("item", "it");
        format!("{} {}", std::hint::black_box(&built).len(), edited.len())
    });
}
