// Port of audio-mix.sb: Rust has no mixer of its own, so AudioMixer's as it
// is: looping stereo voices, each at its gain, added into a block of
// interleaved floats that is cleared first. The case is the voice count
// compare.py passes.

#[path = "../../support/rust/bench.rs"]
mod bench;

use std::hint::black_box;

struct Voice {
    samples: Vec<f32>,
    position: usize,
    gain: f32,
    playing: bool,
}

fn render(voices: &mut [Voice], block: &mut [f32]) {
    block.fill(0.0);
    let frames = block.len() / 2;
    for voice in voices.iter_mut() {
        if !voice.playing {
            continue;
        }

        let length = voice.samples.len() / 2;
        let mut position = voice.position;
        let mut frame = 0;
        while frame < frames {
            let run = (frames - frame).min(length - position);
            let into = &mut block[frame * 2..(frame + run) * 2];
            let from = &voice.samples[position * 2..(position + run) * 2];
            for (to, s) in into.iter_mut().zip(from) {
                *to += s * voice.gain;
            }

            frame += run;
            position += run;
            if position == length {
                position = 0;
            }
        }

        voice.position = position;
    }
}

fn main() {
    let count: usize = bench::case().parse().unwrap_or(8);
    let mut voices: Vec<Voice> = (0..count)
        .map(|v| {
            let frames = 4000 + v * 97;
            let samples = (0..frames * 2).map(|i| (((i * 37 + v * 11) % 200) as i64 - 100) as f32 / 100.0).collect();
            Voice { samples, position: 0, gain: 0.0, playing: false }
        })
        .collect();
    let mut block = vec![0.0f32; 960];

    bench::run(|| {
        for (v, voice) in voices.iter_mut().enumerate() {
            voice.position = 0;
            voice.gain = (v % 4 + 1) as f32 / 8.0;
            voice.playing = true;
        }

        let mut total = 0.0f64;
        for _ in 0..100 {
            render(black_box(&mut voices), &mut block);
            for s in &block {
                total += *s as f64;
            }
        }

        format!("{}", (total * 1000.0).round() as i64)
    });
}
