using MemoLite.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MemoLite;

/// <summary>
/// Memos behind the window: tabs are kept and classified as the user pauses typing, memos open
/// in a reusable preview tab, and categories, trash, and learned words are changed here.
/// </summary>
public sealed partial class MainWindow
{
    private string libraryDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MemoLite", "library");
    private MemoLibraryData libraryData = new();
    private bool libraryReady;
    private readonly SemaphoreSlim libraryGate = new(1, 1);
    private readonly Dictionary<EditorDocument, KeptState> keptStates = [];
    private sealed record KeptState(string Text, string Title, string? Path);

    private static readonly TimeSpan keepDelay = TimeSpan.FromSeconds(1);
    private TimeSpan keepRetryDelay = TimeSpan.FromSeconds(5);
    private readonly DispatcherTimer keepTimer = new() { Interval = keepDelay };
    private bool keepFailureShown;
    private bool keepRunning;
    private DateTime? lastKept;

    private void InitializeLibrary()
    {
        keepTimer.Tick += async (_, _) => { keepTimer.Stop(); await KeepNowAsync(); };
        Closed += (_, _) => keepTimer.Stop();
        InitializeSidebar();
    }

    // ── Keeping tabs in the library ─────────────────────────────────────

    private async Task LoadLibraryAsync()
    {
        try
        {
            libraryData = await MemoStore.LoadAsync(libraryDirectory);
            libraryReady = true;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            libraryReady = false;
            ShowNotice("메모 보관함 기록을 읽지 못했어요. 기록 파일은 그대로 두었고, 이번 실행에서는 자동 보관을 멈춥니다.");
        }
        foreach (var doc in documents.Values)
            if (doc.State.LibraryId is { } id && libraryData.Memos.FirstOrDefault(memo => memo.Id == id) is { IsDeleted: false } memo &&
                memo.Body == doc.State.Text)
                keptStates[doc] = new KeptState(doc.State.Text, MemoStore.Title(doc.State.DisplayName), doc.State.Path);
        if (libraryReady && libraryData.Memos.Any(Organizer.NeedsOrganizing))
        {
            // Memos from an earlier version, or kept while the app was closing, are classified quietly.
            try { await LibraryUpdateAsync(data => Organizer.AutoClassify(data, null, DateTime.UtcNow)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        RefreshMemoViews();
        ScheduleKeep();
    }

    private void OnDocumentEdited(EditorDocument doc)
    {
        ScheduleKeep();
        ScheduleSearchRefresh();
    }

    private void ScheduleKeep()
    {
        if (!libraryReady) return;
        keepTimer.Stop();
        keepTimer.Interval = keepDelay;
        keepTimer.Start();
        UpdateMemoStatus();
    }

    private void ScheduleSearchRefresh()
    {
        if (!searchActive) return;
        searchTimer.Stop();
        searchTimer.Start();
    }

    private IEnumerable<EditorDocument> OrderedDocuments() =>
        Tabs.TabItems.OfType<TabViewItem>().Select(tab => documents.GetValueOrDefault(tab)).OfType<EditorDocument>();

    private bool NeedsKeep(EditorDocument doc)
    {
        if (doc.State.LibraryId is null) return !string.IsNullOrWhiteSpace(doc.State.Text);
        return !keptStates.TryGetValue(doc, out var kept) || kept.Text != doc.State.Text ||
               kept.Title != MemoStore.Title(doc.State.DisplayName) || kept.Path != doc.State.Path;
    }

    /// <summary>
    /// Runs one library change under this window's gate and the cross-window file lock.
    /// <paramref name="change"/> runs on a worker thread and must not touch the window.
    /// </summary>
    private async Task<T> LibraryUpdateAsync<T>(Func<MemoLibraryData, T> change)
    {
        await libraryGate.WaitAsync();
        try { return await GatedUpdateAsync(change); }
        finally { libraryGate.Release(); }
    }

    private async Task<T> GatedUpdateAsync<T>(Func<MemoLibraryData, T> change)
    {
        var (result, snapshot) = await MemoStore.UpdateAsync(libraryDirectory, data => (change(data), Copy(data)));
        libraryData = snapshot;
        return result;
    }

    private static MemoLibraryData Copy(MemoLibraryData data) => new()
    {
        Memos = [.. data.Memos],
        Rules = data.Rules.ToDictionary(pair => pair.Key, pair => new Dictionary<string, int>(pair.Value))
    };

    private List<(EditorDocument Doc, MemoDraft Draft)> PendingDrafts(IEnumerable<EditorDocument>? only = null) =>
        (only ?? OrderedDocuments()).Where(doc => documents.ContainsKey(doc.Tab) && NeedsKeep(doc))
            .Select(doc => (doc, new MemoDraft(doc.State.LibraryId, doc.State.DisplayName, doc.State.Text, doc.State.Path)))
            .ToList();

    private void ApplyKept(List<(EditorDocument Doc, MemoDraft Draft)> pending, List<string> ids)
    {
        for (int i = 0; i < pending.Count; i++)
        {
            if (ids[i].Length == 0) continue;
            var (doc, draft) = pending[i];
            // Recovery must know the link too, or it would keep the same draft a second time.
            if (doc.State.LibraryId != ids[i]) ScheduleSessionSave();
            doc.State.MarkKeptInLibrary(ids[i], draft.Text);
            keptStates[doc] = new KeptState(draft.Text, MemoStore.Title(draft.Title), draft.SourcePath);
            if (documents.ContainsKey(doc.Tab)) UpdateHeader(doc);
        }
    }

    /// <summary>
    /// Writes changed tabs to the library and classifies those memos in the same step.
    /// Failures leave the tab text and its save prompt untouched.
    /// </summary>
    private async Task KeepNowAsync(IEnumerable<EditorDocument>? only = null)
    {
        if (!libraryReady) return;
        List<LabelChange> changes;
        // Drafts are captured inside the gate: an earlier save may just have given a tab its memo id.
        await libraryGate.WaitAsync();
        try
        {
            foreach (var doc in (only ?? documents.Values).Where(doc => documents.ContainsKey(doc.Tab)).ToList())
            {
                doc.State.Text = TextFiles.Normalize(doc.Editor.Text);
                PinIfEdited(doc);
            }
            var pending = PendingDrafts(only);
            if (pending.Count == 0)
            {
                if (only is null) keepFailureShown = false;
                return;
            }
            keepRunning = true;
            UpdateMemoStatus();
            List<string> ids;
            (ids, changes) = await GatedUpdateAsync(data =>
            {
                var now = DateTime.UtcNow;
                var kept = MemoStore.Keep(data, pending.Select(item => item.Draft).ToList(), now);
                return (kept, Organizer.AutoClassify(data, kept.Where(id => id.Length > 0).ToHashSet(), now));
            });
            ApplyKept(pending, ids);
            lastKept = DateTime.Now;
            keepFailureShown = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!keepFailureShown) ShowNotice("메모를 보관함에 저장하지 못했어요. 탭의 내용은 그대로 있으니 잠시 후 다시 시도합니다.");
            keepFailureShown = true;
            keepTimer.Stop();
            keepTimer.Interval = keepRetryDelay;
            keepTimer.Start();
            return;
        }
        finally { keepRunning = false; libraryGate.Release(); UpdateMemoStatus(); }
        // The first labels only fill the tab badge; a later change is announced with undo.
        if (changes.LastOrDefault(change => change.From.Count > 0) is { } moved) AnnounceChange(moved);
        RefreshMemoViews();
    }

    /// <summary>"회의 · 할 일", or 미분류 for a memo without labels.</summary>
    private static string LabelText(IReadOnlyList<string> labels) => labels.Count > 0 ? string.Join(" · ", labels) : Classifier.Unsorted;

    private void AnnounceChange(LabelChange change)
    {
        freshMemoId = change.Id;
        string reason = change.To.Count > 0 ? $" · 근거: {string.Join(" / ", change.Reason)}" : "";
        ShowToast($"{LabelText(change.From)} → {LabelText(change.To)}(으)로 분류했어요{reason}", change.To.FirstOrDefault() ?? Classifier.Unsorted,
            () => SetLabelsAsync(change.Id, change.From, keepOrder: true));
    }

    /// <summary>Redraws everything that shows memos: list, rail, tab badges, and the status bar.</summary>
    private void RefreshMemoViews()
    {
        foreach (var doc in documents.Values) UpdateHeader(doc);
        RenderSidebar();
        UpdateMemoStatus();
    }

    /// <summary>A kept untitled memo whose text was erased goes to the trash when its tab closes.</summary>
    private async Task TrashIfEmptiedAsync(EditorDocument doc)
    {
        if (!libraryReady || doc.State.Path is not null || doc.State.LibraryId is not { } id || !string.IsNullOrWhiteSpace(doc.State.Text)) return;
        try { await LibraryUpdateAsync(data => MemoStore.Trash(data, id, DateTime.UtcNow)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        RenderSidebar();
    }

    // ── Categories ──────────────────────────────────────────────────────

    /// <summary>The user's choice: fixed against automatic classification, and its title words are learned.</summary>
    private Task SetLabelsAsync(string memoId, IReadOnlyList<string> labels, bool keepOrder = false) =>
        ChooseLabelsAsync(memoId, data => Organizer.SetLabels(data, memoId, labels, DateTime.UtcNow, keepOrder));

    /// <summary>Changes only this label, on the newest record, so labels changed meanwhile elsewhere are kept.</summary>
    private Task SetLabelAsync(string memoId, string label, bool on) =>
        ChooseLabelsAsync(memoId, data => Organizer.SetLabel(data, memoId, label, on, DateTime.UtcNow));

    private async Task ChooseLabelsAsync(string memoId, Func<MemoLibraryData, bool> choose)
    {
        await KeepNowAsync();
        if (await LibraryUpdateAsync(choose) && FindMemo(memoId) is { } memo)
            ShowToast($"{LabelText(memo.AllLabels)}(으)로 고정했어요. 제목 단어를 다음 분류에 반영해요.", memo.Category);
        RefreshMemoViews();
    }

    private void FillCategoryMenu(IList<MenuFlyoutItemBase> items, MemoRecord? memo)
    {
        items.Clear();
        foreach (string category in Classifier.Categories.Concat(Classifier.Retired.Where(label => memo?.Has(label) == true)))
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = category, IsChecked = memo?.Has(category) == true, IsEnabled = memo is not null,
                Icon = new FontIcon { Glyph = CategoryLetter(category), FontFamily = new("Malgun Gothic"), FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = CategoryBrush(category) }
            };
            // What the user saw checked decides the request, not what the label has become since.
            bool on = !item.IsChecked;
            if (memo is not null) item.Click += async (_, _) => await RunAsync(() => SetLabelAsync(memo.Id, category, on));
            items.Add(item);
        }
        items.Add(new MenuFlyoutSeparator());
        // An unlabeled memo can be fixed as it is, so that it is not labeled later.
        var clear = MenuItem(memo?.AllLabels.Count == 0 ? "미분류로 고정" : "모두 떼기 (미분류)", "", () => memo is null ? Task.CompletedTask : SetLabelsAsync(memo.Id, []));
        clear.IsEnabled = memo is not null && (memo.AllLabels.Count > 0 || memo.CategorySource != CategorySource.Manual);
        items.Add(clear);
    }

    private MemoRecord? MemoOf(EditorDocument doc) => doc.State.LibraryId is { } id ? FindMemo(id) : null;

    private MemoRecord? FindMemo(string id) => libraryData.Memos.FirstOrDefault(memo => memo.Id == id && !memo.IsDeleted);

    private static string SourceLabel(MemoRecord memo) => memo.CategorySource == CategorySource.Manual ? "직접 지정" : "자동 분류";

    /// <summary>F-007: the category and the clues behind it, next to the open memo.</summary>
    private string TabToolTip(EditorDocument doc, string title, MemoRecord? memo)
    {
        var lines = new List<string> { title };
        if (memo is { OrganizedUtc: not null })
        {
            lines.Add($"{LabelText(memo.AllLabels)} · {SourceLabel(memo)}");
            if (memo.CategorySource != CategorySource.Manual && memo.Reason.Count > 0) lines.Add("근거: " + string.Join("\n", memo.Reason));
        }
        if (doc.State.Path is { } path) lines.Add(path);
        if (doc.Preview) lines.Add("미리보기 · 두 번 누르거나 고치면 고정돼요");
        return string.Join("\n", lines);
    }

    private MenuFlyout CreateTabMenu(EditorDocument doc)
    {
        var flyout = new MenuFlyout();
        flyout.Opening += (_, _) =>
        {
            flyout.Items.Clear();
            var move = new MenuFlyoutSubItem { Text = "분류 변경", Icon = new SymbolIcon(Symbol.Tag), IsEnabled = MemoOf(doc) is not null };
            FillCategoryMenu(move.Items, MemoOf(doc));
            flyout.Items.Add(move);
            if (doc.Preview)
            {
                var pin = new MenuFlyoutItem { Text = "탭 고정", Icon = new SymbolIcon(Symbol.Pin) };
                pin.Click += (_, _) => Pin(doc);
                flyout.Items.Add(pin);
            }
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(MenuItem("탭 닫기", "Ctrl+W", async () => { if (documents.ContainsKey(doc.Tab)) await CloseDocumentAsync(doc); }));
        };
        return flyout;
    }

    // ── Preview tab ─────────────────────────────────────────────────────

    private void Pin(EditorDocument doc)
    {
        if (!doc.Preview) return;
        doc.Preview = false;
        UpdateHeader(doc);
    }

    private void PinIfEdited(EditorDocument doc)
    {
        if (doc.Preview && doc.State.Text != doc.OpenedText) Pin(doc);
    }

    /// <summary>
    /// Opens a document where an untouched preview tab, or the untouched blank tab, already is.
    /// Only an unedited tab is ever replaced, so nothing the user typed can be lost.
    /// </summary>
    private EditorDocument OpenInPlace(bool preview, Func<int?, EditorDocument> create)
    {
        var replaced = (preview ? documents.Values.FirstOrDefault(doc => doc.Preview && !doc.State.IsDirty &&
            TextFiles.Normalize(doc.Editor.Text) == doc.OpenedText) : null) ?? ReplaceableBlank();
        int? index = replaced is null ? null : Tabs.TabItems.IndexOf(replaced.Tab);
        var opened = create(index);
        if (replaced is not null) RemoveDocument(replaced);
        return opened;
    }

    // ── Opening, trash ──────────────────────────────────────────────────

    private async Task OpenMemoAsync(MemoRecord memo, string[]? terms = null, bool pin = false)
    {
        var doc = documents.Values.FirstOrDefault(open => open.State.LibraryId == memo.Id);
        string? path = memo.SourcePath;
        bool useFile = doc is null && path is not null && File.Exists(path);
        // A tab that has the file open for another memo stays linked to that memo.
        if (useFile && documents.Values.Any(open => DocumentState.SamePath(open.State.Path, path) && open.State.LibraryId is not null)) useFile = false;
        string? keptText = null;
        if (useFile)
        {
            try
            {
                var file = await TextFiles.ReadAsync(path!);
                if (TextFiles.Normalize(file.Text) != memo.Body)
                {
                    // The memo has text its file does not. Opening the file would replace it at the next keep,
                    // so the kept text opens as an unsaved change, unless the file was changed afterwards.
                    if (File.GetLastWriteTimeUtc(path!) <= memo.UpdatedUtc) keptText = memo.Body;
                    else
                    {
                        var choice = await ConfirmAsync("파일 변경 확인",
                            $"'{memo.Title}'의 파일이 메모를 보관한 뒤에 바뀌었습니다. 어느 내용을 열까요?\n\n파일 내용을 열면 보관된 내용이 파일 내용으로 바뀝니다.",
                            "보관된 내용", "파일 내용");
                        if (choice == ContentDialogResult.None) return;
                        if (choice == ContentDialogResult.Primary) keptText = memo.Body;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { useFile = false; }
        }
        if (useFile)
        {
            // A tab with unsaved text is never a preview that the next click replaces.
            if (keptText is not null) pin = true;
            doc = await OpenFileAsync(path!, preview: !pin, keptText);
            if (doc is null) return;
            doc.State.LibraryId = memo.Id;
            if (keptText is not null)
            {
                keptStates[doc] = new KeptState(keptText, MemoStore.Title(doc.State.DisplayName), doc.State.Path);
                ShowNotice("보관된 내용이 파일과 달라서 보관된 내용을 열었어요. Ctrl+S를 누르면 파일에 저장돼요.");
            }
        }
        else if (doc is null)
        {
            doc = OpenInPlace(!pin, index => NewDocument(restoredState: DocumentState.FromLibrary(memo.Id, memo.Body), index: index, preview: !pin));
            keptStates[doc] = new KeptState(doc.State.Text, MemoStore.Title(doc.State.DisplayName), null);
        }
        if (doc is not null)
        {
            if (pin) Pin(doc);
            UpdateHeader(doc);
            ShowDocument(doc, terms);
        }
        ScheduleSessionSave();
    }

    private void ShowDocument(EditorDocument doc, string[]? terms)
    {
        Tabs.SelectedItem = doc.Tab;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Active != doc || dialogOpen) return;
            if (terms is { Length: > 0 } && MemoSearch.Match(doc.State.DisplayName, doc.State.Text, terms) is { TextIndex: >= 0 } match)
            {
                string raw = doc.Editor.Text;
                int start = TextFiles.OriginalOffset(raw, match.TextIndex);
                int end = TextFiles.OriginalOffset(raw, match.TextIndex + match.Length);
                doc.Editor.Select(start, end - start);
            }
            doc.Editor.Focus(FocusState.Programmatic);
        });
    }

    private async Task TrashMemoAsync(MemoRecord memo)
    {
        // Close the tab first so its latest text is kept; a file tab may still ask to save the file.
        if (documents.Values.FirstOrDefault(doc => doc.State.LibraryId == memo.Id) is { } open && !await CloseDocumentAsync(open)) return;
        await LibraryUpdateAsync(data => MemoStore.Trash(data, memo.Id, DateTime.UtcNow));
        ShowNotice($"'{memo.Title}'을(를) 휴지통으로 옮겼어요. 휴지통에서 복원할 수 있어요.");
        RenderSidebar();
    }

    private async Task RestoreMemoAsync(MemoRecord memo)
    {
        await LibraryUpdateAsync(data => MemoStore.Restore(data, memo.Id));
        ShowNotice($"'{memo.Title}'을(를) 복원했어요.");
        RenderSidebar();
    }

    private async Task PurgeMemoAsync(MemoRecord memo)
    {
        if (await ConfirmAsync("영구 삭제", $"'{memo.Title}'을(를) 영구 삭제할까요?\n이 작업은 되돌릴 수 없습니다.", "영구 삭제")
            != ContentDialogResult.Primary) return;
        if (!await LibraryUpdateAsync(data => MemoStore.Purge(data, memo.Id)))
            ShowNotice("이미 복원되었거나 삭제된 메모라서 지우지 않았어요.");
        RenderSidebar();
    }

    private async Task ShowLearnedRulesAsync()
    {
        if (libraryReady)
        {
            await libraryGate.WaitAsync();
            try { libraryData = await MemoStore.LoadAsync(libraryDirectory); }
            finally { libraryGate.Release(); }
        }
        var list = new StackPanel { Spacing = 4, MinWidth = 320 };
        void Empty() => list.Children.Add(new TextBlock
        {
            Text = "아직 학습한 규칙이 없어요.\n메모의 분류를 직접 바꾸면 그 제목의 단어를 학습해서 다음 정리에 반영해요.",
            TextWrapping = TextWrapping.Wrap
        });
        foreach (var (word, weights) in libraryData.Rules.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = $"'{word}' → " + string.Join(", ", weights.OrderByDescending(pair => pair.Value).Select(pair => pair.Value < 0 ? $"{pair.Key} 아님 ×{-pair.Value}" : $"{pair.Key} ×{pair.Value}")),
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
            var remove = new Button { Content = "지우기", Padding = new Thickness(8, 2, 8, 2) };
            remove.Click += async (_, _) =>
            {
                try
                {
                    await LibraryUpdateAsync(data => LearnedRules.Forget(data.Rules, word));
                    list.Children.Remove(row);
                    if (list.Children.Count == 0) Empty();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            list.Children.Add(row);
        }
        if (list.Children.Count == 0) Empty();
        dialogOpen = true;
        try
        {
            await new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "학습된 분류 규칙", CloseButtonText = "닫기",
                Content = new ScrollViewer { Content = list, MaxHeight = 360 }
            }.ShowAsync();
        }
        finally { dialogOpen = false; }
    }
}
