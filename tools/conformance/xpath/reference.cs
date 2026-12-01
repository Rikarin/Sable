// What .NET's XPath 1.0 (System.Xml.XPath, on an XPathDocument) makes of
// each expression at each document, as the table
// tests/lib/Sable.Serialize.Xml/XPathReference.sb, which
// XPathConformanceTests.sb compares Sable.Serialize.Xml's XPath with:
//
//     dotnet run tools/conformance/xpath/reference.cs > tests/lib/Sable.Serialize.Xml/XPathReference.sb
//
// Each case is a document, an expression and what it gives, written as
// the test writes it: nodes as "kind name=value" each, joined by " | ";
// a boolean, a number (as XPath's string() writes it) or a string. Where
// XPath leaves the order or the set open (the namespace axis's order,
// id() without a DTD), the cases ask what both must agree on. Where .NET
// departs from XPath 1.0 itself, the table has what XPath 1.0 says, with
// .NET's answer in a comment above it, and `departures` says which: XPath
// writes a number with no exponent and either zero as "0" (§4.2), and
// counts characters, not UTF-16 units (§4.2's string-length() and
// substring()).

using System.Text;
using System.Xml;
using System.Xml.XPath;

string[] documents = [
    "<library xmlns:b='urn:books' xml:lang='en'><b:book id='1' year='1999' price='10.5'><title>Alpha</title><author>Ann</author><author>Bob</author></b:book><b:book id='2' year='2005' price='7'><title xml:lang='fr'>Beta</title><author>Cy</author></b:book><!-- shelf --><?sort by='year'?><magazine id='3'><title>Gamma</title></magazine></library>",
    "<a>one<b>two<c>three</c></b><![CDATA[four]]>five<d/><e x='1' y='2'><f/><g>6</g><g>7</g></e>\n  <h> </h></a>",
    "<r xmlns='urn:default' xmlns:p='urn:p'><p:x p:k='v' k='w'>1</p:x><y>2</y><z xmlns='' >3</z></r>",
    "<n><v>3</v><v>-1.5</v><v>x</v><v> 12 </v><w>0</w><w>.5</w><w>1e3</w></n>",
];

