using Avalonia.Controls;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private GroundDiagnosticsWindow? liveGroundDiagnostics;

    private void ShowGroundDiagnostics(object? sender, RoutedEventArgs args)
    {
        if (liveGroundDiagnostics is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new GroundDiagnosticsWindow(options.SupportRoot, frame => Detect(frame, 0).Detections, () => capture.Frame);
        liveGroundDiagnostics = window;
        window.Closed += (_, _) => liveGroundDiagnostics = null;
        window.Show(this);
    }

    private void InspectRecordingGround(Window owner, BgraFrame frame, VisualReplayGroundInput? input, string title)
    {
        var window = new GroundDiagnosticsWindow(options.SupportRoot, image => Detect(image, 0).Detections);
        window.Show(owner);
        window.InspectRecording(frame, input, title);
    }
}
