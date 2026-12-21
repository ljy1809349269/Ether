using System.Text;
using System.Text.RegularExpressions;

namespace Ether.Services;

/// <summary>Turns CC-CEDICT numbered pinyin ("ren2 wu4") into tone marks ("rén wù") for display only.</summary>
internal static class PinyinFormatter
{
    private static readonly Regex Numbered = new(@"^(?:[A-Za-zÜü:]+[1-5]?)(?:[\s·,]+[A-Za-zÜü:]+[1-5]?)*$", RegexOptions.Compiled);
    private static readonly Regex Syllable = new(@"([A-Za-zÜü:]+)([1-5])", RegexOptions.Compiled);
    private const string Vowels = "aeiouüAEIOUÜ";
    private static readonly Dictionary<char, string> Marks = new()
    {
        ['a'] = "āáǎà", ['e'] = "ēéěè", ['i'] = "īíǐì", ['o'] = "ōóǒò", ['u'] = "ūúǔù", ['ü'] = "ǖǘǚǜ",
        ['A'] = "ĀÁǍÀ", ['E'] = "ĒÉĚÈ", ['I'] = "ĪÍǏÌ", ['O'] = "ŌÓǑÒ", ['U'] = "ŪÚǓÙ", ['Ü'] = "ǕǗǙǛ",
    };

    internal static string Format(string? reading)
    {
        if (string.IsNullOrWhiteSpace(reading)) return reading ?? "";
        var text = reading.Trim();
        if (!text.Any(char.IsDigit) || !Numbered.IsMatch(text)) return text;
        return Syllable.Replace(text, m => Mark(m.Groups[1].Value, m.Groups[2].Value[0] - '0'));
    }

    private static string Mark(string syllable, int tone)
    {
        var s = syllable.Replace("u:", "ü").Replace("U:", "Ü").Replace('v', 'ü').Replace('V', 'Ü');
        if (tone is < 1 or > 4) return s;
        int index = s.IndexOfAny(['a', 'A', 'e', 'E']);
        if (index < 0)
        {
            int ou = s.IndexOf("ou", StringComparison.OrdinalIgnoreCase);
            index = ou >= 0 ? ou : s.LastIndexOfAny(Vowels.ToCharArray());
        }
        if (index < 0 || !Marks.TryGetValue(s[index], out var marks)) return s;
        var sb = new StringBuilder(s);
        sb[index] = marks[tone - 1];
        return sb.ToString();
    }
}
