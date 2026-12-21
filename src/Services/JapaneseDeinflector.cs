namespace Ether.Services;

public sealed record DeinflectionCandidate(string BaseForm, string Reason);

/// <summary>
/// Rule-based Japanese verb and adjective deinflector for prototype lookup.
/// </summary>
public static class JapaneseDeinflector
{
    private sealed record SuffixRule(string InflectedSuffix, string StemSuffix, string Reason);

    // Ordered roughly longest-first so compound inflections (e.g. られなかった) match cleanly.
    private static readonly SuffixRule[] Rules =
    [
        // Polite / negative / passive / potential past chains
        new("られなかった", "る", "可能/被动过去否定"),
        new("られませんでした", "る", "可能/被动礼貌过去否定"),
        new("ませんでした", "る", "礼貌过去否定(一段)"),
        new("ませんでした", "す", "礼貌过去否定(す)"),
        new("てしまいました", "う", "遗憾/彻底完成(礼貌)"),
        new("てしまいました", "つ", "遗憾/彻底完成(礼貌)"),
        new("てしまいました", "る", "遗憾/彻底完成(礼貌)"),
        new("ちゃいました", "く", "遗憾/彻底完成(口语)"),
        new("じゃいました", "ぐ", "遗憾/彻底完成(口语)"),
        new("ちゃった", "く", "口语完了(てしまった)"),
        new("ちゃった", "る", "口语完了(てしまった)"),
        new("じゃった", "ぐ", "口语完了(てしまった)"),
        new("ちゃう", "く", "口语完了(てしまう)"),
        new("ちゃう", "る", "口语完了(てしまう)"),
        new("ていた", "る", "持续态过去(一段)"),
        new("ている", "る", "持续态(一段)"),
        new("ていた", "す", "持续态过去(す)"),
        new("ている", "す", "持续态(す)"),
        new("ていた", "う", "持续态过去(五段)"),
        new("ている", "う", "持续态(五段)"),
        new("ていた", "く", "持续态过去(五段)"),
        new("ている", "く", "持续态(五段)"),
        new("ていた", "つ", "持续态过去(五段)"),
        new("ている", "つ", "持续态(五段)"),
        new("ていた", "", "持续态过去"),
        new("ている", "", "持续态"),
        new("てる", "る", "口语持续(ている)"),
        new("てる", "す", "口语持续(ている)"),
        new("てた", "る", "口语持续过去"),
        new("なかった", "る", "过去否定(一段)"),
        new("なかった", "す", "过去否定(さ行)"),
        new("なかった", "く", "过去否定(か行)"),
        new("なかった", "う", "过去否定(あ行)"),
        new("なかった", "つ", "过去否定(た行)"),
        new("なかった", "ぬ", "过去否定(な行)"),
        new("なかった", "ぶ", "过去否定(ば行)"),
        new("なかった", "む", "过去否定(ま行)"),
        new("くなかった", "い", "い形容词过去否定"),
        new("くありません", "い", "い形容词礼貌否定"),
        new("すぎる", "る", "过度(一段)"),
        new("すぎる", "い", "过度(形容词)"),
        new("ました", "る", "礼貌过去(一段)"),
        new("ました", "す", "礼貌过去(五段)"),
        new("ました", "く", "礼貌过去(五段)"),
        new("ました", "つ", "礼貌过去(五段)"),
        new("ました", "う", "礼貌过去(五段)"),
        new("ました", "", "礼貌过去"),
        new("ません", "る", "礼貌否定(一段)"),
        new("ません", "す", "礼貌否定(五段)"),
        new("ません", "", "礼貌否定"),
        new("ない", "る", "否定(一段)"),
        new("ない", "す", "否定(さ行)"),
        new("ない", "く", "否定(か行)"),
        new("ない", "う", "否定(あ行)"),
        new("ない", "つ", "否定(た行)"),
        new("ない", "む", "否定(ま行)"),
        new("くない", "い", "い形容词否定"),
        new("かった", "い", "い形容词过去"),
        new("くて", "い", "い形容词て形"),
        new("ます", "る", "礼貌体(一段)"),
        new("ます", "す", "礼貌体(五段)"),
        new("ます", "", "礼貌体"),
        new("れば", "る", "假定形(ば)"),
        new("れば", "", "假定形(ば)"),
        // Godan past/te sound changes (音便)
        new("いた", "く", "过去形(か行五段)"),
        new("いて", "く", "て形(か行五段)"),
        new("いだ", "ぐ", "过去形(が行五段)"),
        new("いで", "ぐ", "て形(が行五段)"),
        new("した", "す", "过去形(さ行五段)"),
        new("して", "す", "て形(さ行五段)"),
        new("った", "う", "过去形(促音便)"),
        new("った", "つ", "过去形(促音便)"),
        new("った", "る", "过去形(促音便)"),
        new("って", "う", "て形(促音便)"),
        new("って", "つ", "て形(促音便)"),
        new("って", "る", "て形(促音便)"),
        new("んだ", "む", "过去形(拨音便)"),
        new("んだ", "ぶ", "过去形(拨音便)"),
        new("んだ", "ぬ", "过去形(拨音便)"),
        new("んで", "む", "て形(拨音便)"),
        new("んで", "ぶ", "て形(拨音便)"),
        new("んで", "ぬ", "て形(拨音便)"),
        // Ichidan & general past/te
        new("た", "る", "过去形(一段)"),
        new("て", "る", "て形(一段)"),
        new("だ", "", "过去形"),
        new("で", "", "て形")
    ];

