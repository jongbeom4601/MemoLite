namespace MemoLite.Core;

/// <summary>The state a memo had before one 정리 run, used to undo the run.</summary>
public sealed record OrganizeChange(string Id, string Category, List<string>? Labels, CategorySource Source, List<string> Reason, DateTime? OrganizedUtc);

public sealed record OrganizeRun(DateTime TimeUtc, List<OrganizeChange> Previous, List<KeyValuePair<string, int>> Counts)
{
    public int Count => Previous.Count;
}

/// <summary>Labels the app changed by itself while the memo was being written.</summary>
public sealed record LabelChange(string Id, string Title, IReadOnlyList<string> From, IReadOnlyList<string> To, List<string> Reason);

/// <summary>정리 module: runs the classifier over memos that need it, undoes a run, and applies manual choices.</summary>
public static class Organizer
{
    /// <summary>New, edited since the last 정리, or labeled before the model; not trashed, chosen by the user, or blank.</summary>
    public static bool NeedsOrganizing(MemoRecord memo) =>
        !memo.IsDeleted && memo.CategorySource != CategorySource.Manual && !string.IsNullOrWhiteSpace(memo.Body) &&
        (memo.OrganizedUtc is null || memo.Labels is null || memo.UpdatedUtc > memo.OrganizedUtc);

    public static OrganizeRun Organize(MemoLibraryData data, DateTime nowUtc)
    {
        var previous = new List<OrganizeChange>();
        var counts = new Dictionary<string, int>();
        for (int i = 0; i < data.Memos.Count; i++)
        {
            var memo = data.Memos[i];
            if (!NeedsOrganizing(memo)) continue;
            var result = Classifier.Classify(memo.Title, memo.Body, data.Rules);
            previous.Add(new OrganizeChange(memo.Id, memo.Category, memo.Labels, memo.CategorySource, memo.Reason, memo.OrganizedUtc));
            data.Memos[i] = Apply(memo, result, nowUtc);
            counts[result.Category] = counts.GetValueOrDefault(result.Category) + 1;
        }
        return new OrganizeRun(nowUtc, previous,
            counts.OrderBy(pair => Classifier.Order(pair.Key)).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToList());
    }

    private static MemoRecord Apply(MemoRecord memo, Classification result, DateTime nowUtc) => memo.WithLabels(result.Labels) with
    {
        Reason = result.Reason, OrganizedUtc = nowUtc,
        CategorySource = result.Labels.Count == 0 ? CategorySource.None : CategorySource.Auto
    };

    /// <summary>Shorter memos wait for a first label: a word or two says too little about the topic.</summary>
    public const int MinimumLiveLength = 6;

    /// <summary>
    /// Classifies waiting memos as they are saved. <paramref name="ids"/> limits the run to the memos
    /// just kept; null takes every waiting memo. Returns only memos whose labels changed.
    /// </summary>
    public static List<LabelChange> AutoClassify(MemoLibraryData data, IReadOnlyCollection<string>? ids, DateTime nowUtc)
    {
        var changes = new List<LabelChange>();
        for (int i = 0; i < data.Memos.Count; i++)
        {
            var memo = data.Memos[i];
            // A label given automatically by an earlier version is judged again however short the memo is.
            bool legacy = memo.Labels is null && memo.CategorySource == CategorySource.Auto;
            if (!NeedsOrganizing(memo) || (ids is not null && !ids.Contains(memo.Id)) ||
                (!legacy && memo.Body.Trim().Length < MinimumLiveLength)) continue;
            var result = Classifier.Classify(memo.Title, memo.Body, data.Rules, memo.Labels is null ? null : memo.AllLabels);
            data.Memos[i] = Apply(memo, result, nowUtc);
            if (!result.Labels.ToHashSet().SetEquals(memo.AllLabels))
                changes.Add(new LabelChange(memo.Id, memo.Title, memo.AllLabels, result.Labels, result.Reason));
        }
        return changes;
    }

    /// <summary>Restores memos still holding this run's result; memos edited or re-categorized since are left alone.</summary>
    public static int Undo(MemoLibraryData data, OrganizeRun run)
    {
        int restored = 0;
        foreach (var change in run.Previous)
        {
            int index = data.Memos.FindIndex(memo => memo.Id == change.Id);
            if (index < 0) continue;
            var memo = data.Memos[index];
            if (memo.OrganizedUtc != run.TimeUtc || memo.CategorySource == CategorySource.Manual || memo.UpdatedUtc > run.TimeUtc) continue;
            data.Memos[index] = memo with
            {
                Category = change.Category, Labels = change.Labels, CategorySource = change.Source, Reason = change.Reason, OrganizedUtc = change.OrganizedUtc
            };
            restored++;
        }
        return restored;
    }

    /// <summary>Adds or removes one label and leaves the memo's other labels as they are now.</summary>
    public static bool SetLabel(MemoLibraryData data, string id, string label, bool on, DateTime nowUtc) =>
        data.Memos.Find(memo => memo.Id == id) is { } memo &&
        SetLabels(data, id, on ? [.. memo.AllLabels, label] : [.. memo.AllLabels.Where(other => other != label)], nowUtc);

    /// <summary>
    /// The user's choice: fixed against later runs, and its title words are learned.
    /// <paramref name="keepOrder"/> makes the first of <paramref name="labels"/> the primary one, as an undo needs.
    /// </summary>
    public static bool SetLabels(MemoLibraryData data, string id, IReadOnlyList<string> labels, DateTime nowUtc, bool keepOrder = false)
    {
        int index = data.Memos.FindIndex(memo => memo.Id == id && !memo.IsDeleted);
        if (index < 0) return false;
        var memo = data.Memos[index];
        if (labels.Any(label => !Classifier.Categories.Contains(label) && !Classifier.Retired.Contains(label))) return false;
        // Otherwise the primary label stays first while it is kept; the others follow the fixed order.
        var ordered = keepOrder ? labels.Distinct().ToList()
            : labels.Distinct().OrderBy(label => label == memo.Category ? 0 : 1).ThenBy(Classifier.Order).ToList();
        LearnedRules.Learn(data.Rules, memo.Title, ordered.Except(memo.AllLabels), memo.AllLabels.Except(ordered));
        data.Memos[index] = memo.WithLabels(ordered) with
        {
            Reason = ["직접 지정"], OrganizedUtc = nowUtc,
            // Choosing 미분류 is a choice too: automatic classification must not override it.
            CategorySource = CategorySource.Manual
        };
        return true;
    }
}
