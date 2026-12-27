using System.Diagnostics;

// Port of baggage.sb.
[Benchmark("library/baggage", "short")]
[Benchmark("library/baggage", "long")]
[Benchmark("library/baggage", "encoded")]
static class LibraryBaggage {
    public static Func<string> Setup(string kind) {
        var header = kind == "short"
            ? "tenant=acme,user=7%20ann"
            : "tenant=" + (kind == "long" ? new string('v', 8000) : string.Concat(Enumerable.Repeat("v%20v", 1600)));
        return () => Run(header, 1000);
    }

    static string Run(string header, int times) {
        checked {
            var propagator = DistributedContextPropagator.CreateW3CPropagator();
            var total = 0;
            for (var i = 0; i < times; i++) {
                var taken = propagator.ExtractBaggage(header, static (object? carrier, string name, out string? value, out IEnumerable<string>? values) => {
                    value = name == "baggage" ? (string)carrier! : null;
                    values = null;
                });
                foreach (var (key, value) in taken!) {
                    total += key == "tenant" ? value!.Length : 0;
                }
            }

            return total.ToString();
        }
    }
}
