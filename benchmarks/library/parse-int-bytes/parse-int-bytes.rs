// Port of parse-int-bytes.sb: the bytes checked as UTF-8 and parsed, which
// is how stable Rust reads an integer from bytes.

#[path = "../../support/rust/bench.rs"]
mod bench;

fn number(bytes: &[u8]) -> i64 {
    std::str::from_utf8(bytes).unwrap().parse().unwrap()
}

fn main() {
    let mut bytes: Vec<u8> = Vec::new();
    let mut ends: Vec<usize> = Vec::new();
    let mut x: i64 = 12345;
    for i in 0..200000 {
        x = (x * 1103515245 + 12345) % 2147483648;
        bytes.extend_from_slice(format!("{}", if i % 2 == 0 { x } else { -x }).as_bytes());
        ends.push(bytes.len());
    }

    bench::run(|| {
        let mut total: i64 = 0;
        for _ in 0..5 {
            let mut start = 0;
            for &end in &ends {
                total += number(&bytes[start..end]);
                start = end;
            }

            start = 0;
            for &end in &ends {
                total -= number(&bytes[start..end]) / 2;
                start = end;
            }
        }
        format!("{total}")
    });
}
