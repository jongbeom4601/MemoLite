namespace MemoLite.Core;

/// <summary>Terms to find and an optional category filter (from the sidebar or a #주제 term).</summary>
public sealed record SearchQuery(string[] Terms, string? Category)
{
    public bool IsEmpty => Terms.Length == 0 && Category is null;
}

/// <summary>A hit: whether the title matched, the first body match, and a one-line excerpt with highlight ranges.</summary>
public sealed record SearchMatch(bool InTitle, int TextIndex, int Length, string Snippet,
    IReadOnlyList<(int Start, int Length)> Highlights, int Occurrences = 0);

public sealed record SearchHit(MemoRecord Memo, SearchMatch Match);

/// <summary>
/// 검색 module: case-insensitive search where every whitespace-separated term must appear in
/// the title or body. Title hits rank first, then more occurrences, then recent edits.
/// </summary>
public static class MemoSearch
{
    public const int SnippetWidth = 60;

    public static string[] Terms(string? query) =>
        (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Splits text into terms; "#회의" or "#할일" selects a category instead of being searched.</summary>
    public static SearchQuery Parse(string? text, string? category = null)
    {
        var terms = new List<string>();
        foreach (string term in Terms(text))
        {
            if (term.Length > 1 && term[0] == '#' && FindCategory(term[1..]) is { } found) category = found;
            else terms.Add(term);
        }
        return new SearchQuery([.. terms], category);
    }

    private static string? FindCategory(string name)
    {
        string wanted = name.Replace(" ", "");
        return Classifier.AllCategories.Concat(Classifier.Retired).FirstOrDefault(category => category.Replace(" ", "") == wanted);
    }

    public static List<SearchHit> Search(IEnumerable<MemoRecord> memos, SearchQuery query)
    {
        var hits = new List<SearchHit>();
        foreach (var memo in memos)
        {
            if (memo.IsDeleted || (query.Category is { } category && !memo.Has(category))) continue;
            if (query.Terms.Length == 0)
            {
                string preview = Preview(memo.Title, memo.Body);
                hits.Add(new SearchHit(memo, new SearchMatch(false, -1, 0, preview, [])));
            }
            else if (Match(memo.Title, memo.Body, query.Terms) is { } match) hits.Add(new SearchHit(memo, match));
        }
        return hits.OrderByDescending(hit => hit.Match.InTitle).ThenByDescending(hit => hit.Match.Occurrences)
            .ThenByDescending(hit => hit.Memo.UpdatedUtc).ToList();
    }

    public static SearchMatch? Match(string title, string text, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return null;
        bool inTitle = false;
        int first = -1, length = 0, occurrences = 0;
        foreach (string term in terms)
        {
            bool titleHit = title.Contains(term, StringComparison.OrdinalIgnoreCase);
            int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (!titleHit && at < 0) return null;
            inTitle |= titleHit;
            if (at >= 0 && (first < 0 || at < first)) { first = at; length = term.Length; }
            for (int i = at; i >= 0 && occurrences < 100; i = text.IndexOf(term, i + term.Length, StringComparison.OrdinalIgnoreCase))
                occurrences++;
        }
        string snippet = Snippet(text, Math.Max(0, first));
        return new SearchMatch(inTitle, first, length, snippet, Highlights(snippet, terms), occurrences);
    }

    /// <summary>Every occurrence of every term in <paramref name="text"/>, merged where they overlap.</summary>
    public static List<(int Start, int Length)> Highlights(string text, IReadOnlyList<string> terms)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (string term in terms)
            for (int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = text.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
                ranges.Add((at, at + term.Length));
        var merged = new List<(int Start, int Length)>();
        int start = -1, end = -1;
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (range.Start <= end) { end = Math.Max(end, range.End); continue; }
            if (start >= 0) merged.Add((start, end - start));
            (start, end) = range;
        }
        if (start >= 0) merged.Add((start, end - start));
        return merged;
    }

    /// <summary>A one-line excerpt around <paramref name="index"/> with ellipses where text was cut.</summary>
    public static string Snippet(string text, int index, int width = SnippetWidth)
    {
        index = Math.Clamp(index, 0, text.Length);
        int start = Math.Max(0, index - width / 3);
        int end = Math.Min(text.Length, start + width);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        string body = string.Join(' ', text[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (start > 0 ? "…" : "") + body + (end < text.Length ? "…" : "");
    }

    /// <summary>The body under the title line, for list previews.</summary>
    public static string Preview(string title, string text)
    {
        text = TextFiles.Normalize(text).TrimStart();
        int end = text.IndexOf('\n');
        string firstLine = (end < 0 ? text : text[..end]).Trim();
        if (firstLine == title.Trim()) text = end < 0 ? "" : text[(end + 1)..];
        return Snippet(text, 0);
    }
}
