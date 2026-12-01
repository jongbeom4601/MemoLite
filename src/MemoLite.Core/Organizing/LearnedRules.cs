namespace MemoLite.Core;

/// <summary>
/// 정리 module: learns from the user's label corrections. The words of the memo's title gain
/// weight for a label the user adds and lose weight for one the user removes, below zero if need
/// be, so later memos follow the user's own habits.
/// </summary>
public static class LearnedRules
{
    public const int MaxWeight = 5;
    public const int MaxWordsPerTitle = 5;
    // Longest first, so "에서" is removed before "서"-like shorter endings would be considered.
    private static readonly string[] Particles = ["에서", "으로", "은", "는", "이", "가", "을", "를", "에", "의", "로", "와", "과", "도"];

    public static void Learn(Dictionary<string, Dictionary<string, int>> rules, string title,
        IEnumerable<string> added, IEnumerable<string> removed)
    {
        var changes = added.Select(label => (Label: label, Step: 1)).Concat(removed.Select(label => (Label: label, Step: -1)))
            .Where(change => Classifier.Categories.Contains(change.Label)).ToList();
        foreach (string word in Words(title))
        {
            if (!rules.TryGetValue(word, out var weights)) rules[word] = weights = [];
            foreach (var (label, step) in changes)
            {
                int weight = Math.Clamp(weights.GetValueOrDefault(label) + step, -MaxWeight, MaxWeight);
                if (weight == 0) weights.Remove(label); else weights[label] = weight;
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
