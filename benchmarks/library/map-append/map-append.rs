// Port of map-append.sb: each key's Vec pushed to through get_mut.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::collections::HashMap;

fn main() {
    let values: Vec<i64> = (0..100000i64).map(|i| i * 7919 % 100000).collect();

    bench::run(|| {
        let mut lists: HashMap<i64, Vec<i64>> = HashMap::new();
        for key in 0..64 {
            lists.insert(key, Vec::new());
        }

        for &v in &values {
            let key = v % 64;
            lists.get_mut(&key).unwrap().push(v);
            if let Some(missing) = lists.get_mut(&(key + 64)) {
                missing.push(v);
            }
        }

        let mut total: i64 = 0;
        for key in 0..64 {
            let list = &lists[&key];
            total += key * list.len() as i64 + list[list.len() - 1];
        }

        format!("{} {}", lists.len(), total)
    });
}
