namespace MemoLite.Core;

/// <summary>The state a memo had before one 정리 run, used to undo the run.</summary>
public sealed record OrganizeChange(string Id, string Category, CategorySource Source, List<string> Reason, DateTime? OrganizedUtc);

public sealed record OrganizeRun(DateTime TimeUtc, List<OrganizeChange> Previous, List<KeyValuePair<string, int>> Counts)
{
    public int Count => Previous.Count;
}

/// <summary>A category the app changed by itself while the memo was being written.</summary>
public sealed record CategoryChange(string Id, string Title, string From, string To, List<string> Reason);

/// <summary>정리 module: runs the classifier over memos that need it, undoes a run, and applies manual choices.</summary>
public static class Organizer
{
    /// <summary>New or edited since the last 정리, not trashed, not chosen by the user, and not blank.</summary>
    public static bool NeedsOrganizing(MemoRecord memo) =>
        !memo.IsDeleted && memo.CategorySource != CategorySource.Manual && !string.IsNullOrWhiteSpace(memo.Body) &&
        (memo.OrganizedUtc is null || memo.UpdatedUtc > memo.OrganizedUtc);

    public static OrganizeRun Organize(MemoLibraryData data, DateTime nowUtc)
    {
        var previous = new List<OrganizeChange>();
        var counts = new Dictionary<string, int>();
        for (int i = 0; i < data.Memos.Count; i++)
        {
            var memo = data.Memos[i];
            if (!NeedsOrganizing(memo)) continue;
            var result = Classifier.Classify(memo.Title, memo.Body, data.Rules);
            previous.Add(new OrganizeChange(memo.Id, memo.Category, memo.CategorySource, memo.Reason, memo.OrganizedUtc));
            data.Memos[i] = memo with
            {
                Category = result.Category, Reason = result.Reason, OrganizedUtc = nowUtc,
                CategorySource = result.Category == Classifier.Unsorted ? CategorySource.None : CategorySource.Auto
            };
            counts[result.Category] = counts.GetValueOrDefault(result.Category) + 1;
        }
        return new OrganizeRun(nowUtc, previous,
            counts.OrderBy(pair => Classifier.Order(pair.Key)).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToList());
    }

    /// <summary>Shorter memos wait: a word or two says too little about the topic.</summary>
    public const int MinimumLiveLength = 6;

    /// <summary>
    /// Classifies waiting memos as they are saved. <paramref name="ids"/> limits the run to the memos
    /// just kept; null takes every waiting memo. Returns only memos whose category changed.
    /// </summary>
    public static List<CategoryChange> AutoClassify(MemoLibraryData data, IReadOnlyCollection<string>? ids, DateTime nowUtc)
    {
        var changes = new List<CategoryChange>();
        for (int i = 0; i < data.Memos.Count; i++)
        {
            var memo = data.Memos[i];
            if (!NeedsOrganizing(memo) || (ids is not null && !ids.Contains(memo.Id)) ||
                memo.Body.Trim().Length < MinimumLiveLength) continue;
            var result = Classifier.ClassifyLive(memo.Title, memo.Body, memo.Category, data.Rules);
            data.Memos[i] = memo with
            {
                Category = result.Category, Reason = result.Reason, OrganizedUtc = nowUtc,
                CategorySource = result.Category == Classifier.Unsorted ? CategorySource.None : CategorySource.Auto
            };
            if (result.Category != memo.Category)
                changes.Add(new CategoryChange(memo.Id, memo.Title, memo.Category, result.Category, result.Reason));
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
            if (memo.OrganizedUtc != run.TimeUtc || memo.CategorySource == CategorySource.Manual || memo.UpdatedUtc > run.TimeUtc) continue;            data.Memos[index] = memo with
            {
                Category = change.Category, CategorySource = change.Source, Reason = change.Reason, OrganizedUtc = change.OrganizedUtc
            };
            restored++;
        }
        return restored;
    }

    /// <summary>The user's choice: fixed against later runs, and its title words are learned.</summary>
    public static bool SetCategory(MemoLibraryData data, string id, string category, DateTime nowUtc)
    {
        if (!Classifier.AllCategories.Contains(category)) return false;
        int index = data.Memos.FindIndex(memo => memo.Id == id && !memo.IsDeleted);
        if (index < 0) return false;
        var memo = data.Memos[index];
        LearnedRules.Learn(data.Rules, memo.Title, memo.Category, category);
        data.Memos[index] = memo with
        {
            Category = category, Reason = ["직접 지정"], OrganizedUtc = nowUtc,
            // Choosing 미분류 is a choice too: automatic classification must not override it.
            CategorySource = CategorySource.Manual
        };
        return true;
    }
}
