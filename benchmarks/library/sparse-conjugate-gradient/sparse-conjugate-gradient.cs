// Port of sparse-conjugate-gradient.sb: Vixen's solver (VixenSolving.cs).
[Benchmark("library/sparse-conjugate-gradient")]
static class LibrarySparseConjugateGradient {
    public static Func<string> Setup() {
        var a = SparseBench.Poisson(256);
        var right = SparseBench.Right(a.RowCount);
        return () => Run(a, right);
    }

    static string Run(VixenSolving.SparseMatrix a, double[] right) {
        var x = new double[a.ColumnCount];
        var report = new VixenSolving.ConjugateGradient(a).Solve(right, x, 1000);
        return $"{report.Iterations} {SparseBench.Bits(report.Residual)} {SparseBench.Hash(x)}";
    }
}
