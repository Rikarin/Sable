// Port of directory-list.sb.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::fs;
use std::io;
use std::path::Path;

fn run(root: &Path) -> io::Result<String> {
    let mut files: i64 = 0;
    let mut characters: i64 = 0;
    for _ in 0..10 {
        for entry in fs::read_dir(root)? {
            let entry = entry?;
            files += i64::from(entry.file_type()?.is_file());
            characters += entry.file_name().len() as i64;
        }
    }

    Ok(format!("{files} {characters}"))
}

fn main() -> io::Result<()> {
    let root = std::env::current_dir()?.join("directory-list-rust");
    fs::create_dir_all(&root)?;
    for i in 0..5000 {
        fs::write(root.join(format!("a file of some name {i}.txt")), b"")?;
    }

    bench::run(|| run(&root).unwrap());
    fs::remove_dir_all(&root)
}
