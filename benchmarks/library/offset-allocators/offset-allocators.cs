// Port of offset-allocators.sb. .NET has no allocator of offsets, so each is
// written here as Sable.Core has it: "buddy" a BuddyAllocator, free blocks
// as bits, a level for each size; "range" a RangeAllocator, its free runs in
// a two-level segregated fit, the ranges out in a table by where they start.

[Benchmark("library/offset-allocators", "buddy")]
[Benchmark("library/offset-allocators", "range")]
static class LibraryOffsetAllocators {
    const long Span = 64L << 20;
    const int Kept = 512;
    const int Requests = 100_000;

    static long Size(long i) {
        checked {
            var k = i * 2654435761 % 1000;
            return k < 700 ? 256 + k * 8 : k < 950 ? 8192 + k * 16 : 65536;
        }
    }

    sealed class Buddy {
        readonly ulong[] bits;
        readonly int[] levelStart, lowestWord;
        readonly long[] freeBlocks;
        readonly byte[] levelOut;
        readonly long minimumBlockSize;
        public long Count;

        public Buddy(long capacity, long minimumBlockSize) {
            this.minimumBlockSize = minimumBlockSize;
            var levels = Log2(capacity) - Log2(minimumBlockSize) + 1;
            levelStart = new int[levels];
            lowestWord = new int[levels];
            freeBlocks = new long[levels];
            var start = 0;
            for (var level = 0; level < levels; level++) {
                levelStart[level] = lowestWord[level] = start;
                start += (int)((capacity / (minimumBlockSize << level) + 63) / 64);
            }

            bits = new ulong[start];
            levelOut = new byte[capacity / minimumBlockSize];
            MarkFree(levels - 1, 0);
        }

        static int Log2(long value) => 63 - (int)long.LeadingZeroCount(value);

        long BlockSize(int level) => minimumBlockSize << level;

        (int Word, ulong Bit) Place(int level, long offset) {
            var index = offset / BlockSize(level);
            return (levelStart[level] + (int)(index >> 6), 1UL << (int)(index & 63));
        }

        void MarkFree(int level, long offset) {
            var (word, bit) = Place(level, offset);
            bits[word] |= bit;
            freeBlocks[level]++;
            if (word < lowestWord[level]) {
                lowestWord[level] = word;
            }
        }

        void ClearFree(int level, long offset) {
            var (word, bit) = Place(level, offset);
            bits[word] &= ~bit;
            freeBlocks[level]--;
        }

        bool IsFree(int level, long offset) {
            var (word, bit) = Place(level, offset);
            return (bits[word] & bit) != 0;
        }

        public (long Start, long End)? Allocate(long size, long alignment) {
            var wanted = Math.Max(Math.Max(size, alignment), minimumBlockSize);
            var level = Log2((long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)wanted)) - Log2(minimumBlockSize);
            var found = level;
            while (found < freeBlocks.Length && freeBlocks[found] == 0) {
                found++;
            }

            if (found == freeBlocks.Length) {
                return null;
            }

            var word = lowestWord[found];
            while (bits[word] == 0) {
                word++;
            }

            lowestWord[found] = word;
            var block = (((long)(word - levelStart[found]) << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits[word])) * BlockSize(found);
            ClearFree(found, block);
            while (found > level) {
                found--;
                MarkFree(found, block + BlockSize(found));
            }

            levelOut[block / minimumBlockSize] = (byte)(level + 1);
            Count++;
            return (block, block + BlockSize(level));
        }

