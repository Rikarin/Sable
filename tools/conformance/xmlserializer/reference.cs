// What .NET's XmlSerializer (System.Xml.Serialization) writes for each
// value, as the table tests/lib/Sable.Serialize.Xml/XmlSerializerReference.sb,
// which XmlSerializerConformanceTests.sb compares Xml.encode and Xml.decode
// with:
//
//     dotnet run tools/conformance/xmlserializer/reference.cs > tests/lib/Sable.Serialize.Xml/XmlSerializerReference.sb
//
// Each class here is the C# twin of a Sable type of the test, with the
// attributes that ask XmlSerializer for Sable's mapping (Xml.sb): a field as
// an element of its name, `[XmlAttribute]` for a field renamed `@name`,
// `[XmlText]` for one renamed `#text`, a sequence's elements as `item`s, a
// map as `entry`s with their `key`s, and a union's case as an element of the
// case's name. Each value is written twice, as one line and indented, with
// no declaration and no namespace declarations.

#:property PublishAot=false

using System.Text;
using System.Xml;
using System.Xml.Serialization;

var cases = new (string Name, object Value)[] {
    ("person", new Person {
        id = 7, name = "Ada", age = 36, email = "ada@example.org",
        address = new Address { street = "1 Loop Rd", city = "Cambridge" },
        tags = ["math", "engines"], level = Level.High,
    }),
    ("personWithoutEmail", new Person {
        id = 8, name = "Bob", age = 0, email = null,
        address = new Address { street = "", city = "Brno" },
        tags = [], level = Level.Low,
    }),
    ("numbers", new Numbers {
        i8 = -128, u8 = 255, i16 = -32768, u16 = 65535, i32 = int.MinValue, u32 = uint.MaxValue,
        i64 = long.MinValue, u64 = ulong.MaxValue, f32 = 1.5f, f64 = 0.1, flag = true,
    }),
    ("smallNumbers", new Numbers {
        i8 = 0, u8 = 0, i16 = 1, u16 = 2, i32 = -3, u32 = 4, i64 = 5, u64 = 6, f32 = -0.25f, f64 = 12345.6789, flag = false,
    }),
    ("floats", new Floats { values = [double.PositiveInfinity, double.NegativeInfinity, 0, -2.5, 3, 1e-7, 1e21, 123456789012] }),
    ("texts", new Texts {
        plain = "plain", markup = "a < b & c > d \"q\" 'a'", spaces = "  lead and trail  ",
        lines = "one\ntwo\tthree", unicode = "žluťoučký kůň 🐎", empty = "",
    }),
    ("blob", new Blob { data = [0, 1, 2, 250, 255, 64, 65] }),
    ("emptyBlob", new Blob { data = [] }),
    ("notes", new Notes { notes = [new Note { lang = "en", body = "hello" }, new Note { lang = "cs", body = "ahoj & čau" }] }),
    ("matrix", new Matrix { rows = [[1, 2, 3], [], [-4]] }),
    ("scores", new Scores { scores = [new Entry { key = "a", value = 1 }, new Entry { key = "b & c", value = -2 }] }),
    ("circle", new Drawing { title = "c", shape = new ShapeHolder { Item = new Circle { radius = 1.5 } } }),
    ("square", new Drawing { title = "s", shape = new ShapeHolder { Item = new Square { side = 2 } } }),
    ("moment", new Moment {
        at = new DateTime(2024, 2, 29, 13, 45, 30, DateTimeKind.Utc),
        id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
    }),
};

var output = new StringBuilder();
output.Append("""
module XmlSerializerReference

// What .NET's XmlSerializer writes for each value of the test, made by
// tools/conformance/xmlserializer/reference.cs: do not change it by hand.

/// Each case: its name, the value as one line, and the value indented.
public let xmlSerializerCases: (String, String, String)[>..] = [

""");

foreach (var (name, value) in cases) {
    output.Append($"    ({Quoted(name)}, {Quoted(Write(value, indent: false))}, {Quoted(Write(value, indent: true))}),\n");
}

output.Append("]\n");
Console.Out.Write(output.ToString());

static string Write(object value, bool indent) {
    var namespaces = new XmlSerializerNamespaces();
    namespaces.Add("", "");
    var settings = new XmlWriterSettings {
        OmitXmlDeclaration = true, Indent = indent, IndentChars = "  ", NewLineChars = "\n",
        NewLineHandling = NewLineHandling.Entitize,
    };
    var text = new StringBuilder();
    using (var writer = XmlWriter.Create(text, settings)) {
        new XmlSerializer(value.GetType()).Serialize(writer, value, namespaces);
    }

    return text.ToString();
}

// A Sable string literal of the text.
static string Quoted(string text) {
    var quoted = new StringBuilder("\"");
    foreach (var rune in text.EnumerateRunes()) {
        quoted.Append(rune.Value switch {
            '"' => "\\\"",
            '\\' => "\\\\",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            < 0x20 => $"\\u{{{rune.Value:X}}}",
            _ => rune.ToString(),
        });
    }

    return quoted.Append('"').ToString();
}

public enum Level { Low, High }

public class Address {
    public string street = "";
    public string city = "";
}

public class Person {
    [XmlAttribute] public int id;
    public string name = "";
    public int age;
    public string? email;
    public Address address = new();
    [XmlArrayItem("item")] public List<string> tags = [];
    public Level level;
}

public class Numbers {
    public sbyte i8;
    public byte u8;
    public short i16;
    public ushort u16;
    public int i32;
    public uint u32;
    public long i64;
    public ulong u64;
    public float f32;
    public double f64;
    public bool flag;
}

public class Floats {
    [XmlArrayItem("item")] public List<double> values = [];
}

public class Texts {
    public string plain = "";
    public string markup = "";
    public string spaces = "";
    public string lines = "";
    public string unicode = "";
    public string empty = "";
}

public class Blob {
    // A U8[>..] is a sequence of numbers in Sable, not bytes (byte[], base64).
    [XmlArrayItem("item")] public List<byte> data = [];
}

public class Note {
    [XmlAttribute] public string lang = "";
    [XmlText] public string body = "";
}

public class Notes {
    [XmlArrayItem("item")] public List<Note> notes = [];
}

public class Matrix {
    [XmlArrayItem("item"), XmlArrayItem("item", NestingLevel = 1)] public List<List<int>> rows = [];
}

public class Entry {
    [XmlAttribute] public string key = "";
    [XmlText] public int value;
}

public class Scores {
    [XmlArrayItem("entry")] public List<Entry> scores = [];
}

public class Circle {
    public double radius;
}

public class Square {
    public double side;
}

public class ShapeHolder {
    [XmlElement("Circle", typeof(Circle)), XmlElement("Square", typeof(Square))] public object? Item;
}

public class Drawing {
    public string title = "";
    public ShapeHolder shape = new();
}

public class Moment {
    public DateTime at;
    public Guid id;
}
