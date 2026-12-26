using System.ComponentModel.DataAnnotations;

// Port of validate-custom.sb, with DataAnnotations' CustomValidation, which
// asks that the class, and so what it is in, be public.
[Benchmark("library/validate-custom")]
public static class LibraryValidateCustom {
    public sealed class Order {
        [CustomValidation(typeof(Order), nameof(CheckNumber))]
        public int Number { get; init; }

        [CustomValidation(typeof(Order), nameof(CheckLines))]
        public int[] Lines { get; init; } = [];

        public static ValidationResult? CheckNumber(int number, ValidationContext context) {
            return number % 100 == 0 ? new ValidationResult($"{context.DisplayName} {number} is not one of ours.") : ValidationResult.Success;
        }

        public static ValidationResult? CheckLines(int[] lines, ValidationContext context) {
            return lines.Length > 100 ? new ValidationResult($"{context.DisplayName} are too many.") : ValidationResult.Success;
        }
    }

    static readonly int[] lines = Enumerable.Range(0, 100).Select(i => i * 1000).ToArray();

    public static string Run() {
        checked {
            var failures = 0;
            var text = 0;
            for (var i = 1; i <= 20000; i++) {
                var order = new Order { Number = i, Lines = lines };
                var results = new List<ValidationResult>();
                Validator.TryValidateObject(order, new ValidationContext(order), results, true);
                foreach (var result in results) {
                    failures++;
                    text += result.ErrorMessage!.Length;
                }
            }

            return $"{failures} {text}";
        }
    }
}
