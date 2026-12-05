// Vixen's sparse solver stack (Core/Vixen.Geometry.Uv/Solving), the code
// Sable.Math.Sparse ports, for the sparse-* benchmarks' .NET side: their
// serial path, with the job scheduler taken out. Comments are Vixen's, trimmed.

namespace VixenSolving;

sealed class SparseMatrix {
    public const int ParallelThreshold = 4096;

    public int RowCount { get; }

    public int ColumnCount { get; }

    public int NonZeroCount => Value.Length;

    public int[] RowStart { get; }

    public int[] ColumnIndex { get; }

    public double[] Value { get; }

    public bool IsSquare => RowCount == ColumnCount;

    public SparseMatrix(int rowCount, int columnCount, int[] rowStart, int[] columnIndex, double[] value) {
        RowCount = rowCount;
        ColumnCount = columnCount;
        RowStart = rowStart;
        ColumnIndex = columnIndex;
        Value = value;
    }

    public double this[int row, int column] {
        get {
            var start = RowStart[row];
            var found = Array.BinarySearch(ColumnIndex, start, RowStart[row + 1] - start, column);

            return found < 0 ? 0d : Value[found];
        }
    }

    public double Diagonal(int row) => row < ColumnCount ? this[row, row] : 0d;

    public double RowMagnitude(int row) {
        var magnitude = 0d;

        for (var index = RowStart[row]; index < RowStart[row + 1]; index++) {
            var absolute = Math.Abs(Value[index]);

            if (absolute > magnitude) {
                magnitude = absolute;
            }
        }

        return magnitude;
    }

    public void Multiply(double[] source, double[] destination) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        if (source.Length != ColumnCount) {
            throw new ArgumentException(
                $"The source is {source.Length} long for {ColumnCount} columns.",
                nameof(source)
            );
        }

        if (destination.Length != RowCount) {
            throw new ArgumentException(
                $"The destination is {destination.Length} long for {RowCount} rows.",
                nameof(destination)
            );
        }

        MultiplyRows(this, source, destination, 0, RowCount);
    }

    public SparseMatrix Transpose() {
        var starts = new int[ColumnCount + 1];

        foreach (var column in ColumnIndex) {
            starts[column + 1]++;
        }

        for (var column = 0; column < ColumnCount; column++) {
            starts[column + 1] += starts[column];
        }

        var cursor = new int[ColumnCount];
        starts.AsSpan(0, ColumnCount).CopyTo(cursor);

        var columns = new int[NonZeroCount];
        var values = new double[NonZeroCount];

        // Rows ascend and entries within a row ascend, so each transposed row is filled in ascending
        // order without a sort.
        for (var row = 0; row < RowCount; row++) {
            for (var index = RowStart[row]; index < RowStart[row + 1]; index++) {
                var slot = cursor[ColumnIndex[index]]++;
                columns[slot] = row;
                values[slot] = Value[index];
            }
        }

        return new(ColumnCount, RowCount, starts, columns, values);
    }

    static void MultiplyRows(SparseMatrix matrix, double[] source, double[] destination, int first, int end) {
        var rowStart = matrix.RowStart;
        var columnIndex = matrix.ColumnIndex;
        var value = matrix.Value;

        for (var row = first; row < end; row++) {
            var sum = 0d;

            for (var index = rowStart[row]; index < rowStart[row + 1]; index++) {
                sum += value[index] * source[columnIndex[index]];
            }

            destination[row] = sum;
        }
    }
}

sealed class SparseMatrixBuilder {
    readonly List<int> rows = [];
    readonly List<int> columns = [];
    readonly List<double> values = [];

    public int RowCount { get; }

    public int ColumnCount { get; }

    public int TripletCount => rows.Count;

    public SparseMatrixBuilder(int rowCount, int columnCount) {
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentOutOfRangeException.ThrowIfNegative(columnCount);

        RowCount = rowCount;
        ColumnCount = columnCount;
    }

    public void Add(int row, int column, double value) {
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, ColumnCount);

