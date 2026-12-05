// Port of audio-mix.sb: C has no mixer of its own, so AudioMixer's as it is:
// looping stereo voices, each at its gain, added into a block of interleaved
// floats that is cleared first. The case is the voice count compare.py
// passes after --case.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

typedef struct {
    float *samples;
    int64_t frames, position;
    float gain;
    int playing;
} Voice;

static Voice *voices;
static int64_t voice_count;
static float block[960];

static void render(float *into, int64_t frames) {
    memset(into, 0, (size_t)frames * 2 * sizeof(float));
    for (int64_t v = 0; v < voice_count; v++) {
        Voice *voice = &voices[v];
        if (!voice->playing) {
            continue;
        }

        int64_t position = voice->position, frame = 0;
        float g = voice->gain;
        while (frame < frames) {
            int64_t run = frames - frame < voice->frames - position ? frames - frame : voice->frames - position;
            float *to = into + frame * 2;
            const float *from = voice->samples + position * 2;
            for (int64_t i = 0; i < run * 2; i++) {
                to[i] += from[i] * g;
            }

            frame += run;
            position += run;
            if (position == voice->frames) {
                position = 0;
            }
        }

        voice->position = position;
    }
}

static void run(void) {
    for (int64_t v = 0; v < voice_count; v++) {
        voices[v].position = 0;
        voices[v].gain = (float)(v % 4 + 1) / 8.0f;
        voices[v].playing = 1;
    }

    double total = 0;
    for (int r = 0; r < 100; r++) {
        render((float *)opaque(block), 480);
        for (int i = 0; i < 960; i++) {
            total += block[i];
        }
    }

    bench_printf("%lld", (long long)llround(total * 1000));
}

int main(int argc, char **argv) {
    voice_count = 8;
    for (int i = 1; i + 1 < argc; i++) {
        if (strcmp(argv[i], "--case") == 0) {
            voice_count = atoll(argv[i + 1] + (argv[i + 1][0] == '('));
        }
    }

    voices = xrealloc(NULL, (size_t)voice_count * sizeof(Voice));
    for (int64_t v = 0; v < voice_count; v++) {
        int64_t frames = 4000 + v * 97;
        voices[v] = (Voice){xrealloc(NULL, (size_t)frames * 2 * sizeof(float)), frames, 0, 0, 0};
        for (int64_t i = 0; i < frames * 2; i++) {
            voices[v].samples[i] = (float)((i * 37 + v * 11) % 200 - 100) / 100.0f;
        }
    }

    return bench_main(argc, argv, run);
}