    // Godan a-stem / i-stem / e-stem helper endings
    private static readonly (string InflectedEnd, string BaseEnd, string Reason)[] StemMap =
    [
        ("おう","う","五段意向形"),
        ("こう","く","五段意向形"),
        ("ごう","ぐ","五段意向形"),
        ("そう","す","五段意向形"),
        ("とう","つ","五段意向形"),
        ("のう","ぬ","五段意向形"),
        ("ぼう","ぶ","五段意向形"),
        ("もう","む","五段意向形"),
        ("ろう","る","五段意向形"),
        ("よう","る","一段意向形"),
        ("わない", "う", "五段否定"),
        ("わなかった", "う", "五段过去否定"),
        ("かない", "く", "五段否定"),
        ("かなかった", "く", "五段过去否定"),
        ("がない", "ぐ", "五段否定"),
        ("がなかった", "ぐ", "五段过去否定"),
        ("さなかった", "す", "五段过去否定"),
        ("たなかった", "つ", "五段过去否定"),
        ("まなかった", "む", "五段过去否定"),
        ("ばなかった", "ぶ", "五段过去否定"),
        ("らなかった", "る", "五段过去否定"),
        ("ななかった", "ぬ", "五段过去否定"),
        ("いませんでした", "う", "五段礼貌过去否定"),
        ("きませんでした", "く", "五段礼貌过去否定"),
        ("ぎませんでした", "ぐ", "五段礼貌过去否定"),
        ("しませんでした", "す", "五段礼貌过去否定"),
        ("ちませんでした", "つ", "五段礼貌过去否定"),
        ("にませんでした", "ぬ", "五段礼貌过去否定"),
        ("みませんでした", "む", "五段礼貌过去否定"),
        ("びませんでした", "ぶ", "五段礼貌过去否定"),
        ("りませんでした", "る", "五段礼貌过去否定"),
        ("さない", "す", "五段否定"),
        ("たない", "つ", "五段否定"),
        ("まない", "む", "五段否定"),
        ("ばない", "ぶ", "五段否定"),
        ("らない", "る", "五段否定"),
        ("ります", "る", "五段礼貌"),
        ("りました", "る", "五段礼貌过去"),
        ("きます", "く", "五段礼貌"),
        ("きました", "く", "五段礼貌过去"),
        ("します", "す", "五段/サ变礼貌"),
        ("しました", "す", "五段/サ变礼貌过去"),
        ("います", "う", "五段礼貌"),
        ("いました", "う", "五段礼貌过去"),
        ("ちます", "つ", "五段礼貌"),
        ("みました", "む", "五段礼貌过去"),
        ("みます", "む", "五段礼貌"),
        ("れる", "る", "一段/被动可能"),
        ("られる", "る", "一段被动/可能")
    ];

    private static readonly (string Suffix,string Reason)[] Desideratives =
    [
        ("たくなかった","愿望过去否定"), ("たくない","愿望否定"),
        ("たかった","愿望过去"), ("たくて","愿望て形"), ("たい","愿望")
    ];

