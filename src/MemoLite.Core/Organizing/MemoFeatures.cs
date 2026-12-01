using System.Text.RegularExpressions;

namespace MemoLite.Core;

/// <summary>A clue in a memo. Source is what the user sees as the reason: a word or a format.</summary>
public readonly record struct MemoFeature(string Key, string Source);

/// <summary>
/// Turns a memo into the clues the label model counts: words without particles, two-letter pieces
/// of Korean words (so "회의록" also counts as "회의"), and formats such as checkboxes and times.
/// Each clue counts once per memo. Training and classification use this same code.
/// </summary>
public static partial class MemoFeatures
{
    // The topic shows early; a limit keeps a very long memo fast while it is being written.
    private const int MaxLength = 20_000;
    private static readonly string[] Particles =
        ["에서", "으로", "까지", "부터", "에게", "한테", "은", "는", "이", "가", "을", "를", "에", "의", "로", "와", "과", "도"];
    private static readonly (string Name, Regex Pattern)[] Formats =
    [
        ("체크박스", Checkbox()), ("회의록 형식", Minutes()), ("날짜", Date()), ("시각", Time()), ("요일", Weekday()),
        ("가까운 날짜", NearDay()), ("목록", Bullet()), ("오류 코드", ErrorCode()),
    ];

    public static List<MemoFeature> Extract(string title, string body)
    {
        string text = title + "\n" + TextFiles.Normalize(body);
        if (text.Length > MaxLength) text = text[..MaxLength];
        var seen = new HashSet<string>();
        var features = new List<MemoFeature>();
        void Add(string key, string source) { if (seen.Add(key)) features.Add(new MemoFeature(key, source)); }

        foreach (var (name, pattern) in Formats)
            if (pattern.IsMatch(text)) Add("f:" + name, name);
        foreach (Match match in Word().Matches(text.ToLowerInvariant()))
        {
            string word = match.Value, shown = match.Value;
            foreach (string particle in Particles)
                if (word.Length - particle.Length >= 2 && word.EndsWith(particle, StringComparison.Ordinal))
                {
                    word = word[..^particle.Length];
                    // "주간회의" loses its last letter as a clue, but reads better whole as a reason.
                    if (particle != "의") shown = word;
                    break;
                }
            string source = $"'{shown}'";
            if (word.Length >= 2) Add("w:" + word, source);
            if (word[0] is >= '가' and <= '힣')
                for (int i = 0; i + 2 <= word.Length; i++) Add("b:" + word.Substring(i, 2), source);
        }
        return features;
    }

    [GeneratedRegex("[가-힣]+|[a-z]+")]
    private static partial Regex Word();
    [GeneratedRegex(@"^\s*([-*]\s*)?(\[[ xXvV]?\]|☐|☑|✔|✅)|\[ \]", RegexOptions.Multiline)]
    private static partial Regex Checkbox();
    [GeneratedRegex(@"^\s*(참석자?|안건|결정(사항)?|논의|결론|회의\s?일시|회의\s?내용)\s*\d?\s*[:：.]", RegexOptions.Multiline)]
    private static partial Regex Minutes();
    [GeneratedRegex(@"(?<!\d)\d{1,2}/\d{1,2}(?!\d)|\d{1,2}월\s?\d{1,2}일")]
    private static partial Regex Date();
    [GeneratedRegex(@"(오전|오후|새벽|밤|저녁)\s?\d{1,2}시|(?<!\d)\d{1,2}:\d{2}(?!\d)|(?<!\d)\d{1,2}시(?!간)")]
    private static partial Regex Time();
    [GeneratedRegex(@"[월화수목금토일]요일|(^|\s)[월화수목금토일]\s\d{1,2}시", RegexOptions.Multiline)]
    private static partial Regex Weekday();
    [GeneratedRegex("내일|모레|다음 ?주|차주|이번 ?주")]
    private static partial Regex NearDay();
    [GeneratedRegex(@"^\s*[-*•]\s", RegexOptions.Multiline)]
    private static partial Regex Bullet();
    [GeneratedRegex(@"(?<!\d)[45]\d\d(?!\d)|5xx")]
    private static partial Regex ErrorCode();
}
