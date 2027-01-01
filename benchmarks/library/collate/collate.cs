// Port of collate.sb.
[Benchmark("library/collate", "swedish")]
[Benchmark("library/collate", "thai")]
[Benchmark("library/collate", "korean")]
static class LibraryCollate {
    public static Func<string> Setup(string language) {
        (string tag, string[] letters) = language switch {
            "swedish" => ("sv-SE", new[] { "a", "b", "c", "e", "k", "l", "o", "r", "s", "t", "å", "ä", "ö" }),
            "thai" => ("th-TH", new[] { "ก", "ข", "เก", "แม", "น", "ม", "โร", "ส", "า", "ทิ", "ไห", "ง", "บ" }),
            _ => ("ko-KR", new[] { "가", "나", "한", "국", "어", "문", "서", "울", "부", "산", "대", "민", "강" }),
        };
        var words = new List<string>();
        long x = 42;
        for (var i = 0; i < 5000; i++) {
            var word = "";
            for (var j = 0; j < 6; j++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                word += letters[(int)(x / 65536 % letters.Length)];
            }

            words.Add(word);
        }

        var collator = new System.Globalization.CultureInfo(tag).CompareInfo;
        return () => Run(words, collator);
    }

    static string Run(List<string> words, System.Globalization.CompareInfo collator) {
        var sorted = new List<string>(words);
        sorted.Sort((a, b) => collator.Compare(a, b));
        var keyed = words.Select(w => (Key: collator.GetSortKey(w), Word: w)).ToList();
        keyed.Sort((a, b) => System.Globalization.SortKey.Compare(a.Key, b.Key));
        return $"{sorted[0]} {sorted[^1]} {sorted[2500]} {keyed[2500].Word}";
    }
}
