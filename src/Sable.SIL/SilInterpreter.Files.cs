namespace Sable.SIL;

/// <summary>
///     Files by handle, interpreted as the runtime gives them (runtime/io.c,
///     "File handles"): each a .NET <see cref="FileStream" /> under a handle
///     of its own, the standard streams handles 0, 1 and 2. A call that fails
///     gives -1, nothing or false, and <c>file_error</c> then says why by
///     IoError's kinds (platform.h's FILE_ERROR_), <c>file_error_code</c> by
///     the exception's HRESULT. Standard output and error go to
///     <see cref="Output" /> and <see cref="ErrorOutput" />, as everything the
///     program prints does here; standard input, handle 0, reads
///     <see cref="Input" /> as UTF-8, the same stream <c>io_read_line</c> reads.
/// </summary>
public sealed partial class SilInterpreter {
    readonly Dictionary<long, FileStream> _files = [];
    long _nextFile = 3;
    long _fileError;
    long _fileErrorCode;

    // Standard input's bytes read from Input but not yet given to the program,
    // and the encoder that keeps a surrogate pair split across two reads whole.
    readonly List<byte> _inputBytes = [];
    readonly System.Text.Encoder _inputEncoder = new System.Text.UTF8Encoding(false).GetEncoder();
    bool _inputEnded;

    /// <summary>Up to <paramref name="most" /> bytes of standard input, none at its end.</summary>
    byte[] ReadInput(int most) {
        if (_inputBytes.Count == 0 && !_inputEnded && most > 0) {
            var chars = new char[Math.Clamp(most, 1, 4096)];
            var got = Input.Read(chars, 0, chars.Length);
            _inputEnded = got == 0;
            var bytes = new byte[_inputEncoder.GetByteCount(chars, 0, got, flush: _inputEnded)];
            _inputEncoder.GetBytes(chars, 0, got, bytes, 0, flush: _inputEnded);
            _inputBytes.AddRange(bytes);
        }

        var taken = Math.Min(most, _inputBytes.Count);
        var result = _inputBytes.GetRange(0, taken).ToArray();
        _inputBytes.RemoveRange(0, taken);
        return result;
    }

    /// <summary>
    ///     A line of standard input without its end, as <see cref="TextReader.ReadLine" />
    ///     gives it, first from the bytes a <c>file_read</c> left; nothing at its end.
    /// </summary>
    string? ReadInputLine() {
        if (_inputBytes.Count == 0) {
            return Input.ReadLine();
        }

        var end = _inputBytes.IndexOf((byte)'\n');
        if (end >= 0) {
            var line = _inputBytes.GetRange(0, end > 0 && _inputBytes[end - 1] == '\r' ? end - 1 : end).ToArray();
            _inputBytes.RemoveRange(0, end + 1);
            return DecodeUtf8(line);
        }

        var start = DecodeUtf8([.. _inputBytes]);
        _inputBytes.Clear();
        if (start.EndsWith('\r')) {
            // "\r\n" split across reads: the "\n" is still in Input.
            if (Input.Peek() == '\n') {
                _ = Input.Read();
            }

            return start[..^1];
        }

        return start + Input.ReadLine();
    }

    // platform.h's FILE_ flags.
    const long FileRead = 1, FileWrite = 2, FileAppend = 4, FileCreate = 8, FileCreateNew = 16, FileTruncate = 32;

    object? Files(string name, object?[] operands) {
        if (name is "file_error") {
            return _fileError;
        }

        if (name is "file_error_code") {
            return _fileErrorCode;
        }

        _fileError = 0;
        _fileErrorCode = 0;
        try {
            return FileCall(name, operands);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or ObjectDisposedException) {
            if (e is FileSystemFailure failure) {
                _fileError = failure.Kind;
                _fileErrorCode = failure.Code;
                return name is "file_metadata" ? null : false;
            }

            Failed(e, name is "file_open" or "file_copy" or "file_canonical" ? PathFor(operands[0], SilAccess.Read) : null);
            return name switch {
                "file_read" or "file_metadata" or "file_map" or "file_map_advise" or "file_flush_standard" => null,
                "file_map_store" or "file_map_flush" => false,
                "file_canonical" => Allocate(new HeapString("")),
                "file_sync" or "file_set_length" or "file_close" or "file_copy" => false,
                _ => -1L,
            };
        }
    }

