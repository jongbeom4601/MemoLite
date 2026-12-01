using System.Text.Json.Serialization;

namespace MemoLite.Core;

/// <summary>How a memo got its category: not organized yet, by the classifier, or chosen by the user.</summary>
public enum CategorySource { None, Auto, Manual }

/// <summary>
/// One memo in the library. Body uses "\n" line endings. Category is the primary label, or 미분류;
/// Labels holds all of them and is null on memos not yet labeled by the model.
/// </summary>
public sealed record MemoRecord(
    string Id,
    string Title,
    string Body,
    string Category,
    CategorySource CategorySource,
    List<string> Reason,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    DateTime? OrganizedUtc = null,
    DateTime? DeletedUtc = null,
    string? SourcePath = null,
    List<string>? Labels = null)
{
    /// <summary>Primary first. An earlier version may have changed Category alone; then that choice counts.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> AllLabels => Labels is { Count: > 0 } labels && labels[0] == Category ? labels
        : Category == Classifier.Unsorted ? [] : [Category];

    public bool Has(string label) => label == Classifier.Unsorted ? AllLabels.Count == 0 : AllLabels.Contains(label);

    public MemoRecord WithLabels(IReadOnlyList<string> labels) =>
        this with { Category = labels.Count > 0 ? labels[0] : Classifier.Unsorted, Labels = [.. labels] };

    public bool IsDeleted => DeletedUtc is not null;
}

/// <summary>Everything kept in memos.json: the memos and the words learned from the user's corrections.</summary>
public sealed class MemoLibraryData
{
    public const int CurrentVersion = 2;
    [JsonRequired] public int Version { get; set; } = CurrentVersion;
    [JsonRequired] public List<MemoRecord> Memos { get; set; } = [];
    /// <summary>word → category → weight.</summary>
    [JsonRequired] public Dictionary<string, Dictionary<string, int>> Rules { get; set; } = [];
}

/// <summary>An open tab offered to the library. LibraryId links the tab to its memo.</summary>
public sealed record MemoDraft(string? LibraryId, string Title, string Text, string? SourcePath);
