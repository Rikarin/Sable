using System.Formats.Asn1;

// Port of asn1-values.sb.
[Benchmark("library/asn1-values", "integer")]
[Benchmark("library/asn1-values", "string")]
[Benchmark("library/asn1-values", "utc-time")]
static class LibraryAsn1Values {
    public static Func<string> Setup(string kind) {
        var when = new DateTimeOffset(2024, 4, 30, 14, 25, 34, TimeSpan.Zero);
        return () => {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            for (var i = 0; i < 10000; i++) {
                switch (kind) {
                    case "integer":
                        writer.WriteInteger(i);
                        break;
                    case "string":
                        writer.WriteCharacterString(UniversalTagNumber.IA5String, "host-0123456789-abcdef");
                        break;
                    default:
                        writer.WriteUtcTime(when);
                        break;
                }
            }

            return $"{writer.Encode().Length}";
        };
    }
}