        rows.Add(row);
        columns.Add(column);
        values.Add(value);
    }

    public SparseMatrix Build() {
        var count = rows.Count;
        var starts = new int[RowCount + 1];

        for (var triplet = 0; triplet < count; triplet++) {
            starts[rows[triplet] + 1]++;
        }

        for (var row = 0; row < RowCount; row++) {
            starts[row + 1] += starts[row];
        }

        var cursor = new int[RowCount];
        starts.AsSpan(0, RowCount).CopyTo(cursor);

        var scatteredColumns = new int[count];
        var scatteredValues = new double[count];

        for (var triplet = 0; triplet < count; triplet++) {
            var slot = cursor[rows[triplet]]++;
            scatteredColumns[slot] = columns[triplet];
            scatteredValues[slot] = values[triplet];
        }

        for (var row = 0; row < RowCount; row++) {
            SortRow(scatteredColumns, scatteredValues, starts[row], starts[row + 1]);
        }

        var mergedStarts = new int[RowCount + 1];
        var mergedColumns = new int[count];
        var mergedValues = new double[count];
        var written = 0;

        for (var row = 0; row < RowCount; row++) {
            var index = starts[row];
            var end = starts[row + 1];

            while (index < end) {
                var column = scatteredColumns[index];
                var sum = scatteredValues[index];
                index++;

                while (index < end && scatteredColumns[index] == column) {
                    sum += scatteredValues[index];
                    index++;
                }

                mergedColumns[written] = column;
                mergedValues[written] = sum;
                written++;
            }

            mergedStarts[row + 1] = written;
        }

        Array.Resize(ref mergedColumns, written);
        Array.Resize(ref mergedValues, written);

        return new(RowCount, ColumnCount, mergedStarts, mergedColumns, mergedValues);
    }

    static void SortRow(int[] columns, double[] values, int first, int end) {
        for (var index = first + 1; index < end; index++) {
            var column = columns[index];
            var value = values[index];
            var slot = index - 1;

            // Strictly greater, so entries that tie keep the order they were added in. An `>=` here
            // reverses duplicates and changes the sum in the last bits.
            while (slot >= first && columns[slot] > column) {
                columns[slot + 1] = columns[slot];
                values[slot + 1] = values[slot];
                slot--;
            }

            columns[slot + 1] = column;
            values[slot + 1] = value;
        }
    }
}

enum PreconditionerKind {
    None,

    Jacobi,

    IncompleteCholesky
}

sealed class Preconditioner {
    const double RelativeEpsilon = 1e-12;

    readonly double[]? inverseDiagonal;
    readonly SparseMatrix? factor;
    readonly double[]? factorDiagonal;

    public PreconditionerKind Kind { get; }

    public bool FellBack { get; }

    Preconditioner(
        PreconditionerKind kind,
        double[]? inverseDiagonal,
        SparseMatrix? factor,
        double[]? factorDiagonal,
        bool fellBack
    ) {
        Kind = kind;
        FellBack = fellBack;
        this.inverseDiagonal = inverseDiagonal;
        this.factor = factor;
        this.factorDiagonal = factorDiagonal;
    }

    public static Preconditioner Create(SparseMatrix matrix, PreconditionerKind kind) {
        ArgumentNullException.ThrowIfNull(matrix);

        if (!matrix.IsSquare) {
            throw new ArgumentException(
                $"A preconditioner wants a square matrix and this one is {matrix.RowCount} by {matrix.ColumnCount}.",
                nameof(matrix)
            );
        }

        if (kind == PreconditionerKind.None) {
            return new(PreconditionerKind.None, null, null, null, false);
        }

        if (kind == PreconditionerKind.IncompleteCholesky) {
            var factorized = Factorize(matrix);

            if (factorized is not null) {
                return new(
                    PreconditionerKind.IncompleteCholesky,
                    null,
                    factorized.Value.Factor,
                    factorized.Value.Diagonal,
                    false
                );
            }

            return new(PreconditionerKind.Jacobi, InvertDiagonal(matrix), null, null, true);
        }

        return new(PreconditionerKind.Jacobi, InvertDiagonal(matrix), null, null, false);
    }

    public void Apply(double[] residual, double[] destination) {
        switch (Kind) {
            case PreconditionerKind.None:
                if (!ReferenceEquals(residual, destination)) {
                    residual.CopyTo(destination, 0);
                }

                return;

            case PreconditionerKind.Jacobi: {
                var inverse = inverseDiagonal!;

                for (var row = 0; row < inverse.Length; row++) {
                    destination[row] = residual[row] * inverse[row];
                }

                return;
            }

            default:
                Substitute(residual, destination);
                return;
        }
    }

    static double[] InvertDiagonal(SparseMatrix matrix) {
        var inverse = new double[matrix.RowCount];

        for (var row = 0; row < matrix.RowCount; row++) {
            var diagonal = matrix.Diagonal(row);
            var magnitude = matrix.RowMagnitude(row);

            inverse[row] = Math.Abs(diagonal) > RelativeEpsilon * magnitude ? 1d / diagonal : 1d;
        }

        return inverse;
    }

