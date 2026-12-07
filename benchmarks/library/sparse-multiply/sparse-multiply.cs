// Port of sparse-multiply.sb: Vixen's serial product (VixenSolving.cs).
[Benchmark("library/sparse-multiply")]
static class LibrarySparseMultiply {
    public static Func<string> Setup() {
        var a = SparseBench.Poisson(256);
        var x = SparseBench.Right(a.ColumnCount);
        var y = new double[a.RowCount];
        return () => Run(a, x, y);
    }

    static string Run(VixenSolving.SparseMatrix a, double[] x, double[] y) {
        var total = 0.0;
        for (var round = 0; round < 100; round++) {
            a.Multiply(x, y);
            total += y[y.Length / 3];
        }

        var sum = 0.0;
        foreach (var v in y) {
            sum += v;
        }

        return $"{SparseBench.Bits(total)} {SparseBench.Bits(sum)}";
    }
}

// What the sparse-* ports share: the matrices and the right-hand side.
static class SparseBench {
    public static VixenSolving.SparseMatrix Poisson(int extent) {
        var size = extent * extent;
        var builder = new VixenSolving.SparseMatrixBuilder(size, size);
        for (var y = 0; y < extent; y++) {
            for (var x = 0; x < extent; x++) {
                var row = y * extent + x;
                builder.Add(row, row, 4);
                if (x > 0) {
                    builder.Add(row, row - 1, -1);
                }

                if (x < extent - 1) {
                    builder.Add(row, row + 1, -1);
                }

                if (y > 0) {
                    builder.Add(row, row - extent, -1);
                }

                if (y < extent - 1) {
                    builder.Add(row, row + extent, -1);
                }
            }
        }

        return builder.Build();
    }

    public static VixenSolving.SparseMatrix Rectangular(int rows, int columns) {
        var builder = new VixenSolving.SparseMatrixBuilder(rows, columns);
        for (var r = 0; r < rows; r++) {
            builder.Add(r, r % columns, 1 + r % 7 / 4.0);
            builder.Add(r, (r * 13 + 5) % columns, -(r % 5 + 1) / 8.0);
            builder.Add(r, (r * 29 + 11) % columns, (r % 3 - 1) / 2.0);
        }

        return builder.Build();
    }

    public static double[] Right(int count) {
        var right = new double[count];
        for (var i = 0; i < count; i++) {
            right[i] = (i * 37 % 101 - 50) / 8.0;
        }

        return right;
    }

    public static ulong Bits(double v) => (ulong)BitConverter.DoubleToInt64Bits(v);

    public static ulong Hash(double[] x) {
        var hash = 14695981039346656037UL;
        foreach (var v in x) {
            hash = unchecked((hash ^ Bits(v)) * 1099511628211UL);
        }

        return hash;
    }
}
