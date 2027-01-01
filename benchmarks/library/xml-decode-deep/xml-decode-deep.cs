using System.Text;
using System.Xml;
using System.Xml.Serialization;

// Port of xml-decode-deep.sb, with System.Xml.Serialization's XmlSerializer,
// asked for the same mapping (Sable.Serialize.Xml's).
[Benchmark("library/xml-decode-deep")]
public static class LibraryXmlDecodeDeep {
    public sealed class Section {
        [XmlElement(Order = 0)] public string title = "";
        [XmlArray(Order = 1), XmlArrayItem("item")] public List<Section> sections = [];
        [XmlElement(Order = 2)] public string body = "";
    }

    public static Func<string> Setup() {
        var text = Document();
        var serializer = new XmlSerializer(typeof(Section));
        return () => {
            var (sections, length) = Count((Section)serializer.Deserialize(new StringReader(text))!);
            return $"{Encoding.UTF8.GetByteCount(text)} {sections} {length}";
        };
    }

    static string Document() {
        var body = string.Concat(Enumerable.Repeat("text of a section, ", 50));
        var section = new Section { title = "last", body = body };
        for (var i = 0; i < 200; i++) {
            section = new Section {
                title = $"section {i}",
                sections = [new Section { title = "a", body = body }, section, new Section { title = "b", body = "short" }],
                body = body,
            };
        }

        // Written by hand, as an empty list is `<sections/>`.
        var builder = new StringBuilder();
        Write(builder, section, "Section");
        return builder.ToString();
    }

    static void Write(StringBuilder to, Section section, string name) {
        to.Append($"<{name}><title>{section.title}</title>");
        if (section.sections.Count == 0) {
            to.Append("<sections/>");
        } else {
            to.Append("<sections>");
            foreach (var inner in section.sections) {
                Write(to, inner, "item");
            }

            to.Append("</sections>");
        }

        to.Append($"<body>{section.body}</body></{name}>");
    }

    static (long, long) Count(Section section) {
        long sections = 1;
        long length = section.title.Length + section.body.Length;
        foreach (var inner in section.sections) {
            var (more, longer) = Count(inner);
            sections = checked(sections + more);
            length = checked(length + longer);
        }

        return (sections, length);
    }
}
