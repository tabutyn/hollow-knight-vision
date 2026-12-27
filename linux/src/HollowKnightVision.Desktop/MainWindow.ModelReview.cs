using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private bool modelLibraryOpen;
    private string? modelReviewClass;
    private Guid? modelReviewScreenshot;

    private void ShowModelObjects(object? sender, RoutedEventArgs args) => ShowModelLibrary(objects: true);
    private void ShowModelScreenshots(object? sender, RoutedEventArgs args) => ShowModelLibrary(objects: false);

    private async void ShowModelLibrary(bool objects)
    {
        if (modelLibraryOpen || transferringLibrary || !MayReplaceEditor()) return;
        modelLibraryOpen = true;
        try
        {
            var (examples, custom) = await Task.Run(() => (store.Inspect(), CustomClasses()));
            if (closed) return;
            var session = new LabelingScreenshotReviewSession(store);
            session.SetExamples(examples);
            if (modelReviewScreenshot is { } screenshot) session.Select(screenshot);
            var preferences = new LabelingObjectReferenceStore(
                Path.Combine(options.SupportRoot, "labeling-v1", "object-references.json"));
            var review = new ModelReviewWindow(session, preferences,
                LabelingObjectReferencePolicy.ModelClasses(custom), custom, objects,
                modelReviewClass ?? (ClassPicker.SelectedItem as Choice)?.Id, () => training is null,
                result =>
                {
                    if (saved is { } record && result.Deleted.Contains(record.Id)) ResetEditor();
                    RefreshLibrary();
                    UpdateModels();
                });
            var target = await review.ShowDialog<ModelReviewWindow.Repair?>(this);
            if (closed) return;
            modelReviewClass = review.SelectedClass;
            modelReviewScreenshot = session.Selected?.Id;
            if (target is null || !MayReplaceEditor()) return;
            Show(Workspace.Labels);
            OpenSavedLabel(target.Example);
            RefreshClasses(target.ClassIdentifier);
            HardNegative.IsChecked = false;
            if (target.AnnotationId is { } annotationId && boxes.Any(box => box.Id == annotationId))
                Viewport.Select(annotationId);
            RefreshLibrary();
        }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { modelLibraryOpen = false; }
    }
}
