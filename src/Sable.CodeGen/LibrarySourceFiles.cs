namespace Sable.CodeGen;

/// <summary>
///     The standard library's files, which are embedded in the compiler,
///     written out for a debugger that cannot be given their text: CodeView,
///     unlike DWARF 5, has no place for a file's source, so a Windows build's
///     PDB names these files instead. Each is kept in
///     <c>$SABLE_HOME/sources/&lt;hash&gt;/</c>, the hash of its name and
///     text, written once and shared by every build that has it.
/// </summary>
/// <remarks>
///     The PDB names the file on the machine that compiled the code: a
///     library archive prebuilt elsewhere (<c>sable cache warm --into</c>)
///     names that machine's, which a debugger maps with its source path.
/// </remarks>
public static class LibrarySourceFiles {
    /// <summary>The directory <paramref name="fileName" />, with <paramref name="text" />, is in; null when it could not be written.</summary>
    public static string? Place(string fileName, string text) {
        var directory = Path.Combine(NativeBuild.SableHome, "sources", CacheKey.Checksum(fileName + "\n" + text)[..32]);
        try {
            var made = AtomicDirectory.GetOrCreate(directory, temporary => {
                var path = Path.Combine(temporary, fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                return new(true, "");
            });
            return made.Succeeded ? directory : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }
}
