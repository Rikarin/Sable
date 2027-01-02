using System.Numerics.Tensors;

// Port of tensor-matmul.sb. System.Numerics.Tensors 11.0's Tensor<T> has no
// matrix product (its Multiply is elementwise, its Dot of all the elements),
// so the product is the one written over its TensorPrimitives: each row of C
// the rows of B times A's elements, added in by MultiplyAdd. The broadcast is
// the same loops a Tensor's Add and Multiply make, over spans; broadcast-tensor
// is the Tensor<T> itself, its Add broadcasting and its Multiply in place.
// stack is the same product for each pair, max TensorPrimitives' Max and
// IndexOfMax, max-axis TensorPrimitives' Max of each row and the best so far and
// a loop for the places, sum-axis a loop of each column, and gathered a copy of each row's span.
[Benchmark("library/tensor-matmul", "matmul")]
[Benchmark("library/tensor-matmul", "matmul-large")]
[Benchmark("library/tensor-matmul", "broadcast")]
[Benchmark("library/tensor-matmul", "broadcast-tensor")]
[Benchmark("library/tensor-matmul", "stack")]
[Benchmark("library/tensor-matmul", "max")]
[Benchmark("library/tensor-matmul", "max-axis")]
[Benchmark("library/tensor-matmul", "sum-axis")]
[Benchmark("library/tensor-matmul", "gathered")]
static class LibraryTensorMatmul {
    public static Func<string> Setup(string name) =>
        name switch {
            "matmul" => Product(512),
            "matmul-large" => Product(1024),
            "broadcast" => Broadcast(),
            "stack" => Stack(),
            "max" => Greatest(),
            "max-axis" => GreatestOfColumns(),
            "sum-axis" => SumOfColumns(),
            "gathered" => Gathered(),
            _ => BroadcastTensor(),
        };

