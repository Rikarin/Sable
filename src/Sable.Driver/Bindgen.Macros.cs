using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sable.Driver;

/// <summary>The constants of a header's <c>#define</c>s: those written as a literal, and those clang works out.</summary>
public static partial class Bindgen {
    /// <summary>An object-like macro a bound header defines: its name, and its body without comments.</summary>
    sealed record Macro(string Name, string Body);

    /// <summary>
    ///     What clang makes of a macro's body: its type, its value's bits where
    ///     that is an integer constant (or an address), and, for a float,
    ///     1 where it is NaN and ±2 where it is infinite.
    /// </summary>
    sealed record Probed(JsonObject Type, ulong? Bits, int Float);

    [GeneratedRegex(@"^[ \t]*#[ \t]*define[ \t]+([A-Za-z_]\w*)(?![\w(])((?:[^\n\\]|\\\r?\n|\\[^\n])*)", RegexOptions.Multiline)]
    private static partial Regex Define();

    [GeneratedRegex(@"^\(?(-?(?:0[xX][0-9A-Fa-f]+|\d+))[uUlL]*\)?$")]
    private static partial Regex IntegerLiteral();

    [GeneratedRegex(@"^(?:""(?:[^""\\\n]|\\.)*""\s*)+$")]
    private static partial Regex StringLiterals();

    /// <summary>The object-like macros <paramref name="sources" /> define, in order: a function-like one is no constant.</summary>
    static List<Macro> Macros(IEnumerable<Source> sources) {
        var macros = new List<Macro>();
        foreach (var source in sources) {
            foreach (Match define in Define().Matches(source.Text)) {
                var body = WithoutComments(Regex.Replace(define.Groups[2].Value, @"\\\r?\n", " ")).Trim();
                if (body.Length > 0) {
                    macros.Add(new(define.Groups[1].Value, body));
                }
            }
        }

        return macros;
    }

    /// <summary>C's text without its comments, those in a string or a character left as they are.</summary>
    static string WithoutComments(string text) {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++) {
            if (text[i] is '"' or '\'') {
                var quote = text[i];
                var end = i + 1;
                while (end < text.Length && text[end] != quote) {
                    end += text[end] == '\\' ? 2 : 1;
                }

                end = Math.Min(end, text.Length - 1);
                builder.Append(text, i, end - i + 1);
                i = end;
            } else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/') {
                break;
            } else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*') {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                builder.Append(' ');
                if (close < 0) {
                    break;
                }

