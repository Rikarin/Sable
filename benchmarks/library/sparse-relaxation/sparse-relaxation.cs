using System.Collections.Concurrent;

// Port of sparse-relaxation.sb: the rows of a color by Parallel.ForEach over a
// range partitioner, 256 rows at a time, in place.
[Benchmark("library/sparse-relaxation", 1)]
[Benchmark("library/sparse-relaxation", 4)]
static class LibrarySparseRelaxation {
    const int Extent = 400;

    public static Func<string> Setup(int degree) {
        var a = SparseBench.Poisson(Extent);
        var inverse = new double[a.RowCount];
        for (var row = 0; row < a.RowCount; row++) {
            inverse[row] = 1 / a.Diagonal(row);
        }

        // The greedy coloring of the grid is a chessboard's.
        var colors = new[] { new List<int>(), new List<int>() };
        for (var row = 0; row < a.RowCount; row++) {
            colors[(row / Extent + row % Extent) % 2].Add(row);
        }

        var rows = colors.Select(c => c.ToArray()).ToArray();
        var right = SparseBench.Right(a.RowCount);
        return () => Run(a, inverse, rows, right, degree);
    }

    static string Run(VixenSolving.SparseMatrix a, double[] inverse, int[][] colors, double[] right, int degree) {
        var x = new double[right.Length];
        for (var sweep = 0; sweep < 10; sweep++) {
            foreach (var rows in colors) {
                if (degree == 1) {
                    Relax(a, inverse, rows, 0, rows.Length, right, x);
                } else {
                    Parallel.ForEach(Partitioner.Create(0, rows.Length, 256), new ParallelOptions { MaxDegreeOfParallelism = degree },
                        taken => Relax(a, inverse, rows, taken.Item1, taken.Item2, right, x));
                }
            }
        }

        var sum = 0.0;
        foreach (var v in x) {
            sum += v;
        }

        return $"{SparseBench.Bits(x[x.Length / 3])} {SparseBench.Bits(sum)}";
    }

    static void Relax(VixenSolving.SparseMatrix a, double[] inverse, int[] rows, int first, int end, double[] right, double[] x) {
        var rowStart = a.RowStart;
        var columnIndex = a.ColumnIndex;
        var value = a.Value;
        for (var k = first; k < end; k++) {
            var i = rows[k];
            var sum = right[i];
            for (var index = rowStart[i]; index < rowStart[i + 1]; index++) {
                sum -= value[index] * x[columnIndex[index]];
            }

            x[i] += sum * inverse[i];
        }
    }
}
