namespace MemoLite.Core;

/// <summary>The labels that belong on a memo, strongest first, with the clues behind each.</summary>
public sealed record Classification(List<string> Labels, List<string> Reason)
{
    public string Category => Labels.Count > 0 ? Labels[0] : Classifier.Unsorted;
}

/// <summary>
/// 정리 module: puts zero or more labels on a memo. The built-in model scores every label; words learned
/// from the user's corrections shift the scores. A memo without any label is 미분류.
/// </summary>
public static class Classifier
{
    public const string Unsorted = "미분류";
    /// <summary>A label already on the memo stays until its score falls this far below the threshold.</summary>
    public const double StayMargin = 0.5;
    private const double LearnedTitleWeight = 1.2;
    private const double LearnedBodyWeight = 0.4;
    private const double MaxLearned = 4;

    public static IReadOnlyList<string> Categories { get; } = ["회의", "할 일", "일정", "장애 대응"];
    public static IReadOnlyList<string> AllCategories { get; } = [.. Categories, Unsorted];
    /// <summary>Labels of an earlier version: shown on memos the user put them on, never given automatically.</summary>
    public static IReadOnlyList<string> Retired { get; } = ["아이디어"];

    /// <param name="current">Labels already on the memo, primary first, so one added line does not make them flicker.</param>
    public static Classification Classify(string title, string body,
        IReadOnlyDictionary<string, Dictionary<string, int>>? learned = null, IReadOnlyList<string>? current = null)
    {
        var model = LabelModel.BuiltIn;
        var (scores, clues) = model.Score(MemoFeatures.Extract(title, body));
        if (learned is not null) AddLearned(title, body, learned, scores, clues);

        var found = new List<(string Label, double Margin, int Index)>();
        for (int k = 0; k < Categories.Count; k++)
        {
            double margin = scores[k] - model.Data.Thresholds[k];
            if (margin >= (current?.Contains(Categories[k]) == true ? -StayMargin : 0)) found.Add((Categories[k], margin, k));
        }
        if (found.Count == 0) return new Classification([], ["단서 부족"]);
        // What the title says weighs most in choosing the label that the badge shows.
        var inTitle = model.Score(MemoFeatures.Extract(title, "")).Scores;
        string primary = current?.FirstOrDefault(label => found.Any(item => item.Label == label)) ??
            found.MaxBy(item => item.Margin + inTitle[item.Index]).Label;
        var ordered = found.OrderBy(item => item.Label == primary ? 0 : 1).ThenBy(item => item.Index).ToList();
        string Clues(int k) => string.Join(", ", clues.Where(pair => pair.Value[k] > 0).OrderByDescending(pair => pair.Value[k])
            .ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(3).Select(pair => pair.Key));
        return new Classification(ordered.Select(item => item.Label).ToList(),
            ordered.Count == 1 ? [Clues(ordered[0].Index)] : ordered.Select(item => $"{item.Label}: {Clues(item.Index)}").ToList());
    }

    private static void AddLearned(string title, string body, IReadOnlyDictionary<string, Dictionary<string, int>> learned,
        double[] scores, Dictionary<string, double[]> clues)
    {
        var total = new double[scores.Length];
        foreach (var (word, ruleWeights) in learned)
        {
            bool inTitle = title.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (!inTitle && !body.Contains(word, StringComparison.OrdinalIgnoreCase)) continue;
            var points = new double[scores.Length];
            for (int k = 0; k < points.Length; k++)
            {
                points[k] = ruleWeights.GetValueOrDefault(Categories[k]) * (inTitle ? LearnedTitleWeight : LearnedBodyWeight);
                total[k] += points[k];
            }
            // Shown ahead of the model's own clues.
            clues[$"내 규칙 '{word}'"] = points.Select(value => value * 100).ToArray();
        }
        for (int k = 0; k < scores.Length; k++) scores[k] += Math.Clamp(total[k], -MaxLearned, MaxLearned);
    }

    public static int Order(string category)
    {
        for (int i = 0; i < AllCategories.Count; i++)
            if (AllCategories[i] == category) return i;
        return int.MaxValue;
    }
}