    static (SparseMatrix Factor, double[] Diagonal)? Factorize(SparseMatrix matrix) {
        var size = matrix.RowCount;
        var starts = new int[size + 1];

        for (var row = 0; row < size; row++) {
            var kept = 0;

            for (var index = matrix.RowStart[row]; index < matrix.RowStart[row + 1]; index++) {
                if (matrix.ColumnIndex[index] <= row) {
                    kept++;
                }
            }

            starts[row + 1] = starts[row] + kept;
        }

        var columns = new int[starts[size]];
        var values = new double[starts[size]];
        var written = 0;

        for (var row = 0; row < size; row++) {
            for (var index = matrix.RowStart[row]; index < matrix.RowStart[row + 1]; index++) {
                if (matrix.ColumnIndex[index] <= row) {
                    columns[written] = matrix.ColumnIndex[index];
                    values[written] = matrix.Value[index];
                    written++;
                }
            }
        }

        var factor = new SparseMatrix(size, size, starts, columns, values);
        var diagonal = new double[size];
        var accumulator = new double[size];

        for (var row = 0; row < size; row++) {
            var first = starts[row];
            var end = starts[row + 1];

            for (var index = first; index < end; index++) {
                accumulator[columns[index]] = values[index];
            }

            // The diagonal entry is what the pivot is measured against, and a row without one has
            // nothing to measure: that is a breakdown, and the empty-row case lands here too.
            var original = end > first && columns[end - 1] == row ? values[end - 1] : 0d;

            for (var index = first; index < end && columns[index] < row; index++) {
                var column = columns[index];
                var scaled = accumulator[column] / diagonal[column];
                accumulator[column] = scaled;

                for (var later = index + 1; later < end; later++) {
                    var target = columns[later];

                    // ⚠ The last column of this row is the row itself, and its factor entry is the
                    // one just computed rather than anything in `values` — the write-back below has
                    // not happened yet, so a lookup would read the original matrix and the diagonal
                    // would come out too large. Every other target is an earlier row, finished.
                    if (target == row) {
                        accumulator[target] -= scaled * scaled;
                        continue;
                    }

                    var start = starts[target];
                    var found = Array.BinarySearch(columns, start, starts[target + 1] - start, column);

                    if (found >= 0) {
                        accumulator[target] -= scaled * values[found];
                    }
                }
            }

            var pivot = accumulator[row];

            if (!(pivot > RelativeEpsilon * original)) {
                return null;
            }

            var root = Math.Sqrt(pivot);
            diagonal[row] = root;
            accumulator[row] = root;

            for (var index = first; index < end; index++) {
                values[index] = accumulator[columns[index]];
                accumulator[columns[index]] = 0d;
            }
        }

        return (factor, diagonal);
    }

    void Substitute(double[] residual, double[] destination) {
        var matrix = factor!;
        var diagonal = factorDiagonal!;

        if (!ReferenceEquals(residual, destination)) {
            residual.CopyTo(destination, 0);
        }

        for (var row = 0; row < matrix.RowCount; row++) {
            var sum = destination[row];

            for (var index = matrix.RowStart[row]; index < matrix.RowStart[row + 1] - 1; index++) {
                sum -= matrix.Value[index] * destination[matrix.ColumnIndex[index]];
            }

            destination[row] = sum / diagonal[row];
        }

        for (var row = matrix.RowCount - 1; row >= 0; row--) {
            var scaled = destination[row] / diagonal[row];
            destination[row] = scaled;

            for (var index = matrix.RowStart[row]; index < matrix.RowStart[row + 1] - 1; index++) {
                destination[matrix.ColumnIndex[index]] -= matrix.Value[index] * scaled;
            }
        }
    }
}

readonly record struct SolveReport(
    int Iterations,
    PreconditionerKind Preconditioner,
    bool PreconditionerFellBack,
    bool StoppedEarly,
    double Residual
);

sealed class ConjugateGradient {
    internal const double Exhausted = 1e-30;

    readonly double[] residual;
    readonly double[] applied;
    readonly double[] direction;
    readonly double[] product;

    readonly int[] unconstrained;

    public SparseMatrix Matrix { get; }

    public Preconditioner Preconditioner { get; }

