using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace MemoLite;

/// <summary>
/// The window frame: caption buttons as tall as the title bar (Windows only offers 32 or 48), and
/// the list pane's draggable edge.
/// </summary>
public sealed partial class MainWindow
{
    private const double MinimumListWidth = 240;
    private const double MaximumListWidth = 560;
    private const double MinimumEditorWidth = 400;
    private double listWidth = ListWidth;
    private (double Pointer, double Width)? listDrag;

    private bool IsMaximized => AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    private void InitializeCaption()
    {
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        MinimizeButton.Click += (_, _) => (AppWindow.Presenter as OverlappedPresenter)?.Minimize();
        MaximizeButton.Click += (_, _) => ToggleMaximized();
        CloseButton.Click += async (_, _) => await RequestCloseAsync();
        AppWindow.Changed += (_, e) => { if (e.DidSizeChange || e.DidPresenterChange) UpdateMaximizeButton(); };
        Activated += (_, e) => CaptionButtons.Opacity = e.WindowActivationState == WindowActivationState.Deactivated ? 0.55 : 1;

        Root.SizeChanged += (_, _) => FitListWidth();
        UpdateMaximizeButton();
        InitializeListEdge();
    }

    private void ToggleMaximized()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (IsMaximized) presenter.Restore(); else presenter.Maximize();
    }

    private void UpdateMaximizeButton()
    {
        MaximizeGlyph.Glyph = IsMaximized ? "" : "";
        AutomationProperties.SetName(MaximizeButton, IsMaximized ? "이전 크기로" : "최대화");
    }

    // ── List pane edge ──────────────────────────────────────────────────

    private void InitializeListEdge()
    {
        ListEdge.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(ListEdge).Properties.IsLeftButtonPressed || !ListEdge.CapturePointer(e.Pointer)) return;
            listDrag = (e.GetCurrentPoint(Root).Position.X, ListColumn.ActualWidth);
            ListEdge.Show(true);
            e.Handled = true;
        };
        ListEdge.PointerMoved += (_, e) =>
        {
            if (listDrag is { } drag) SetListWidth(drag.Width + e.GetCurrentPoint(Root).Position.X - drag.Pointer);
        };
        ListEdge.PointerReleased += (_, e) => ListEdge.ReleasePointerCapture(e.Pointer);
        ListEdge.PointerCaptureLost += (_, _) => { listDrag = null; ListEdge.Show(false); ScheduleSessionSave(); };
        ListEdge.PointerEntered += (_, _) => ListEdge.Show(true);
        ListEdge.PointerExited += (_, _) => { if (listDrag is null) ListEdge.Show(false); };
        ListEdge.GotFocus += (_, _) => ListEdge.Show(ListEdge.FocusState == FocusState.Keyboard);
        ListEdge.LostFocus += (_, _) => ListEdge.Show(false);
        ListEdge.DoubleTapped += (_, e) => { e.Handled = true; SetListWidth(ListWidth); ScheduleSessionSave(); };
        ListEdge.KeyDown += (_, e) =>
        {
            int step = e.Key == VirtualKey.Left ? -16 : e.Key == VirtualKey.Right ? 16 : 0;
            if (step == 0) return;
            e.Handled = true;
            SetListWidth(listWidth + step);
            ScheduleSessionSave();
        };
    }

    /// <summary>The wanted width, kept while a narrow window shows less of it.</summary>
    private void SetListWidth(double width)
    {
        double room = Root.ActualWidth > 0 ? Root.ActualWidth - 44 - MinimumEditorWidth : MaximumListWidth;
        listWidth = Math.Round(Math.Clamp(width, MinimumListWidth, Math.Max(MinimumListWidth, Math.Min(MaximumListWidth, room))));
        FitListWidth();
    }

    private void FitListWidth()
    {
        if (listMotion is not null) { EndListMotion(); return; }
        double room = Root.ActualWidth > 0 ? Root.ActualWidth - 44 - MinimumEditorWidth : MaximumListWidth;
        ListColumn.Width = new GridLength(sidebarCollapsed ? 0 : Math.Max(MinimumListWidth, Math.Min(listWidth, room)));
        ListEdge.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        FitTabs();
    }
}

/// <summary>The grip over the list | editor line: a resize cursor, and a thicker line while in use.</summary>
public sealed partial class EdgeGrip : ContentControl
{
    public EdgeGrip()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
    }

    public void Show(bool active) { if (Content is Grid { Children: [UIElement line] }) line.Opacity = active ? 1 : 0; }
}
