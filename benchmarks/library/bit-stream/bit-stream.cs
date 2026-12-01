using System.Numerics;

// Port of bit-stream.sb. .NET has no bit stream nor quantisation, so this is
// what a C# engine writes for itself: the same bits, low first, with the
// same quantisation in double and the same smallest three.
[Benchmark("library/bit-stream")]
static class LibraryBitStream {
    sealed class BitWriter {
        byte[] _bytes = new byte[256];
        int _count;
        ulong _pending;
        int _pendingCount;

        public int BitCount => _count * 8 + _pendingCount;

        public void Write(ulong value, int count) {
            if (count > 56) {
                Write(value, 32);
                Write(value >> 32, count - 32);
                return;
            }

            var kept = count == 64 ? value : value & ((1UL << count) - 1);
            _pending |= kept << _pendingCount;
            _pendingCount += count;
            while (_pendingCount >= 8) {
                if (_count == _bytes.Length) {
                    Array.Resize(ref _bytes, _bytes.Length * 2);
                }

                _bytes[_count++] = (byte)_pending;
                _pending >>= 8;
                _pendingCount -= 8;
            }
        }

        public void Write(bool value) => Write(value ? 1UL : 0, 1);

        public ReadOnlySpan<byte> Finish() {
            if (_pendingCount > 0) {
                Write(0, 8 - _pendingCount);
            }

            return _bytes.AsSpan(0, _count);
        }

        public void Clear() {
            _count = 0;
            _pending = 0;
            _pendingCount = 0;
        }
    }

    ref struct BitReader(ReadOnlySpan<byte> bytes) {
        readonly ReadOnlySpan<byte> _bytes = bytes;
        int _cursor;

        public ulong Read(int count) {
            if (count > _bytes.Length * 8 - _cursor) {
                throw new InvalidDataException("past the end");
            }

            ulong result = 0;
            var got = 0;
            while (got < count) {
                var offset = _cursor & 7;
                var take = Math.Min(8 - offset, count - got);
                var part = ((ulong)_bytes[_cursor >> 3] >> offset) & ((1UL << take) - 1);
                result |= part << got;
                got += take;
                _cursor += take;
            }

            return result;
        }

        public bool ReadBool() => Read(1) == 1;
    }

    struct Entity {
        public int Id;
        public float X, Y, Z;
        public Quaternion Rotation;
        public int Health;
        public bool Alive;
    }

    const double Range = 1024;
    const int PositionBits = 20;
    const int RotationBits = 10;
    const double Smallest = 0.7071067811865476;

    static int WidthOf(long span) => 64 - BitOperations.LeadingZeroCount((ulong)span);

    static void WriteRanged(BitWriter w, long value, long lower, long upper) {
        if (value < lower || value > upper) {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        w.Write((ulong)(value - lower), WidthOf(upper - lower));
    }

    static long ReadRanged(ref BitReader r, long lower, long upper) {
        var offset = r.Read(WidthOf(upper - lower));
        if (offset > (ulong)(upper - lower)) {
            throw new InvalidDataException("past the range");
        }

        return lower + (long)offset;
    }

    static ulong Quantize(double value, double lower, double upper, ulong steps) {
        if (!(value > lower)) {
            return 0;
        }

        if (value >= upper) {
            return steps;
        }

        return (ulong)Math.Round((value - lower) * (steps / (upper - lower)), MidpointRounding.ToEven);
    }

    static double Dequantize(ulong code, double lower, double upper, ulong steps) =>
        code >= steps ? upper : lower + code * ((upper - lower) / steps);

    static ulong PositionCode(float value) => Quantize(value, -Range, Range, (1UL << PositionBits) - 1);

    static float Position(ulong code) => (float)Dequantize(code, -Range, Range, (1UL << PositionBits) - 1);

    /// <summary>Which component is greatest, and the other three, as Sable.Serialize writes them.</summary>
    static (ulong, ulong, ulong, ulong) RotationCodes(Quaternion q) {
        Span<double> v = [q.X, q.Y, q.Z, q.W];
        var length = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2] + v[3] * v[3]);
        if (!(length > 0) || !double.IsFinite(length)) {
            v[0] = 0;
            v[1] = 0;
            v[2] = 0;
            v[3] = 1;
        } else {
            var inverse = 1 / length;
            for (var i = 0; i < 4; i++) {
                v[i] *= inverse;
            }
        }

        var largest = 0;
        for (var i = 1; i < 4; i++) {
            if (Math.Abs(v[i]) > Math.Abs(v[largest])) {
                largest = i;
            }
        }

        var sign = v[largest] < 0 ? -1.0 : 1.0;
        var steps = (1UL << RotationBits) - 2;
        Span<ulong> codes = stackalloc ulong[3];
        var at = 0;
        for (var i = 0; i < 4; i++) {
            if (i != largest) {
                codes[at++] = Quantize(v[i] * sign, -Smallest, Smallest, steps);
            }
        }