    // What went wrong, by IoError's kinds: as errno would say it natively.
    void Failed(Exception e, string? path) {
        _fileErrorCode = e.HResult;
        _fileError = e switch {
            FileNotFoundException or DirectoryNotFoundException => 1,
            UnauthorizedAccessException when path is not null && Directory.Exists(path) => 4,
            UnauthorizedAccessException => 2,
            // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS, EEXIST.
            IOException when (e.HResult & 0xFFFF) is 80 or 183 or 17 => 3,
            ArgumentException or ObjectDisposedException => 6,
            _ => 7,
        };
    }

    object? FileCall(string name, object?[] operands) {
        switch (name) {
            case "file_open": {
                var path = PathFor(operands[0], SilAccess.Read);
                var flags = (long)operands[1]!;
                if (Directory.Exists(path)) {
                    _fileError = 4;
                    return -1L;
                }

                var writes = (flags & (FileWrite | FileAppend)) != 0;
                if (writes) {
                    PathFor(operands[0], SilAccess.Write);
                }

                var mode = (flags & FileCreateNew) != 0 ? FileMode.CreateNew
                    : (flags & FileCreate) != 0 && (flags & FileTruncate) != 0 ? FileMode.Create
                    : (flags & FileCreate) != 0 ? FileMode.OpenOrCreate
                    : (flags & FileTruncate) != 0 ? FileMode.Truncate
                    : FileMode.Open;
                var access = (flags & FileRead) != 0 && writes ? FileAccess.ReadWrite : writes ? FileAccess.Write : FileAccess.Read;
                var stream = new FileStream(path, mode, access, FileShare.ReadWrite | FileShare.Delete);
                if ((flags & FileAppend) != 0) {
                    stream.Seek(0, SeekOrigin.End);
                }

                var handle = _nextFile++;
                _files[handle] = stream;
                _appending[handle] = (flags & FileAppend) != 0;
                return handle;
            }

            case "file_read": {
                var handle = (long)operands[0]!;
                var most = (int)Math.Clamp((long)operands[1]!, 0, 1 << 24);
                var offset = (long)operands[2]!;
                if (handle is 0) {
                    var input = ReadInput(most);
                    return input.Length == 0 ? null : Allocate(new HeapArray(new ArrayType(SilType.U8), [.. input.Select(static b => (object?)(long)b)]));
                }

                if (handle is 1 or 2) {
                    return null;
                }

                var stream = FileOf(handle);
                var buffer = new byte[most];
                var got = offset < 0 ? stream.Read(buffer) : RandomAccess.Read(stream.SafeFileHandle, buffer, offset);
                return got == 0 ? null : Allocate(new HeapArray(new ArrayType(SilType.U8), [..buffer.Take(got).Select(static b => (object?)(long)b)]));
            }

            case "file_write": {
                var handle = (long)operands[0]!;
                var bytes = BytesOf(operands[1]);
                var offset = (long)operands[2]!;
                if (handle is 1 or 2) {
                    (handle == 1 ? Output : ErrorOutput).Append(System.Text.Encoding.UTF8.GetString(bytes));
                    return (long)bytes.Length;
                }

                var stream = FileOf(handle);
                if (offset < 0 || _appending.GetValueOrDefault(handle)) {
                    if (_appending.GetValueOrDefault(handle)) {
                        stream.Seek(0, SeekOrigin.End);
                    }

                    stream.Write(bytes);
                } else {
                    RandomAccess.Write(stream.SafeFileHandle, bytes, offset);
                }

                stream.Flush();
                return (long)bytes.Length;
            }

            case "file_seek": {
                var origin = (long)operands[2]! switch {
                    0 => SeekOrigin.Begin,
                    1 => SeekOrigin.Current,
                    _ => SeekOrigin.End,
                };
                return FileOf((long)operands[0]!).Seek((long)operands[1]!, origin);
            }

            case "file_sync":
                FileOf((long)operands[0]!).Flush(flushToDisk: true);
                return true;

            case "file_set_length":
                FileOf((long)operands[0]!).SetLength((long)operands[1]!);
                return true;

            case "file_metadata":
                return IntArray(Metadata(FileOf((long)operands[0]!)));

            case "file_close": {
                var handle = (long)operands[0]!;
                if (_files.Remove(handle, out var stream)) {
                    stream.Dispose();
                    _appending.Remove(handle);
                    return true;
                }

                _fileError = 6;
                return false;
            }

            case "file_canonical": {
                var path = PathFor(operands[0], SilAccess.Read);
                if (!File.Exists(path) && !Directory.Exists(path)) {
                    throw new FileNotFoundException(path);
                }

                return Allocate(new HeapString(Canonical(Path.GetFullPath(path))));
            }

            case "file_map": {
                var stream = FileOf((long)operands[0]!);
                var length = (long)operands[1]!;
                var mode = (long)operands[2]!;
                if (length <= 0) {
                    return null;
                }

                // A copy of the bytes stands in for the mapping; a mapping to
                // be written writes through to the file, on a handle of its
                // own that outlives the one it was made from.
                var bytes = new byte[length];
                var got = 0;
                while (got < length) {
                    var read = RandomAccess.Read(stream.SafeFileHandle, bytes.AsSpan(got), got);
                    if (read == 0) {
                        break;
                    }

                    got += read;
                }

                var through = mode == MapReadWrite ? new FileStream(stream.Name, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete) : null;
                var array = Allocate(new HeapArray(new ArrayType(SilType.U8), [..bytes.Select(static b => (object?)(long)b)]));
                _mappings.AddOrUpdate(array, new Mapping(through, mode));
                return array;
            }

            case "file_map_store": {
                var at = (long)operands[1]!;
                var bytes = BytesOf(operands[2]);
                if (operands[0] is not HeapArray array || !_mappings.TryGetValue(array, out var mapping) || mapping.Mode == MapReadOnly
                    || at < 0 || at > array.Elements.Count - bytes.Length) {
                    return false;
                }

                for (var i = 0; i < bytes.Length; i++) {
                    array.Elements[(int)at + i] = (long)bytes[i];
                }

                if (mapping.Through is { } through) {
                    RandomAccess.Write(through.SafeFileHandle, bytes, at);
                }

                return true;
            }

            case "file_map_flush": {
                var at = (long)operands[1]!;
                var count = (long)operands[2]!;
                if (operands[0] is not HeapArray array || !_mappings.TryGetValue(array, out var mapping) || at < 0 || count < 0 || at > array.Elements.Count - count) {
                    _fileError = 6;
                    return false;
                }

                mapping.Through?.Flush(flushToDisk: true);
                return true;
            }

            case "file_map_advise":
                return null;

            // The interpreter's output holds nothing back.
            case "file_flush_standard":
                return null;

            case "file_standard":
                return operands[0];

            case "file_copy": {
                var source = PathFor(operands[0], SilAccess.Read);
                var target = PathFor(operands[1], SilAccess.Write);
                CopyFile(source, target, (bool)operands[2]!);
                return true;
            }

            default:
                throw new InvalidOperationException($"no file builtin '{name}'");
        }
    }

    readonly Dictionary<long, bool> _appending = [];

    // platform.h's FILE_MAP_ modes.
    const long MapReadOnly = 0, MapReadWrite = 1;

    // What a mapped array was mapped as, and the handle a mapping to be
    // written writes through.
    sealed record Mapping(FileStream? Through, long Mode);

    readonly System.Runtime.CompilerServices.ConditionalWeakTable<HeapArray, Mapping> _mappings = new();

    // The full path with every link on it resolved, a component at a time:
    // realpath, which .NET has no call for.
    static string Canonical(string full) {
        var root = Path.GetPathRoot(full)!;
        var resolved = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            var next = Path.Combine(resolved, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            // A link's target may itself go through links: resolved again.
            resolved = info.LinkTarget is null ? next : Canonical(info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? next);
        }

        return resolved;
    }

    FileStream FileOf(long handle) =>
        _files.TryGetValue(handle, out var stream) ? stream : throw new ObjectDisposedException($"file handle {handle}");
}