    static Func<string> BroadcastTensor() {
        var elements = new float[256 * 256 * 16];
        for (var i = 0; i < 256; i++) {
            for (var j = 0; j < 256; j++) {
                for (var k = 0; k < 16; k++) {
                    elements[(i * 256 + j) * 16 + k] = (i + j * 3 + k * 5) % 13;
                }
            }
        }

        var biases = new float[16];
        for (var k = 0; k < 16; k++) {
            biases[k] = k / 4f;
        }

        var t = Tensor.Create(elements, [256, 256, 16]);
        var bias = Tensor.Create(biases, [16]);
        return () => {
            var scaled = Tensor.Add<float>(t, bias);
            Tensor.Multiply<float>(scaled, 0.5f, scaled);
            var flat = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref scaled.GetPinnableReference(), 256 * 256 * 16);
            var sums = new float[256 * 256];
            for (var r = 0; r < 256 * 256; r++) {
                var total = 0f;
                for (var k = 0; k < 16; k++) {
                    total += flat[r * 16 + k];
                }

                sums[r] = total;
            }

            return $"{(long)(sums[256 * 256 - 1] * 4)}";
        };
    }

    static Func<string> Stack() {
        const int count = 2000;
        var x = new float[count * 16];
        var y = new float[count * 16];
        for (var s = 0; s < count; s++) {
            for (var i = 0; i < 4; i++) {
                for (var j = 0; j < 4; j++) {
                    x[s * 16 + i * 4 + j] = (s * 5 + i * 7 + j * 3) % 11;
                    y[s * 16 + i * 4 + j] = (s * 3 + i * 2 + j * 5) % 7;
                }
            }
        }

        return () => {
            var c = new float[count * 16];
            for (var s = 0; s < count; s++) {
                for (var i = 0; i < 4; i++) {
                    var row = new Span<float>(c, s * 16 + i * 4, 4);
                    for (var k = 0; k < 4; k++) {
                        TensorPrimitives.MultiplyAdd(new ReadOnlySpan<float>(y, s * 16 + k * 4, 4), x[s * 16 + i * 4 + k], row, row);
                    }
                }
            }

            return $"{(long)(c[1999 * 16 + 15] + c[7 * 16 + 6])}";
        };
    }

    static Func<string> Greatest() {
        var t = new float[1_000_000];
        for (var i = 0; i < t.Length; i++) {
            t[i] = (long)i * 7919 % 999983;
        }

        return () => $"{(long)TensorPrimitives.Max(t)} {TensorPrimitives.IndexOfMax(t)}";
    }

    static Func<string> GreatestOfColumns() {
        var t = new float[1_000_000];
        for (var i = 0; i < t.Length; i++) {
            t[i] = i * 7919L % 999983;
        }

        return () => {
            var values = new ReadOnlySpan<float>(t, 0, 1000).ToArray();
            for (var r = 1; r < 1000; r++) {
                TensorPrimitives.Max(values, new ReadOnlySpan<float>(t, r * 1000, 1000), values);
            }

            var best = new ReadOnlySpan<float>(t, 0, 1000).ToArray();
            var places = new long[1000];
            for (var r = 1; r < 1000; r++) {
                var row = new ReadOnlySpan<float>(t, r * 1000, 1000);
                for (var c = 0; c < row.Length; c++) {
                    if (best[c] < row[c]) {
                        best[c] = row[c];
                        places[c] = r;
                    }
                }
            }

            return $"{(long)(values[17] + values[999])} {places[17] + places[999]}";
        };
    }

    static Func<string> SumOfColumns() {
        var t = new float[200_000];
        for (var i = 0; i < t.Length; i++) {
            t[i] = (i / 2 * 7 + i % 2) % 13;
        }

        return () => {
            var (first, second) = (0f, 0f);
            for (var i = 0; i < t.Length; i += 2) {
                first += t[i];
                second += t[i + 1];
            }

            return $"{(long)first} {(long)second}";
        };
    }

    static Func<string> Gathered() {
        var t = new float[8000];
        for (var i = 0; i < t.Length; i++) {
            t[i] = i;
        }

        var places = new int[10_000];
        for (var i = 0; i < places.Length; i++) {
            places[i] = i * 37 % 1000;
        }

        return () => {
            var rows = new float[places.Length * 8];
            for (var i = 0; i < places.Length; i++) {
                new ReadOnlySpan<float>(t, places[i] * 8, 8).CopyTo(new Span<float>(rows, i * 8, 8));
            }

            return $"{(long)(rows[9999 * 8 + 7] + rows[5000 * 8])}";
        };
    }

    static Func<string> Product(int size) {
        var x = Matrix(size, 1);
        var y = Matrix(size, 2);
        return () => {
            var c = Multiply(x, y, size);
            double total = 0;
            for (var i = 0; i < size; i++) {
                total += c[i * size + i];
            }

            return $"{total}";
        };
    }

    static Func<string> Broadcast() {
        var t = new float[256 * 256 * 16];
        for (var i = 0; i < 256; i++) {
            for (var j = 0; j < 256; j++) {
                for (var k = 0; k < 16; k++) {
                    t[(i * 256 + j) * 16 + k] = (i + j * 3 + k * 5) % 13;
                }
            }
        }

        var bias = new float[16];
        for (var k = 0; k < 16; k++) {
            bias[k] = k / 4f;
        }

        return () => {
            var scaled = new float[t.Length];
            for (var r = 0; r < 256 * 256; r++) {
                var row = new Span<float>(scaled, r * 16, 16);
                TensorPrimitives.Add(new ReadOnlySpan<float>(t, r * 16, 16), bias, row);
                TensorPrimitives.Multiply(row, 0.5f, row);
            }

            var sums = new float[256 * 256];
            for (var r = 0; r < 256 * 256; r++) {
                var total = 0f;
                for (var k = 0; k < 16; k++) {
                    total += scaled[r * 16 + k];
                }

                sums[r] = total;
            }

            return $"{(long)(sums[256 * 256 - 1] * 4)}";
        };
    }

    static float[] Matrix(int size, int seed) {
        var m = new float[size * size];
        for (var i = 0; i < size; i++) {
            for (var j = 0; j < size; j++) {
                m[i * size + j] = (i * 7 + j * 3 + seed) % 11 / 8f - 0.5f;
            }
        }

        return m;
    }

    static float[] Multiply(float[] a, float[] b, int n) {
        var c = new float[n * n];
        for (var i = 0; i < n; i++) {
            var row = new Span<float>(c, i * n, n);
            for (var k = 0; k < n; k++) {
                TensorPrimitives.MultiplyAdd(new ReadOnlySpan<float>(b, k * n, n), a[i * n + k], row, row);
            }
        }

        return c;
    }
}
