using Sable.Driver.Generators;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Sable.Localization's <c>@localizable</c> generator: typed accessors
///     for a package's Fluent files, and what it says at compile time is
///     wrong with them — a message or a variable a translation has that the
///     default locale has not, a file that is not Fluent — and that calling
///     an accessor with a message or an argument that is not there does not
///     compile. What the messages format to is tests/lib's to test.
/// </summary>
public sealed class LocalizationTests {
    const string English = """
        -brand = Sable
        hello = Hello, { $user-name }!
        shipped = { $count ->
            [one] One parcel was shipped by { -brand }.
           *[other] { $count } parcels were shipped by { -brand }.
        }
        login = Log in
            .placeholder = { hello } Your e-mail
        total = { NUMBER($amount, minimumFractionDigits: 2) } in all
        default = The default
        """;

    const string Slovak = """
        -brand = Sable
        hello = Ahoj, { $user-name }!
        shipped = { $count ->
            [one] Jeden balík odoslal { -brand }.
            [few] { $count } balíky odoslal { -brand }.
           *[other] { $count } balíkov odoslal { -brand }.
        }
        """;

    const string Polish = """
        shipped = { $count ->
            [one] Wysłano jedną paczkę.
            [few] Wysłano { $count } paczki.
           *[many] Wysłano { $count } paczek.
        }
        """;

    static GeneratorSet Set => LibraryGenerators.All.Single(static g => g.Module == "Sable.Localization").Set;

    static ParseOptions Options => ParseOptions.Default with { Package = "app", GeneratorAttributes = [..Set.Attributes.Types], GeneratorMemberAttributes = [..Set.Attributes.Members] };

    static string Source(string body, string attribute = "@localizable(defaultLocale: \"en\")") => $$"""
        module App

        import Sable.Globalization
        import Sable.Localization

        {{attribute}}
        public enum L10n { }

        @main
        fn main() {
        {{body}}
        }
        """;

    static GenerationResult Generate(SyntaxTree tree, params (string Path, string Text)[] inputs) =>
        SourceGenerators.Run(new GenerationInput("app", [Set], [tree]) { Inputs = [..inputs.Select(static i => new GeneratorInputFile(i.Path, i.Text))] });

    static (string[] Messages, CompileResult? Compiled, string Generated) Build(string source, params (string Path, string Text)[] inputs) {
        var tree = SyntaxTree.Parse(new SourceText(source, "src/main.sb"), Options);
        var result = Generate(tree, inputs);
        string[] messages = [..result.Diagnostics.Select(static d => $"{d.Diagnostic.Id} {d.Diagnostic.Message}")];
        var generated = string.Join("\n", result.Files.Select(static f => f.Text));
        if (result.HasErrors) {
            return (messages, null, generated);
        }

        var trees = result.Files.Select(static f => SyntaxTree.Parse(new SourceText(f.Text, $"target/generated/app/{f.Generator}/{f.FileName}"), Options));
        return (messages, Pipeline.Compile([tree, ..trees]), generated);
    }

    static readonly (string, string)[] Locales = [("locales/en.ftl", English), ("locales/sk/main.ftl", Slovak), ("locales/pl.ftl", Polish)];

