using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private bool modelSummaryOpen;

    private async void ShowModelSummary(object? sender, RoutedEventArgs args)
    {
        if (modelSummaryOpen || transferringLibrary) return;
        modelSummaryOpen = true;
        try
        {
            var candidates = (Candidates.ItemsSource as IEnumerable<RunItem>)?.Select(item => item.Candidate).ToArray() ?? [];
            var selectedId = (Candidates.SelectedItem as RunItem)?.Candidate.Id;
            var (examples, custom) = await Task.Run(() => (store.Load(), CustomClasses()));
            if (closed) return;
            var summary = new DetectorSummaryWindow(candidates, selectedId, examples,
                LabelingSharedModelPolicy.ClassIdentifiers(custom).Order(StringComparer.Ordinal).ToArray(), custom);
            var target = await summary.ShowDialog<(SavedLabelingExample Example, string Class)?>(this);
            if (closed || target is not { } repair || !MayReplaceEditor()) return;
            Show(Workspace.Labels);
            OpenSavedLabel(repair.Example);
            RefreshClasses(repair.Class);
            RefreshLibrary();
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { modelSummaryOpen = false; }
    }
}
