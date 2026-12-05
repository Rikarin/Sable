using Sable.Syntax.Generator;

var check = args.Contains("--check", StringComparer.Ordinal);

var schema = File.ReadAllText(RepositoryPaths.SchemaFile);
var kinds = File.ReadAllText(RepositoryPaths.SyntaxKindFile);
var files = SyntaxGenerator.Generate(schema, kinds)
    .Select(static f => (Path: Path.Combine(RepositoryPaths.OutputDirectory, f.Key), Name: f.Key, Content: f.Value))
    .ToList();

// The Sable compiler's syntax (#496), from the same schema.
files.AddRange(SableSyntaxGenerator.GenerateAll()
    .Select(static f => (Path: Path.Combine(RepositoryPaths.Root, f.Name), f.Name, f.Content)));

var stale = new List<string>();
foreach (var (path, name, content) in files) {
    var existing = File.Exists(path) ? File.ReadAllText(path) : null;

    if (existing == content) {
        Console.WriteLine($"  unchanged  {name}");
        continue;
    }

    if (check) {
        stale.Add(name);
        continue;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
    Console.WriteLine($"  written    {name}  ({content.Length:N0} chars)");
}

if (stale.Count > 0) {
    Console.Error.WriteLine("Generated syntax files are out of date: " + string.Join(", ", stale));
    Console.Error.WriteLine("Run: dotnet run --project tools/Sable.Syntax.Generator");
    return 1;
}

return 0;
