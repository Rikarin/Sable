using System.Text;

namespace Sable.Syntax.Tests;

/// <summary>
///     The lexer's own Unicode data (spec/lexical.md §3), checked against the
///     UCD's conformance tests that Sable.Text's tests also read.
/// </summary>
public sealed class UnicodeTablesTests {
    static string Scalars(string field) =>
        string.Concat(field.Split(' ').Select(static code => new Rune(Convert.ToInt32(code, 16)).ToString()));

    [Fact]
    public void NfcPassesTheUnicodeNormalizationTests() {
        var path = Path.Combine(TestHelpers.RepositoryRoot, "tests", "lib", "Sable.Text", "ucd", "NormalizationTest.txt");
        var failures = new List<string>();
        var count = 0;
        foreach (var line in File.ReadLines(path)) {
            if (line.Length == 0 || line[0] is '#' or '@') {
                continue;
            }

            // c1;c2;c3;c4;c5: NFC(c1) = NFC(c2) = NFC(c3) = c2 and
            // NFC(c4) = NFC(c5) = c4.
            var fields = line.Split(';');
            var (c1, c2, c3, c4, c5) =
                (Scalars(fields[0]), Scalars(fields[1]), Scalars(fields[2]), Scalars(fields[3]), Scalars(fields[4]));
            foreach (var (source, expected) in new[] { (c1, c2), (c2, c2), (c3, c2), (c4, c4), (c5, c4) }) {
                count++;
                if (UnicodeTables.ToNfc(source) != expected && failures.Count < 10) {
                    failures.Add(line);
                }
            }
        }

        Assert.True(count > 90_000, $"read {count} cases");
        Assert.Empty(failures);
    }

    [Fact]
    public void NfcReturnsTextAlreadyInNfcUnchanged() {
        const string text = "café";
        Assert.Same(text, UnicodeTables.ToNfc(text));
        Assert.Equal("각", UnicodeTables.ToNfc("각"));
    }

    [Theory]
    [InlineData(0x41, true, true)]
    [InlineData(0x30, false, true)]
    [InlineData(0x0301, false, true)]
    [InlineData(0x1D465, true, true)]
    [InlineData(0x2E2F, false, false)] // Pattern_Syntax
    [InlineData(0x037A, false, false)] // NFKC begins with a space
    [InlineData(0x0E33, false, true)] // NFKC begins with a mark
    [InlineData(0x1F600, false, false)]
    public void XidPropertiesAreTheUcds(int scalar, bool start, bool @continue) {
        Assert.Equal(start, UnicodeTables.IsXidStart(scalar));
        Assert.Equal(@continue, UnicodeTables.IsXidContinue(scalar));
    }
}