                i = close + 1;
            } else {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }

    /// <summary>A macro's body that is a string, or several, as Sable writes it; null for one that is not, or holds what Sable's cannot.</summary>
    static string? SableString(string body) {
        if (!StringLiterals().IsMatch(body)) {
            return null;
        }

        var text = new StringBuilder("\"");
        foreach (Match literal in Regex.Matches(body, @"""((?:[^""\\\n]|\\.)*)""")) {
            var c = literal.Groups[1].Value;
            for (var i = 0; i < c.Length; i++) {
                if (c[i] != '\\') {
                    text.Append(c[i]);
                    continue;
                }

                var escape = c[++i];
                switch (escape) {
                    case 'n' or 't' or 'r' or '\\' or '"':
                        text.Append('\\').Append(escape);
                        break;
                    case '\'':
                        text.Append('\'');
                        break;
                    case 'x' or >= '0' and <= '7': {
                        // A byte of ASCII, '\x41' or '\101'; another is a byte of UTF-8 alone, which no String holds.
                        var digits = escape == 'x' ? new string(c[(i + 1)..].TakeWhile(char.IsAsciiHexDigit).ToArray()) : new string(c[i..].TakeWhile(static d => d is >= '0' and <= '7').Take(3).ToArray());
                        var value = escape == 'x' ? int.Parse(digits.Length == 0 ? "-" : digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : Convert.ToInt32(digits, 8);
                        if (value >= 0x80) {
                            return null;
                        }

                        text.Append(CultureInfo.InvariantCulture, $"\\u{{{value:X}}}");
                        i += escape == 'x' ? digits.Length : digits.Length - 1;
                        break;
                    }
                    default:
                        return null;
                }
            }
        }

        return text.Append('"').ToString();
    }

    /// <summary>
    ///     Whether a macro's body may be an expression, for clang to work out:
    ///     not a statement, an attribute, a storage class or what would end the
    ///     declaration it is put in.
    /// </summary>
    static bool MayBeExpression(string body) {
        if (body.IndexOfAny([';', '{', '}', '#']) >= 0 || body.Contains("__attribute__", StringComparison.Ordinal) || body.Contains("__declspec", StringComparison.Ordinal)) {
            return false;
        }

        var depth = 0;
        foreach (var c in body) {
            depth += c switch { '(' or '[' => 1, ')' or ']' => -1, _ => 0 };
            if (depth < 0) {
                return false;
            }
        }

        var first = Regex.Match(body, @"^[A-Za-z_]\w*").Value;
        return depth == 0 && first is not ("extern" or "static" or "inline" or "__inline" or "__inline__" or "typedef" or "struct" or "union" or "enum"
            or "const" or "volatile" or "register" or "_Pragma" or "__pragma" or "__extension__" or "_Noreturn" or "_Alignas" or "alignas" or "_Static_assert" or "static_assert");
    }

    /// <summary>
    ///     What clang makes of each macro that is neither a literal nor a
    ///     string: each is put in a declaration of its own, its type the
    ///     macro's, and in an enum, the halves of its bits; one that is no
    ///     constant has no value, and one that is no expression is not there.
    /// </summary>
    static Dictionary<string, Probed> Probe(IReadOnlyList<string> names, string unit, IReadOnlyList<string> arguments) {
        var probed = new Dictionary<string, Probed>(StringComparer.Ordinal);
        var candidates = names.Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 0) {
            return probed;
        }

        var directory = Directory.CreateTempSubdirectory("sable-bindgen-");
        try {
            var probe = new StringBuilder();
            probe.Append(CultureInfo.InvariantCulture, $"#include \"{Path.GetFullPath(unit).Replace('\\', '/')}\"\n");
            for (var i = 0; i < candidates.Count; i++) {
                var name = candidates[i];
                var floating = $"_Generic(({name}), float: ({name}), double: ({name}), long double: ({name}), default: 0.0)";
                probe.Append(CultureInfo.InvariantCulture, $"static __auto_type __sable_probe_{i} = ({name}); ");
                probe.Append(CultureInfo.InvariantCulture, $"enum {{ __sable_probe_{i}_h = (int)(((unsigned long long)({name})) >> 32), __sable_probe_{i}_l = (int)(((unsigned long long)({name})) & 0xFFFFFFFFu), ");
                probe.Append(CultureInfo.InvariantCulture, $"__sable_probe_{i}_f = __builtin_isinf_sign({floating}) * 2 + __builtin_isnan({floating}) }};\n");
            }

            var file = Path.Combine(directory.FullName, "probe.c");
            File.WriteAllText(file, probe.ToString());

            // Errors are expected: they are the macros that are no constants.
            var (output, _, _) = Clang([..arguments, "-Xclang", "-ast-dump=json", "-Xclang", "-ast-dump-filter=__sable_probe_", "-fsyntax-only", "-ferror-limit=0", "-Wno-everything", file]);
            var declarations = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output), new JsonReaderOptions { AllowMultipleValues = true, MaxDepth = 4096 });
            while (reader.Read()) {
                if (JsonNode.Parse(ref reader) is JsonObject node && node["name"]?.GetValue<string>() is { } named) {
                    declarations[named] = node;
                }
            }

            for (var i = 0; i < candidates.Count; i++) {
                if (declarations.GetValueOrDefault($"__sable_probe_{i}") is not { } declaration || declaration["isInvalid"] is not null
                    || declaration["type"] is not JsonObject type || type["qualType"]?.GetValue<string>() is null or "__auto_type") {
                    continue;
                }

                string? Value(string part) => declarations.GetValueOrDefault($"__sable_probe_{i}_{part}") is { } constant ? FirstValue(constant) : null;
                var (high, low) = (Value("h"), Value("l"));
                ulong? bits = high is null || low is null
                    ? null
                    : ((ulong)(uint)int.Parse(high, CultureInfo.InvariantCulture) << 32) | (uint)int.Parse(low, CultureInfo.InvariantCulture);
                probed[candidates[i]] = new(type, bits, Value("f") is { } floating ? int.Parse(floating, CultureInfo.InvariantCulture) : 0);
            }
        } finally {
            directory.Delete(true);
        }

        return probed;
    }

    /// <summary>
    ///     A macro that is a limit of a type, <c>stdint.h</c>'s, <c>limits.h</c>'s
    ///     or <c>math.h</c>'s (<c>UINT32_MAX</c>, <c>SIZE_MAX</c>, <c>NAN</c>):
    ///     Sable's own of the type, whose width each platform gives as C's does.
    /// </summary>
    static (string Type, string Value)? Limit(string body) {
        var name = OtherName().Match(body) is { Success: true } named ? named.Groups[1].Value : null;
        (string Type, string Member)? limit = name switch {
            "INT8_MAX" => ("I8", "max"), "INT8_MIN" => ("I8", "min"), "UINT8_MAX" => ("U8", "max"),
            "INT16_MAX" => ("I16", "max"), "INT16_MIN" => ("I16", "min"), "UINT16_MAX" => ("U16", "max"),
            "INT32_MAX" => ("I32", "max"), "INT32_MIN" => ("I32", "min"), "UINT32_MAX" => ("U32", "max"),
            "INT64_MAX" => ("I64", "max"), "INT64_MIN" => ("I64", "min"), "UINT64_MAX" => ("U64", "max"),
            "SIZE_MAX" or "UINTPTR_MAX" => ("CSize", "max"),
            "INTPTR_MAX" or "PTRDIFF_MAX" or "SSIZE_MAX" => ("CSignedSize", "max"), "INTPTR_MIN" or "PTRDIFF_MIN" => ("CSignedSize", "min"),
            "SCHAR_MAX" => ("CSignedChar", "max"), "SCHAR_MIN" => ("CSignedChar", "min"), "UCHAR_MAX" => ("CUnsignedChar", "max"),
            "SHRT_MAX" => ("CShort", "max"), "SHRT_MIN" => ("CShort", "min"), "USHRT_MAX" => ("CUnsignedShort", "max"),
            "INT_MAX" => ("CInt", "max"), "INT_MIN" => ("CInt", "min"), "UINT_MAX" => ("CUnsignedInt", "max"),
            "LONG_MAX" => ("CLong", "max"), "LONG_MIN" => ("CLong", "min"), "ULONG_MAX" => ("CUnsignedLong", "max"),
            "LLONG_MAX" => ("CLongLong", "max"), "LLONG_MIN" => ("CLongLong", "min"), "ULLONG_MAX" => ("CUnsignedLongLong", "max"),
            "NAN" => ("CFloat", "nan"), "INFINITY" or "HUGE_VALF" => ("CFloat", "infinity"), "HUGE_VAL" => ("CDouble", "infinity"),
            "FLT_MAX" => ("CFloat", "greatestFiniteMagnitude"), "DBL_MAX" => ("CDouble", "greatestFiniteMagnitude"),
            _ => null,
        };
        return limit is var (type, member) ? (type, $"{type}.{member}") : null;
    }

    [GeneratedRegex(@"^\(?\s*(-?(?:\d+\.\d*|\.\d+|\d+)(?:[eE][+-]?\d+)?)[fFlL]?\s*\)?$")]
    private static partial Regex FloatLiteral();

    /// <summary>A float's constant: NaN, an infinity, or <paramref name="literal" /> written as Sable writes a float; null for another.</summary>
    static string? FloatConstant(string type, int kind, string? literal) {
        switch (kind) {
            case 1:
                return $"{type}.nan";
            case 2 or -2:
                return $"{(kind < 0 ? "-" : "")}{type}.infinity";
        }

        if (literal is null || FloatLiteral().Match(literal) is not { Success: true } match) {
            return null;
        }

        // '1.f', '.5' and '1e5' are '1.0', '0.5' and '1.0e5'.
        var text = match.Groups[1].Value;
        var exponent = text.IndexOfAny(['e', 'E']);
        var (mantissa, power) = exponent < 0 ? (text, "") : (text[..exponent], "e" + text[(exponent + 1)..]);
        var negative = mantissa.StartsWith('-');
        mantissa = negative ? mantissa[1..] : mantissa;
        mantissa = mantissa.StartsWith('.') ? "0" + mantissa : mantissa;
        mantissa = !mantissa.Contains('.') ? mantissa + ".0" : mantissa.EndsWith('.') ? mantissa + "0" : mantissa;
        return (negative ? "-" : "") + mantissa + power;
    }

    /// <summary>
    ///     A <c>static const</c> value that is not a flag: a constant of its
    ///     type, as clang works its initialiser out; null, with why, for one
    ///     Sable has no constant of.
    /// </summary>
    static (string Type, string Value)? StaticConstant(JsonObject node, Probed? probed, Context context, IReadOnlyDictionary<string, string> unbindable, out string? reason) {
        reason = null;
        var mapped = MapSpelling(Strip(node["type"]!["qualType"]!.GetValue<string>()), context, unbindable, 0);
        if (mapped.Sable is not { } type) {
            reason = $"its type is {mapped.Reason}";
            return null;
        }

        var scalar = Scalar(type, context);
        if (scalar is "CFloat" or "CDouble" or "F32" or "F64") {
            // The initialiser's literal, under the casts and the parentheses C puts around it.
            var init = node["inner"]?.AsArray().OfType<JsonObject>().LastOrDefault();
            while (init is not null && Kind(init) is "ImplicitCastExpr" or "ParenExpr" or "ConstantExpr") {
                init = init["inner"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
            }

            var literal = init is not null && Kind(init) is "FloatingLiteral" or "IntegerLiteral" ? init["value"]?.GetValue<string>() : null;
            if (FloatConstant(scalar, probed?.Float ?? 0, literal) is { } value) {
                return (type, value);
            }

            reason = "its value is not a float's literal";
            return null;
        }

        if (probed?.Bits is not { } bits) {
            reason = IsInteger(scalar) || scalar == "Bool" ? "its value is not a constant" : $"its value is a '{type}'";
            return null;
        }

        var signed = Signed(Strip(probed.Type["desugaredQualType"]?.GetValue<string>() ?? probed.Type["qualType"]!.GetValue<string>())) ?? false;
        var number = signed ? ((long)bits).ToString(CultureInfo.InvariantCulture) : bits.ToString(CultureInfo.InvariantCulture);
        if (scalar == "Bool") {
            return (type, bits != 0 ? "true" : "false");
        }

        if (IsInteger(scalar)) {
            return (type, number);
        }

        if (context.Kinds.GetValueOrDefault(type) == Declared.Enum) {
            return (type, $"{type}(rawValue: {number})");
        }

        reason = $"its value is a '{type}'";
        return null;
    }

    /// <summary>C's integer types, as clang spells them: whether each is signed.</summary>
    static bool? Signed(string spelled) => spelled switch {
        "char" or "signed char" or "short" or "int" or "long" or "long long" => true,
        "unsigned char" or "unsigned short" or "unsigned int" or "unsigned long" or "unsigned long long" or "_Bool" or "bool" => false,
        _ when spelled.StartsWith("enum ", StringComparison.Ordinal) => true,
        _ => null,
    };

    /// <summary>Sable's integers that C's are, as <see cref="Map" /> gives them.</summary>
    static bool IsInteger(string sable) => sable is "I8" or "U8" or "I16" or "U16" or "I32" or "U32" or "I64" or "U64" or "Int" or "UInt"
        or "CChar" or "CSignedChar" or "CUnsignedChar" or "CShort" or "CUnsignedShort" or "CInt" or "CUnsignedInt" or "CLong" or "CUnsignedLong"
        or "CLongLong" or "CUnsignedLongLong" or "CSize" or "CSignedSize" or "CWChar";

    /// <summary>
    ///     The constant of a macro clang worked out: its Sable type and value;
    ///     a reason where it is a constant Sable cannot have; null where it is
    ///     no constant at all (a function, a type, a variable).
    /// </summary>
    static (string Type, string Value)? MacroConstant(Probed probed, string body, Context context, IReadOnlyDictionary<string, string> unbindable, out string? reason) {
        reason = null;
        var named = Strip(probed.Type["qualType"]!.GetValue<string>());
        var spelled = Strip(probed.Type["desugaredQualType"]?.GetValue<string>() ?? named);

        // A pointer, of a cast ('EGL_CAST(EGLDisplay, 0)'): null, or the address, of the type cast to.
        if (spelled.EndsWith('*') || spelled.Contains("(*", StringComparison.Ordinal)) {
            if (probed.Bits is not { } address) {
                return null; // a function's other name, or a variable's address
            }

            var pointer = MapSpelling(named, context, unbindable, 0);
            var value = ((long)address).ToString(CultureInfo.InvariantCulture);
            switch (pointer.Sable) {
                case null:
                    reason = $"its type is {pointer.Reason}";
                    return null;
                case { } type when address == 0 && (type.StartsWith("RawPtr<", StringComparison.Ordinal) || type.StartsWith("CFunction<", StringComparison.Ordinal)
                                                    || context.Kinds.GetValueOrDefault(type) == Declared.Handle || context.Named.GetValueOrDefault(named).Pointer):
                    return (type, $"{type}.null");
                case { } type when type.StartsWith("RawPtr<", StringComparison.Ordinal):
                    return (type, $"{type}(address: {value})");
                case { } type when context.Named.TryGetValue(named, out var handle) && handle.Pointer && context.Kinds.GetValueOrDefault(type) == Declared.Handle && !context.Interfaces.ContainsKey(named):
                    return (type, $"{type}(raw: RawPtr<Opaque>(address: {value}))");
                default:
                    reason = $"it is the address {value} as a '{named}'";
                    return null;
            }
        }

        // A float: NaN, an infinity, or the literal the macro is.
        if (spelled is "float" or "double") {
            var type = spelled == "float" ? "CFloat" : "CDouble";
            if (FloatConstant(type, probed.Float, body) is { } value) {
                return (type, value);
            }

            reason = $"its value is a '{spelled}' that is not a literal";
            return null;
        }

        if (Signed(spelled) is not { } signed) {
            if (spelled.Contains('(')) {
                return null; // a function
            }

            reason = $"its value is {(spelled.EndsWith(']') ? "an array" : $"a '{spelled}'")}";
            return null;
        }

        if (probed.Bits is not { } bits) {
            reason = "its value is not a constant";
            return null;
        }

        // Of a cast to a type the header names ('EGL_CAST(EGLint, -1)'): of that type.
        var number = signed ? ((long)bits).ToString(CultureInfo.InvariantCulture) : bits.ToString(CultureInfo.InvariantCulture);
        if (named != spelled && MapSpelling(named, context, unbindable, 0).Sable is { } typed) {
            if (IsInteger(Scalar(typed, context))) {
                return (typed, number);
            }

            if (context.Kinds.GetValueOrDefault(typed) == Declared.Enum) {
                return (typed, $"{typed}(rawValue: {number})");
            }
        }

        // An integer is Int, as a literal's is, where it fits; past that, unsigned long long's own type.
        if (signed || bits <= long.MaxValue) {
            return ("Int", ((long)bits).ToString(CultureInfo.InvariantCulture));
        }

        if (spelled == "unsigned long long") {
            return ("CUnsignedLongLong", bits.ToString(CultureInfo.InvariantCulture));
        }

        reason = $"its value, {bits}, is past Int's, and '{spelled}' is as wide as each platform makes it";
        return null;
    }
}
