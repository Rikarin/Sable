using G = Bench.Generated;
using Google.Protobuf;

// Port of protobuf-generated.sb: Google.Protobuf's generated messages, from
// protobuf-generated.proto (protoc, through Grpc.Tools), written to the
// binary format and read back, or to JSON and read back, twice over.
[Benchmark("library/protobuf-generated", "binary")]
[Benchmark("library/protobuf-generated", "json")]
static class LibraryProtobufGenerated {
    static G.Orders Make() {
        var all = new G.Orders();
        for (var i = 0; i < 10000; i++) {
            var order = new G.Order { Id = i, Customer = $"customer {i % 5003}", Paid = i % 3 == 0 };
            for (var k = 0; k < 3; k++) {
                order.Items.Add(new G.Item { Sku = $"SKU-{i % 977}-{k}", Quantity = (i + k) % 7 + 1, Price = (i * 3 + k) % 1000 + 0.25 });
            }

            order.Tags.Add(-i % 50);
            order.Tags.Add(i % 13);
            all.Orders_.Add(order);
        }

        return all;
    }

    static long Quantities(G.Orders read) {
        long quantity = 0;
        foreach (var order in read.Orders_) {
            foreach (var item in order.Items) {
                quantity += item.Quantity;
            }
        }

        return quantity;
    }

    public static Func<string> Setup(string format) {
        var root = Make();
        var json = format == "json";
        return () => Run(root, json);
    }

    static string Run(G.Orders root, bool json) {
        long size = 0;
        long quantity = 0;
        for (var round = 0; round < 2; round++) {
            if (json) {
                var text = JsonFormatter.Default.Format(root);
                size += text.Length == 0 ? 0 : 1;
                quantity += Quantities(JsonParser.Default.Parse<G.Orders>(text));
            } else {
                var bytes = root.ToByteArray();
                size += bytes.Length;
                quantity += Quantities(G.Orders.Parser.ParseFrom(bytes));
            }
        }

        return $"{size} {quantity}";
    }
}
