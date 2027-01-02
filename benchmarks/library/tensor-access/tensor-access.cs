using System.Numerics.Tensors;

#pragma warning disable SYSLIB5001

// Elements read and written one at a time by their place, at each rank from
// 1 to 3: by Tensor<double>'s indexers, and a ReadOnlyTensorSpan's and a
// TensorSpan's for its views.
[Benchmark("library/tensor-access")]
static class LibraryTensorAccess {
    static double Sum(ReadOnlyTensorSpan<double> line, ReadOnlyTensorSpan<double> grid, ReadOnlyTensorSpan<double> cube) {
        var total = 0.0;
        for (var i = 0; i < line.FlattenedLength; i++) total += line[[i]];
        for (var i = 0; i < 64; i++)
            for (var j = 0; j < 64; j++) total += grid[[j, i]];
        for (var i = 0; i < 16; i++)
            for (var j = 0; j < 16; j++)
                for (var k = 0; k < 16; k++) total += cube[[k, j, i]];
        return total;
    }

    static void Halve(TensorSpan<double> line, TensorSpan<double> grid, TensorSpan<double> cube) {
        for (var i = 0; i < line.FlattenedLength; i++) line[[i]] *= 0.5;
        for (var i = 0; i < 64; i++)
            for (var j = 0; j < 64; j++) grid[[i, j]] *= 0.5;
        for (var i = 0; i < 16; i++)
            for (var j = 0; j < 16; j++)
                for (var k = 0; k < 16; k++) cube[[i, j, k]] *= 0.5;
    }

    public static string Run() {
        const int n = 4096;
        var ones = new double[n];
        var twos = new double[n];
        var threes = new double[n];
        Array.Fill(ones, 1.0);
        Array.Fill(twos, 2.0);
        Array.Fill(threes, 3.0);
        var line = Tensor.Create(ones, [n]);
        var grid = Tensor.Create(twos, [64, 64]);
        var cube = Tensor.Create(threes, [16, 16, 16]);
        var total = 0.0;
        for (var round = 0; round < 20; round++) {
            for (var i = 0; i < n; i++) line[[i]] += 1;
            for (var i = 0; i < 64; i++)
                for (var j = 0; j < 64; j++) grid[[i, j]] += 1;
            for (var i = 0; i < 16; i++)
                for (var j = 0; j < 16; j++)
                    for (var k = 0; k < 16; k++) cube[[i, j, k]] += 1;
            total += Sum(line, grid, cube);
            Halve(line, grid, cube);
            total += line[[round]] + grid[[round, 1]] + cube[[1, 1, round % 16]];
        }

        return total.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
    }
}
