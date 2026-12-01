using System.Text.Json;

namespace MemoLite.Core;

public sealed record LabeledMemo(string Title, string Body, List<string> Labels);

/// <summary>Right, wrong, and missed labels per label, and memos whose whole label set is right.</summary>
public sealed record LabelReport(int Memos, int Exact, int[] Right, int[] Wrong, int[] Missed)
{
    public double Precision => Ratio(Right.Sum(), Wrong.Sum());
    public double Recall => Ratio(Right.Sum(), Missed.Sum());
    private static double Ratio(int right, int other) => right + other == 0 ? 0 : (double)right / (right + other);
}

/// <summary>Builds the built-in label model. The tests run it again to prove that the shipped model matches its data.</summary>
public static class LabelTrainer
{
    private const int Folds = 5;
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static List<LabeledMemo> Read(string folder, string name) => File.ReadAllLines(Path.Combine(folder, name + ".jsonl"))
        .Where(line => line.Trim().Length > 0).Select(line => JsonSerializer.Deserialize<LabeledMemo>(line, Options)!).ToList();

    /// <summary>
    /// Counts clues in all training memos. Thresholds come from the tuning memos plus the varied training
    /// memos, the latter scored by models that did not see them. The test memos are never read here.
    /// </summary>
    public static LabelModelData Train(string folder)
    {
        var template = Read(folder, "train");
        var varied = Read(folder, "train-varied");
        var scored = new List<(double[] Scores, LabeledMemo Memo)>();
        for (int fold = 0; fold < Folds; fold++)
        {
            var model = new LabelModel(Count([.. template, .. varied.Where((_, i) => i % Folds != fold)]));
            scored.AddRange(varied.Where((_, i) => i % Folds == fold).Select(memo => (Score(model, memo), memo)));
        }
        var data = Count([.. template, .. varied]);
        var full = new LabelModel(data);
        scored.AddRange(Read(folder, "tune").Select(memo => (Score(full, memo), memo)));
        return data with { Thresholds = data.Labels.Select((label, k) => Threshold(scored, label, k)).ToArray() };
    }

    private static double[] Score(LabelModel model, LabeledMemo memo) => model.Score(MemoFeatures.Extract(memo.Title, memo.Body)).Scores;

    private static LabelModelData Count(IReadOnlyList<LabeledMemo> memos)
    {
        string[] labels = [.. Classifier.Categories];
        var features = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var memo in memos)
            foreach (var feature in MemoFeatures.Extract(memo.Title, memo.Body))
            {
                if (!features.TryGetValue(feature.Key, out var counts)) features[feature.Key] = counts = new int[labels.Length + 1];
                counts[0]++;
                for (int k = 0; k < labels.Length; k++) if (memo.Labels.Contains(labels[k])) counts[k + 1]++;
            }
        return new LabelModelData(labels, memos.Count, labels.Select(label => memos.Count(memo => memo.Labels.Contains(label))).ToArray(),
            new double[labels.Length], new Dictionary<string, int[]>(features));
    }

    /// <summary>The cut with the best F0.5: a wrong label costs more trust than a missing one.</summary>
    private static double Threshold(List<(double[] Scores, LabeledMemo Memo)> scored, string label, int k)
    {
        double best = -1, chosen = 0;
        var cuts = scored.Select(item => item.Scores[k]).Distinct().Order().ToList();
        for (int i = 0; i + 1 < cuts.Count; i++)
        {
            double cut = (cuts[i] + cuts[i + 1]) / 2;
            int right = scored.Count(item => item.Scores[k] >= cut && item.Memo.Labels.Contains(label));
            int given = scored.Count(item => item.Scores[k] >= cut);
            int all = scored.Count(item => item.Memo.Labels.Contains(label));
            double precision = (double)right / Math.Max(1, given), recall = (double)right / all;
            double value = right == 0 ? 0 : 1.25 * precision * recall / (0.25 * precision + recall);
            if (value > best) { best = value; chosen = cut; }
        }
        return Math.Round(chosen, 2);
    }

    public static LabelReport Evaluate(IReadOnlyList<LabeledMemo> memos, Func<LabeledMemo, IReadOnlyList<string>> classify)
    {
        int count = Classifier.Categories.Count, exact = 0;
        int[] right = new int[count], wrong = new int[count], missed = new int[count];
        foreach (var memo in memos)
        {
            var labels = classify(memo);
            if (labels.ToHashSet().SetEquals(memo.Labels)) exact++;
            for (int k = 0; k < count; k++)
            {
                bool given = labels.Contains(Classifier.Categories[k]), expected = memo.Labels.Contains(Classifier.Categories[k]);
                if (given && expected) right[k]++; else if (given) wrong[k]++; else if (expected) missed[k]++;
            }
        }
        return new LabelReport(memos.Count, exact, right, wrong, missed);
    }

    public static IReadOnlyList<string> Classify(LabelModel model, LabeledMemo memo)
    {
        var scores = Score(model, memo);
        return model.Data.Labels.Where((_, k) => scores[k] >= model.Data.Thresholds[k]).ToList();
    }

    public static void Print(string name, LabelReport report)
    {
        Console.WriteLine($"  {name}: 붙인 라벨 중 맞음 {report.Precision:P1}, 붙여야 할 라벨 중 찾음 {report.Recall:P1}, 메모 전체가 맞음 {report.Exact}/{report.Memos}");
        for (int k = 0; k < Classifier.Categories.Count; k++)
            Console.WriteLine($"    {Classifier.Categories[k]}: 맞음 {report.Right[k]}, 잘못 붙임 {report.Wrong[k]}, 놓침 {report.Missed[k]}");
    }
}
