using System.Text.Encodings.Web;
using System.Text.Json;

namespace MemoLite.Core;

/// <summary>What training produces: how many memos carry each clue, in all and per label, and each label's threshold.</summary>
public sealed record LabelModelData(string[] Labels, int Memos, int[] Positives, double[] Thresholds, Dictionary<string, int[]> Features)
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string ToJson() => JsonSerializer.Serialize(this, Options);
    public static LabelModelData FromJson(string json) => JsonSerializer.Deserialize<LabelModelData>(json, Options)!;
}

/// <summary>
/// One naive Bayes model per label, each deciding on its own whether its label belongs on a memo, so a
/// memo gets any number of labels. The built-in counts come from data/label-training through
/// tools/MemoLite.TrainLabels and work offline from the first memo on.
/// </summary>
public sealed class LabelModel
{
    private const double Smoothing = 0.5;
    // The pieces of one word are strongly related, so each counts less than the word itself.
    private const double PieceWeight = 0.5;
    private static readonly Lazy<LabelModel> builtIn = new(() => new LabelModel(LabelModelData.FromJson(BuiltInJson())));

    private readonly Dictionary<string, double[]> weights = new(StringComparer.Ordinal);

    public static LabelModel BuiltIn => builtIn.Value;
    public LabelModelData Data { get; }

    public static string BuiltInJson()
    {
        using var stream = typeof(LabelModel).Assembly.GetManifestResourceStream("label-model.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public LabelModel(LabelModelData data)
    {
        Data = data;
        foreach (var (key, counts) in data.Features)
        {
            double factor = key[0] == 'b' ? PieceWeight : 1;
            var weight = new double[data.Labels.Length];
            for (int k = 0; k < weight.Length; k++)
            {
                double with = (counts[k + 1] + Smoothing) / (data.Positives[k] + 2 * Smoothing);
                double without = (counts[0] - counts[k + 1] + Smoothing) / (data.Memos - data.Positives[k] + 2 * Smoothing);
                weight[k] = factor * Math.Log(with / without);
            }
            weights[key] = weight;
        }
    }

    /// <summary>One score per label, and how much each visible clue gave to it.</summary>
    public (double[] Scores, Dictionary<string, double[]> Clues) Score(IReadOnlyList<MemoFeature> features)
    {
        var scores = new double[Data.Labels.Length];
        var clues = new Dictionary<string, double[]>(StringComparer.Ordinal);
        int known = 0;
        foreach (var feature in features)
        {
            if (!weights.TryGetValue(feature.Key, out var weight)) continue;
            known++;
            if (!clues.TryGetValue(feature.Source, out var clue)) clues[feature.Source] = clue = new double[scores.Length];
            for (int k = 0; k < scores.Length; k++) { scores[k] += weight[k]; clue[k] += weight[k]; }
        }
        // Clues overlap, so a long memo must not win by length alone.
        double scale = Math.Sqrt(Math.Max(known, 4));
        for (int k = 0; k < scores.Length; k++) scores[k] /= scale;
        return (scores, clues);
    }
}