    public ConjugateGradient(SparseMatrix matrix, PreconditionerKind kind = PreconditionerKind.IncompleteCholesky) {
        ArgumentNullException.ThrowIfNull(matrix);

        if (!matrix.IsSquare) {
            throw new ArgumentException(
                $"A conjugate gradient wants a square matrix and this one is {matrix.RowCount} by {matrix.ColumnCount}. "
                + $"For a least-squares system use {nameof(LeastSquaresSolver)}.",
                nameof(matrix)
            );
        }

        Matrix = matrix;
        Preconditioner = Preconditioner.Create(matrix, kind);

        residual = new double[matrix.RowCount];
        applied = new double[matrix.RowCount];
        direction = new double[matrix.RowCount];
        product = new double[matrix.RowCount];

        var empty = new List<int>();

        for (var row = 0; row < matrix.RowCount; row++) {
            if (matrix.RowStart[row] == matrix.RowStart[row + 1]) {
                empty.Add(row);
            }
        }

        unconstrained = [..empty];
    }

    public SolveReport Solve(
        double[] right,
        double[] solution,
        int iterations
    ) {
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentOutOfRangeException.ThrowIfNegative(iterations);

        var size = Matrix.RowCount;

        if (right.Length != size) {
            throw new ArgumentException($"The right-hand side is {right.Length} long for {size} rows.", nameof(right));
        }

        if (solution.Length != size) {
            throw new ArgumentException($"The solution is {solution.Length} long for {size} rows.", nameof(solution));
        }

        if (size == 0) {
            return new(0, Preconditioner.Kind, Preconditioner.FellBack, false, 0d);
        }

        // What a cold start would have had to work through, which is what the floor is measured
        // against. `residual` and `applied` are scratch here; their real values come next.
        right.CopyTo(residual, 0);
        Mask(residual);
        Preconditioner.Apply(residual, applied);
        var floor = Exhausted * Dot(residual, applied);

        // r = b − Ax, which is where the warm start is spent: a good x makes this small and the
        // Krylov space it generates only has to cover what is left.
        Matrix.Multiply(solution, product);

        for (var row = 0; row < size; row++) {
            residual[row] = right[row] - product[row];
        }

        // ⚠ An unconstrained unknown's residual is `b` forever, because nothing the iteration can do
        // touches it. Left in, it keeps `rho` above the floor while contributing nothing to the
        // curvature — so the step length is divided by a quantity that has converged and the unknown
        // runs off to infinity. Masked out, the solve is over the part of the system that exists and
        // the unknown stays exactly where the warm start put it.
        Mask(residual);
        Preconditioner.Apply(residual, applied);
        applied.CopyTo(direction, 0);

        var rho = Dot(residual, applied);
        var ran = 0;
        var stopped = false;

        for (; ran < iterations; ran++) {
            // ⚠ Not a convergence test — see `Exhausted`. `!(rho > floor)` is also true for zero and
            // for NaN, and both of those mean the next division would put an infinity into the
            // solution and never take it out again.
            if (!(rho > floor)) {
                stopped = true;
                break;
            }

            Matrix.Multiply(direction, product);
            var curvature = Dot(direction, product);

            if (!(curvature > 0d)) {
                stopped = true;
                break;
            }

            var step = rho / curvature;

            for (var row = 0; row < size; row++) {
                solution[row] += step * direction[row];
                residual[row] -= step * product[row];
            }

            Mask(residual);
            Preconditioner.Apply(residual, applied);
            var next = Dot(residual, applied);
            var beta = next / rho;
            rho = next;

            for (var row = 0; row < size; row++) {
                direction[row] = applied[row] + beta * direction[row];
            }
        }

        return new(ran, Preconditioner.Kind, Preconditioner.FellBack, stopped, TrueNorm(residual, right));
    }

    void Mask(double[] vector) {
        foreach (var row in unconstrained) {
            vector[row] = 0d;
        }
    }

    double TrueNorm(double[] masked, double[] right) {
        var sum = Dot(masked, masked);

        foreach (var row in unconstrained) {
            sum += right[row] * right[row];
        }

        return Math.Sqrt(sum);
    }

    internal static double Dot(double[] left, double[] right) {
        var sum = 0d;

        for (var index = 0; index < left.Length; index++) {
            sum += left[index] * right[index];
        }

        return sum;
    }

    internal static double Norm(double[] vector) => Math.Sqrt(Dot(vector, vector));
}

sealed class LeastSquaresSolver {
    const double RelativeEpsilon = 1e-12;

    readonly SparseMatrix transpose;
    readonly double[] inverseDiagonal;

    readonly double columnEnergy;

    readonly double[] residual;
    readonly double[] gradient;
    readonly double[] applied;
    readonly double[] direction;
    readonly double[] product;

    public SparseMatrix Matrix { get; }

