using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private StencilDiagnosticsWindow? stencilDiagnostics;

    private void ShowStencilDiagnostics(object? sender, RoutedEventArgs args) => OpenStencilDiagnostics().FollowLive();

    private async Task InspectStencilReferenceAsync(SavedLabelingExample example) =>
        await OpenStencilDiagnostics().OpenReferenceAsync(example.ImagePath, options.SupportRoot);

    private StencilDiagnosticsWindow OpenStencilDiagnostics()
    {
        if (stencilDiagnostics is { } existing)
        {
            existing.Activate();
            return existing;
        }
        var window = new StencilDiagnosticsWindow(options.SupportRoot, ResetGameTextCapture);
        stencilDiagnostics = window;
        window.Closed += (_, _) => stencilDiagnostics = null;
        window.Show(this);
        return window;
    }
}
