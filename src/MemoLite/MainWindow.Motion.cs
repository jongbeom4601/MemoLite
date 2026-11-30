using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MemoLite;

/// <summary>
/// Short layout animations: the list pane opening and closing, and tabs growing into the space of
/// a closed one. Windows' "animation effects" setting turns them off.
/// </summary>
public sealed partial class MainWindow
{
    private const double MotionMilliseconds = 180;
    // Every frame lays the editor out again, which a very long memo cannot do smoothly.
    private const int LongestAnimatedText = 100_000;
    private static readonly Windows.UI.ViewManagement.UISettings systemSettings = new();
    private Motion? listMotion;
    private Motion? tabMotion;
    private double tabMotionTarget;

    /// <summary>Calls back once per frame with eased progress, ending with exactly 1.</summary>
    private sealed class Motion
    {
        private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly Action<double> step;
        private readonly Action done;
        private bool ended;

        public Motion(Action<double> step, Action done)
        {
            this.step = step;
            this.done = done;
            CompositionTarget.Rendering += OnFrame;
        }

        private void OnFrame(object? sender, object e)
        {
            if (ended) return;
            double time = Math.Min(1, clock.Elapsed.TotalMilliseconds / MotionMilliseconds);
            step(1 - Math.Pow(1 - time, 3));
            if (time < 1) return;
            Cancel();
            done();
        }

        public void Cancel()
        {
            ended = true;
            CompositionTarget.Rendering -= OnFrame;
        }
    }

    // ── List pane ───────────────────────────────────────────────────────

    private void AnimateListPane(double from)
    {
        double to = ListColumn.Width.Value;
        // The pane keeps its open width and is uncovered, so its lines do not rewrap on every frame.
        ListPane.Width = Math.Max(from, to) - 1;
        SearchFrame.Width = Math.Max(0, Math.Max(from, to) - 24);
        ListPane.HorizontalAlignment = SearchFrame.HorizontalAlignment = HorizontalAlignment.Left;
        SetListPaneVisible(true);
        ListEdge.Visibility = Visibility.Collapsed;
        ListColumn.Width = new GridLength(from);
        listMotion = new Motion(
            progress => { ListColumn.Width = new GridLength(Math.Round(from + (to - from) * progress)); FitTabs(); },
            () => { EndListMotion(); RenderSidebar(); });
        FitTabs();
    }

    /// <summary>Stops any running list animation and leaves the pane in its final state.</summary>
    private void EndListMotion()
    {
        listMotion?.Cancel();
        listMotion = null;
        ListPane.Width = SearchFrame.Width = double.NaN;
        ListPane.HorizontalAlignment = SearchFrame.HorizontalAlignment = HorizontalAlignment.Stretch;
        SetListPaneVisible(!sidebarCollapsed);
        FitListWidth();
    }

    private void SetListPaneVisible(bool visible) =>
        SearchFrame.Visibility = ListPane.Visibility = ListSurface.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    // ── Tabs ────────────────────────────────────────────────────────────

    /// <summary>Tabs right of the closed one slide over its gap while all of them grow to the new width.</summary>
    private void AnimateTabClose(int index, double from)
    {
        double to = TabWidth();
        if (!systemSettings.AnimationsEnabled || Tabs.TabItems.Count == 0 || double.IsInfinity(from)) return;
        EndTabMotion();
        var next = index >= 0 && index < Tabs.TabItems.Count ? Tabs.TabItems[index] as FrameworkElement : null;
        void Step(double progress)
        {
            SetTabWidths(WholePixels(from + (to - from) * progress));
            if (next is not null) next.Margin = new Thickness(WholePixels(from * (1 - progress)), 0, 0, 0);
        }
        tabMotionTarget = to;
        tabMotion = new Motion(Step, () => { EndTabMotion(); FitTabs(); SettleStrip(); });
        Step(0);
    }

    private void EndTabMotion()
    {
        tabMotion?.Cancel();
        tabMotion = null;
        foreach (var tab in documents.Keys) tab.Margin = new Thickness(0);
    }
}
