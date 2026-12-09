// Port of tree-rewrite.sb: a Box per node, each rewrite moving the box it
// is given and changing it in place, as Rust's ownership lets it.

#[path = "../../support/rust/bench.rs"]
mod bench;

struct Node {
    key: i64,
    value: i64,
    left: Option<Box<Node>>,
    right: Option<Box<Node>>,
}

fn build(low: i64, high: i64) -> Option<Box<Node>> {
    if low >= high {
        return None;
    }
    let middle = low + (high - low) / 2;
    Some(Box::new(Node { key: middle, value: middle, left: build(low, middle), right: build(middle + 1, high) }))
}

fn bump(tree: Option<Box<Node>>) -> Option<Box<Node>> {
    let mut node = tree?;
    node.value += 1;
    node.left = bump(node.left.take());
    node.right = bump(node.right.take());
    Some(node)
}

fn insert(tree: Option<Box<Node>>, key: i64) -> Box<Node> {
    let Some(mut node) = tree else {
        return Box::new(Node { key, value: key, left: None, right: None });
    };
    if key < node.key {
        node.left = Some(insert(node.left.take(), key));
    } else if key > node.key {
        node.right = Some(insert(node.right.take(), key));
    } else {
        node.value += key;
    }
    node
}

fn sum(tree: &Option<Box<Node>>) -> i64 {
    match tree {
        None => 0,
        Some(node) => node.value + sum(&node.left) + sum(&node.right),
    }
}

fn count(tree: &Option<Box<Node>>) -> i64 {
    match tree {
        None => 0,
        Some(node) => 1 + count(&node.left) + count(&node.right),
    }
}

fn main() {
    bench::run(|| {
        let size: i64 = 1 << 16;
        let mut tree = build(0, size);
        for _ in 0..20 {
            tree = bump(tree);
        }
        for i in 0..20000i64 {
            tree = Some(insert(tree, i * 7919 % (size * 2)));
        }
        format!("{} nodes, values summing to {}", count(&tree), sum(&tree))
    });
}
