using System.IO.Enumeration;

// Port of directory-list.sb, with FileSystemEnumerable, which gives an
// entry's kind without asking the system again.
[Benchmark("library/directory-list")]
static class LibraryDirectoryList {
    static string Root => Path.GetFullPath("directory-list-dotnet");

    public static Func<string> Setup() {
        var root = Root;
        Directory.CreateDirectory(root);
        for (var i = 0; i < 5000; i++) {
            File.WriteAllBytes($"{root}/a file of some name {i}.txt", []);
        }

        return () => Run(root);
    }

    public static void Cleanup() => Directory.Delete(Root, recursive: true);

    static string Run(string root) {
        checked {
            long files = 0;
            long characters = 0;
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            for (var round = 0; round < 10; round++) {
                var entries = new FileSystemEnumerable<(string Name, bool IsDirectory)>(
                    root,
                    static (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.IsDirectory),
                    options);
                foreach (var (name, isDirectory) in entries) {
                    files += isDirectory ? 0 : 1;
                    characters += name.Length;
                }
            }

            return $"{files} {characters}";
        }
    }
}
