// Port of byte-buffer.sb.

#[path = "../../support/rust/bench.rs"]
mod bench;

fn write_var_uint(buffer: &mut Vec<u8>, mut value: u64) {
    while value >= 0x80 {
        buffer.push(value as u8 & 0x7F | 0x80);
        value >>= 7;
    }
    buffer.push(value as u8);
}

fn main() {
    bench::run(|| {
        let names = ["identifier", "naïve café", "x", "a longer piece of text, of ASCII alone"];
        let mut buffer: Vec<u8> = Vec::new();
        let mut total: u64 = 0;
        for round in 0..10u64 {
            buffer.clear();
            for i in 0..10_000u64 {
                let name = names[(i & 3) as usize];
                buffer.extend_from_slice(&(i as u16).to_be_bytes());
                buffer.extend_from_slice(&((i * 7 + round) as u32).to_be_bytes());
                buffer.extend_from_slice(&(i * 1_000_003).to_be_bytes());
                write_var_uint(&mut buffer, i * round);
                buffer.push(name.len() as u8);
                buffer.extend_from_slice(name.as_bytes());
            }
            total += buffer.len() as u64;
            let mut at = 0;
            while at + 8 <= buffer.len() {
                let word = u64::from_be_bytes(buffer[at..at + 8].try_into().unwrap());
                total = (total + word % 1_000_000_007) % 1_000_000_007;
                at += 64;
            }
        }
        format!("{total}")
    });
}