(int, string)[] cases = [
    // Location paths and abbreviations.
    (0, "/"), (0, "/library"), (0, "/*"), (0, "//title"), (0, "//title/text()"), (0, "/library/magazine/title"),
    (0, "//@id"), (0, "//b:book"), (0, "//b:*"), (0, "/library/*"), (0, "/library/node()"), (0, "//comment()"),
    (0, "//processing-instruction()"), (0, "//processing-instruction('sort')"), (0, "//processing-instruction('none')"),
    (0, "//author[2]"), (0, "(//author)[2]"), (0, "//author[last()]"), (0, "(//author)[last()]"), (0, "//b:book[@year > 2000]/title"),
    (0, "//b:book[author = 'Bob']/@id"), (0, "//b:book[not(@price > 8)]"), (0, "//title[../@id = '2']"),
    (0, "//*[@id][position() mod 2 = 1]"), (0, "/library/b:book[1]/following-sibling::*"), (0, "/library/magazine/preceding-sibling::node()"),
    (0, "//author[1]/following::*"), (0, "//magazine/preceding::*"), (0, "//magazine/preceding::title"), (0, "//title[1]/ancestor::*"),
    (0, "//title/ancestor-or-self::*[1]"), (0, "//author/parent::*"), (0, "//author/.."), (0, "//title/self::title"),
    (0, "//title/self::author"), (0, "/library/descendant::author"), (0, "/library/descendant-or-self::*[@id]"),
    (0, "//b:book[1]/@*"), (0, "//b:book/attribute::year"), (0, "//b:book[2]/title/@xml:lang"), (0, "//*[lang('fr')]"),
    (0, "//*[lang('en')]"), (0, "//title[lang('EN')]"), (0, "//b:book/preceding::node()"), (0, "//@year/following::author"),
    (0, "//@year/preceding::author"), (0, "//@year/following-sibling::*"), (0, "//@id/ancestor::*"), (0, "//b:book[1]/title | //magazine"),
    (0, "//magazine | //b:book | //title"), (0, "//author[position() >= 2]"), (0, "//author[position() = last() - 1]"),
    (0, "//b:book[title][author[2]]"), (0, "//b:book[.//author = 'Cy']/title"), (0, "//*[count(*) = 3]"), (0, "count(//*)"),
    (0, "count(//node())"), (0, "count(//@*)"), (0, "count(//namespace::*)"), (0, "count(/library/namespace::*)"),
    (0, "/library/namespace::b"), (0, "/library/namespace::xml"), (0, "name(//b:book[1])"), (0, "local-name(//b:book[1])"),
    (0, "namespace-uri(//b:book[1])"), (0, "name(//@xml:lang)"), (0, "namespace-uri(//@xml:lang)"), (0, "name(//processing-instruction())"),
    (0, "name(//comment())"), (0, "name()"), (0, "name(/library)"), (0, "string(//b:book[2])"), (0, "string(/)"),
    (0, "//processing-instruction()/self::node()"), (0, "string(//comment())"), (0, "string(//processing-instruction())"),
    (0, "sum(//@price)"), (0, "sum(//@year) div count(//@year)"), (0, "//b:book[@price = 7]/title"), (0, "//b:book[@price < //b:book[1]/@price]"),
    (0, "//title = 'Gamma'"), (0, "//title != 'Gamma'"), (0, "//title = //magazine/title"), (0, "//author = //title"),
    (0, "//@year > 2004"), (0, "2004 < //@year"), (0, "//@year < 1000"), (0, "//@price >= 10.5"), (0, "//@id = true()"),
    (0, "//nothing = false()"), (0, "//nothing != 'x'"), (0, "//nothing = //nothing"), (0, "id('1')"), (0, "//b:book[1]/title/following::text()"),
    // Text, CDATA, mixed content and white space.
    (1, "/a/text()"), (1, "/a/node()"), (1, "string(/a)"), (1, "string-length(/a)"), (1, "//text()"), (1, "//c/ancestor::*"),
    (1, "//b/following::node()"), (1, "//d/preceding::node()"), (1, "//d/preceding::text()"), (1, "//h/text()"), (1, "//e/@*[2]"),
    (1, "//e/@*[last()]"), (1, "//g[. = 7]"), (1, "//g[. > 6.5]"), (1, "sum(//g)"), (1, "//e/*[2]/following-sibling::*"),
    (1, "//e/*[3]/preceding-sibling::*[1]"), (1, "//e/*[3]/preceding-sibling::*[last()]"), (1, "(//e/*[3]/preceding-sibling::*)[1]"),
    (1, "//*[not(*)]"), (1, "//*[not(node())]"), (1, "count(//text())"), (1, "//text()[normalize-space()]"), (1, "//node()[self::text()][2]"),
    (1, "/a/node()[4]/self::text()"), (1, "/descendant::node()[7]"), (1, "//b//text()"), (1, "/a//c/../text()"),
    (1, "//e/f/following::*"), (1, "//e/g[1]/preceding::*"), (1, "//e/descendant-or-self::node()"), (1, "//@x/.."),
    (1, "//@x/following::node()"), (1, "//@x/preceding::node()"), (1, "//@x/ancestor-or-self::node()"), (1, "//@x/self::node()"),
    (1, "//@x/child::node()"), (1, "//@x/following-sibling::node()"),
    // Namespaces: XPath 1.0 has an unprefixed name in no namespace.
    (2, "/r"), (2, "/p:r"), (2, "/d:r"), (2, "/d:r/d:y"), (2, "//p:x"), (2, "//p:x/@p:k"), (2, "//p:x/@k"), (2, "//p:x/@*"),
    (2, "//z"), (2, "//*[local-name() = 'z']"), (2, "namespace-uri(//z)"), (2, "namespace-uri(//d:y)"), (2, "namespace-uri(//p:x/@k)"),
    (2, "namespace-uri(//p:x/@p:k)"), (2, "count(//z/namespace::*)"), (2, "count(/d:r/namespace::*)"), (2, "/d:r/namespace::p"),
    (2, "string(/d:r/namespace::*[name() = ''])"), (2, "name(//p:x/@p:k)"), (2, "local-name(//p:x/@p:k)"), (2, "//p:*"), (2, "//d:*"),
    // Numbers and strings.
    (3, "//v[. > 0]"), (3, "//v[. < 0]"), (3, "//v[number(.) = number(.)]"), (3, "sum(//v)"), (3, "sum(//w)"), (3, "number(//w[2])"),
    (3, "number(//w[3])"), (3, "number(//v[4])"), (3, "//w[. = 0]"), (3, "//w = 0.5"), (3, "count(//v[string(number()) != 'NaN'])"),
    (3, "1 + 2 * 3"), (3, "(1 + 2) * 3"), (3, "7 div 2"), (3, "7 mod 3"), (3, "-7 mod 3"), (3, "7 mod -3"), (3, "5.5 mod 2"),
    (3, "1 div 0"), (3, "-1 div 0"), (3, "0 div 0"), (3, "--3"), (3, "- - 3"), (3, "1 - -1"), (3, "3 - 2 - 1"), (3, "12 div 4 div 3"),
    (3, "0.1 + 0.2"), (3, "1 div 3"), (3, "100000000000000000000"), (3, "0.000001"), (3, "123456789.125"), (3, "-0.5"), (3, ".5"),
    (3, "5."), (3, "1 = 1.0"), (3, "'1' = 1"), (3, "'abc' = 'abc'"), (3, "true() = 1"), (3, "false() = ''"), (3, "'0' = false()"),
    (3, "1 < 2 < 3"), (3, "3 > 2 > 1"), (3, "'10' < '9'"), (3, "true() > false()"), (3, "1 = 1 and 2 = 3"), (3, "1 = 2 or 2 = 2"),
    (3, "floor(2.5)"), (3, "floor(-2.5)"), (3, "ceiling(2.1)"), (3, "ceiling(-2.1)"), (3, "ceiling(-0.5)"), (3, "round(2.5)"),
    (3, "round(-2.5)"), (3, "round(-0.4)"), (3, "round(1 div 0)"), (3, "round(0 div 0)"), (3, "number('  42  ')"), (3, "number('4 2')"),
    (3, "number('-')"), (3, "number('+1')"), (3, "number('1e2')"), (3, "number(true())"), (3, "number()"), (3, "string(1 div 0)"),
    (3, "string(0 div 0)"), (3, "string(-0)"), (3, "string(1.50)"), (3, "string(true())"), (3, "boolean('')"), (3, "boolean('false')"),
    (3, "boolean(0 div 0)"), (3, "boolean(-0.0)"), (3, "boolean(//v)"), (3, "boolean(//none)"), (3, "not(1)"),
    (3, "concat('a', 'b', 'c', 1, true())"), (3, "starts-with('hello', 'he')"), (3, "starts-with('hello', '')"), (3, "contains('hello', 'll')"),
    (3, "contains('hello', 'z')"), (3, "substring-before('1999/04/01', '/')"), (3, "substring-after('1999/04/01', '/')"),
    (3, "substring-after('abc', '')"), (3, "substring-before('abc', '')"), (3, "substring-after('abc', 'z')"), (3, "substring('12345', 2, 3)"),
    (3, "substring('12345', 2)"), (3, "substring('12345', 1.5, 2.6)"), (3, "substring('12345', 0, 3)"), (3, "substring('12345', 0 div 0, 3)"),
    (3, "substring('12345', 1, 0 div 0)"), (3, "substring('12345', -42, 1 div 0)"), (3, "substring('12345', -1 div 0, 1 div 0)"),
    (3, "substring('abé😀cd', 3, 2)"), (3, "string-length('abé😀')"), (3, "string-length('')"),
    (3, "normalize-space('  a  b \t\n c  ')"), (3, "normalize-space('')"), (3, "translate('bar', 'abc', 'ABC')"),
    (3, "translate('--aaa--', 'abc-', 'ABC')"), (3, "translate('abc', 'aa', 'xy')"), (3, "translate('été', 'é', 'e')"),
    (3, "string(//v)"), (3, "string(//none)"), (3, "count(//v | //w)"), (3, "count(//v | //v)"), (3, "local-name(//none)"),
    (3, "last()"), (3, "position()"), (3, "//v[last()]"), (3, "//v[position() = 2]"), (3, "//v[2.0]"), (3, "//v[2.5]"), (3, "//v['x']"),
    (3, "//v[''] "), (3, "//v[true()][1]"), (3, "//*[self::v or self::w][3]"), (3, "/n/*[. = 'x' or . = '0']"),
    (3, "/n/v[1] | /n/w[1]"), (3, "(/n/v | /n/w)[last()]"), (3, "(/n/*)[position() > 5]"), (3, "/n/v[. = 3]/following-sibling::*[1]"),
    (3, "//v[. = //w]"), (3, "//v[1] = //w"), (3, "//v[1] = //v[1]"), (3, "//v[1] != //v[1]"), (3, "string(/n/v[1] + /n/v[4])"),
];

