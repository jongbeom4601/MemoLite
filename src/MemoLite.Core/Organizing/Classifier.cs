using System.Text.RegularExpressions;

namespace MemoLite.Core;

/// <summary>A category with the words or signals that decided it.</summary>
public sealed record Classification(string Category, List<string> Reason, int Score);

/// <summary>
/// 정리 module: offline rules for office memos. Keywords count twice in the title, structural
/// signals (checkboxes, dates, minutes headers) add fixed points, and the user's learned words
/// add their weight. A weak or tied result stays 미분류 instead of guessing.
/// </summary>
public static partial class Classifier
{
    public const string Unsorted = "미분류";
    public const int MinimumScore = 2;
    private const int MaxCountPerKeyword = 3;
    private const int SignalScore = 2;

    public static IReadOnlyList<string> Categories { get; } = ["회의", "할 일", "일정", "아이디어"];
    public static IReadOnlyList<string> AllCategories { get; } = [.. Categories, Unsorted];

    private sealed record Rule(string Category, string[] Keywords, (Regex Pattern, string Label)[] Signals);

    private static readonly Rule[] Rules =
    [
        new("회의",
            ["회의", "회의록", "미팅", "안건", "참석", "논의", "결정사항", "결정 사항", "스탠드업", "브리핑", "공유 사항", "보고회", "주간회의", "회고"],
            [(MinutesHeader(), "회의록 형식")]),
        new("할 일",
            ["할 일", "할일", "todo", "to-do", "해야", "요청", "지시", "마감", "제출", "처리", "확인 부탁", "부탁", "완료", "체크리스트", "작성하기", "보내기"],
            [(Checkbox(), "체크박스")]),
        new("일정",
            ["일정", "약속", "예약", "출장", "방문", "휴가", "오전", "오후", "내일", "모레", "다음 주", "다음주", "이번 주", "스케줄"],
            [(DateText(), "날짜"), (TimeText(), "시각"), (Weekday(), "요일"), (DDay(), "D-day")]),
        new("아이디어",
            ["아이디어", "구상", "제안", "개선", "아이템", "브레인스토밍", "기획", "컨셉", "떠오른", "해 보면", "하면 어떨까", "좋을 듯", "좋겠다"],
            []),
    ];

    /// <summary>A new category must lead the current one by this much before a live result replaces it.</summary>
    public const int SwitchMargin = 2;

    public static Classification Classify(string title, string body,
        IReadOnlyDictionary<string, Dictionary<string, int>>? learned = null)
    {
        var (scores, reasons) = Score(title, body, learned);
        var ranked = scores.OrderByDescending(pair => pair.Value).ThenBy(pair => Order(pair.Key)).ToList();
        if (ranked.Count == 0) return new Classification(Unsorted, ["단서 없음"], 0);
        var (best, score) = ranked[0];
        int second = ranked.Count > 1 ? ranked[1].Value : 0;
        if (score < MinimumScore) return new Classification(Unsorted, ["단서 부족"], score);
        if (score == second) return new Classification(Unsorted, [$"'{best}'와 '{ranked[1].Key}' 단서가 비슷함"], score);
        return new Classification(best, TopReasons(reasons[best]), score);
    }

    /// <summary>
    /// Classifies a memo that is still being written. A memo keeps its current category unless
    /// another one clearly leads, so one added line does not make the category flicker.
    /// </summary>
    public static Classification ClassifyLive(string title, string body, string current,
        IReadOnlyDictionary<string, Dictionary<string, int>>? learned = null)
    {
        var fresh = Classify(title, body, learned);
        if (!Categories.Contains(current) || fresh.Category == current) return fresh;
        var (scores, reasons) = Score(title, body, learned);
        int held = scores.GetValueOrDefault(current);
        if (held < MinimumScore) return fresh;
        if (fresh.Category != Unsorted && fresh.Score - held >= SwitchMargin) return fresh;
        return new Classification(current, TopReasons(reasons[current]), held);
    }

    private static List<string> TopReasons(List<(string Label, int Points)> reasons) =>
        reasons.OrderByDescending(item => item.Points).Select(item => item.Label).Distinct().Take(3).ToList();

    private static (Dictionary<string, int> Scores, Dictionary<string, List<(string Label, int Points)>> Reasons) Score(
        string title, string body, IReadOnlyDictionary<string, Dictionary<string, int>>? learned)
    {
        var scores = new Dictionary<string, int>();
        var reasons = new Dictionary<string, List<(string Label, int Points)>>();
        void Add(string category, string label, int points)
        {
            if (points <= 0) return;
            scores[category] = scores.GetValueOrDefault(category) + points;
            if (!reasons.TryGetValue(category, out var list)) reasons[category] = list = [];
            list.Add((label, points));
        }

        foreach (var rule in Rules)
        {
            foreach (string keyword in rule.Keywords)
                Add(rule.Category, $"'{keyword}'", 2 * Count(title, keyword) + Count(body, keyword));
            foreach (var (pattern, label) in rule.Signals)
                if (pattern.IsMatch(title) || pattern.IsMatch(body)) Add(rule.Category, label, SignalScore);
        }
        if (learned is not null)
            foreach (var (word, weights) in learned)
            {
                bool inTitle = title.Contains(word, StringComparison.OrdinalIgnoreCase);
                bool inBody = !inTitle && body.Contains(word, StringComparison.OrdinalIgnoreCase);
                if (!inTitle && !inBody) continue;
                foreach (var (category, weight) in weights)
                    if (Categories.Contains(category)) Add(category, $"내 규칙 '{word}'", weight * (inTitle ? 3 : 1));
            }

        return (scores, reasons);
    }

    public static int Order(string category)
    {
        for (int i = 0; i < AllCategories.Count; i++)
            if (AllCategories[i] == category) return i;
        return int.MaxValue;
    }

    private static int Count(string source, string word)
    {
        int count = 0;
        for (int at = source.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0 && count < MaxCountPerKeyword;
             at = source.IndexOf(word, at + word.Length, StringComparison.OrdinalIgnoreCase))
            count++;
        return count;
    }

    [GeneratedRegex(@"^\s*(참석자?|안건|결정|논의|회의\s?일시|회의\s?내용)\s*[:：]", RegexOptions.Multiline)]
    private static partial Regex MinutesHeader();
    [GeneratedRegex(@"^\s*([-*]\s*)?(\[[ xXvV]\]|☐|☑|✔|✅)", RegexOptions.Multiline)]
    private static partial Regex Checkbox();
    [GeneratedRegex(@"(?<!\d)(\d{1,2})[/.](\d{1,2})(?!\d)|\d{1,2}월\s?\d{1,2}일")]
    private static partial Regex DateText();
    [GeneratedRegex(@"(오전|오후)\s?\d{1,2}시|(?<!\d)\d{1,2}:\d{2}(?!\d)|(?<!\d)\d{1,2}시(\s?\d{1,2}분|\s?반)?")]
    private static partial Regex TimeText();
    [GeneratedRegex(@"[월화수목금토일]요일")]
    private static partial Regex Weekday();
    [GeneratedRegex(@"\bD-\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex DDay();
}