    public bool Preconditioned { get; }

    public LeastSquaresSolver(SparseMatrix matrix, bool preconditioned = true) {
        ArgumentNullException.ThrowIfNull(matrix);

        Matrix = matrix;
        Preconditioned = preconditioned;
        transpose = matrix.Transpose();

        residual = new double[matrix.RowCount];
        product = new double[matrix.RowCount];
        gradient = new double[matrix.ColumnCount];
        applied = new double[matrix.ColumnCount];
        direction = new double[matrix.ColumnCount];
        inverseDiagonal = ColumnScaling(transpose, preconditioned, out columnEnergy);
    }

    public SolveReport Solve(
        double[] right,
        double[] solution,
        int iterations
    ) {
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentOutOfRangeException.ThrowIfNegative(iterations);

        var rows = Matrix.RowCount;
        var columns = Matrix.ColumnCount;

        if (right.Length != rows) {
            throw new ArgumentException($"The right-hand side is {right.Length} long for {rows} rows.", nameof(right));
        }

        if (solution.Length != columns) {
            throw new ArgumentException(
                $"The solution is {solution.Length} long for {columns} columns.",
                nameof(solution)
            );
        }

        var kind = Preconditioned ? PreconditionerKind.Jacobi : PreconditionerKind.None;

        if (rows == 0 || columns == 0) {
            return new(0, kind, false, false, 0d);
        }

        // The exhaustion floor. See ConjugateGradient.Exhausted for why there is one at all — this is
        // the path it was measured diverging on — and the remarks on this method for why the anchor is
        // the residual a cold start would have carried and not the gradient it would have begun from.
        var floor = ConjugateGradient.Exhausted * columnEnergy * ConjugateGradient.Dot(right, right);

        Matrix.Multiply(solution, product);

        for (var row = 0; row < rows; row++) {
            residual[row] = right[row] - product[row];
        }

        transpose.Multiply(residual, gradient);
        Scale(gradient, applied);
        applied.CopyTo(direction, 0);

        var rho = ConjugateGradient.Dot(gradient, applied);
        var ran = 0;
        var stopped = false;

        for (; ran < iterations; ran++) {
            if (!(rho > floor)) {
                stopped = true;
                break;
            }

            Matrix.Multiply(direction, product);

            // ⚠ ‖Ap‖² and not pᵀ(AᵀA)p spelled out, which is the same number and one multiply fewer.
            // Zero means A maps the direction to nothing — a rank-deficient system, not a converged
            // one — and dividing by it is the NaN this guard exists for.
            var curvature = ConjugateGradient.Dot(product, product);

            if (!(curvature > 0d)) {
                stopped = true;
                break;
            }

            var step = rho / curvature;

            for (var column = 0; column < columns; column++) {
                solution[column] += step * direction[column];
            }

            for (var row = 0; row < rows; row++) {
                residual[row] -= step * product[row];
            }

            transpose.Multiply(residual, gradient);
            Scale(gradient, applied);

            var next = ConjugateGradient.Dot(gradient, applied);
            var beta = next / rho;
            rho = next;

            for (var column = 0; column < columns; column++) {
                direction[column] = applied[column] + beta * direction[column];
            }
        }

        return new(ran, kind, false, stopped, ConjugateGradient.Norm(residual));
    }

    static double[] ColumnScaling(SparseMatrix transpose, bool preconditioned, out double energy) {
        // ⚠ Both legs need the column norms now — the unpreconditioned one does not scale by them but
        // its floor is still measured in them — so they are gathered before the branch.
        var scaling = new double[transpose.RowCount];
        var largest = 0d;

        for (var column = 0; column < transpose.RowCount; column++) {
            var sum = 0d;

            for (var index = transpose.RowStart[column]; index < transpose.RowStart[column + 1]; index++) {
                var value = transpose.Value[index];
                sum += value * value;
            }

            scaling[column] = sum;

            if (sum > largest) {
                largest = sum;
            }
        }

        var total = 0d;

        for (var column = 0; column < scaling.Length; column++) {
            var norm = scaling[column];

            // Relative to the largest column, because the whole matrix carries the mesh's units and an
            // absolute floor here would be a claim about how big the model is.
            scaling[column] = preconditioned && norm > RelativeEpsilon * largest ? 1d / norm : 1d;
            total += norm * scaling[column];
        }

        energy = total;

        return scaling;
    }

    void Scale(double[] source, double[] destination) {
        for (var index = 0; index < source.Length; index++) {
            destination[index] = source[index] * inverseDiagonal[index];
        }
    }
}
