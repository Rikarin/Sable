// Port of sort-unstable.sb, with std's sort_unstable (ipnsort); the case is
// the shape compare.py passes.

#[path = "../../support/rust/bench.rs"]
mod bench;

fn main() {
    let shape = bench::case();
    let mut values: Vec<i64> = Vec::with_capacity(1000000);
    let mut x: i64 = 42;
    for i in 0..1000000i64 {
        x = (x * 1103515245 + 12345) % 2147483648;
        values.push(match shape.as_str() {
            "random" => x,
            "sorted" => i,
            "reversed" => 1000000 - i,
            _ => x % 16,
        });
    }

    bench::run(|| {
        let mut a = values.clone();
        a.sort_unstable();
        format!("{} {} {} {}", a.is_sorted(), a[0], a[a.len() / 2], a[a.len() - 1])
    });
}