        return ((ulong)largest, codes[0], codes[1], codes[2]);
    }

    static Quaternion Rotation((ulong Largest, ulong A, ulong B, ulong C) codes) {
        var steps = (1UL << RotationBits) - 2;
        Span<double> v = stackalloc double[4];
        Span<ulong> parts = [codes.A, codes.B, codes.C];
        var sum = 0.0;
        var at = 0;
        for (var i = 0; i < 4; i++) {
            if (i != (int)codes.Largest) {
                if (parts[at] > steps) {
                    throw new InvalidDataException("no step");
                }

                v[i] = Dequantize(parts[at++], -Smallest, Smallest, steps);
                sum += v[i] * v[i];
            }
        }

        v[(int)codes.Largest] = Math.Sqrt(Math.Max(1 - sum, 0));
        return new((float)v[0], (float)v[1], (float)v[2], (float)v[3]);
    }

    static void WriteRotation(BitWriter w, (ulong Largest, ulong A, ulong B, ulong C) codes) {
        w.Write(codes.Largest, 2);
        w.Write(codes.A, RotationBits);
        w.Write(codes.B, RotationBits);
        w.Write(codes.C, RotationBits);
    }

    static (ulong, ulong, ulong, ulong) ReadRotation(ref BitReader r) => (r.Read(2), r.Read(RotationBits), r.Read(RotationBits), r.Read(RotationBits));

    static void Pack(BitWriter w, in Entity e) {
        WriteRanged(w, e.Id, 0, 1023);
        w.Write(PositionCode(e.X), PositionBits);
        w.Write(PositionCode(e.Y), PositionBits);
        w.Write(PositionCode(e.Z), PositionBits);
        WriteRotation(w, RotationCodes(e.Rotation));
        WriteRanged(w, e.Health, 0, 100);
        w.Write(e.Alive);
    }

    static Entity Unpack(ref BitReader r) => new() {
        Id = (int)ReadRanged(ref r, 0, 1023),
        X = Position(r.Read(PositionBits)),
        Y = Position(r.Read(PositionBits)),
        Z = Position(r.Read(PositionBits)),
        Rotation = Rotation(ReadRotation(ref r)),
        Health = (int)ReadRanged(ref r, 0, 100),
        Alive = r.ReadBool(),
    };

    static void PackRanged(BitWriter w, long value, long baseline, long lower, long upper) {
        w.Write(value != baseline);
        if (value != baseline) {
            WriteRanged(w, value, lower, upper);
        }
    }

    static void PackPosition(BitWriter w, float value, float baseline) {
        var code = PositionCode(value);
        var changed = code != PositionCode(baseline);
        w.Write(changed);
        if (changed) {
            w.Write(code, PositionBits);
        }
    }

    static void Pack(BitWriter w, in Entity e, in Entity baseline) {
        PackRanged(w, e.Id, baseline.Id, 0, 1023);
        PackPosition(w, e.X, baseline.X);
        PackPosition(w, e.Y, baseline.Y);
        PackPosition(w, e.Z, baseline.Z);
        var codes = RotationCodes(e.Rotation);
        var changed = codes != RotationCodes(baseline.Rotation);
        w.Write(changed);
        if (changed) {
            WriteRotation(w, codes);
        }

        PackRanged(w, e.Health, baseline.Health, 0, 100);
        w.Write(e.Alive);
    }

    static Entity Unpack(ref BitReader r, in Entity baseline) => new() {
        Id = r.ReadBool() ? (int)ReadRanged(ref r, 0, 1023) : baseline.Id,
        X = r.ReadBool() ? Position(r.Read(PositionBits)) : baseline.X,
        Y = r.ReadBool() ? Position(r.Read(PositionBits)) : baseline.Y,
        Z = r.ReadBool() ? Position(r.Read(PositionBits)) : baseline.Z,
        Rotation = r.ReadBool() ? Rotation(ReadRotation(ref r)) : baseline.Rotation,
        Health = r.ReadBool() ? (int)ReadRanged(ref r, 0, 100) : baseline.Health,
        Alive = r.ReadBool(),
    };

    static Entity[] Frame(int count, int step) {
        var entities = new Entity[count];
        for (var i = 0; i < count; i++) {
            var moved = i % 4 == step % 4 ? step : 0;
            var angle = (float)((i * 7 + moved) % 628) / 100;
            entities[i] = new() {
                Id = i,
                X = i % 97 * 10.5f - 500 + moved,
                Y = i % 13 * 3.25f,
                Z = i % 89 * -7.75f + 300,
                Rotation = Quaternion.CreateFromAxisAngle(new Vector3(0, 1, 0), angle),
                Health = (i * 31 + moved) % 101,
                Alive = i % 5 != 0,
            };
        }

        return entities;
    }

    public static Func<string> Setup() {
        Entity[][] frames = [..Enumerable.Range(0, 8).Select(static step => Frame(1000, step))];
        return () => Run(frames);
    }

    static string Run(Entity[][] frames) {
        checked {
            var bits = 0;
            var health = 0;
            var writer = new BitWriter();
            for (var f = 0; f < frames.Length; f++) {
                var entities = frames[f];
                foreach (ref readonly var entity in entities.AsSpan()) {
                    Pack(writer, entity);
                }

                if (f > 0) {
                    var before = frames[f - 1];
                    for (var i = 0; i < entities.Length; i++) {
                        Pack(writer, entities[i], before[i]);
                    }
                }

                bits += writer.BitCount;
                var reader = new BitReader(writer.Finish());
                for (var i = 0; i < entities.Length; i++) {
                    health += Unpack(ref reader).Health;
                }

                if (f > 0) {
                    var before = frames[f - 1];
                    for (var i = 0; i < entities.Length; i++) {
                        health += Unpack(ref reader, before[i]).Health;
                    }
                }

                writer.Clear();
            }

            return $"{bits} {health}";
        }
    }
}
