// Port of tensor-operations.sb: System.Numerics.Tensors' TensorPrimitives'
// Sin, Exp2, Log2, Round, Floor, IsNaN, IsInfinityAny, ShiftLeft,
// BitwiseAnd, PopCount, Max, Sqrt, CopySign, Remainder and DivRem over 4096
// elements, a thousand rounds, one
// element changed a round.
[Benchmark("library/tensor-operations")]
static class LibraryTensorOperations {
    public static string Run() {
        checked {
            const int n = 4096;
            var x = new float[n];
            var ints = new int[n];
            var masks = new int[n];
            var signs = new float[n];
            var divisors = new int[n];
            for (var i = 0; i < n; i++) {
                x[i] = (i % 200) * 0.03125f - 3.0f;
                ints[i] = i * 37 % 1000;
                masks[i] = i * 11 % 255;
                signs[i] = i % 3 - 1;
                divisors[i] = i % 9 + 1;
            }

            x[3] = float.NaN;
            var output = new float[n];
            var bools = new bool[n];
            var shifted = new int[n];
            var counted = new int[n];
            var quotients = new int[n];
            var remainders = new int[n];
            var functions = 0.0;
            var rounded = 0.0;
            var tests = 0;
            long integers = 0;
            for (var round = 0; round < 1000; round++) {
                var place = round * 13 % (n - 8) + 8;
                x[place] = (round % 200) * 0.03125f - 3.0f;
                ints[place] = round % 1000;
                var read = round % (n - 8) + 8;
                System.Numerics.Tensors.TensorPrimitives.Sin<float>(x, output);
                functions += output[read];
                System.Numerics.Tensors.TensorPrimitives.Exp2<float>(x, output);
                functions += output[read];
                System.Numerics.Tensors.TensorPrimitives.Log2<float>(x, output);
                functions += float.IsFinite(output[read]) ? output[read] : 0;
                System.Numerics.Tensors.TensorPrimitives.Round<float>(x, output);
                rounded += output[read];
                System.Numerics.Tensors.TensorPrimitives.Floor<float>(x, output);
                rounded += output[read];
                System.Numerics.Tensors.TensorPrimitives.IsNaN<float>(x, bools);
                tests += (bools[3] ? 1 : 0) + (bools[read] ? 1 : 0);
                tests += System.Numerics.Tensors.TensorPrimitives.IsInfinityAny<float>(x) ? 1 : 0;
                System.Numerics.Tensors.TensorPrimitives.ShiftLeft<int>(ints, 3, shifted);
                System.Numerics.Tensors.TensorPrimitives.BitwiseAnd<int>(shifted, masks, counted);
                integers += counted[read];
                System.Numerics.Tensors.TensorPrimitives.PopCount<int>(ints, counted);
                integers += counted[read] + System.Numerics.Tensors.TensorPrimitives.Max<int>(shifted);
                System.Numerics.Tensors.TensorPrimitives.Sqrt<float>(x, output);
                rounded += float.IsFinite(output[read]) ? output[read] : 0;
                System.Numerics.Tensors.TensorPrimitives.CopySign<float>(x, signs, output);
                rounded += output[read];
                System.Numerics.Tensors.TensorPrimitives.Remainder<float>(x, 0.75f, output);
                rounded += output[read];
                System.Numerics.Tensors.TensorPrimitives.DivRem<int>(ints, divisors, quotients, remainders);
                integers += quotients[read] + remainders[read];
            }

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return string.Format(inv, "{0:F1} {1:F1} {2} {3}", functions, rounded, tests, integers);
        }
    }
}
