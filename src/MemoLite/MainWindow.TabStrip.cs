using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MemoLite;

/// <summary>
/// Tab widths. Every tab always fits: tabs share the strip equally and drop their title, close
/// button, and letter as they get narrower, so the strip never scrolls.
/// </summary>
public sealed partial class MainWindow
{
    private const double MaximumTabWidth = 176;
    // The strip's own padding, the new-tab button, and the caption buttons beside the tabs.
    private const double StripPadding = 56;
    private const double CaptionWidth = 138;
    private bool settling;

    private void InitializeTabStrip()
    {
        Tabs.SizeChanged += (_, _) => { FitTabs(); SettleStrip(); };
        Tabs.TabItemsChanged += (_, _) => { FitTabs(); SettleStrip(); };
        Tabs.SelectionChanged += (_, _) => FitTabs();
    }

    /// <summary>
    /// TabView decides about scroll arrows before the new widths are laid out, and would keep a
    /// space for them. Asking again once they are makes it see that everything fits.
    /// </summary>
    private void SettleStrip()
    {
        if (settling) return;
        settling = DispatcherQueue.TryEnqueue(() =>
        {
            settling = false;
            Tabs.UpdateLayout();
            Tabs.TabWidthMode = TabViewWidthMode.Compact;
            Tabs.TabWidthMode = TabViewWidthMode.SizeToContent;
        });
    }

    // Whole pixels, rounded down: rounding up would add up to more than the strip.
    private double WholePixels(double value)
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        return Math.Floor(value * scale + 0.001) / scale;
    }

    private double TabWidth()
    {
        // From the columns, not the strip itself: they already hold the coming size when the sidebar opens.
        double room = Root.ActualWidth - 44 - ListColumn.Width.Value - StripPadding - CaptionWidth - TabDragRegion.MinWidth;
        return Math.Clamp(WholePixels(room / Math.Max(1, Tabs.TabItems.Count)), 1, MaximumTabWidth);
    }

    private void FitTabs()
    {
        if (Tabs.TabItems.Count == 0 || Root.ActualWidth == 0) return;
        double width = TabWidth();
        if (tabMotion is not null)
        {
            if (Math.Abs(width - tabMotionTarget) < 0.01) return;
            EndTabMotion();
        }
        SetTabWidths(width);
    }

    private void SetTabWidths(double width)
    {
        foreach (var doc in documents.Values) FitTab(doc, width);
    }

    private void FitTab(EditorDocument doc, double width)
    {
        bool selected = ReferenceEquals(Tabs.SelectedItem, doc.Tab);
        doc.Tab.MinWidth = doc.Tab.MaxWidth = width;
        // The close button also carries the unsaved marker, so it stays longer where it is needed.
        bool closable = width >= (selected || doc.State.IsDirty ? 70 : 110);
        doc.Tab.IsClosable = closable;
        doc.Caption.Visibility = width >= (closable ? 96 : 56) ? Visibility.Visible : Visibility.Collapsed;
        bool bare = doc.Caption.Visibility == Visibility.Collapsed;
        if (doc.Tab.Header is Grid header)
        {
            header.ColumnSpacing = bare ? 0 : 8;
            // A lone badge sits in the middle of its tab.
            header.Margin = new Thickness(bare ? -8 : 0, 0, bare && !closable ? -2 : 0, 0);
        }
        Grid.SetColumnSpan(doc.Badge, bare ? 2 : 1);
        doc.Badge.HorizontalAlignment = HorizontalAlignment.Center;
        doc.Badge.Width = Math.Clamp(width - 4, 1, 18);
        doc.Badge.Child.Opacity = width >= 20 ? 1 : 0;
    }
}
