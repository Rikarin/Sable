// Exp, log, tanh, sigmoid, abs, multiply-add, index of the greatest,
// distance, conversion to Half and the Hamming bit distance over 4096
// elements, System.Numerics.Tensors' TensorPrimitives: two thousand rounds,
// one element changed a round.
[Benchmark("library/tensor-functions")]
static class LibraryTensorFunctions {
    public static string Run() {
        checked {
            const int n = 4096;
            var x = new float[n];
            var positive = new float[n];
            var y = new float[n];
            var bytes = new byte[n];
            var others = new byte[n];
            for (var i = 0; i < n; i++) {
                x[i] = (i % 17 - 8) * 0.25f;
                positive[i] = (i % 13 + 1) * 0.5f;
                y[i] = i % 5 - 2;
                bytes[i] = (byte)(i % 251);
                others[i] = (byte)((i * 7) % 253);
            }

            var result = new float[n];
            var halves = new System.Half[n];
            var functions = 0.0;
            var exact = 0.0;
            for (var round = 0; round < 2000; round++) {
                var k = round % n;
                x[k] = (round % 17 - 8) * 0.25f;
                System.Numerics.Tensors.TensorPrimitives.Exp<float>(x, result);
                functions += result[k];
                System.Numerics.Tensors.TensorPrimitives.Log<float>(positive, result);
                functions += result[k];
                System.Numerics.Tensors.TensorPrimitives.Tanh<float>(x, result);
                functions += result[k];
                System.Numerics.Tensors.TensorPrimitives.Sigmoid<float>(x, result);
                functions += result[k];
                System.Numerics.Tensors.TensorPrimitives.Abs<float>(x, result);
                exact += result[k];
                System.Numerics.Tensors.TensorPrimitives.MultiplyAdd<float>(x, y, x, result);
                exact += result[k];
                exact += System.Numerics.Tensors.TensorPrimitives.IndexOfMax<float>(result);
                exact += System.Numerics.Tensors.TensorPrimitives.Distance<float>(x, y);
                System.Numerics.Tensors.TensorPrimitives.ConvertToHalf(x, halves);
                exact += (float)halves[k];
                bytes[k] = (byte)(round % 251);
                exact += System.Numerics.Tensors.TensorPrimitives.HammingBitDistance<byte>(bytes, others);
            }

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return string.Format(inv, "{0:F2} {1:F2}", functions, exact);
        }
    }
}