    public static IReadOnlyList<DeinflectionCandidate> GetCandidates(string surface)
    {
        var results = new List<DeinflectionCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(surface))
            return results;

        if(surface.Length>=3 && (surface.EndsWith("たら",StringComparison.Ordinal) || surface.EndsWith("だら",StringComparison.Ordinal)))
        {
            foreach(var possible in GetCandidates(surface[..^1]))
                if(seen.Add(possible.BaseForm))
                    results.Add(new(possible.BaseForm,possible.Reason.Contains("否定")?"否定条件":"条件"));
        }
        foreach(var (suffix,reason) in Desideratives)
        {
            if(surface.Length<=suffix.Length || !surface.EndsWith(suffix,StringComparison.Ordinal))continue;
            var stem=surface[..^suffix.Length];
            void AddVerb(string verb)
            {
                if(seen.Add(verb))results.Add(new(verb,reason));
            }
            if(stem.EndsWith('し'))AddVerb(stem[..^1]+"する");
            if(stem=="き")AddVerb("来る");
            int index="いきぎしちにびみり".IndexOf(stem[^1]);
            if(index>=0 && stem.Length>1)AddVerb(stem[..^1]+"うくぐすつぬぶむる"[index]);
            AddVerb(stem+"る");
        }

        // Irregular common verbs
        AddIfIrregular(surface, results, seen);

        foreach (var (infEnd, baseEnd, reason) in StemMap)
        {
            if (surface.Length > infEnd.Length && surface.EndsWith(infEnd, StringComparison.Ordinal))
            {
                var candidate = surface[..^infEnd.Length] + baseEnd;
                if (seen.Add(candidate))
                    results.Add(new DeinflectionCandidate(candidate, reason));
            }
        }

        foreach (var rule in Rules)
        {
            if (surface.Length > rule.InflectedSuffix.Length &&
                surface.EndsWith(rule.InflectedSuffix, StringComparison.Ordinal))
            {
                var stem = surface[..^rule.InflectedSuffix.Length];
                var candidate = stem + rule.StemSuffix;
                if (!string.IsNullOrEmpty(candidate) && seen.Add(candidate))
                    results.Add(new DeinflectionCandidate(candidate, rule.Reason));
            }
        }

        return results;
    }

    private static void AddIfIrregular(string surface, List<DeinflectionCandidate> results, HashSet<string> seen)
    {
        string Reason(string fallback) =>
            surface.EndsWith("なかった",StringComparison.Ordinal) || surface.EndsWith("ませんでした",StringComparison.Ordinal) ? fallback+"过去否定" :
            surface.Contains("ない",StringComparison.Ordinal) ? fallback+"否定":fallback;
        if (surface is "しなかった" or "しませんでした" or "した" or "して" or "しない" or "しないです" or "しました" or "します" or "できる" or "できた" or "された" or "される" && seen.Add("する"))
            results.Add(new DeinflectionCandidate("する", Reason("サ变动词")));

        if (surface.Length > 2 && (surface.EndsWith("した", StringComparison.Ordinal) || surface.EndsWith("して", StringComparison.Ordinal) || surface.EndsWith("しない", StringComparison.Ordinal) || surface.EndsWith("します", StringComparison.Ordinal)))
        {
            var suffixLen = surface.EndsWith("しない", StringComparison.Ordinal) || surface.EndsWith("します", StringComparison.Ordinal) ? 3 : 2;
            var prefix = surface[..^suffixLen];
            var suruForm = prefix + "する";
            if (seen.Add(suruForm))
                results.Add(new DeinflectionCandidate(suruForm, Reason("サ变动词")));
        }

        if (surface is "こなかった" or "来なかった" or "きませんでした" or "来ませんでした" or "きた" or "きて" or "こない" or "きます" or "きました" or "来た" or "来て" or "来ない" && seen.Add("来る"))
            results.Add(new DeinflectionCandidate("来る", Reason("カ变动词")));

        if (surface is "行った" or "行って" or "行っちゃった" or "行かない" or "行きます" && seen.Add("行く"))
            results.Add(new DeinflectionCandidate("行く", Reason("特殊音便")));

        if (surface is "なかった" or "ない" or "なくて" && seen.Add("ない"))
            results.Add(new DeinflectionCandidate("ない", "原型"));
    }
}
