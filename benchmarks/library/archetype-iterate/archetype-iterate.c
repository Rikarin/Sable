// Port of archetype-iterate.sb: C has no entity component system, so the
// layout the .NET port has, Vixen's chunks: 16 KB of bytes a chunk, the
// entity column first and then one column a component, each aligned, and
// the system's loop over the columns cast from the bytes. The case is the
// entity count compare.py passes after --case.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

typedef struct { float x, y, z; } Position;
typedef struct { float x, y, z; } Velocity;
typedef struct { int32_t value; } Health;

typedef struct {
    unsigned char *bytes;
    int64_t count;
} Chunk;

enum { BUDGET = 16 * 1024, COLUMNS = 4 };
static const int64_t sizes[COLUMNS] = {8, 12, 12, 4};
static const int64_t alignments[COLUMNS] = {8, 4, 4, 4};

static Chunk *chunks;
static int64_t chunk_count, offsets[COLUMNS];

static void setup(int64_t count) {
    int64_t stride = 0, slack = 0;
    for (int c = 0; c < COLUMNS; c++) {
        stride += sizes[c];
        slack += alignments[c] - 1;
    }

    int64_t capacity = (BUDGET - slack) / stride;
    capacity = capacity < 1 ? 1 : capacity;
    int64_t offset = 0;
    for (int c = 0; c < COLUMNS; c++) {
        offset = (offset + alignments[c] - 1) & ~(alignments[c] - 1);
        offsets[c] = offset;
        offset += sizes[c] * capacity;
    }

    chunks = xrealloc(NULL, (size_t)((count + capacity - 1) / capacity) * sizeof(Chunk));
    for (int64_t i = 0; i < count; i++) {
        if (chunk_count == 0 || chunks[chunk_count - 1].count == capacity) {
            chunks[chunk_count].bytes = xrealloc(NULL, (size_t)offset);
            chunks[chunk_count].count = 0;
            chunk_count++;
        }

        Chunk *chunk = &chunks[chunk_count - 1];
        int64_t row = chunk->count++;
        ((uint64_t *)(chunk->bytes + offsets[0]))[row] = (uint64_t)i;
        ((Position *)(chunk->bytes + offsets[1]))[row] = (Position){0, 0, 0};
        ((Velocity *)(chunk->bytes + offsets[2]))[row] = (Velocity){1, 0, 0};
        ((Health *)(chunk->bytes + offsets[3]))[row] = (Health){(int32_t)(i % 100)};
    }
}

static void run(void) {
    Chunk *all = (Chunk *)opaque(chunks);
    for (int round = 0; round < 32; round++) {
        for (int64_t c = 0; c < chunk_count; c++) {
            Position *positions = (Position *)(all[c].bytes + offsets[1]);
            const Velocity *velocities = (const Velocity *)(all[c].bytes + offsets[2]);
            for (int64_t i = 0; i < all[c].count; i++) {
                positions[i].x = positions[i].x * 0.5f + velocities[i].x;
            }
        }
    }

    double total = 0;
    for (int64_t c = 0; c < chunk_count; c++) {
        const Position *positions = (const Position *)(chunks[c].bytes + offsets[1]);
        for (int64_t i = 0; i < chunks[c].count; i++) {
            total += positions[i].x;
        }
    }

    bench_printf("%lld", (long long)total);
}

int main(int argc, char **argv) {
    int64_t count = 10000;
    for (int i = 1; i + 1 < argc; i++) {
        if (strcmp(argv[i], "--case") == 0) {
            count = atoll(argv[i + 1] + (argv[i + 1][0] == '('));
        }
    }

    setup(count);
    return bench_main(argc, argv, run);
}
