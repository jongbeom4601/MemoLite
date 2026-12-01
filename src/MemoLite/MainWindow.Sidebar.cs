using System.Collections.ObjectModel;
using System.Globalization;
using MemoLite.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace MemoLite;

/// <summary>
/// What the window shows around the editor: the category rail, the memo list, search results,
/// the calendar, the status bar, and short notices.
/// </summary>
public sealed partial class MainWindow
{
    private const string AllFilter = "전체";
    private const string CalendarFilter = "캘린더";
    private const string TrashFilter = "휴지통";
    private const double ListWidth = 288;
    // The selected rail cell: rounded on the left, flaring into the rail | list line on the right.
    private const string JoinedCell = "M 40.5,0 A 8,8 0 0 1 32.5,8.5 L 8.5,8.5 A 8,8 0 0 0 0.5,16.5 L 0.5,35.5 A 8,8 0 0 0 8.5,43.5 L 32.5,43.5 A 8,8 0 0 1 40.5,52";
    private static readonly CultureInfo Korean = new("ko-KR");

    /// <summary>One visible list line. Equal rows are left alone, so the list never jumps while typing.</summary>
    private sealed record MemoRow(string Id, string Title, string Meta, string Labels, string? Snippet, string Terms,
        bool Current, bool Marked, bool Fresh, bool Deleted);

    private readonly ObservableCollection<MemoRow> rows = [];
    private readonly Dictionary<string, Button> railButtons = [];
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private string navFilter = AllFilter;
    private bool sidebarCollapsed;
    private bool searchActive;
    private string[] searchTerms = [];
    private int selectedResult;
    private string? freshMemoId;
    private Func<Task>? toastUndo;
    private (string Id, long Time) lastListClick;
    private DateOnly calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateOnly calendarDay = DateOnly.FromDateTime(DateTime.Today);
    private string railState = "";
    private string calendarState = "";
    private int calendarWheel;

    private static readonly Dictionary<string, (string Letter, Color Color)> CategoryLooks = new()
    {
        ["회의"] = ("회", Color.FromArgb(255, 0x1D, 0x4E, 0xD8)),
        ["할 일"] = ("할", Color.FromArgb(255, 0xB4, 0x53, 0x09)),
        ["일정"] = ("일", Color.FromArgb(255, 0x04, 0x78, 0x57)),
        ["장애 대응"] = ("장", Color.FromArgb(255, 0x6D, 0x28, 0xD9)),
        ["아이디어"] = ("아", Color.FromArgb(255, 0x0E, 0x74, 0x90)),
        [Classifier.Unsorted] = ("?", Color.FromArgb(255, 0x4B, 0x55, 0x63)),
    };

    private static (string Letter, Color Color) Look(string category) =>
        CategoryLooks.TryGetValue(category, out var look) ? look : CategoryLooks[Classifier.Unsorted];

    private static string CategoryLetter(string category) => Look(category).Letter;
    private static Brush CategoryBrush(string category) => new SolidColorBrush(Look(category).Color);
    private static bool darkTheme;
    // Looked up by the window's own theme; Application resources only follow the system theme.
    private static Brush ThemeBrush(string key) =>
        (Brush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries[darkTheme ? "Default" : "Light"])[key];
    private static Brush Transparent() => new SolidColorBrush(Colors.Transparent);