// The cases where .NET departs from XPath 1.0, and what XPath 1.0 says.
var departures = new Dictionary<string, string> {
    ["100000000000000000000"] = "number: 100000000000000000000",
    ["0.000001"] = "number: 0.000001",
    ["ceiling(-0.5)"] = "number: 0",
    ["round(-0.4)"] = "number: 0",
    ["string(-0)"] = "string: 0",
    ["substring('abé😀cd', 3, 2)"] = "string: é😀",
    ["string-length('abé😀')"] = "number: 4",
};

static string Kind(XPathNodeType type) => type switch {
    XPathNodeType.Root => "Root",
    XPathNodeType.Element => "Element",
    XPathNodeType.Attribute => "Attribute",
    XPathNodeType.Namespace => "Namespace",
    XPathNodeType.Comment => "Comment",
    XPathNodeType.ProcessingInstruction => "ProcessingInstruction",
    _ => "Text",
};

static string Quoted(string text) {
    var made = new StringBuilder("\"");
    foreach (var rune in text.EnumerateRunes()) {
        made.Append(rune.Value switch {
            '"' => "\\\"",
            '\\' => "\\\\",
            '\n' => "\\n",
            '\t' => "\\t",
            '\r' => "\\r",
            _ => rune.ToString(),
        });
    }

    return made.Append('"').ToString();
}

