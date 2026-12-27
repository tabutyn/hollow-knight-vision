using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

internal sealed class TargetWindowCapture : IDisposable
{
    private readonly GdiWindowCapture gdi = new();
    private LinuxX11GameWindow? linux;

    public BgraFrame Capture(HollowKnightWindow window, long captureId) => OperatingSystem.IsLinux()
        ? (linux ??= new LinuxX11GameWindow()).Capture(window, captureId)
        : gdi.Capture(window, captureId);

    public InputButtons? NativeInput(HollowKnightWindow window) => linux?.ReadInput(window);

    public void Dispose() => linux?.Dispose();
}
