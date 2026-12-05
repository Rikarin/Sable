// Port of sparse-least-squares.sb: Vixen's solver (VixenSolving.cs).
[Benchmark("library/sparse-least-squares")]
static class LibrarySparseLeastSquares {
    public static Func<string> Setup() {
        var a = SparseBench.Rectangular(10000, 4000);
        var right = SparseBench.Right(a.RowCount);
        return () => Run(a, right);
    }

    static string Run(VixenSolving.SparseMatrix a, double[] right) {
        var x = new double[a.ColumnCount];
        var report = new VixenSolving.LeastSquaresSolver(a).Solve(right, x, 200);
        return $"{report.Iterations} {SparseBench.Bits(report.Residual)} {SparseBench.Hash(x)}";
    }
}
