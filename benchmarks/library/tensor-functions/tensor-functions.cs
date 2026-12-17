// Exp, log, tanh, sigmoid, abs, multiply-add, index of the greatest,
// distance, the conversions to Half and back, to BFloat16 and back and from
// int to short saturating, and the Hamming bit distance over 4096 elements, System.Numerics.Tensors' TensorPrimitives: two thousand rounds,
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
            var wide = new int[n];
            for (var i = 0; i < n; i++) {
                x[i] = (i % 17 - 8) * 0.25f;
                positive[i] = (i % 13 + 1) * 0.5f;
                y[i] = i % 5 - 2;
                bytes[i] = (byte)(i % 251);
                others[i] = (byte)((i * 7) % 253);
                wide[i] = i * 37 % 100000 - 50000;
            }

            var result = new float[n];
            var halves = new System.Half[n];
            var brains = new System.Numerics.BFloat16[n];
            var narrow = new short[n];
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
                System.Numerics.Tensors.TensorPrimitives.ConvertToSingle(halves, result);
                exact += result[k];
                System.Numerics.Tensors.TensorPrimitives.Multiply<float>(positive, 1.1f, result);
                System.Numerics.Tensors.TensorPrimitives.ConvertTruncating<float, System.Numerics.BFloat16>(result, brains);
                System.Numerics.Tensors.TensorPrimitives.ConvertTruncating<System.Numerics.BFloat16, float>(brains, result);
                exact += result[k];
                wide[k] = round * 37 % 100000 - 50000;
                System.Numerics.Tensors.TensorPrimitives.ConvertSaturating<int, short>(wide, narrow);
                exact += narrow[k];
                bytes[k] = (byte)(round % 251);
                exact += System.Numerics.Tensors.TensorPrimitives.HammingBitDistance<byte>(bytes, others);
            }

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return string.Format(inv, "{0:F2} {1:F2}", functions, exact);
        }
    }
}
