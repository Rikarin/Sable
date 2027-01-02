using System.Numerics.Tensors;

// The norm, distance, cosine similarity and mean of Halfs, the mean and
// standard deviation of floats, the sum of magnitudes and the index of the
// greatest of ints, which are powers of two, and a softmax, an addition, a
// scaling and a rectifier whose destination is the input, of
// System.Numerics.Tensors' TensorPrimitives: two thousand rounds over 4096
// elements, one element changed a round.
[Benchmark("library/tensor-reductions")]
static class LibraryTensorReductions {
    public static string Run() {
        const int n = 4096;
        var halves = new System.Half[n];
        var others = new System.Half[n];
        var x = new float[n];
        var whole = new int[n];
        for (var i = 0; i < n; i++) {
            halves[i] = (System.Half)((i % 17 - 8) * 0.25f);
            others[i] = (System.Half)(i % 5 - 2);
            x[i] = (i % 13 - 5) * 0.5f;
            whole[i] = i % 4001 - 1000;
        }

        var gradient = (float[])x.Clone();
        var flags = new bool[n];
        var weights = new float[n];
        var total = 0.0;
        for (var round = 0; round < 2000; round++) {
            var k = round % n;
            halves[k] = (System.Half)((round % 15 - 7) * 0.25f);
            whole[k] = round % 3000;
            x[k] = (round % 11 - 4) * 0.5f;
            total += TensorPrimitives.Norm<System.Half>(halves) > System.Half.One ? 1 : 0;
            total += TensorPrimitives.Distance<System.Half>(halves, others) > System.Half.One ? 1 : 0;
            total += TensorPrimitives.CosineSimilarity<System.Half>(halves, others) < System.Half.One ? 1 : 0;
            total += TensorPrimitives.Average<System.Half>(halves) < System.Half.One ? 1 : 0;
            total += TensorPrimitives.Average<float>(x);
            total += TensorPrimitives.StdDev<float>(x);
            total += TensorPrimitives.SumOfMagnitudes<int>(whole);
            total += TensorPrimitives.IndexOfMax<int>(whole);
            TensorPrimitives.IsPow2<float>(x, flags);
            total += flags[k] ? 1 : 0;
            TensorPrimitives.Add<float>(weights, gradient, weights);
            TensorPrimitives.Multiply<float>(weights, 0.5f, weights);
            TensorPrimitives.Max<float>(weights, 0f, weights);
            total += weights[k];
            TensorPrimitives.SoftMax<float>(weights.AsSpan(0, 4093), weights.AsSpan(0, 4093));
            total += weights[k];
        }

        return total.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
    }
}