var namespaces = new XmlNamespaceManager(new NameTable());
namespaces.AddNamespace("b", "urn:books");
namespaces.AddNamespace("p", "urn:p");
namespaces.AddNamespace("d", "urn:default");

var output = new StringBuilder();
output.Append("""
    module XPathReference

    // What .NET's XPath 1.0 makes of each expression, made by
    // tools/conformance/xpath/reference.cs: do not change it by hand.

    /// The documents the cases are evaluated at.
    public let xpathDocuments: String[>..] = [

    """);
foreach (var document in documents) {
    output.Append($"    {Quoted(document)},\n");
}

output.Append("""
    ]

    /// Each case: the document's index, the expression, and what it gives.
    public let xpathCases: (Int, String, String)[>..] = [

    """);
foreach (var (index, expression) in cases) {
    var reader = XmlReader.Create(new StringReader(documents[index]), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
    var navigator = new XPathDocument(reader, XmlSpace.Preserve).CreateNavigator();
    var compiled = XPathExpression.Compile(expression, namespaces);
    var value = navigator.Evaluate(compiled);
    string answer;
    if (value is XPathNodeIterator nodes) {
        var parts = new List<string>();
        while (nodes.MoveNext()) {
            var node = nodes.Current!;
            parts.Add($"{Kind(node.NodeType)} {node.Name}={node.Value}");
        }

        answer = "nodes: " + string.Join(" | ", parts);
    } else if (value is bool b) {
        answer = b ? "true" : "false";
    } else if (value is double) {
        answer = "number: " + navigator.Evaluate(XPathExpression.Compile($"string({expression})", namespaces));
    } else {
        answer = "string: " + value;
    }

    if (departures.TryGetValue(expression, out var specified)) {
        if (specified == answer) {
            throw new InvalidOperationException($"{expression}: .NET no longer departs from XPath 1.0 here");
        }

        output.Append($"    // .NET departs from XPath 1.0: {Quoted(answer)}\n");
        answer = specified;
    }

    output.Append($"    ({index}, {Quoted(expression)}, {Quoted(answer)}),\n");
}

output.Append("]\n");
Console.Out.Write(output.ToString().Replace("\r\n", "\n"));
