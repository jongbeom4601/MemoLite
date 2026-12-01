using System.Text.Json;

namespace MemoLite.Core;

/// <summary>
/// 관리 module: reads and updates memos.json. Every update reads the latest file under a
/// lock shared by all windows and writes it back atomically. A damaged file throws before
/// anything is written, so it is never overwritten.
/// </summary>
public static class MemoStore
{
    public const string FileName = "memos.json";
    public const string LegacyFileName = "library.json";
    public const string LegacyBackupName = "library.v1.bak.json";
    public const int MaxTitleLength = 80;
    // A record missing a field is damaged; filling in defaults would overwrite it on the next save.
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, RespectRequiredConstructorParameters = true };
    private static readonly JsonSerializerOptions LegacyOptions = new();

    public static async Task<MemoLibraryData> LoadAsync(string directory)
    {
        if (!File.Exists(Path.Combine(directory, FileName)) && !File.Exists(Path.Combine(directory, LegacyFileName)))
            return new MemoLibraryData();
        return await UpdateAsync(directory, data => data, writeBack: false);
    }

    /// <summary><paramref name="change"/> runs on a worker thread.</summary>
    public static Task<T> UpdateAsync<T>(string directory, Func<MemoLibraryData, T> change) =>
        UpdateAsync(directory, change, writeBack: true);

    // Reading, serializing, and the durable flush must not block the UI thread.
    private static Task<T> UpdateAsync<T>(string directory, Func<MemoLibraryData, T> change, bool writeBack) => Task.Run(async () =>
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName);
        string legacy = Path.Combine(directory, LegacyFileName);
        using var gate = await AcquireAsync(path + ".lock");
        if (!File.Exists(path) && File.Exists(legacy))
        {
            // Also hold the v1 app's lock, so a memo it saves meanwhile is not lost.
            using var legacyGate = await AcquireAsync(legacy + ".lock");
            if (File.Exists(legacy))
            {
                var migrated = await MigrateAsync(directory);
                T migratedResult = change(migrated);
                await WriteAsync(path, migrated);
                // Only the file just migrated is removed; a v1 file written later is left alone.
                try { File.Delete(legacy); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return migratedResult;
            }
        }
        var data = File.Exists(path) ? Read(await File.ReadAllBytesAsync(path)) : new MemoLibraryData();
        T result = change(data);
        if (writeBack) await WriteAsync(path, data);
        return result;
    });

    /// <summary>
    /// Inserts or updates one memo per draft. Returns one id per draft, or "" for a blank
    /// draft with no memo yet. Explicit links are resolved before path matches, so two tabs
    /// never claim one memo; trashed memos are never matched.
    /// </summary>
    public static List<string> Keep(MemoLibraryData data, IReadOnlyList<MemoDraft> drafts, DateTime nowUtc)
    {
        var memos = data.Memos;
        var texts = drafts.Select(draft => TextFiles.Normalize(draft.Text)).ToArray();
        var targets = Enumerable.Repeat(-1, drafts.Count).ToArray();
        var claimed = new HashSet<int>();
        for (int i = 0; i < drafts.Count; i++)
        {
            if (drafts[i].LibraryId is not { } id) continue;
            int index = memos.FindIndex(memo => memo.Id == id && !memo.IsDeleted);
            if (index >= 0 && claimed.Add(index)) targets[i] = index;
        }
        for (int i = 0; i < drafts.Count; i++)
        {
            if (targets[i] >= 0 || drafts[i].SourcePath is not { } path) continue;
            for (int index = 0; index < memos.Count; index++)
                if (!claimed.Contains(index) && !memos[index].IsDeleted && DocumentState.SamePath(memos[index].SourcePath, path))
                { claimed.Add(index); targets[i] = index; break; }
        }

        var ids = new List<string>(drafts.Count);
        for (int i = 0; i < drafts.Count; i++)
        {
            string title = Title(drafts[i].Title);
            if (targets[i] < 0)
            {
                if (string.IsNullOrWhiteSpace(texts[i])) { ids.Add(""); continue; }
                var created = new MemoRecord(Guid.NewGuid().ToString("N"), title, texts[i], Classifier.Unsorted,
                    CategorySource.None, [], nowUtc, nowUtc, SourcePath: drafts[i].SourcePath);
                memos.Add(created);
                ids.Add(created.Id);
                continue;
            }
            var existing = memos[targets[i]];
            // An erased untitled draft keeps its last text, so the trash can bring it back.
            if (drafts[i].SourcePath is null && string.IsNullOrWhiteSpace(texts[i])) { ids.Add(existing.Id); continue; }
            // A copy opened while its file was missing has no path; keep the file association.
            string? source = drafts[i].SourcePath ?? existing.SourcePath;
            if (existing.Title != title || existing.Body != texts[i] || existing.SourcePath != source)
                memos[targets[i]] = existing with { Title = title, Body = texts[i], SourcePath = source, UpdatedUtc = nowUtc };
            ids.Add(existing.Id);
        }
        return ids;
    }

    public static bool Trash(MemoLibraryData data, string id, DateTime nowUtc) =>
        Replace(data, id, memo => memo.IsDeleted ? null : memo with { DeletedUtc = nowUtc });

    public static bool Restore(MemoLibraryData data, string id) =>
        Replace(data, id, memo => memo.IsDeleted ? memo with { DeletedUtc = null } : null);

    /// <summary>Removes a trashed memo for good. One that was restored meanwhile, in any window, is kept.</summary>
    public static bool Purge(MemoLibraryData data, string id) => data.Memos.RemoveAll(memo => memo.Id == id && memo.IsDeleted) > 0;

    private static bool Replace(MemoLibraryData data, string id, Func<MemoRecord, MemoRecord?> change)
    {
        int index = data.Memos.FindIndex(memo => memo.Id == id);
        if (index < 0 || change(data.Memos[index]) is not { } updated) return false;
        data.Memos[index] = updated;
        return true;
    }

    public static string Title(string title)
    {
        title = title.Trim();
        if (title.Length == 0) return DocumentState.UntitledName;
        if (title.Length <= MaxTitleLength) return title;
        int end = MaxTitleLength;
        if (char.IsHighSurrogate(title[end - 1])) end--;
        return title[..end] + "…";
    }

    private static MemoLibraryData Read(byte[] data)
    {
        MemoLibraryData? library;
        try { library = JsonSerializer.Deserialize<MemoLibraryData>(data, JsonOptions); }
        catch (JsonException error) { throw Damaged(error); }
        if (library is null || library.Version != MemoLibraryData.CurrentVersion || library.Memos is null || library.Rules is null ||
            library.Memos.Any(memo => memo is null || string.IsNullOrWhiteSpace(memo.Id) || memo.Title is null ||
                memo.Body is null || string.IsNullOrWhiteSpace(memo.Category) || memo.Reason is null ||
                !Enum.IsDefined(memo.CategorySource) || memo.Labels?.Any(string.IsNullOrWhiteSpace) == true ||
                (memo.SourcePath is not null && !Path.IsPathFullyQualified(memo.SourcePath))) ||
            library.Rules.Values.Any(weights => weights is null))
            throw Damaged(null);
        return library;
    }

    private static InvalidDataException Damaged(Exception? inner) =>
        new("메모 보관함 기록을 읽을 수 없습니다. 원본 기록은 그대로 보관했습니다.", inner);

    private sealed record LegacyMemo(string Id, string Title, string Text, string Category, string? SourcePath, DateTime UpdatedUtc);
    private sealed record LegacySnapshot(List<LegacyMemo> Memos, int Version = 1);

    /// <summary>Converts the v1 library.json, keeps it as a backup, and marks memos with retired topics for re-organizing.</summary>
    private static async Task<MemoLibraryData> MigrateAsync(string directory)
    {
        string legacy = Path.Combine(directory, LegacyFileName);
        LegacySnapshot? old;
        try { old = JsonSerializer.Deserialize<LegacySnapshot>(await File.ReadAllBytesAsync(legacy), LegacyOptions); }
        catch (JsonException error) { throw Damaged(error); }
        if (old is null || old.Version != 1 || old.Memos is null || old.Memos.Any(memo => memo is null || memo.Id is null || memo.Text is null))
            throw Damaged(null);
        var data = new MemoLibraryData();
        foreach (var memo in old.Memos)
        {
            bool kept = Classifier.Categories.Contains(memo.Category);
            data.Memos.Add(new MemoRecord(memo.Id, Title(memo.Title ?? ""), TextFiles.Normalize(memo.Text),
                kept ? memo.Category : Classifier.Unsorted, kept ? CategorySource.Auto : CategorySource.None, [],
                memo.UpdatedUtc, memo.UpdatedUtc, kept ? memo.UpdatedUtc : null,
                SourcePath: memo.SourcePath is { } path && Path.IsPathFullyQualified(path) ? path : null));
        }
        File.Copy(legacy, Path.Combine(directory, LegacyBackupName), overwrite: true);
        return data;
    }

    private static async Task WriteAsync(string path, MemoLibraryData data)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<FileStream> AcquireAsync(string lockPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { await Task.Delay(100); }
        }
    }
}