    [Fact]
    public void EachMessageAndAttributeHasAnAccessorThatTakesItsVariables() {
        var (messages, compiled, generated) = Build(Source("""
                let slovak = Locale.of("sk-SK")!
                print(L10n.hello(userName: "Jana", locale: slovak))
                print(L10n.shipped(count: 1, locale: Locale.of("en")!))
                print(L10n.shipped(count: 3, locale: slovak))
                print(L10n.shipped(count: 22, locale: Locale.of("pl")!))
                print(L10n.shipped(count: 25, locale: Locale.of("pl-PL")!))
                print(L10n.loginPlaceholder(userName: "Ola", locale: Locale.of("pl")!))
                // Slovak has no 'total': it is English's, written as English writes numbers.
                print(L10n.total(amount: 1234, locale: slovak))
                print(L10n.`default`(locale: slovak))
                print(L10n.localizer.locales.count)
            """), Locales);
        Assert.Empty(messages);
        Assert.True(compiled!.Succeeded, string.Join("\n", compiled.Errors) + "\n\n" + generated);
        Assert.Contains("public static fn shipped(count: Int, locale: Locale) -> String {", generated);
        Assert.Contains("/// en: Hello, { $user-name }!", generated);
        var interpreter = new SilInterpreter(compiled.Sil!);
        interpreter.Run(compiled.Sil!.EntryPoint!);
        Assert.Equal(
            """
            Ahoj, Jana!
            One parcel was shipped by Sable.
            3 balíky odoslal Sable.
            Wysłano 22 paczki.
            Wysłano 25 paczek.
            Hello, Ola! Your e-mail
            1,234.00 in all
            The default
            3

            """,
            interpreter.Output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AMissingMessageOrArgumentDoesNotCompile() {
        var (_, missingMessage, _) = Build(Source("""    print(L10n.goodbye(locale: Locale.of("en")!))"""), Locales);
        Assert.Contains(missingMessage!.Errors, static e => e.Contains("'L10n' has no member named 'goodbye'", StringComparison.Ordinal));

        var (_, missingArgument, _) = Build(Source("""    print(L10n.hello(locale: Locale.of("en")!))"""), Locales);
        Assert.Contains(missingArgument!.Errors, static e => e.Contains("'hello' cannot be called with these arguments", StringComparison.Ordinal));

        var (_, wrongType, _) = Build(Source("""    print(L10n.shipped(count: "three", locale: Locale.of("en")!))"""), Locales);
        Assert.False(wrongType!.Succeeded);
    }

    [Fact]
    public void WhatATranslationSaysThatTheDefaultDoesNotIsAnError() {
        var (messages, _, _) = Build(Source("    print(1)"),
            ("locales/en.ftl", English),
            ("locales/sk.ftl", """
                hello = Ahoj, { $name }!
                farewell = Zbohom
                login = Prihlásiť
                    .title = Prihlásenie
                shipped = { $count ->
                   *[other] { $count } { $unit }
                }
                total = { $amount ->
                   *[other] { $amount }
                }
                """),
            ("locales/pl.ftl", "default = { NUMBER($n) }"));
        Assert.Equal(
            [
                "S3232 localizable: 'hello' in the locale 'sk' uses '$name', which the default locale's 'hello' does not take",
                "S3232 localizable: 'farewell' in the locale 'sk' is no message of the default locale 'en'",
                "S3232 localizable: 'login.title' in the locale 'sk' is no message of the default locale 'en'",
                "S3232 localizable: 'shipped' in the locale 'sk' uses '$unit', which the default locale's 'shipped' does not take",
                "S3232 localizable: 'default' in the locale 'pl' uses '$n', which the default locale's 'default' does not take",
            ],
            messages);
    }

    [Fact]
    public void ANumberWhereTheDefaultTakesTextIsAnError() {
        var (messages, _, _) = Build(Source("    print(1)"),
            ("locales/en.ftl", "hello = Hello, { $name }!"),
            ("locales/sk.ftl", "hello = { $name ->\n    [one] Ahoj\n   *[other] Ahojte\n}"));
        Assert.Equal(["S3232 localizable: 'hello' in the locale 'sk' uses '$name' as a number, which the default locale's 'hello' takes as text"], messages);
    }

    [Fact]
    public void ReferencesAndFunctionsAreCheckedInEachLocale() {
        var (messages, _, _) = Build(Source("    print(1)"),
            ("locales/en.ftl", "a = { -missing } { b } { c.title } { UPPER($x) }\nb = B\nb = again"),
            ("locales/sk.ftl", "a = { b }"));
        Assert.Equal(
            [
                "S3232 localizable: 'a' in the locale 'en' refers to the message 'c.title', which that locale does not have",
                "S3232 localizable: 'a' in the locale 'en' refers to the term '-missing', which that locale does not have",
                "S3232 localizable: 'a' in the locale 'en' calls 'UPPER', and the functions are NUMBER alone",
                "S3232 localizable: 'b' is defined twice in the locale 'en'",
                "S3232 localizable: 'a' in the locale 'sk' refers to the message 'b', which that locale does not have",
            ],
            messages);
    }

    [Theory]
    [InlineData("a = { $x", "locales/en.ftl:1:9: '}' expected")]
    [InlineData("a = { $x ->\n   [one] A\n}", "locales/en.ftl:3:1: one variant is the default, marked with '*'")]
    [InlineData("a = {\"unclosed}", "locales/en.ftl:1:16: the string is not closed on its line")]
    [InlineData("  a = A", "locales/en.ftl:1:1: an entry begins at the start of a line")]
    [InlineData("a =", "locales/en.ftl:1:1: the message 'a' has neither a value nor an attribute")]
    [InlineData("a = }", "locales/en.ftl:1:5: '}' without a '{' before it; write { \"}\" } for the character")]
    [InlineData("a = { lower() }", "locales/en.ftl:1:7: a function's name is in capitals: 'lower'")]
    [InlineData("a = { -t(1) }", "locales/en.ftl:1:12: a term is given named arguments only")]
    [InlineData("a = { b -> \n *[x] X\n}", "locales/en.ftl:1:11: a message cannot be chosen by; a variable, a term's attribute or a function can")]
    [InlineData("a = { $x ->\n *[x] X\n *[y] Y\n}", "locales/en.ftl:3:2: only one variant is the default")]
    [InlineData("a = { $x ->\n *x\n}", "locales/en.ftl:2:3: '[' expected after '*'")]
    [InlineData("a = { NUMBER(x: $y) }", "locales/en.ftl:1:14: a named argument's value is a literal")]
    [InlineData("a = { \"\\q\" }", "locales/en.ftl:1:8: '\\q' is no escape; there are \\\", \\\\, \\uXXXX and \\UXXXXXX")]
    public void AFileThatIsNotFluentIsSaidWithItsPlace(string text, string message) {
        var (messages, _, _) = Build(Source("    print(1)"), ("locales/en.ftl", text));
        Assert.Equal([$"S3232 localizable: {message}"], messages);
    }

    [Fact]
    public void TheAttributeIsOnAStructOrEnumWithItsDefaultLocaleAndResources() {
        var (noDefault, _, _) = Build(Source("    print(1)", "@localizable"), Locales);
        Assert.Equal(["S3232 localizable: '@localizable' names the locale whose messages are complete: '@localizable(defaultLocale: \"en\")'"], noDefault);

        var (noFiles, _, _) = Build(Source("    print(1)", "@localizable(defaultLocale: \"de\")"), Locales);
        Assert.Equal(["S3232 localizable: there are no messages for the default locale 'de' under 'locales/': a file 'locales/de.ftl' or files in 'locales/de/', with the directory listed in the manifest's '[generators] inputs'"], noFiles);

        var (elsewhere, compiled, _) = Build(Source("    print(L10n.hello(locale: Locale.of(\"en\")!))", "@localizable(defaultLocale: \"en\", resources: \"./i18n/\")"), ("i18n/en.ftl", "hello = Hi"), ("locales/en.ftl", "other = Other"));
        Assert.Empty(elsewhere);
        Assert.True(compiled!.Succeeded, string.Join("\n", compiled.Errors));

        var tree = SyntaxTree.Parse(new SourceText("module App\n\nimport Sable.Localization\n\n@localizable(defaultLocale: \"en\")\nclass Strings<T> { }\n", "src/main.sb"), Options);
        Assert.Equal(
            ["S3232 '@localizable' is put on a struct or an enum that is not generic, which its accessors extend; 'Strings' is not one"],
            Generate(tree, Locales).Diagnostics.Select(static d => $"{d.Diagnostic.Id} {d.Diagnostic.Message.Replace("localizable: ", "")}"));
    }

    [Fact]
    public void AnAccessorNamedTwiceOrAVariableNamedLocaleIsAnError() {
        var (messages, _, _) = Build(Source("    print(1)"), ("locales/en.ftl", "a-b = One\na_b = Two\nc = { $locale }"));
        Assert.Equal(
            [
                "S3232 localizable: 'a_b' would be the accessor 'aB', which another message's is already",
                "S3232 localizable: 'c' takes '$locale', which would be the accessor's parameter 'locale'; it needs another name",
            ],
            messages);
    }

    [Fact]
    public void APackageListsItsResourcesForTheGenerator() {
        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "1.0.0", "[generators]\ninputs = [\"locales\"]\n",
            ("src/main.sb", Source("    print(L10n.hello(userName: \"Ada\", locale: Locale.of(\"sk\")!))")),
            ("locales/en.ftl", English),
            ("locales/sk/main.ftl", Slovak));
        var workspace = fixture.Load("app");
        Assert.True(PackageBuilder.Check(workspace, fixture.Environment, new()) == 0, fixture.Errors.ToString());
        var written = File.ReadAllText(Path.Combine(workspace.TargetDirectory, "generated", "app", "localizable", "L10n.localizable.sb"));
        Assert.Contains("public static fn hello(userName: String, locale: Locale) -> String {", written);
        Assert.Contains("(\"sk\", \"-brand = Sable\\nhello = Ahoj, { $user-name }!", written);

        // A translation that takes what the default does not stops the build.
        fixture.Write("app/locales/sk/main.ftl", "hello = Ahoj, { $meno }!");
        Assert.Equal(1, PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("'hello' in the locale 'sk' uses '$meno', which the default locale's 'hello' does not take", fixture.Errors.ToString());
    }
}
