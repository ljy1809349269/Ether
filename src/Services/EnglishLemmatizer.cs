namespace Ether.Services;

public sealed record EnglishLemmaCandidate(string BaseForm, string Note);

/// <summary>
/// Rule-based English inflection analyzer used alongside ECDICT's irregular exchange table.
/// </summary>
public static class EnglishLemmatizer
{
    public static IReadOnlyList<EnglishLemmaCandidate> GetRuleCandidates(string rawWord)
    {
        var w = (rawWord ?? string.Empty).Trim().ToLowerInvariant();
        if (w.Length < 3)
            return [];

        var list = new List<EnglishLemmaCandidate>(8);
        var seen = new HashSet<string>(StringComparer.Ordinal) { w };

        void Add(string candidate, string note)
        {
            if (candidate.Length >= 2 && seen.Add(candidate))
                list.Add(new EnglishLemmaCandidate(candidate, note));
        }

        if (w.EndsWith("'s", StringComparison.Ordinal) || w.EndsWith("’s", StringComparison.Ordinal))
            Add(w[..^2], "所有格/缩写");

        if (w.EndsWith("n't", StringComparison.Ordinal) || w.EndsWith("n’t", StringComparison.Ordinal))
            Add(w[..^3], "否定缩写");

        // Plural / 3rd-person singular (-ies, -ves, -es, -s)
        if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 4)
            Add(w[..^3] + "y", "复数/三单 -ies");
        if (w.EndsWith("ves", StringComparison.Ordinal) && w.Length > 4)
        {
            Add(w[..^3] + "f", "复数 -ves");
            Add(w[..^3] + "fe", "复数 -ves");
        }
        if (w.EndsWith("es", StringComparison.Ordinal) && w.Length > 3)
            Add(w[..^2], "复数/三单 -es");
        if (w.EndsWith("s", StringComparison.Ordinal) && !w.EndsWith("ss", StringComparison.Ordinal))
            Add(w[..^1], "复数/三单 -s");

        // Past / Past participle (-ied, -ed)
        if (w.EndsWith("ied", StringComparison.Ordinal) && w.Length > 4)
            Add(w[..^3] + "y", "过去式/分词 -ied");
        if (w.EndsWith("ed", StringComparison.Ordinal) && w.Length > 4)
        {
            var stem = w[..^2];
            Add(stem, "过去式/分词 -ed");
            Add(stem + "e", "去e加 -ed");
            if (stem.Length >= 3 && stem[^1] == stem[^2] && !IsVowel(stem[^1]))
                Add(stem[..^1], "双写辅音加 -ed");
        }

        // Present participle / Gerund (-ying, -ing)
        if (w.EndsWith("ying", StringComparison.Ordinal) && w.Length > 5)
            Add(w[..^4] + "ie", "进行时 -ying");
        if (w.EndsWith("ing", StringComparison.Ordinal) && w.Length > 5)
        {
            var stem = w[..^3];
            Add(stem, "进行时/动名词 -ing");
            Add(stem + "e", "去e加 -ing");
            if (stem.Length >= 3 && stem[^1] == stem[^2] && !IsVowel(stem[^1]))
                Add(stem[..^1], "双写辅音加 -ing");
        }

        // Comparative / Superlative / Adverb
        if (w.EndsWith("ier", StringComparison.Ordinal) && w.Length > 4)
            Add(w[..^3] + "y", "比较级 -ier");
        if (w.EndsWith("er", StringComparison.Ordinal) && w.Length > 4)
        {
            var stem = w[..^2];
            Add(stem, "比较级/名词后缀 -er");
            Add(stem + "e", "去e加 -er");
        }
        if (w.EndsWith("iest", StringComparison.Ordinal) && w.Length > 5)
            Add(w[..^4] + "y", "最高级 -iest");
        if (w.EndsWith("est", StringComparison.Ordinal) && w.Length > 5)
        {
            var stem = w[..^3];
            Add(stem, "最高级 -est");
            Add(stem + "e", "去e加 -est");
        }
        if (w.EndsWith("ily", StringComparison.Ordinal) && w.Length > 5)
            Add(w[..^3] + "y", "副词 -ily");
        if (w.EndsWith("ly", StringComparison.Ordinal) && w.Length > 4)
            Add(w[..^2], "副词 -ly");

        return list;
    }

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';
}