        public void Free(long offset) {
            var held = levelOut[offset / minimumBlockSize];
            if (held == 0) {
                throw new InvalidOperationException($"no block starting at {offset} is allocated");
            }

            levelOut[offset / minimumBlockSize] = 0;
            Count--;
            var level = held - 1;
            var block = offset;
            while (level < freeBlocks.Length - 1) {
                var buddy = block ^ BlockSize(level);
                if (!IsFree(level, buddy)) {
                    break;
                }

                ClearFree(level, buddy);
                block = Math.Min(block, buddy);
                level++;
            }

            MarkFree(level, block);
        }
    }

    struct Piece {
        public long Start, End;
        public bool IsFree;
        public int Prev, Next, PreviousFree, NextFree;
    }

    sealed class Ranges {
        Piece[] nodes = new Piece[16];
        int nodeCount, spare = -1;
        readonly int[] heads = new int[64 * 16];
        ulong levels;
        readonly ulong[] classes = new ulong[64];
        int[] slots = new int[16];
        int slotBits = 4;
        readonly long capacity;
        public int Count;

        public Ranges(long capacity) {
            this.capacity = capacity;
            Array.Fill(heads, -1);
            Array.Fill(slots, -1);
            Push(NewPiece(0, capacity, -1, -1));
        }

        static int ClassOf(long size) {
            if (size < 16) {
                return (int)size;
            }

            var bit = 63 - (int)long.LeadingZeroCount(size);
            return ((bit - 3) << 4) | (int)((size >> (bit - 4)) - 16);
        }

        static int RoundedClass(long size) =>
            size < 16 ? (int)size : ClassOf(size + (1L << (63 - (int)long.LeadingZeroCount(size) - 4)) - 1);

        int FirstClass(int c) {
            var level = c >> 4;
            var here = classes[level] & (~0UL << (c & 15));
            if (here != 0) {
                return (level << 4) | System.Numerics.BitOperations.TrailingZeroCount(here);
            }

            if (level == 63) {
                return -1;
            }

            var above = levels & (~0UL << (level + 1));
            if (above == 0) {
                return -1;
            }

            var next = System.Numerics.BitOperations.TrailingZeroCount(above);
            return (next << 4) | System.Numerics.BitOperations.TrailingZeroCount(classes[next]);
        }

        int NewPiece(long start, long end, int prev, int next) {
            var node = new Piece { Start = start, End = end, IsFree = true, Prev = prev, Next = next, PreviousFree = -1, NextFree = -1 };
            if (spare >= 0) {
                var i = spare;
                spare = nodes[i].Next;
                nodes[i] = node;
                return i;
            }

            if (nodeCount == nodes.Length) {
                Array.Resize(ref nodes, nodes.Length * 2);
            }

            nodes[nodeCount] = node;
            return nodeCount++;
        }

        bool Holds(int i, long size, long mask) => ((nodes[i].Start + mask) & ~mask) <= nodes[i].End - size;

        int Walk(long size, long mask) {
            for (var c = FirstClass(ClassOf(size)); c >= 0; c = c == 64 * 16 - 1 ? -1 : FirstClass(c + 1)) {
                for (var i = heads[c]; i >= 0; i = nodes[i].NextFree) {
                    if (Holds(i, size, mask)) {
                        return i;
                    }
                }
            }

            return -1;
        }

        void Push(int i) {
            var c = ClassOf(nodes[i].End - nodes[i].Start);
            var head = heads[c];
            nodes[i].PreviousFree = -1;
            nodes[i].NextFree = head;
            if (head >= 0) {
                nodes[head].PreviousFree = i;
            }

            heads[c] = i;
            levels |= 1UL << (c >> 4);
            classes[c >> 4] |= 1UL << (c & 15);
        }

        void Unlink(int i) {
            var previous = nodes[i].PreviousFree;
            var next = nodes[i].NextFree;
            if (next >= 0) {
                nodes[next].PreviousFree = previous;
            }

            if (previous >= 0) {
                nodes[previous].NextFree = next;
                return;
            }

            var c = ClassOf(nodes[i].End - nodes[i].Start);
            heads[c] = next;
            if (next < 0) {
                classes[c >> 4] &= ~(1UL << (c & 15));
                if (classes[c >> 4] == 0) {
                    levels &= ~(1UL << (c >> 4));
                }
            }
        }

        int Home(long offset) => (int)(((ulong)offset * 0x9E3779B97F4A7C15UL) >> (64 - slotBits));

        int Slot(long offset) {
            var mask = slots.Length - 1;
            var s = Home(offset);
            while (slots[s] >= 0 && nodes[slots[s]].Start != offset) {
                s = (s + 1) & mask;
            }

            return s;
        }

        void Vacate(int at) {
            var mask = slots.Length - 1;
            var hole = at;
            for (var s = (at + 1) & mask; slots[s] >= 0; s = (s + 1) & mask) {
                if (((s - Home(nodes[slots[s]].Start)) & mask) >= ((s - hole) & mask)) {
                    slots[hole] = slots[s];
                    hole = s;
                }
            }

            slots[hole] = -1;
        }

        void Grow() {
            var old = slots;
            slots = new int[old.Length * 2];
            Array.Fill(slots, -1);
            slotBits++;
            foreach (var i in old) {
                if (i >= 0) {
                    slots[Slot(nodes[i].Start)] = i;
                }
            }
        }

        public (long Start, long End)? Allocate(long size, long alignment) {
            if (size > capacity) {
                return null;
            }

            var mask = alignment - 1;
            var c = FirstClass(RoundedClass(size));
            if (c >= 0 && !Holds(heads[c], size, mask)) {
                c = alignment > 1 && size <= capacity - mask ? FirstClass(RoundedClass(size + mask)) : -1;
            }

            var i = c >= 0 ? heads[c] : Walk(size, mask);
            if (i < 0) {
                return null;
            }

            var run = nodes[i];
            var start = (run.Start + mask) & ~mask;
            var end = start + size;
            Unlink(i);
            nodes[i].Start = start;
            nodes[i].End = end;
            nodes[i].IsFree = false;
            if (start > run.Start) {
                var before = NewPiece(run.Start, start, run.Prev, i);
                if (run.Prev >= 0) {
                    nodes[run.Prev].Next = before;
                }

                nodes[i].Prev = before;
                Push(before);
            }

            if (end < run.End) {
                var after = NewPiece(end, run.End, i, run.Next);
                if (run.Next >= 0) {
                    nodes[run.Next].Prev = after;
                }

                nodes[i].Next = after;
                Push(after);
            }

            if ((Count + 1) * 2 > slots.Length) {
                Grow();
            }

            slots[Slot(start)] = i;
            Count++;
            return (start, end);
        }

        public void Free(long offset) {
            var s = Slot(offset);
            var i = slots[s];
            if (i < 0) {
                throw new InvalidOperationException($"no range starting at {offset} is allocated");
            }

            Vacate(s);
            Count--;
            nodes[i].IsFree = true;
            var p = nodes[i].Prev;
            if (p >= 0 && nodes[p].IsFree) {
                var before = nodes[p];
                Unlink(p);
                nodes[i].Start = before.Start;
                nodes[i].Prev = before.Prev;
                if (before.Prev >= 0) {
                    nodes[before.Prev].Next = i;
                }

                nodes[p].Next = spare;
                spare = p;
            }

            var n = nodes[i].Next;
            if (n >= 0 && nodes[n].IsFree) {
                var after = nodes[n];
                Unlink(n);
                nodes[i].End = after.End;
                nodes[i].Next = after.Next;
                if (after.Next >= 0) {
                    nodes[after.Next].Prev = i;
                }

                nodes[n].Next = spare;
                spare = n;
            }

            Push(i);
        }
    }

    static string RunBuddy() {
        checked {
            var heap = new Buddy(Span, 256);
            var ring = new long[Kept];
            Array.Fill(ring, -1);
            long total = 0;
            for (var i = 0; i < Requests; i++) {
                var slot = i % Kept;
                if (ring[slot] >= 0) {
                    heap.Free(ring[slot]);
                }

                var block = heap.Allocate(Size(i), 256)!.Value;
                ring[slot] = block.Start;
                total += block.End - block.Start;
            }

            return $"{total} {heap.Count}";
        }
    }

    static string RunRange() {
        checked {
            var heap = new Ranges(Span);
            var ring = new long[Kept];
            Array.Fill(ring, -1);
            long total = 0;
            for (var i = 0; i < Requests; i++) {
                var slot = i % Kept;
                if (ring[slot] >= 0) {
                    heap.Free(ring[slot]);
                }

                var block = heap.Allocate(Size(i), 256)!.Value;
                ring[slot] = block.Start;
                total += block.End - block.Start;
            }

            return $"{total} {heap.Count}";
        }
    }

    public static Func<string> Setup(string how) => how == "buddy" ? RunBuddy : RunRange;
}
