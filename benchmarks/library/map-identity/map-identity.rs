// Port of map-identity.sb: std's HashMap keyed by each Rc's address.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::collections::HashMap;
use std::rc::Rc;

struct Node {
    id: i64,
}

fn main() {
    let n = 200000;
    let mut nodes: Vec<Rc<Node>> = Vec::new();
    let mut others: Vec<Rc<Node>> = Vec::new();
    for i in 0..n {
        nodes.push(Rc::new(Node { id: i as i64 }));
        others.push(Rc::new(Node { id: i as i64 }));
    }

    bench::run(|| {
        let mut map: HashMap<*const Node, i64> = HashMap::new();
        for node in &nodes {
            map.insert(Rc::as_ptr(node), node.id);
        }

        let mut sum: i64 = 0;
        for _ in 0..3 {
            for node in &nodes {
                sum += map.get(&Rc::as_ptr(node)).copied().unwrap_or(0);
            }
        }

        let mut misses: i64 = 0;
        for node in &others {
            if !map.contains_key(&Rc::as_ptr(node)) {
                misses += 1;
            }
        }

        for i in (0..n).step_by(2) {
            map.remove(&Rc::as_ptr(&nodes[i]));
        }

        let mut hits: i64 = 0;
        for node in &nodes {
            if map.contains_key(&Rc::as_ptr(node)) {
                hits += 1;
            }
        }
        format!("{} {sum} {misses} {hits}", map.len())
    });
}
