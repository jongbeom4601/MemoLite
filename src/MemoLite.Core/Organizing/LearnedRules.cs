namespace MemoLite.Core;

/// <summary>
/// 정리 module: learns from the user's category corrections. When a memo is moved to a
/// category, the words of its title gain weight for that category and lose weight for the
/// category it left, so the next 정리 follows the user's own habits.
/// </summary>
public static class LearnedRules
{
    public const int MaxWeight = 5;
    public const int MaxWordsPerTitle = 5;
    // Longest first, so "에서" is removed before "서"-like shorter endings would be considered.
    private static readonly string[] Particles = ["에서", "으로", "은", "는", "이", "가", "을", "를", "에", "의", "로", "와", "과", "도"];

    public static void Learn(Dictionary<string, Dictionary<string, int>> rules, string title, string from, string to)
    {
        foreach (string word in Words(title))
        {
            if (!rules.TryGetValue(word, out var weights)) rules[word] = weights = [];
            if (Classifier.Categories.Contains(to)) weights[to] = Math.Min(MaxWeight, weights.GetValueOrDefault(to) + 1);
            if (from != to && weights.TryGetValue(from, out int old))
            {
                if (old <= 1) weights.Remove(from); else weights[from] = old - 1;
            }
            if (weights.Count == 0) rules.Remove(word);
        }
    }

    public static bool Forget(Dictionary<string, Dictionary<string, int>> rules, string word) => rules.Remove(word);

    /// <summary>Title words without trailing particles; single letters and numbers are skipped.</summary>
    public static List<string> Words(string title)
    {
        var words = new List<string>();
        foreach (string raw in title.Split(c => !char.IsLetterOrDigit(c)))
        {
            string word = raw.ToLowerInvariant();
            foreach (string particle in Particles)
                if (word.Length - particle.Length >= 2 && word.EndsWith(particle, StringComparison.Ordinal))
                { word = word[..^particle.Length]; break; }
            if (word.Length < 2 || word.All(char.IsDigit) || words.Contains(word)) continue;
            words.Add(word);
            if (words.Count == MaxWordsPerTitle) break;
        }
        return words;
    }

    private static string[] Split(this string text, Func<char, bool> separator)
    {
        var parts = new List<string>();
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
            if (i == text.Length || separator(text[i]))
            {
                if (i > start) parts.Add(text[start..i]);
                start = i + 1;
            }
        return [.. parts];
    }
}
