// Port of audio-mix.sb: .NET has no mixer of its own, so AudioMixer's as it
// is — looping stereo voices, each at its gain, added into a block of
// interleaved floats that is cleared first — over arrays and spans.
[Benchmark("library/audio-mix", 8)]
[Benchmark("library/audio-mix", 64)]
static class LibraryAudioMix {
    sealed class Voice {
        public float[] Samples = [];
        public int Position;
        public float Gain;
        public bool Playing;
    }

    static float[] Sound(int voice, int frames) {
        var samples = new float[frames * 2];
        for (var i = 0; i < frames * 2; i++) {
            samples[i] = (float)((i * 37 + voice * 11) % 200 - 100) / 100f;
        }

        return samples;
    }

    static void Render(Voice[] voices, Span<float> block) {
        block.Clear();
        var frames = block.Length / 2;
        foreach (var voice in voices) {
            if (!voice.Playing) {
                continue;
            }

            var source = voice.Samples;
            var length = source.Length / 2;
            var position = voice.Position;
            var g = voice.Gain;
            var frame = 0;
            while (frame < frames) {
                var run = Math.Min(frames - frame, length - position);
                var into = block.Slice(frame * 2, run * 2);
                var from = source.AsSpan(position * 2, run * 2);
                for (var i = 0; i < into.Length; i++) {
                    into[i] += from[i] * g;
                }

                frame += run;
                position += run;
                if (position == length) {
                    position = 0;
                }
            }

            voice.Position = position;
        }
    }

    public static Func<string> Setup(int count) {
        var voices = new Voice[count];
        for (var v = 0; v < count; v++) {
            voices[v] = new Voice { Samples = Sound(v, 4000 + v * 97) };
        }

        var block = new float[960];
        return () => {
            for (var v = 0; v < count; v++) {
                voices[v].Position = 0;
                voices[v].Gain = (float)(v % 4 + 1) / 8f;
                voices[v].Playing = true;
            }

            var total = 0.0;
            for (var r = 0; r < 100; r++) {
                Render(voices, block);
                foreach (var s in block) {
                    total += s;
                }
            }

            return $"{(long)Math.Round(total * 1000, MidpointRounding.AwayFromZero)}";
        };
    }
}
