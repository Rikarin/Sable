using System.Text;
using System.Xml;
using System.Xml.Serialization;

// Port of xml-serialize.sb, with System.Xml.Serialization's XmlSerializer,
// asked for the same mapping (Sable.Serialize.Xml's): no declaration, no
// namespace declarations, a sequence's elements as items.
[Benchmark("library/xml-serialize")]
public static class LibraryXmlSerialize {
    public sealed class Line {
        [XmlAttribute] public string sku = "";
        public string name = "";
        public long quantity;
        public double price;
        [XmlArrayItem("item")] public List<string> tags = [];
    }

    public sealed class Order {
        [XmlAttribute] public long id;
        public string customer = "";
        [XmlArrayItem("item")] public List<Line> lines = [];
    }

    static Order Make() {
        var lines = new List<Line>();
        for (var i = 0; i < 5000; i++) {
            lines.Add(new Line { sku = $"SKU-{i}", name = $"part {i} <small & round>", quantity = i % 17, price = i % 100 + 0.5, tags = ["a", "b"] });
        }

        return new Order { id = 7, customer = "Ann & Bob", lines = lines };
    }

    public static Func<string> Setup() {
        var order = Make();
        var serializer = new XmlSerializer(typeof(Order));
        var namespaces = new XmlSerializerNamespaces();
        namespaces.Add("", "");
        return () => Run(order, serializer, namespaces);
    }

    static string Run(Order order, XmlSerializer serializer, XmlSerializerNamespaces namespaces) {
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, new XmlWriterSettings { OmitXmlDeclaration = true })) {
            serializer.Serialize(writer, order, namespaces);
        }

        var text = builder.ToString();
        var read = (Order)serializer.Deserialize(new StringReader(text))!;
        long quantity = 0;
        var price = 0.0;
        long names = 0;
        foreach (var line in read.lines) {
            quantity = checked(quantity + line.quantity);
            price += line.price;
            names = checked(names + line.name.Length + line.sku.Length + line.tags.Count);
        }

        return $"{Encoding.UTF8.GetByteCount(text)} {quantity} {price:F1} {names}";
    }
}
