using Sable.Driver.Generators;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Sable.Serialize.Protobuf's <c>@protobuf</c> generator: a package's
///     <c>.proto</c> files, and those they import, as messages that compile
///     and run, and what it says at compile time is wrong with them. What the
///     messages read and write is tests/lib's to test.
/// </summary>
public sealed class ProtobufGeneratorTests {
    static GeneratorSet Set => LibraryGenerators.All.Single(static g => g.Module == "Sable.Serialize.Protobuf").Set;

    static ParseOptions Options => ParseOptions.Default with { Package = "app", GeneratorAttributes = [..Set.Attributes.Types], GeneratorMemberAttributes = [..Set.Attributes.Members] };

    static string Source(string body, string attribute = "@protobuf(file: \"protos/shop.proto\")") => $$"""
        module App

        import Sable.Serialize.Protobuf

        {{attribute}}
        public enum Shop { }

        @main
        fn main() {
        {{body}}
        }
        """;

    const string ShopProto = """
        syntax = "proto3";
        package shop;

        import "common.proto";

        message Order {
          int64 id = 1;
          repeated Line lines = 2;
          common.Money total = 3;
        }

        message Line {
          string sku = 1;
          uint32 quantity = 2;
        }
        """;

    const string CommonProto = """
        syntax = "proto3";
        package common;

        message Money {
          string currency = 1;
          int64 units = 2;
        }
        """;

    static (string[] Messages, CompileResult? Compiled, string Generated) Build(string source, params (string Path, string Text)[] inputs) {
        var tree = SyntaxTree.Parse(new SourceText(source, "src/main.sb"), Options);
        var result = SourceGenerators.Run(new GenerationInput("app", [Set], [tree]) { Inputs = [..inputs.Select(static i => new GeneratorInputFile(i.Path, i.Text))] });
        string[] messages = [..result.Diagnostics.Select(static d => $"{d.Diagnostic.Id} {d.Diagnostic.Message}")];
        var generated = string.Join("\n", result.Files.Select(static f => f.Text));
        if (result.HasErrors) {
            return (messages, null, generated);
        }

        var trees = result.Files.Select(static f => SyntaxTree.Parse(new SourceText(f.Text, $"target/generated/app/{f.Generator}/{f.FileName}"), Options));
        return (messages, Pipeline.Compile([tree, ..trees]), generated);
    }

