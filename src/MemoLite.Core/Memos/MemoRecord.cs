using System.Text.Json.Serialization;

namespace MemoLite.Core;

/// <summary>How a memo got its category: not organized yet, by the classifier, or chosen by the user.</summary>
public enum CategorySource { None, Auto, Manual }

/// <summary>One memo in the library. Body uses "\n" line endings.</summary>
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
    string? SourcePath = null)
{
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
