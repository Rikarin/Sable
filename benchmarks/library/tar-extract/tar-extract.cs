using System.Formats.Tar;

// A tar archive of five hundred files of a hundred bytes extracted to a directory.
[Benchmark("library/tar-extract")]
static class LibraryTarExtract {
    static readonly string Root = Path.GetFullPath("tar-extract-dotnet");

    public static Func<string> Setup() {
        var text = new byte[100];
        Array.Fill(text, (byte)0x61);
        var memory = new MemoryStream();
        using (var writer = new TarWriter(memory, TarEntryFormat.Pax, true)) {
            for (var i = 0; i < 500; i++) {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"directory {i % 10}/entry {i}.txt") {
                    DataStream = new MemoryStream(text),
                });
            }
        }

        return () => Run(memory, Root);
    }

    static string Run(MemoryStream archive, string target) {
        archive.Position = 0;
        Directory.CreateDirectory(target);
        TarFile.ExtractToDirectory(archive, target, overwriteFiles: false);
        var last = new FileInfo(Path.Combine(target, "directory 9", "entry 499.txt")).Length;
        Directory.Delete(target, true);
        return $"{last}";
    }
}
