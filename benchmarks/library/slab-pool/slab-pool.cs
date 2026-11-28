// Port of slab-pool.sb. .NET has no pool of generational handles, so "slab"
// is SlabPool<T> as Sable.Core has it, written here over arrays: a slot and a
// generation for each value, odd while it holds one, and the slots emptied,
// the last at the end. "dictionary" is a Dictionary<long, Body>, the general
// way, as in Sable.

[Benchmark("library/slab-pool", "slab")]
[Benchmark("library/slab-pool", "dictionary")]
static class LibrarySlabPool {
    struct Body(long x, long speed) {
        public long X = x;
        public long Speed = speed;
    }

    readonly record struct Handle(int Index, long Generation);

    sealed class Pool<T>(int capacity) {
        readonly List<T?> slots = new(capacity);
        readonly List<long> generations = new(capacity);
        readonly List<int> vacant = [];

        public int Count { get; private set; }

        public Handle Insert(T value) {
            Count++;
            if (vacant.Count > 0) {
                var index = vacant[^1];
                vacant.RemoveAt(vacant.Count - 1);
                generations[index]++;
                slots[index] = value;
                return new Handle(index, generations[index]);
            }

            slots.Add(value);
            generations.Add(1);
            return new Handle(slots.Count - 1, 1);
        }

        bool Contains(Handle handle) => handle.Index >= 0 && handle.Index < generations.Count && generations[handle.Index] == handle.Generation;

        public T this[Handle handle] {
            get => Contains(handle) ? slots[handle.Index]! : throw new InvalidOperationException("a stale handle");
            set => slots[Contains(handle) ? handle.Index : throw new InvalidOperationException("a stale handle")] = value;
        }

        public bool Remove(Handle handle) {
            if (!Contains(handle)) {
                return false;
            }

            slots[handle.Index] = default;
            generations[handle.Index]++;
            vacant.Add(handle.Index);
            Count--;
            return true;
        }
    }

    const int Live = 10_000;
    const int Rounds = 20;

    static string Slab() {
        checked {
            var pool = new Pool<Body>(Live);
            var handles = new List<Handle>();
            for (var i = 0; i < Live; i++) {
                handles.Add(pool.Insert(new Body(i, i % 7)));
            }

            long total = 0;
            for (var round = 0; round < Rounds; round++) {
                for (var i = round % 4; i < Live; i += 4) {
                    pool.Remove(handles[i]);
                    handles[i] = pool.Insert(new Body(round, i % 5));
                }

                foreach (var handle in handles) {
                    var body = pool[handle];
                    body.X += body.Speed;
                    pool[handle] = body;
                    total += body.X;
                }
            }

            return $"{total} {pool.Count}";
        }
    }

    static string Dictionary() {
        checked {
            var bodies = new Dictionary<long, Body>();
            var keys = new List<long>();
            long next = 0;
            for (var i = 0; i < Live; i++) {
                bodies[next] = new Body(i, i % 7);
                keys.Add(next);
                next++;
            }

            long total = 0;
            for (var round = 0; round < Rounds; round++) {
                for (var i = round % 4; i < Live; i += 4) {
                    bodies.Remove(keys[i]);
                    bodies[next] = new Body(round, i % 5);
                    keys[i] = next;
                    next++;
                }

                foreach (var key in keys) {
                    var body = bodies[key];
                    body.X += body.Speed;
                    bodies[key] = body;
                    total += body.X;
                }
            }

            return $"{total} {bodies.Count}";
        }
    }

    public static Func<string> Setup(string how) => how == "slab" ? Slab : Dictionary;
}
