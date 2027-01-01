// Port of sorted-set.sb.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::collections::BTreeSet;

fn main() {
    let mut values: Vec<i64> = Vec::new();
    let mut x: i64 = 12345;
    for _ in 0..200000 {
        x = (x * 1103515245 + 12345) % 2147483648;
        values.push(x);
    }
    let others: Vec<i64> = values.iter().enumerate().map(|(i, &value)| if i % 2 == 0 { value } else { value + 1 }).collect();

    bench::run(|| {
        let mut members: BTreeSet<i64> = BTreeSet::new();
        for &value in &values {
            members.insert(value);
        }
        let mut hits = 0;
        for value in &values {
            if members.contains(value) {
                hits += 1;
            }
            if members.contains(&(value + 2147483648)) {
                hits += 1;
            }
        }
        for i in (0..200000).step_by(3) {
            members.remove(&values[i]);
        }
        let mut total: i64 = 0;
        for value in &members {
            total = (total * 31 + value) % 1000000007;
        }
        let few: BTreeSet<i64> = values[..20].iter().copied().collect();
        let mut shared = 0;
        for _ in 0..50 {
            members.extend(&few);
            shared += members.intersection(&few).count();
            for value in &few {
                members.remove(value);
            }
            if members.is_disjoint(&few) {
                shared += 1;
            }
        }
        let many: BTreeSet<i64> = others.iter().copied().collect();
        let all: BTreeSet<i64> = members.union(&many).copied().collect();
        let both: BTreeSet<i64> = members.intersection(&many).copied().collect();
        shared += all.len() + both.len();
        for value in &many {
            members.remove(value);
        }
        format!("{shared} {} {hits} {total} {} {}", members.len(), members.first().unwrap(), members.last().unwrap())
    });
}
