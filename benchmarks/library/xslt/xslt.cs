using System.IO;
using System.Text;
using System.Xml;
using System.Xml.XPath;
using System.Xml.Xsl;

// Port of xslt.sb, with System.Xml.Xsl's XslCompiledTransform over an
// XPathDocument, the tree it is fastest on.
[Benchmark("library/xslt", "copy")]
[Benchmark("library/xslt", "table")]
[Benchmark("library/xslt", "numbers")]
static class LibraryXslt {
    const int Orders = 1000;

    const string Copy = """
        <xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template>
        """;

    const string Table = """
        <xsl:template match="/">
          <table>
            <xsl:apply-templates select="orders/order"><xsl:sort select="item/price" data-type="number" order="descending"/><xsl:sort select="@customer"/></xsl:apply-templates>
          </table>
        </xsl:template>
        <xsl:template match="order">
          <xsl:variable name="price" select="item/price"/>
          <tr id="r{@id}">
            <xsl:call-template name="cell"><xsl:with-param name="text" select="@customer"/></xsl:call-template>
            <xsl:call-template name="cell"><xsl:with-param name="text" select="item/@sku"/><xsl:with-param name="kind">sku</xsl:with-param></xsl:call-template>
            <xsl:choose>
              <xsl:when test="$price &gt; 25"><td>high</td></xsl:when>
              <xsl:otherwise><td>low</td></xsl:otherwise>
            </xsl:choose>
          </tr>
        </xsl:template>
        <xsl:template name="cell">
          <xsl:param name="text"/>
          <xsl:param name="kind" select="'name'"/>
          <td class="{$kind}"><xsl:value-of select="$text"/></td>
        </xsl:template>
        """;

    const string Numbers = """
        <xsl:template match="/"><list><xsl:apply-templates select="orders/order"/></list></xsl:template>
        <xsl:template match="order"><o n="{@id}"><xsl:number/>/<xsl:apply-templates select="item/price"/></o></xsl:template>
        <xsl:template match="price"><xsl:number level="any"/>/<xsl:number level="multiple" count="order|item" format="1.1"/></xsl:template>
        """;

    static XPathDocument Document() {
        var text = new StringBuilder("<orders>");
        for (var i = 0; i < Orders; i++) {
            text.Append($"<order id='{i}' customer='c{i / 3}'><item sku='s{i % 7}'><price>{i % 50}.5</price></item><!-- {i} --></order> ");
        }

        return new XPathDocument(XmlReader.Create(new StringReader(text + "</orders>")), XmlSpace.Preserve);
    }

    public static Func<string> Setup(string name) {
        var body = name == "copy" ? Copy : name == "table" ? Table : Numbers;
        var stylesheet = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/>" + body + "</xsl:stylesheet>";
        var transform = new XslCompiledTransform();
        transform.Load(XmlReader.Create(new StringReader(stylesheet)));
        var source = Document();
        return () => Run(transform, source);
    }

    static string Run(XslCompiledTransform transform, XPathDocument document) {
        var writer = new Utf8Text();
        transform.Transform(document, null, writer);
        var text = writer.ToString();
        var sum = 0;
        foreach (var c in text) {
            sum = (sum * 31 + c) % 1_000_003;
        }

        return $"{text.Length} {sum}";
    }

    sealed class Utf8Text : StringWriter {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
