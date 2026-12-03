#if DEBUG
using MemoLite.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MemoLite;

public sealed partial class MainWindow
{
    private async Task RunSmokeTestsAsync(string reportPath)
    {
        var results = new List<string>();
        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportPath))!, $"smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            results.Add($"PASS {name}");
        }
        static async Task WaitForEditorUpdateAsync(EditorDocument doc)
        {
            // WinUI dispatches TextChanged asynchronously, especially during initial layout.
            for (int attempt = 0; attempt < 30; attempt++)
            {
                if (doc.State.Text == TextFiles.Normalize(doc.Editor.Text)) return;
                await Task.Delay(50);
            }
            throw new TimeoutException("The document state did not receive the TextChanged update.");
        }
        try
        {
            await Task.Delay(200);
            var first = Active!;
            first.Editor.Text = "첫째 문서\r\n두 번째 줄";
            await WaitForEditorUpdateAsync(first);
            Check(first.State.IsDirty && first.State.Text == "첫째 문서\n두 번째 줄",
                $"Korean text and modified state (dirty={first.State.IsDirty}, editor={System.Text.Json.JsonSerializer.Serialize(first.Editor.Text)}, state={System.Text.Json.JsonSerializer.Serialize(first.State.Text)})");
            string path = Path.Combine(directory, "한글 문서.txt");
            Check(await WriteDocumentAsync(first, path), "Save file");
            Check(!first.State.IsDirty && (await TextFiles.ReadAsync(path)).Text == first.State.Text, "Save content round trip");
            first.Editor.Select(first.Editor.Text.Length, 0);
            first.Editor.SelectedText = " 수정";
            await WaitForEditorUpdateAsync(first);
            Check(first.Editor.CanUndo, "Native undo available");
            first.Editor.Undo();
            await WaitForEditorUpdateAsync(first);
            Check(!first.State.IsDirty && first.Editor.CanRedo, "Undo to saved content");
            first.Editor.Redo();
            await WaitForEditorUpdateAsync(first);
            Check(first.State.IsDirty && first.State.Text.EndsWith(" 수정"), "Native redo");
            first.Editor.Undo();
            await WaitForEditorUpdateAsync(first);
            Check(Root.KeyboardAccelerators.Count > 0 && Descendants<UIElement>(Root).Prepend(Root).All(element => element.KeyboardAccelerators.Count == 0 ||
                element.KeyboardAcceleratorPlacementMode == Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden),
                "Window shortcuts show no tooltip over the memo");
            var second = NewDocument();
            Check(second.Editor.Text == "" && !second.State.IsDirty && first.Editor.Text.Length > 0, "Independent tabs");
            var third = NewDocument();
            Check(second.State.Name == "제목 없음" && third.State.Name == "제목 없음" && second.Tab != third.Tab,
                "New tabs share an unnumbered title and remain separate documents");
            RemoveDocument(third); Tabs.SelectedItem = second.Tab;
            await Task.Delay(80);
            Root.UpdateLayout();
            double cleanWidth = second.Tab.ActualWidth;
            string longTitle = string.Concat(Enumerable.Repeat("아주 긴 첫 줄 제목 😀 ", 12));
            second.Editor.Text = longTitle + "\r\n제목에 포함하지 않는 둘째 줄";
            await WaitForEditorUpdateAsync(second);
            Root.UpdateLayout();
            Check(second.Caption.Text == longTitle.Trim() && second.ModifiedIndicator.Opacity == 1,
                "Unsaved tab uses its first line and shows a separate modified marker");
            Check(Math.Abs(cleanWidth - TabWidth()) < 0.5 && Math.Abs(second.Tab.ActualWidth - cleanWidth) < 0.5 &&
                Math.Abs(first.Tab.ActualWidth - cleanWidth) < 0.5,
                $"Clean, modified and long-title tabs keep the same width (clean={cleanWidth}, modified={second.Tab.ActualWidth}, saved={first.Tab.ActualWidth})");
            Check(second.Caption.IsTextTrimmed, "Long tab title is visually ellipsized");
            Check(second.CloseButton is not null && ReferenceEquals(second.CloseButton.Content, second.ModifiedIndicator) &&
                second.ModifiedIndicator.Parent is not null && second.ModifiedIndicator.Fill is Microsoft.UI.Xaml.Media.SolidColorBrush,
                "Modified marker occupies the native close button instead of the title");
            SetTabPointerOver(second, true);
            Root.UpdateLayout();
            Check(Equals(second.CloseButton!.Content, TabCloseGlyph) && second.ModifiedIndicator.Opacity == 0 &&
                Math.Abs(second.Tab.ActualWidth - cleanWidth) < 0.5,
                "Hover reveals the close glyph without resizing the tab");
            SetTabPointerOver(second, false);
            Check(ReferenceEquals(second.CloseButton.Content, second.ModifiedIndicator), "Leaving a modified tab restores its marker");
            second.Editor.Text = "";
            await WaitForEditorUpdateAsync(second);
            Root.UpdateLayout();
            Check(second.Caption.Text == DocumentState.UntitledName && second.ModifiedIndicator.Opacity == 0 &&
                Math.Abs(second.Tab.ActualWidth - cleanWidth) < 0.5,
                "Clearing the draft restores its title and hides the marker without resizing");
            second.Editor.Text = "선택 영역";
            second.Editor.Select(0, 2);
            Refresh();
            Check(PositionStatus.Text.Contains("2자 선택"), "Selection status");
            second.Editor.Text = "";
            SetWrap(false);
            Check(documents.Values.All(d => d.Editor.TextWrapping == TextWrapping.NoWrap), "Word wrap off across tabs");
            ChangeZoom(20);
            Check(zoom == 120 && documents.Values.All(d => Math.Abs(d.Editor.FontSize - 19.2) < 0.01), "Zoom across tabs");
            SetWrap(true); zoom = 100; ChangeZoom(0);
            StatusBar.Visibility = Visibility.Collapsed;
            Check(StatusBar.Visibility == Visibility.Collapsed, "Status bar hide");
            StatusBar.Visibility = Visibility.Visible;
            var reopened = await OpenFileAsync(path);
            Check(reopened == first && Active == first && documents.Count == 2, "Duplicate file selects existing tab");
            Check(await CloseDocumentAsync(second), "Close clean tab");
            // Every tab stays visible: no scrolling, equal widths, and room to drag the window.
            string TabProblem()
            {
                Root.UpdateLayout();
                var tabs = Tabs.TabItems.OfType<TabViewItem>().ToList();
                double At(FrameworkElement element) => element.TransformToVisual(Tabs).TransformPoint(new Windows.Foundation.Point()).X;
                var strip = TabScroller()!;
                if (strip.ScrollableWidth > 0.5 || strip.HorizontalOffset > 0) return $"scrolls {strip.HorizontalOffset}/{strip.ScrollableWidth}";
                if (strip.ComputedHorizontalScrollBarVisibility == Visibility.Visible) return "scroll arrows";
                if (At(tabs[0]) < 0) return $"first tab at {At(tabs[0])}";
                if (tabs.Any(tab => Math.Abs(tab.ActualWidth - tabs[0].ActualWidth) > 0.5)) return "unequal widths";
                if (TabDragRegion.ActualWidth < 29.5) return $"drag space {TabDragRegion.ActualWidth}";
                return At(tabs[^1]) + tabs[^1].ActualWidth > At(TabDragRegion) ? "last tab passes the drag space" : "";
            }
            foreach (int count in new[] { 8, 20, 40, 80 })
            {
                while (documents.Count < count) NewDocument();
                await Task.Delay(400);
                string problem = TabProblem();
                Check(problem == "", $"{count} tabs all fit ({first.Tab.ActualWidth} wide) {problem}");
                foreach (bool collapsed in new[] { true, false })
                {
                    SetSidebarCollapsed(collapsed);
                    await Task.Delay(250);
                    problem = TabProblem();
                    Check(problem == "", $"{count} tabs stay visible after {(collapsed ? "closing" : "opening")} the sidebar ({first.Tab.ActualWidth} wide) {problem}");
                }
            }
            foreach (var doc in documents.Values.Where(doc => doc != first).Skip(7).ToArray()) RemoveDocument(doc);
            await Task.Delay(250);
            double before = first.Tab.ActualWidth;
            await CloseDocumentAsync(documents.Values.ElementAt(3));
            bool growing = tabMotion is not null && Math.Abs(first.Tab.MaxWidth - before) < 1 && Tabs.TabItems.OfType<TabViewItem>().Any(tab => tab.Margin.Left > 1);
            var frames = new List<double>();
            for (int i = 0; i < 60 && tabMotion is not null; i++) { frames.Add(first.Tab.MaxWidth); await Task.Delay(16); }
            await Task.Delay(150);
            string after = TabProblem();
            Check(growing || !systemSettings.AnimationsEnabled, "Closing a tab keeps its space at first and animates");
            Check(tabMotion is null && first.Tab.ActualWidth > before && after == "" && documents.Keys.All(tab => tab.Margin.Left == 0) &&
                frames.Zip(frames.Skip(1)).All(pair => pair.Second >= pair.First),
                $"The remaining tabs grow steadily into the space ({before} to {first.Tab.ActualWidth}, {frames.Distinct().Count()} sizes) {after}");
            foreach (var doc in documents.Values.Where(doc => doc != first).ToArray()) RemoveDocument(doc);
            await Task.Delay(150);
            Root.UpdateLayout();
            Check(Math.Abs(first.Tab.ActualWidth - MaximumTabWidth) < 1 && first.Tab.IsClosable && first.Caption.Visibility == Visibility.Visible,
                "Tabs return to full width, with title and close button, when there is room");
            results.Add($"SUCCESS {results.Count} UI checks");
        }
        catch (Exception error) { results.Add($"FAIL {error}"); }
        finally
        {
            await File.WriteAllLinesAsync(reportPath, results);
            Directory.Delete(directory, true);
            allowClose = true;
            Close();
        }
    }
}
#endif
