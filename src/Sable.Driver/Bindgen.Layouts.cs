using System.Numerics;
using System.Text.Json.Nodes;

namespace Sable.Driver;

/// <summary>The records packed, or aligned, their own way: how clang lays each out, and how Sable can.</summary>
public static partial class Bindgen {
    /// <summary>
    ///     Whether a record is packed, or aligned, its own way: by <c>#pragma pack</c>,
    ///     <c>__attribute__((packed))</c> or an alignment, its own or a field's.
    /// </summary>
    static bool OwnLayout(JsonObject record) {
        var parts = record["inner"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        return parts.Exists(LayoutAttribute)
               || parts.Exists(static p => Kind(p) == "FieldDecl" && (p["inner"]?.AsArray().OfType<JsonObject>().Any(LayoutAttribute) ?? false));
    }

    static bool LayoutAttribute(JsonObject node) => Kind(node) is "PackedAttr" or "MaxFieldAlignmentAttr" or "AlignedAttr";

    /// <summary>
    ///     How clang lays out each of <paramref name="records" />: its size, its
    ///     alignment and its fields' offsets, which clang's JSON does not give
    ///     (<c>MaxFieldAlignmentAttr</c> has no number). One laid out as any
    ///     struct is, as Sable's <c>@packed</c> or as its <c>@align(n)</c> is
    ///     bound so; another is left out, with how C lays it out.
    /// </summary>
    static void OwnLayouts(List<JsonObject> records, Context context, Func<IReadOnlyList<string>, Dictionary<string, Probed>> probe, Dictionary<string, string> unbindable) {
        var asked = new List<(string Id, bool Union, string C, List<string> Fields)>();
        foreach (var record in records) {
            var id = record["id"]!.GetValue<string>();
            var fields = record["inner"]?.AsArray().OfType<JsonObject>().Where(static f => Kind(f) == "FieldDecl").ToList() ?? [];
            if (!context.CSpelling.TryGetValue(id, out var c)) {
                unbindable[id] = "it is packed, or aligned, its own way, and C has no name for it to ask its layout by";
            } else if (fields.Exists(static f => f["isBitfield"] is not null || f["name"]?.GetValue<string>() is not { Length: > 0 })) {
                unbindable[id] = "it is packed, or aligned, its own way, and has bit-fields or members with no name, whose offsets C does not give";
            } else {
                asked.Add((id, record["tagUsed"]?.GetValue<string>() == "union", c, fields.Select(static f => f["name"]!.GetValue<string>()).ToList()));
            }
        }

        if (asked.Count == 0) {
            return;
        }

        static string Offset(string c, string field) => $"__builtin_offsetof({c}, {field})";
        static string FieldSize(string c, string field) => $"sizeof((({c} *)0)->{field})";
        static string FieldAlign(string c, string field) => $"_Alignof(__typeof__((({c} *)0)->{field}))";
        var probed = probe([
            ..asked.SelectMany(static a => (string[])[
                $"sizeof({a.C})", $"_Alignof({a.C})",
                ..a.Fields.SelectMany(f => (string[])[Offset(a.C, f), FieldSize(a.C, f), FieldAlign(a.C, f)]),
            ]),
        ]);

        foreach (var (id, union, c, fields) in asked) {
            long? Value(string expression) => probed.GetValueOrDefault(expression)?.Bits is { } bits ? (long)bits : null;
            var (size, align) = (Value($"sizeof({c})"), Value($"_Alignof({c})"));
            var laid = fields.Select(f => (Offset: Value(Offset(c, f)), Size: Value(FieldSize(c, f)), Align: Value(FieldAlign(c, f)))).ToList();
            if (size is not { } bytes || align is not { } alignment || laid.Exists(static l => l.Offset is null || l.Size is null || l.Align is null or 0)) {
                unbindable[id] = "it is packed, or aligned, its own way, and clang could not say how it lays it out";
                continue;
            }

            // As any struct is: each field at the next multiple of its type's alignment; '@packed': each
            // right after the one before. A union's members are all at 0.
            var (end, natural, endPacked, asAny, asPacked) = (0L, 1L, 0L, true, true);
            foreach (var (offset, length, fieldAlign) in laid.Select(static l => (l.Offset!.Value, l.Size!.Value, l.Align!.Value))) {
                var at = union ? 0 : (end + fieldAlign - 1) / fieldAlign * fieldAlign;
                asAny &= offset == at;
                asPacked &= offset == (union ? 0 : endPacked);
                end = union ? Math.Max(end, length) : at + length;
                endPacked = union ? Math.Max(endPacked, length) : endPacked + length;
                natural = Math.Max(natural, fieldAlign);
            }

            static long Round(long n, long to) => (n + to - 1) / to * to;
            string? attribute;
            if (asAny && alignment == natural && bytes == Round(end, natural)) {
                attribute = null;
            } else if (asAny && alignment > natural && alignment <= 16 && BitOperations.IsPow2(alignment) && bytes == Round(end, alignment)) {
                attribute = $"@align({alignment})";
            } else if (asPacked && alignment == 1 && bytes == endPacked) {
                attribute = "@packed";
            } else {
                unbindable[id] = $"C lays it out its own way ('#pragma pack', or an alignment): {bytes} bytes aligned to {alignment}, its fields at {string.Join(", ", laid.Select(static l => l.Offset))}, "
                                 + "which is neither as a struct is, '@packed' nor '@align(n)'";
                continue;
            }

            context.OwnLayouts[id] = ((int)bytes, (int)alignment, attribute);
        }
    }
}
