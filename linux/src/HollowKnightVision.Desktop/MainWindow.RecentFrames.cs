using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private readonly RecentCapturedFrameBuffer recentCapturedFrames = new();
    private DesktopCaptureTarget? recentCaptureTarget;
    private long recentCaptureGeneration;
    private long recentCaptureId;
    private long inferenceCaptureGeneration;
    private Guid recentCaptureGroup;

    private void RememberRecentFrame(DesktopCaptureSample sample)
    {
        if (sample.Frame.CaptureId == recentCaptureId) return;
        if (sample.Target != recentCaptureTarget)
        {
            recentCaptureTarget = sample.Target;
            recentCaptureGeneration++;
            recentCaptureGroup = Guid.NewGuid();
        }
        recentCaptureId = sample.Frame.CaptureId;
        recentCapturedFrames.Append(new(recentCaptureGeneration, recentCaptureId, sample.Frame, []));
    }

    private async void ShowRecentFrames(object? sender, RoutedEventArgs args)
    {
        if (workspace != Workspace.Labels || !MayReplaceEditor()) return;
        try
        {
            var savedFrames = RecentCapturedFrameLabelingPolicy.RecentLabeledFrames(store.Load())
                .Take(RecentCapturedFrameBuffer.DefaultCapacity).ToArray();
            var captureGroup = recentCaptureGroup;
            var picker = new RecentFramesWindow(savedFrames, recentCapturedFrames.Frames,
                frame => Try(() => OpenSavedLabel(frame)),
                frame => Try(() => OpenRecentCapture(frame, captureGroup)), () => Show(Workspace.Live));
            await picker.ShowDialog(this);
        }
        catch (Exception error) { SetStatus(error.Message); }
    }

    private void OpenRecentCapture(RecentCapturedFrame captureFrame, Guid captureGroup)
    {
        var state = RecentCapturedFrameLabelingPolicy.StateForOpening(captureFrame, "game",
            (ClassPicker.SelectedItem as Choice)?.Id ?? "", CustomClasses().Select(item => item.Identifier).ToArray());
        var language = (LanguagePicker.SelectedItem as Choice)?.Id ?? ReadLanguage();
        var draft = RecentCapturedFrameLabelingPolicy.SavePredictedDraft(store, captureFrame, state, captureGroup, language);
        ResetEditor(draft);
        if (draft is null)
        {
            ContextPicker.SelectedItem = contexts.FirstOrDefault(item => item.Id == state.ContextIdentifier);
            frozen = captureFrame.Image;
            frozenCaptureGroup = captureGroup;
        }
        HardNegative.IsChecked = false;
        RefreshClasses(state.SelectedClassIdentifier);
        Show(Workspace.Labels);
        if (draft is not null) RefreshLibrary();
        SetStatus(draft is null ? "Opened an unsaved captured frame."
            : $"Opened a draft with {state.Rectangles.Count} predicted boxes.");
    }
}