    [Fact]
    public void AFileAndItsImportsAreMessagesThatRun() {
        var (messages, compiled, generated) = Build(Source("""
                var order = Shop.Order()
                order.id = 7
                var line = Shop.Line()
                line.sku = "tea"
                line.quantity = 2
                order.lines.append(line)
                var money = Shop.Money()
                money.currency = "CZK"
                money.units = 85
                order.total = money
                let bytes = order.serializedBytes()
                let back = try! Shop.Order.parse(bytes)
                print(back == order)
                print(back.lines[0].sku)
                print(try! order.jsonString())
            """), ("protos/shop.proto", ShopProto), ("protos/common.proto", CommonProto));
        Assert.Empty(messages);
        Assert.True(compiled!.Succeeded, string.Join("\n", compiled.Errors) + "\n\n" + generated);
        Assert.Contains("public struct Order: ProtoCodable, Sendable {", generated);
        var interpreter = new SilInterpreter(compiled.Sil!);
        interpreter.Run(compiled.Sil!.EntryPoint!);
        Assert.Equal(
            """
            true
            tea
            {"id":"7","lines":[{"sku":"tea","quantity":2}],"total":{"currency":"CZK","units":"85"}}

            """,
            interpreter.Output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AServiceHasAClientAndOnlyIfAskedAServer() {
        const string greeter = """
            syntax = "proto3";
            package hello;
            message HelloRequest { string name = 1; }
            message HelloReply { string message = 1; }
            service Greeter {
              rpc SayHello (HelloRequest) returns (HelloReply);
              rpc Chat (stream HelloRequest) returns (stream HelloReply);
            }
            """;
        var (_, _, client) = Build(Source("    print(1)"), ("protos/shop.proto", greeter));
        Assert.Contains("public struct GreeterClient: Sendable {", client);
        Assert.Contains("public fn sayHello(_ request: Shop.HelloRequest, options: GrpcCallOptions? = none) async throws(GrpcStatus) -> Shop.HelloReply {", client);
        Assert.Contains("public fn chat(options: GrpcCallOptions? = none) async throws(GrpcStatus) -> GrpcCall<Shop.HelloRequest, Shop.HelloReply> {", client);
        Assert.DoesNotContain("protocol GreeterService", client);

        var (_, _, server) = Build(Source("    print(1)", "@protobuf(file: \"protos/shop.proto\", client: false, server: true)"), ("protos/shop.proto", greeter));
        Assert.Contains("public protocol GreeterService: GrpcService {", server);
        Assert.Contains("fn chat(_ requests: GrpcRequests<Shop.HelloRequest>, _ responses: GrpcResponseWriter<Shop.HelloReply>, _ context: GrpcContext) async throws", server);
        Assert.DoesNotContain("GreeterClient", server);
    }

    [Theory]
    [InlineData("message A { B b = 1; }", "there is no message or enum 'B'")]
    [InlineData("message A { int32 a = 1; int32 b = 1; }", "the number 1 is given to two fields of 'A'")]
    [InlineData("message A { int32 a = 0; }", "0 is not a field's number")]
    [InlineData("message A { map<double, int32> m = 1; }", "a map's key is an integer, a bool or a string, not 'double'")]
    [InlineData("message A { int32 a = 1 }", "expected ';' but found '}'")]
    [InlineData("import \"missing.proto\";", "the import 'missing.proto' is not among the package's inputs")]
    [InlineData("import \"google/protobuf/nothing.proto\";", "'google/protobuf/nothing.proto' is not one of the well-known types' files")]
    [InlineData("import \"google/protobuf/descriptor.proto\"; message A { google.protobuf.FieldOptions o = 1; }", "the messages of google/protobuf/descriptor.proto are not generated")]
    [InlineData("message A { optional group G = 1 { } }", "groups are of proto2")]
    [InlineData("message A { required int32 a = 1; }", "a field of proto3 is not 'required'")]
    [InlineData("message A { int32 a = 1 [features.field_presence = IMPLICIT]; }", "features are given in a file of editions, not of proto3")]
    [InlineData("message A { } extend A { int32 x = 5; }", "5 is not among the numbers of the extensions of 'shop.A'")]
    [InlineData("extend Missing { int32 x = 5; }", "there is no message 'Missing' to extend")]
    [InlineData("enum E { X = 0; } extend E { int32 x = 5; }", "'E' is an enum, not a message to extend")]
    [InlineData("enum E { }", "the enum 'E' has no values")]
    public void WhatIsWrongWithAFileIsAnError(string body, string expected) {
        var (messages, _, _) = Build(Source("    print(1)"), ("protos/shop.proto", "syntax = \"proto3\";\npackage shop;\n" + body));
        Assert.Contains(messages, m => m.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("edition = \"2023\"; message A { optional int32 a = 1; }", "a field of editions is not 'optional'")]
    [InlineData("edition = \"2023\"; message A { repeated int32 a = 1 [packed = true]; }", "packed by the feature 'repeated_field_encoding'")]
    [InlineData("edition = \"2022\";", "the edition '2022' is not 2023 or 2024")]
    [InlineData("edition = \"2024\"; export message A { int32 a = 1; } local enum E { X = 0; }", "")]
    public void AFileOfEditionsSaysPresenceByFeatures(string text, string expected) {
        var (messages, compiled, generated) = Build(Source("    print(1)"), ("protos/shop.proto", text));
        if (expected.Length == 0) {
            Assert.Empty(messages);
            Assert.True(compiled!.Succeeded, string.Join('\n', compiled.Errors) + generated);
        } else {
            Assert.Contains(messages, m => m.Contains(expected, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ItIsPutOnAnEnumAndGivenAFile() {
        var (onStruct, _, _) = Build(Source("    print(1)").Replace("public enum Shop { }", "public struct Shop { }"));
        Assert.Contains(onStruct, m => m.Contains("'@protobuf' is put on an enum", StringComparison.Ordinal));
        var (noFile, _, _) = Build(Source("    print(1)", "@protobuf"));
        Assert.Contains(noFile, m => m.Contains("'@protobuf' is given a file", StringComparison.Ordinal));
        var (missing, _, _) = Build(Source("    print(1)"));
        Assert.Contains(missing, m => m.Contains("there is no input 'protos/shop.proto'", StringComparison.Ordinal));
    }
}
