using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.XPath;

// Port of xpath.sb, with System.Xml's XmlDocument and its navigators, and
// compiled expressions.
[Benchmark("library/xpath")]
static class LibraryXpath {
    const int Orders = 1000;

    static XmlDocument Document() {
        var text = new StringBuilder("<orders>");
        for (var i = 0; i < Orders; i++) {
            text.Append($"<order id='{i}' customer='c{i / 3}'><item sku='s{i % 7}'><price>{i % 50}.5</price></item><!-- {i} --></order>\n");
        }

        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(text + "</orders>");
        return document;
    }

    public static Func<string> Setup() {
        var tree = Document();
        var expressions = new[] {
            "sum(/orders/order/item/price)",
            "count(//item[@sku = 's3'])",
            "count(/orders/order[position() mod 2 = 1])",
            "count(/orders/order[not(@customer = preceding-sibling::order[1]/@customer)])",
            "count(/orders/order/following-sibling::order[1])",
            "count(//price/preceding::price[1])",
        }.Select(XPathExpression.Compile).ToArray();
        var customer = XPathExpression.Compile("string(@customer)");
        return () => Run(tree, expressions, customer);
    }

    static string Run(XmlDocument document, XPathExpression[] expressions, XPathExpression customer) {
        var root = document.CreateNavigator()!;
        var made = new List<string>();
        foreach (var expression in expressions) {
            made.Add(((double)root.Evaluate(expression)).ToString("F1", CultureInfo.InvariantCulture));
        }

        var length = 0;
        for (var order = document.DocumentElement!.FirstChild; order != null; order = order.NextSibling) {
            if (order is XmlElement) {
                length += Encoding.UTF8.GetByteCount((string)order.CreateNavigator()!.Evaluate(customer));
            }
        }

        made.Add(length.ToString(CultureInfo.InvariantCulture));
        return string.Join(" ", made);
    }
}
