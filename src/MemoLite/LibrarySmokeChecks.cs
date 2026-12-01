#if DEBUG
using MemoLite.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MemoLite;

/// <summary>
/// Drives the memo library in the real window against a temporary library folder:
/// keep and classify → undo → manual category → rail → search → preview tab → calendar → collapse → trash.
/// </summary>
public sealed partial class MainWindow
{
    private async Task RunLibraryTestsAsync(string reportPath)
    {
        var results = new List<string>();
        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportPath))!, $"library-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        libraryDirectory = Path.Combine(directory, "library");
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            results.Add($"PASS {name}");
        }
        // WinUI raises TextChanged asynchronously, later still for a tab that has just been opened.
        async Task WaitForEditAsync(EditorDocument doc)
        {
            for (int i = 0; i < 30 && doc.State.Text != TextFiles.Normalize(doc.Editor.Text); i++) await Task.Delay(50);
            if (doc.State.Text != TextFiles.Normalize(doc.Editor.Text)) throw new TimeoutException("The document state did not receive TextChanged.");
        }
        MemoRecord Memo(EditorDocument doc) => libraryData.Memos.Single(memo => memo.Id == doc.State.LibraryId);
        try
        {
            await Task.Delay(200);
            await LoadLibraryAsync();
            Check(libraryReady && libraryData.Memos.Count == 0 && EmptyState.Visibility == Visibility.Visible,
                "Empty library loads with an empty-state message");

            var meeting = Active!;
            meeting.Editor.Text = "주간 운영회의\r\n참석: 김 팀장\r\n안건: 배포 일정";
            await WaitForEditAsync(meeting);
            UpdateMemoStatus();
            Check(SaveStatus.Text == "저장 중…", $"Status shows a pending save ({SaveStatus.Text})");
            await KeepNowAsync();
            Check(libraryData.Memos.Count == 1 && meeting.State.LibraryId is not null && !meeting.State.IsDirty && rows.Count == 1,
                "F-001 typing keeps the memo, lists it, and clears the untitled save marker");
            Check(Memo(meeting).Category == "회의" && ((TextBlock)meeting.Badge.Child).Text == "회" && Toast.Visibility == Visibility.Collapsed,
                "F-005/F-006 saving classifies the memo and only its tab badge shows the first result");
            Check(SaveStatus.Text.StartsWith("자동 저장됨") && CategoryStatus.Text == "자동 분류됨 · 회의",
                $"Status bar reports the save and the category ({SaveStatus.Text} / {CategoryStatus.Text})");
            Check(ToolTipService.GetToolTip(meeting.Tab) is string tip && tip.Contains("회의 · 자동 분류") && tip.Contains("근거:"),
                "F-007 the tab tooltip shows the category and its clues");

            meeting.Editor.Text += "\r\n[ ] 보고서 제출";
            await WaitForEditAsync(meeting);
            await KeepNowAsync();
            Check(Memo(meeting).AllLabels.SequenceEqual(["회의", "할 일"]) && ToastText.Text.StartsWith("회의 → 회의 · 할 일") &&
                CategoryStatus.Text == "자동 분류됨 · 회의 · 할 일" && ((TextBlock)meeting.Badge.Child).Text == "회",
                $"A todo line adds a second label and keeps the primary one ({ToastText.Text} / {CategoryStatus.Text})");
            Navigate("할 일");
            Root.UpdateLayout();
            Check(rows.Count == 1 && MemoList.ContainerFromItem(rows[0]) is ListViewItem shared && Descendants<Microsoft.UI.Xaml.Shapes.Ellipse>(shared).Count() == 1,
                "The memo is also listed under its second label, with a dot for it");
            Navigate(AllFilter);
            var labelMenu = new List<MenuFlyoutItemBase>();
            FillCategoryMenu(labelMenu, Memo(meeting));
            Check(labelMenu.OfType<ToggleMenuFlyoutItem>().Select(item => (item.Text, item.IsChecked)).SequenceEqual(
                [("회의", true), ("할 일", true), ("일정", false), ("장애 대응", false)]), "The menu checks every label of the memo");
            HideToast();

            var todo = NewDocument();
            todo.Editor.Text = "주간 회의\r\n안건: 정산";
            await WaitForEditAsync(todo);
            await KeepNowAsync();
            todo.Editor.Text = "오늘 할 일\r\n[ ] 보고서 제출\r\n[ ] 견적 요청 처리";
            await WaitForEditAsync(todo);
            await KeepNowAsync();
            Check(Memo(todo).Category == "할 일" && Toast.Visibility == Visibility.Visible && ToastText.Text.StartsWith("회의 → 할 일") &&
                rows.Single(row => row.Id == todo.State.LibraryId).Fresh, $"A clear change is announced with its clues ({ToastText.Text})");
            await toastUndo!();
            Check(Memo(todo) is { Category: "회의", CategorySource: CategorySource.Manual }, "Undo restores the category and fixes it");
            await SetLabelsAsync(todo.State.LibraryId!, ["할 일", "일정"]);
            todo.Editor.Text += "\r\n회의 회의록 안건 참석 논의";
            await WaitForEditAsync(todo);
            await KeepNowAsync();
            Check(Memo(todo) is { Category: "할 일", CategorySource: CategorySource.Manual } && CategoryStatus.Text == "직접 분류 · 할 일 · 일정" &&
                libraryData.Rules.ContainsKey("오늘"), $"Chosen labels are learned and never overridden ({CategoryStatus.Text})");

            Navigate("회의");
            Check(rows.Count == 1 && rows[0].Title == "주간 운영회의" && ListTitle.Text == "회의" && railButtons.ContainsKey("회의"), "The rail filters the list");
            Root.UpdateLayout();
            var line = MemoList.ContainerFromItem(rows[0]) as ListViewItem;
            Check(line is not null && Descendants<TextBlock>(line).Any(text => text.Text == "주간 운영회의") && line.ActualHeight is > 34 and < 46,
                $"A memo is one line high ({line?.ActualHeight})");
            Navigate(AllFilter);

            SearchBox.Text = "보고서";
            RenderSidebar();
            Check(searchActive && rows.Count == 2 && ListTitle.Text == "검색 결과" && rows[0].Marked && rows[0].Snippet!.Contains("보고서"),
                "F-008 search lists matching memos with a snippet");
            SelectResult(1);
            Check(!rows[0].Marked && rows[1].Marked, "Arrow keys move the selected result");
            SearchBox.Text = "#할일";
            RenderSidebar();
            Check(rows.Count == 2, "#category search finds every memo with the label");
            SearchBox.Text = "";
            RenderSidebar();
            Check(!searchActive && rows.Count == 2, "Clearing search returns to the list");

            confirmForTest = _ => throw new InvalidOperationException("Closing a kept memo asked to save");
            todo.Editor.Text += "\r\n추가 줄";
            await WaitForEditAsync(todo);
            Check(await CloseDocumentAsync(todo), "A kept untitled memo closes without a save prompt");
            var todoMemo = libraryData.Memos.Single(memo => memo.Body.Contains("추가 줄"));
            Check(await CloseDocumentAsync(meeting), "The second memo closes too");
            var meetingMemo = libraryData.Memos.Single(memo => memo.Id != todoMemo.Id);

            await OpenMemoAsync(todoMemo);
            var preview = Active!;
            Check(preview.Preview && preview.State.LibraryId == todoMemo.Id && preview.Editor.Text.Contains("추가 줄") && documents.Count == 1 &&
                preview.Caption.FontStyle == Windows.UI.Text.FontStyle.Italic, "F-002/F-004 one click opens the full text in a preview tab in place of the blank tab");
            await Task.Delay(150);
            Root.UpdateLayout();
            UpdateMemoStatus();
            Check(!NeedsKeep(preview) && SaveStatus.Text.StartsWith("자동 저장됨"), $"Opening a memo does not save it again ({SaveStatus.Text})");
            await OpenMemoAsync(meetingMemo);
            Check(documents.Count == 1 && Active!.Preview && Active.State.LibraryId == meetingMemo.Id, "The next memo reuses the preview tab");
            Active!.Editor.Text += "\r\n고침";
            for (int i = 0; i < 30 && Active!.Preview; i++) await Task.Delay(50);
            Check(!Active.Preview && Active.Caption.FontStyle == Windows.UI.Text.FontStyle.Normal, "Editing pins the preview tab");
            await OpenMemoAsync(todoMemo);
            Check(documents.Count == 2, "A pinned tab is never replaced");
            await OpenMemoAsync(todoMemo, pin: true);
            Check(documents.Count == 2 && !Active!.Preview, "Opening again pins the tab");
            Check(documents.Keys.All(tab => Math.Abs(tab.MaxWidth - TabWidth()) < 0.01), "Tabs keep equal widths after a preview tab is replaced");
            await KeepNowAsync();

            Navigate(CalendarFilter);
            Root.UpdateLayout();
            var cells = CalendarGrid.Children.OfType<Button>().ToList();
            Check(CalendarPanel.Visibility == Visibility.Visible && cells.Count == 42 && rows.Count == 2 && ListSummary.Text == "작성한 메모 2개",
                "The calendar shows today's memos");
            Check(cells.Any(cell => Descendants<TextBlock>(cell).Select(text => text.Text).SequenceEqual([DateTime.Today.Day.ToString(), "2"])),
                "Today's cell carries the memo count");
            string month = CalendarTitle.Text;
            MoveCalendar(-1);
            Check(CalendarTitle.Text != month && rows.Count == 2, "Changing the month keeps the chosen day's list");
            PickDay(DateOnly.FromDateTime(DateTime.Today).AddDays(-40));
            Check(rows.Count == 0 && EmptyState.Visibility == Visibility.Visible, "A day without memos says so");
            Navigate(AllFilter);
            Check(CalendarPanel.Visibility == Visibility.Collapsed, "Leaving the calendar restores the list");

            Check(CaptionButtons.ActualHeight == 0 || Math.Abs(CaptionButtons.ActualHeight - 39) < 0.5, $"Caption buttons end at the title bar line ({CaptionButtons.ActualHeight})");
            void Press(Button button) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)
                new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button)).Invoke();
            Press(MaximizeButton);
            await Task.Delay(300);
            bool grew = IsMaximized && MaximizeGlyph.Glyph == "\uE923";
            Press(MaximizeButton);
            await Task.Delay(300);
            Check(grew && !IsMaximized && MaximizeGlyph.Glyph == "\uE922", "The maximize button maximizes and restores the window");
            SetListWidth(360);
            Root.UpdateLayout();
            Check(Math.Abs(ListPane.ActualWidth - 359) < 1.5 && CaptureSession().SidebarWidth == 360, "The list pane can be widened and the width is saved");
            SetListWidth(10);
            Check(ListColumn.Width.Value == MinimumListWidth, "The list pane stops at its minimum width");
            SetListWidth(ListWidth);
            SetSidebarCollapsed(true);
            Root.UpdateLayout();
            Check(ListColumn.ActualWidth == 0 && ListPane.Visibility == Visibility.Collapsed && RailTop.ActualWidth > 40 && SearchFrame.Visibility == Visibility.Collapsed, "Collapsing hides the list and keeps the rail");
            FocusSearch();
            bool moving = listMotion is not null && ListColumn.Width.Value < ListWidth;
            for (int i = 0; i < 40 && listMotion is not null; i++) await Task.Delay(25);
            Check(moving || !systemSettings.AnimationsEnabled, "Opening the list pane is animated");
            Check(listMotion is null && double.IsNaN(ListPane.Width), "The list pane settles after its animation");
            Check(!sidebarCollapsed && ListColumn.Width.Value == ListWidth && SearchFrame.Visibility == Visibility.Visible, "Ctrl+F reopens the list for searching");

            await TrashMemoAsync(todoMemo);
            Check(libraryData.Memos.Single(memo => memo.Id == todoMemo.Id).IsDeleted &&
                documents.Values.All(doc => doc.State.LibraryId != todoMemo.Id), "F-003 trash removes the memo from the list and closes its tab");
            Navigate(TrashFilter);
            Check(rows.Count == 1 && rows[0].Deleted, "Trash lists the deleted memo");
            await RestoreMemoAsync(todoMemo);
            Check(!libraryData.Memos.Single(memo => memo.Id == todoMemo.Id).IsDeleted, "Restore brings the memo back");
            Navigate(AllFilter);

            // Saving: nothing is lost, duplicated, or left unsaved.
            foreach (var doc in documents.Values.ToArray()) await CloseDocumentAsync(doc);
            string file = Path.Combine(directory, "메모 파일.txt");
            await Task.Delay(300); // Let the replacement tab load.
            var fileDoc = Active!;
            fileDoc.Editor.Text = "파일 첫 줄";
            await WaitForEditAsync(fileDoc);
            await KeepNowAsync();
            Check(await WriteDocumentAsync(fileDoc, file) && Memo(fileDoc).SourcePath == file && Memo(fileDoc).Title == "메모 파일.txt",
                "Save As records the new path and title in the library at once");
            string fileId = fileDoc.State.LibraryId!;
            fileDoc.Editor.Text = "파일 첫 줄\r\n파일에는 저장하지 않은 줄";
            await WaitForEditAsync(fileDoc);
            confirmForTest = _ => ContentDialogResult.Secondary;
            Check(await CloseDocumentAsync(fileDoc), "The file tab closes without saving the file");
            confirmForTest = _ => throw new InvalidOperationException("Unexpected question");
            await OpenMemoAsync(libraryData.Memos.Single(memo => memo.Id == fileId));
            Check(Active!.State is { IsDirty: true, SavedText: "파일 첫 줄" } && Active.State.Path == file && Active.Editor.Text.Contains("저장하지 않은 줄") && !Active.Preview,
                "Reopening a file memo shows its kept text as an unsaved change");
            await KeepNowAsync();
            Check(Memo(Active).Body.EndsWith("저장하지 않은 줄") && (await TextFiles.ReadAsync(file)).Text == "파일 첫 줄", "Reopening changes neither the library nor the file");
            confirmForTest = _ => ContentDialogResult.Secondary;
            await CloseDocumentAsync(Active);
            await File.WriteAllTextAsync(file, "밖에서 고친 줄");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
            var changedMemo = libraryData.Memos.Single(memo => memo.Id == fileId);
            int tabs = documents.Count;
            confirmForTest = _ => ContentDialogResult.None;
            await OpenMemoAsync(changedMemo);
            Check(documents.Count == tabs && documents.Values.All(doc => doc.State.LibraryId != fileId), "A file changed elsewhere asks first; cancel opens nothing");
            confirmForTest = _ => ContentDialogResult.Secondary;
            await OpenMemoAsync(changedMemo);
            Check(Active!.Editor.Text == "밖에서 고친 줄" && !Active.State.IsDirty, "The changed file can be opened instead");
            await KeepNowAsync();
            await CloseDocumentAsync(Active);
            confirmForTest = _ => throw new InvalidOperationException("Unexpected question");

            await InitializeSessionAsync(Path.Combine(directory, "sessions"));
            var draft = NewDocument();
            draft.Editor.Text = "두 번 저장되면 안 되는 메모";
            await WaitForEditAsync(draft);
            sessionTimer.Stop();
            await Task.WhenAll(KeepNowAsync(), KeepNowAsync([draft]), KeepNowAsync());
            Check(libraryData.Memos.Count(memo => memo.Body == "두 번 저장되면 안 되는 메모") == 1, "Overlapping saves keep a new draft once");
            Check(sessionTimer.IsEnabled, "A new library link is written to the recovery record");
            string draftId = draft.State.LibraryId!;
            draft.Editor.Text = "";
            await WaitForEditAsync(draft);
            await KeepNowAsync();
            Check(await CloseDocumentAsync(draft) && libraryData.Memos.Single(memo => memo.Id == draftId) is { IsDeleted: true, Body: "두 번 저장되면 안 되는 메모" },
                "An erased memo goes to the trash with its last text");
            var trashed = libraryData.Memos.Single(memo => memo.Id == draftId);
            await MemoStore.UpdateAsync(libraryDirectory, data => MemoStore.Restore(data, draftId));
            confirmForTest = _ => ContentDialogResult.Primary;
            await PurgeMemoAsync(trashed);
            Check(libraryData.Memos.Any(memo => memo.Id == draftId && !memo.IsDeleted), "Deleting for good spares a memo another window restored");

            confirmForTest = _ => throw new InvalidOperationException("Unexpected question");
            var labeled = NewDocument();
            labeled.Editor.Text = "주간 회의\r\n안건: 정산";
            await WaitForEditAsync(labeled);
            await KeepNowAsync();
            var shown = Memo(labeled);
            labeled.Editor.Text += "\r\n[ ] 보고서 제출";
            await WaitForEditAsync(labeled);
            await SetLabelAsync(shown.Id, "일정", true);
            Check(shown.AllLabels.SequenceEqual(["회의"]) && Memo(labeled).AllLabels.SequenceEqual(["회의", "할 일", "일정"]),
                $"Choosing a label keeps one that the pending edit just added ({LabelText(Memo(labeled).AllLabels)})");
            var plain = NewDocument();
            plain.Editor.Text = "ㅋㅋㅋㅋ ㅎㅎㅎㅎ";
            await WaitForEditAsync(plain);
            await KeepNowAsync();
            MenuFlyoutItem Clear()
            {
                var items = new List<MenuFlyoutItemBase>();
                FillCategoryMenu(items, Memo(plain));
                return (MenuFlyoutItem)items[^1];
            }
            Check(Memo(plain).AllLabels.Count == 0 && Clear() is { IsEnabled: true, Text: "미분류로 고정" }, "An unlabeled memo offers to stay unlabeled");
            await SetLabelsAsync(plain.State.LibraryId!, []);
            Check(Memo(plain).CategorySource == CategorySource.Manual && !Clear().IsEnabled && CategoryStatus.Text == "직접 분류 · 미분류",
                $"The unlabeled memo is fixed ({CategoryStatus.Text})");

            keepRetryDelay = TimeSpan.FromMilliseconds(200);
            string store = Path.Combine(libraryDirectory, MemoStore.FileName);
            byte[] healthy = await File.ReadAllBytesAsync(store);
            await File.WriteAllTextAsync(store, "{}");
            var retried = NewDocument();
            retried.Editor.Text = "다시 시도하는 메모";
            await WaitForEditAsync(retried);
            await KeepNowAsync();
            Check(keepFailureShown && retried.State.LibraryId is null && await File.ReadAllTextAsync(store) == "{}", "A failed save is reported and the damaged file is left alone");
            await File.WriteAllBytesAsync(store, healthy);
            for (int i = 0; i < 60 && retried.State.LibraryId is null; i++) await Task.Delay(50);
            Check(retried.State.LibraryId is not null && !keepFailureShown, "A failed save is retried without another edit");

            var reloaded = await MemoStore.LoadAsync(libraryDirectory);
            Check(reloaded.Memos.Count == libraryData.Memos.Count && reloaded.Rules.ContainsKey("오늘"), "Library and learned rules persist on disk");
            results.Add($"SUCCESS {results.Count} library checks");
        }
        catch (Exception error) { results.Add($"FAIL {error}"); }
        finally
        {
            confirmForTest = null;
            libraryReady = false;
            keepTimer.Stop();
            await File.WriteAllLinesAsync(reportPath, results);
            try { Directory.Delete(directory, true); } catch (IOException) { }
            allowClose = true;
            Close();
        }
    }
}
#endif