    /// <summary>A category's letter on its color. Null is a hollow badge: not classified yet.</summary>
    private static Border CategoryBadge(string? category, double size)
    {
        var badge = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(Math.Round(size / 3.4)), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Malgun Gothic"), FontSize = Math.Round(size * 0.58), FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.White), IsTextScaleFactorEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                TextLineBounds = TextLineBounds.Tight
            }
        };
        AutomationProperties.SetAccessibilityView(badge, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        PaintBadge(badge, category);
        return badge;
    }

    private static void PaintBadge(Border badge, string? category)
    {
        badge.Background = category is null ? Transparent() : CategoryBrush(category);
        badge.BorderBrush = category is null ? ThemeBrush("ShellTodayBrush") : null;
        badge.BorderThickness = new Thickness(category is null ? 1.5 : 0);
        ((TextBlock)badge.Child).Text = category is null ? "" : CategoryLetter(category);
    }

    private void InitializeSidebar()
    {
        MemoList.ItemsSource = rows;
        MemoList.ContainerContentChanging += OnMemoRowShown;
        MemoList.ItemClick += OnMemoClick;
        MemoList.ContextRequested += OnMemoContext;
        MemoList.KeyDown += OnMemoKey;
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RenderSidebar(); };
        toastTimer.Tick += (_, _) => HideToast();
        ToastUndo.Click += async (_, _) =>
        {
            var undo = toastUndo;
            HideToast();
            if (undo is not null) await RunAsync(undo);
        };
        SearchBox.TextChanged += (_, _) => { selectedResult = 0; searchTimer.Stop(); searchTimer.Start(); };
        SearchBox.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnSearchKeyDown), true);
        SearchBox.GotFocus += (_, _) => ShowSearchFocus(true);
        SearchBox.LostFocus += (_, _) => ShowSearchFocus(false);
        SidebarToggle.Click += (_, _) => SetSidebarCollapsed(!sidebarCollapsed, animate: true);
        ToolTipService.SetToolTip(SidebarToggle, "사이드바 접기");
        Tabs.TabItemsChanged += (_, _) => ScheduleSearchRefresh();
        Tabs.SelectionChanged += (_, _) => { RenderSidebar(); UpdateMemoStatus(); };
        darkTheme = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        Root.ActualThemeChanged += (_, _) =>
        {
            darkTheme = Root.ActualTheme == ElementTheme.Dark;
            PaintSidebarToggle();
            rows.Clear();
            railState = calendarState = "";
            ShowSearchFocus(SearchBox.FocusState != FocusState.Unfocused);
            RefreshMemoViews();
        };
        InitializeCalendar();
        Closed += (_, _) => { searchTimer.Stop(); toastTimer.Stop(); };
        BuildRailBottom();
        RenderSidebar();
    }

    // ── Rail ────────────────────────────────────────────────────────────

    private void SetSidebarCollapsed(bool collapsed, bool animate = false)
    {
        double from = ListColumn.Width.Value;
        animate &= collapsed != sidebarCollapsed && systemSettings.AnimationsEnabled && (Active?.State.Text.Length ?? 0) <= LongestAnimatedText;
        sidebarCollapsed = collapsed;
        EndListMotion();
        if (animate) AnimateListPane(from);
        PaintSidebarToggle();
        string name = collapsed ? "목록 열기" : "사이드바 접기";
        AutomationProperties.SetName(SidebarToggle, name);
        ToolTipService.SetToolTip(SidebarToggle, collapsed ? "목록 열기 · Ctrl+F를 누르면 열리면서 바로 검색" : name);
        RenderSidebar();
        ScheduleSessionSave();
    }

    private void PaintSidebarToggle() => SidebarToggle.Background = sidebarCollapsed ? ThemeBrush("ShellSelectedBrush") : Transparent();

    private void Navigate(string filter)
    {
        navFilter = filter;
        if (sidebarCollapsed) SetSidebarCollapsed(false, animate: true);
        else RenderSidebar();
    }

    private Button settingsButton = null!;

    private void BuildRailBottom()
    {
        settingsButton = new Button
        {
            Style = (Style)Application.Current.Resources["FlatButtonStyle"], Width = 36, Height = 36, CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center, Content = new FontIcon { Glyph = "", FontSize = 17 },
            Flyout = BuildSettingsMenu()
        };
        AutomationProperties.SetName(settingsButton, "설정");
        ToolTipService.SetToolTip(settingsButton, "설정");
    }

    private void RenderRail(List<MemoRecord> memos)
    {
        var active = memos.Where(memo => !memo.IsDeleted).ToList();
        // A label of an earlier version keeps its place while memos still carry it.
        string[] retired = [.. Classifier.Retired.Where(label => active.Any(memo => memo.Has(label)))];
        if (Classifier.Retired.Contains(navFilter) && !retired.Contains(navFilter)) navFilter = AllFilter;
        string[] top = [AllFilter, CalendarFilter, .. Classifier.Categories, .. retired, Classifier.Unsorted];
        int Count(string filter) => filter == AllFilter ? active.Count : filter == TrashFilter ? memos.Count - active.Count
            : active.Count(memo => memo.Has(filter));
        string state = $"{navFilter}|{sidebarCollapsed}|{string.Join(',', retired)}";
        if (state != railState)
        {
            railState = state;
            railButtons.Clear();
            RailTop.Children.Clear();
            RailBottom.Children.Clear();
            foreach (string filter in top) RailTop.Children.Add(RailRow(filter));
            RailBottom.Children.Add(RailRow(TrashFilter));
            RailBottom.Children.Add(settingsButton);
        }
        foreach (var (filter, button) in railButtons)
        {
            string label = filter == CalendarFilter ? filter : $"{filter} {Count(filter):N0}개";
            AutomationProperties.SetName(button, label + (navFilter == filter ? ", 선택됨" : ""));
            ToolTipService.SetToolTip(button, label);
        }
    }

    private Grid RailRow(string filter)
    {
        var row = new Grid { Width = 44, Height = 36 };
        bool selected = navFilter == filter;
        if (selected && !sidebarCollapsed)
        {
            // Erase the rail | list line beside the cell, then draw the cell's own outline over it.
            row.Children.Add(new Rectangle { Width = 1, Margin = new Thickness(0, -8, 0, -8), HorizontalAlignment = HorizontalAlignment.Right,
                Fill = ThemeBrush("ListSurfaceBrush") });
            row.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), JoinedCell), Margin = new Thickness(3, -8, -1, -8),
                HorizontalAlignment = HorizontalAlignment.Left, Fill = ThemeBrush("ListSurfaceBrush"),
                Stroke = ThemeBrush("ShellStrokeBrush"), StrokeThickness = 1, IsHitTestVisible = false
            });
        }
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["FlatButtonStyle"], Width = 36, Height = 36, CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center, Content = RailIcon(filter),
            Background = selected && sidebarCollapsed ? ThemeBrush("ShellSelectedBrush") : Transparent()
        };
        button.Click += (_, _) =>
        {
            var focus = button.FocusState;
            Navigate(filter);
            if (railButtons.TryGetValue(filter, out var current) && focus != FocusState.Unfocused) current.Focus(focus);
        };
        railButtons[filter] = button;
        row.Children.Add(button);
        return row;
    }

    private static FrameworkElement RailIcon(string filter)
    {
        if (filter == TrashFilter) return new FontIcon { Glyph = "", FontSize = 17 };
        if (filter == CalendarFilter)
            return new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1.6, 5, 1.6, 1.6),
                BorderBrush = ThemeBrush("ShellIconBrush") };
        if (filter != AllFilter) return CategoryBadge(filter, 20);
        var dots = new Grid { Width = 20, Height = 20 };
        for (int i = 0; i < Classifier.Categories.Count; i++)
            dots.Children.Add(new Ellipse
            {
                Width = 7, Height = 7, Fill = CategoryBrush(Classifier.Categories[i]),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(i % 2 == 0 ? 1.5 : 11.5, i < 2 ? 1.5 : 11.5, 0, 0)
            });
        return dots;
    }

    // ── List, search, calendar ──────────────────────────────────────────

    /// <summary>The library with open tabs' newest text laid over it, so the list never lags typing.</summary>
    private List<MemoRecord> LiveMemos()
    {
        var open = documents.Values.Where(doc => doc.State.LibraryId is not null)
            .GroupBy(doc => doc.State.LibraryId!).ToDictionary(group => group.Key, group => group.First());
        return libraryData.Memos.Select(memo => open.TryGetValue(memo.Id, out var doc) && !memo.IsDeleted
            ? memo with { Title = MemoStore.Title(doc.State.DisplayName), Body = doc.State.Text }
            : memo).ToList();
    }

    private void RenderSidebar()
    {
        var memos = LiveMemos();
        RenderRail(memos);
        if (sidebarCollapsed) return;
        searchActive = MemoSearch.Terms(SearchBox.Text).Length > 0;
        bool calendar = navFilter == CalendarFilter && !searchActive;
        CalendarPanel.Visibility = calendar ? Visibility.Visible : Visibility.Collapsed;
        // Below the calendar the day is a smaller heading.
        ListTitle.FontSize = calendar ? 14 : 16;
        if (searchActive) RenderSearch(memos);
        else if (calendar) RenderCalendar(memos);
        else RenderList(memos);
    }

    private MemoRow Row(MemoRecord memo, string meta, string? snippet = null, string terms = "", bool marked = false) =>
        new(memo.Id, memo.Title, meta, LabelText(memo.AllLabels), snippet, terms,
            !memo.IsDeleted && Active?.State.LibraryId == memo.Id, marked, memo.Id == freshMemoId, memo.IsDeleted);

    private void RenderList(List<MemoRecord> memos)
    {
        bool trash = navFilter == TrashFilter;
        var shown = memos.Where(memo => trash ? memo.IsDeleted : !memo.IsDeleted && (navFilter == AllFilter || memo.Has(navFilter)))
            .OrderByDescending(memo => trash ? memo.DeletedUtc : memo.UpdatedUtc).ToList();
        ListTitle.Text = navFilter == AllFilter ? "전체 메모" : navFilter;
        ListSummary.Text = shown.Count == 0 ? "" : $"{shown.Count:N0}개 · {(trash ? "최근 삭제순" : "최근 수정순")}";
        ShowRows(shown.Select(memo => Row(memo, DayText(trash ? memo.DeletedUtc!.Value : memo.UpdatedUtc))));
        if (shown.Count > 0) return;
        var (title, description) = navFilter switch
        {
            AllFilter => ("아직 메모가 없어요", "오른쪽에 바로 적어 보세요.\n쓰는 내용은 자동으로 보관되고 분류돼요."),
            TrashFilter => ("휴지통이 비어 있어요", "삭제한 메모는 여기에서 복원할 수 있어요."),
            Classifier.Unsorted => ("미분류 메모가 없어요", "모든 메모가 주제별로 분류되어 있어요."),
            _ => ($"'{navFilter}' 메모가 없어요", "메모를 쓰면 내용에 맞게 자동으로 분류돼요.")
        };
        ShowEmpty(title, description);
    }

    private void RenderSearch(List<MemoRecord> memos)
    {
        string? scope = Classifier.AllCategories.Contains(navFilter) || Classifier.Retired.Contains(navFilter) ? navFilter : null;
        var query = MemoSearch.Parse(SearchBox.Text, scope);
        var hits = MemoSearch.Search(memos, query);
        searchTerms = query.Terms;
        selectedResult = Math.Clamp(selectedResult, 0, Math.Max(0, hits.Count - 1));
        ListTitle.Text = "검색 결과";
        string words = query.Terms.Length > 0 ? $"'{string.Join(' ', query.Terms)}' · " : "";
        ListSummary.Text = $"{words}{(query.Category is { } category ? category + " · " : "")}{hits.Count:N0}개";
        ShowRows(hits.Select((hit, i) => Row(hit.Memo, DayText(hit.Memo.UpdatedUtc), hit.Match.Snippet, string.Join('\n', query.Terms), i == selectedResult)));
        if (hits.Count == 0)
            ShowEmpty("검색 결과가 없어요", query.Category is not null
                ? $"{query.Category}에 일치하는 메모가 없어요.\n왼쪽에서 '전체'를 고르면 모든 메모를 찾아요."
                : "다른 단어로 찾아보세요.\n'#회의 예산'처럼 분류를 함께 쓸 수 있어요.");
        else if (selectedResult < rows.Count) MemoList.ScrollIntoView(rows[selectedResult]);
    }

    private void ShowEmpty(string title, string description)
    {
        EmptyTitle.Text = title;
        EmptyDescription.Text = description;
        EmptyState.Visibility = Visibility.Visible;
    }

    /// <summary>Edits the shown rows into the new ones in place: unchanged lines, focus, and scroll position stay.</summary>
    private void ShowRows(IEnumerable<MemoRow> wanted)
    {
        EmptyState.Visibility = Visibility.Collapsed;
        int i = 0;
        foreach (var row in wanted)
        {
            int at = -1;
            for (int j = i; j < rows.Count; j++) if (rows[j].Id == row.Id) { at = j; break; }
            if (at < 0) rows.Insert(i, row);
            else
            {
                if (at != i) rows.Move(at, i);
                if (rows[i] != row) rows[i] = row;
            }
            i++;
        }
        while (rows.Count > i) rows.RemoveAt(rows.Count - 1);
    }

    private static string ClockText(DateTime local) => local.ToString("tt h:mm", Korean);

    private static string DayText(DateTime utc)
    {
        var local = utc.ToLocalTime();
        int days = (DateTime.Today - local.Date).Days;
        return days <= 0 ? ClockText(local) : days == 1 ? "어제"
            : local.Year == DateTime.Today.Year ? local.ToString("M월 d일") : local.ToString("yyyy.M.d");
    }

    private void OnMemoRowShown(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        args.Handled = true;
        if (args.InRecycleQueue || args.Item is not MemoRow row || args.ItemContainer.ContentTemplateRoot is not Grid root) return;
        BuildRow(root, row);
        AutomationProperties.SetName(args.ItemContainer, $"{row.Title}, {(row.Deleted ? "휴지통" : row.Labels)}, {row.Meta}{(row.Current ? ", 열려 있음" : "")}");
        ToolTipService.SetToolTip(args.ItemContainer, $"{row.Title}\n{row.Labels}");
    }

    private static void BuildRow(Grid root, MemoRow row)
    {
        root.Children.Clear();
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string[] labels = row.Labels.Split(" · ");
        line.Children.Add(CategoryBadge(labels[0], 18));
        string[] terms = row.Terms.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var title = HighlightedText(row.Title, terms, 12.5);
        Grid.SetColumn(title, 1);
        line.Children.Add(title);
        var meta = new TextBlock { Text = row.Meta, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrush("ShellSecondaryTextBrush") };
        // The badge shows the primary label; a dot stands for each other one.
        var tail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (string label in labels.Skip(1))
            tail.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = CategoryBrush(label), VerticalAlignment = VerticalAlignment.Center });
        if (labels.Length > 1) meta.Margin = new Thickness(4, 0, 0, 0);
        tail.Children.Add(meta);
        Grid.SetColumn(tail, 2);
        line.Children.Add(tail);

        var content = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(line);
        if (row.Snippet is { Length: > 0 } snippet)
        {
            var preview = HighlightedText(snippet, terms, 12.5);
            preview.Foreground = ThemeBrush("ShellSecondaryTextBrush");
            preview.Margin = new Thickness(26, 0, 0, 0);
            content.Children.Add(preview);
        }
        if (row.Fresh)
            content.Children.Add(new TextBlock { Text = "방금 분류됨", FontSize = 11,
                Margin = new Thickness(26, 0, 0, 0), Foreground = ThemeBrush("ShellAccentBrush") });
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Child = content,
            Background = row.Current || row.Marked ? ThemeBrush("ListSelectedBrush") : Transparent(),
            BorderThickness = new Thickness(1.5), BorderBrush = row.Marked ? ThemeBrush("ShellAccentBrush") : Transparent()
        });
    }

    private static TextBlock HighlightedText(string text, string[] terms, double size)
    {
        var block = new TextBlock { FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center };
        var ranges = terms.Length > 0 ? MemoSearch.Highlights(text, terms) : [];
        if (ranges.Count == 0) { block.Text = text; return block; }
        var marker = new TextHighlighter { Background = ThemeBrush("ShellHighlightBrush"), Foreground = ThemeBrush("ShellAccentBrush") };
        int at = 0;
        foreach (var (start, length) in ranges)
        {
            if (start > at) block.Inlines.Add(new Run { Text = text[at..start] });
            block.Inlines.Add(new Run { Text = text.Substring(start, length) });
            marker.Ranges.Add(new TextRange(start, length));
            at = start + length;
        }
        if (at < text.Length) block.Inlines.Add(new Run { Text = text[at..] });
        block.TextHighlighters.Add(marker);
        return block;
    }

    private async void OnMemoClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MemoRow row) return;
        if (row.Deleted)
        {
            if (MemoList.ContainerFromItem(row) is FrameworkElement container && libraryData.Memos.FirstOrDefault(memo => memo.Id == row.Id) is { } trashed)
                MemoMenu(trashed).ShowAt(container);
            return;
        }
        // The row is redrawn after the first click, so a double click is recognized by memo, not by element.
        long now = Environment.TickCount64;
        bool again = lastListClick.Id == row.Id && now - lastListClick.Time < 500;
        lastListClick = (row.Id, now);
        await OpenRowAsync(row.Id, pin: again);
    }

    private Task OpenRowAsync(string id, bool pin = false) => RunAsync(async () =>
    {
        if (FindMemo(id) is { } memo) await OpenMemoAsync(memo, searchActive ? searchTerms : null, pin);
    });

    private (FrameworkElement Container, MemoRecord Memo)? MemoAt(object source)
    {
        for (var element = source as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is ListViewItem container)
                return MemoList.ItemFromContainer(container) is MemoRow row && libraryData.Memos.FirstOrDefault(memo => memo.Id == row.Id) is { } memo
                    ? (container, memo) : null;
        return null;
    }

    private void OnMemoContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (MemoAt(e.OriginalSource) is not { } target) return;
        e.Handled = true;
        var options = new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions();
        if (e.TryGetPosition(target.Container, out var point)) options.Position = point;
        MemoMenu(target.Memo).ShowAt(target.Container, options);
    }

    private async void OnMemoKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Delete || MemoAt(e.OriginalSource) is not { } target) return;
        e.Handled = true;
        await RunAsync(() => target.Memo.IsDeleted ? PurgeMemoAsync(target.Memo) : TrashMemoAsync(target.Memo));
    }

    private MenuFlyout MemoMenu(MemoRecord memo)
    {
        var menu = new MenuFlyout();
        if (memo.IsDeleted)
        {
            menu.Items.Add(MenuItem("복원", "", () => RestoreMemoAsync(memo), Symbol.Undo));
            menu.Items.Add(MenuItem("영구 삭제", "", () => PurgeMemoAsync(memo), Symbol.Delete));
            return menu;
        }
        menu.Items.Add(MenuItem("열기", "", () => OpenMemoAsync(memo, pin: true), Symbol.OpenFile));
        var move = new MenuFlyoutSubItem { Text = "분류 변경", Icon = new SymbolIcon(Symbol.Tag) };
        FillCategoryMenu(move.Items, memo);
        menu.Items.Add(move);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("휴지통으로 이동", "Delete", () => TrashMemoAsync(memo), Symbol.Delete));
        return menu;
    }

    // ── Search ──────────────────────────────────────────────────────────

    private void FocusSearch()
    {
        if (sidebarCollapsed) SetSidebarCollapsed(false, animate: true);
        SearchBox.Focus(FocusState.Keyboard);
        SearchBox.SelectAll();
    }

    private void ShowSearchFocus(bool focused)
    {
        SearchFrame.BorderBrush = ThemeBrush(focused ? "ShellAccentBrush" : "ShellStrokeBrush");
        SearchFrame.BorderThickness = new Thickness(focused ? 2 : 1);
        SearchHint.Text = focused ? "Esc" : "Ctrl+F";
    }

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            SearchBox.Text = "";
            Active?.Editor.Focus(FocusState.Keyboard);
            return;
        }
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Up or VirtualKey.Down)) return;
        e.Handled = true;
        if (searchTimer.IsEnabled) { searchTimer.Stop(); RenderSidebar(); }
        if (!searchActive || rows.Count == 0) return;
        if (e.Key == VirtualKey.Enter) { await OpenRowAsync(rows[selectedResult].Id); return; }
        SelectResult(selectedResult + (e.Key == VirtualKey.Down ? 1 : -1));
    }

    private void SelectResult(int index)
    {
        selectedResult = Math.Clamp(index, 0, Math.Max(0, rows.Count - 1));
        RenderSidebar();
    }

    // ── Calendar ────────────────────────────────────────────────────────

    private void InitializeCalendar()
    {
        for (int i = 0; i < 7; i++)
        {
            CalendarWeekdays.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CalendarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var name = new TextBlock { Text = "일월화수목금토"[i].ToString(), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center };
            Grid.SetColumn(name, i);
            CalendarWeekdays.Children.Add(name);
        }
        for (int i = 0; i < 6; i++) CalendarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        CalendarPrevious.Click += (_, _) => MoveCalendar(-1);
        CalendarNext.Click += (_, _) => MoveCalendar(1);
        CalendarToday.Click += (_, _) => PickDay(DateOnly.FromDateTime(DateTime.Today));
        CalendarPanel.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            e.Handled = true;
            // Precision touchpads send many small steps; move one month per full notch.
            calendarWheel += e.GetCurrentPoint(CalendarPanel).Properties.MouseWheelDelta;
            if (Math.Abs(calendarWheel) < 120) return;
            MoveCalendar(calendarWheel > 0 ? -1 : 1);
            calendarWheel = 0;
        }), true);
    }

    private void MoveCalendar(int months)
    {
        calendarMonth = calendarMonth.AddMonths(months);
        RenderSidebar();
    }

    private void PickDay(DateOnly day)
    {
        calendarDay = day;
        calendarMonth = new DateOnly(day.Year, day.Month, 1);
        RenderSidebar();
    }

    private void RenderCalendar(List<MemoRecord> memos)
    {
        var counts = MemoCalendar.CountByDay(memos);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var cells = MemoCalendar.Cells(calendarMonth.Year, calendarMonth.Month);
        string state = $"{calendarMonth}|{calendarDay}|{today}|{string.Join(',', cells.Select(day => counts.GetValueOrDefault(day)))}";
        if (state != calendarState)
        {
            calendarState = state;
            bool keyboard = CalendarGrid.Children.OfType<Button>().Any(cell => cell.FocusState == FocusState.Keyboard);
            CalendarTitle.Text = $"{calendarMonth.Year}년 {calendarMonth.Month}월";
            CalendarGrid.Children.Clear();
            for (int i = 0; i < cells.Count; i++)
            {
                var cell = CalendarCell(cells[i], counts.GetValueOrDefault(cells[i]), today);
                Grid.SetRow(cell, i / 7);
                Grid.SetColumn(cell, i % 7);
                CalendarGrid.Children.Add(cell);
                if (keyboard && cells[i] == calendarDay) DispatcherQueue.TryEnqueue(() => cell.Focus(FocusState.Keyboard));
            }
        }
        var shown = MemoCalendar.OnDay(memos, calendarDay);
        ListTitle.Text = calendarDay.ToString("M월 d일 dddd", Korean);
        ListSummary.Text = $"작성한 메모 {shown.Count:N0}개";
        ShowRows(shown.Select(memo => Row(memo, ClockText(memo.CreatedUtc.ToLocalTime()))));
        if (shown.Count == 0) ShowEmpty("이날 쓴 메모가 없어요", "메모 수가 적힌 날짜를 눌러 보세요.");
    }

    private Button CalendarCell(DateOnly day, int count, DateOnly today)
    {
        bool inMonth = day.Month == calendarMonth.Month, picked = day == calendarDay;
        var number = new TextBlock
        {
            Text = day.Day.ToString(), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = picked || day == today ? FontWeights.Bold : FontWeights.Normal
        };
        if (!inMonth) number.Foreground = ThemeBrush("ShellFaintTextBrush");
        var face = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        face.Children.Add(number);
        if (count > 0 && inMonth)
            face.Children.Add(new Border
            {
                // Hung on the number's upper right corner without moving the number off center.
                MinWidth = 12, Height = 11, CornerRadius = new CornerRadius(5.5), Padding = new Thickness(2.5, 0, 2.5, 0),
                Margin = new Thickness(0, -5, -11, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Background = ThemeBrush("ShellBadgeBrush"),
                Child = new TextBlock { Text = count.ToString(), FontSize = 8, FontWeight = FontWeights.Bold, IsTextScaleFactorEnabled = false,
                    Foreground = new SolidColorBrush(Colors.White), TextLineBounds = TextLineBounds.Tight,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
        var cell = new Button
        {
            Style = (Style)Application.Current.Resources["FlatButtonStyle"], Height = 40, CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch, Content = face,
            Background = picked ? ThemeBrush("ShellSelectedBrush") : Transparent(),
            BorderBrush = ThemeBrush("ShellTodayBrush"), BorderThickness = new Thickness(day == today && !picked ? 1.5 : 0)
        };
        string label = day.ToString("M월 d일 dddd", Korean) + (count > 0 ? $", 메모 {count:N0}개" : "");
        AutomationProperties.SetName(cell, label + (picked ? ", 선택됨" : "") + (day == today ? ", 오늘" : ""));
        if (count > 0) ToolTipService.SetToolTip(cell, $"메모 {count:N0}개");
        cell.Click += (_, _) => PickDay(day);
        return cell;
    }

    // ── Status bar and notices ──────────────────────────────────────────

    private void UpdateMemoStatus()
    {
        if (Active is not { } doc) return;
        var memo = MemoOf(doc);
        bool blank = memo is null && string.IsNullOrWhiteSpace(doc.State.Text);
        bool waiting = libraryReady && !blank && (keepRunning || NeedsKeep(doc));
        string saved = memo is null ? "" : $" · {SavedText(memo.UpdatedUtc.ToLocalTime())}";
        SaveStatus.Text = !libraryReady ? "자동 저장 꺼짐" : keepFailureShown ? "저장하지 못함 · 다시 시도 중" : blank ? "쓰면 자동 저장" : waiting ? "저장 중…" : "자동 저장됨" + saved;
        if (doc.State.Path is not null && doc.State.IsDirty) SaveStatus.Text += " · 파일에는 저장 전 (Ctrl+S)";
        SaveDot.Fill = libraryReady && !keepFailureShown && !blank && !waiting ? CategoryBrush("일정") : ThemeBrush("ShellTodayBrush");
        CategoryStatusHost.Visibility = blank ? Visibility.Collapsed : Visibility.Visible;
        bool sorted = memo is { OrganizedUtc: not null };
        CategoryMark.Fill = sorted ? CategoryBrush(memo!.Category) : ThemeBrush("ShellTodayBrush");
        CategoryStatus.Text = !sorted || (memo!.AllLabels.Count == 0 && memo.CategorySource != CategorySource.Manual) ? "분류 전 · 단서를 기다리는 중"
            : (memo.CategorySource == CategorySource.Manual ? "직접 분류 · " : "자동 분류됨 · ") + LabelText(memo.AllLabels);
    }

    private static string SavedText(DateTime local) =>
        local.Date == DateTime.Today ? ClockText(local) : $"{local:M월 d일} {ClockText(local)}";

    private void ShowNotice(string message) => ShowToast(message);

    private void ShowToast(string message, string? category = null, Func<Task>? undo = null)
    {
        ToastText.Text = message;
        ToastBadge.Visibility = category is null ? Visibility.Collapsed : Visibility.Visible;
        if (category is not null)
        {
            ToastBadge.Child ??= CategoryBadge(category, 18);
            PaintBadge((Border)ToastBadge.Child, category);
        }
        toastUndo = undo;
        ToastUndo.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
        Toast.Visibility = Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void HideToast()
    {
        toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
        toastUndo = null;
        if (freshMemoId is null) return;
        freshMemoId = null;
        RenderSidebar();
    }
}
