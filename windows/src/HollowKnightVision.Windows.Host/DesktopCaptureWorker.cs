using System.Diagnostics;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

internal static class DesktopCaptureWorker
{
    internal static async Task<int> RunAsync(TextWriter errors, int? parentProcessId = null)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            errors.WriteLine("The capture process requires Linux or Windows.");
            return 2;
        }
        WindowsDpiAwareness.TryEnablePerMonitorV2();
        using var parent = ParentProcess(parentProcessId);
        if (parentProcessId.HasValue && parent is null) return 0;
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += Stop;
        try
        {
            using var capture = new TargetWindowCapture();
            using var output = Console.OpenStandardOutput();
            using var cadence = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            HollowKnightWindow? window = null;
            long captureId = 0;
            var previousIssue = "";
            while (!cancellation.IsCancellationRequested && parent?.HasExited != true)
            {
                BgraFrame? frame = null;
                InputButtons? nativeInput = null;
                try
                {
                    window ??= HollowKnightWindowLocator.FindBest();
                    if (window is null)
                        throw new InvalidOperationException("Waiting for a Hollow Knight window.");
                    frame = CpuBgraNormalizer.Normalize(capture.Capture(window, ++captureId));
                    nativeInput = capture.NativeInput(window);
                    previousIssue = "";
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    window = null;
                    if (error.Message != previousIssue)
                    {
                        errors.WriteLine(error.Message);
                        previousIssue = error.Message;
                    }
                }
                if (frame is not null && window is not null)
                {
                    DesktopFrameStream.Write(output, frame, new(window.Handle, window.ProcessId), nativeInput);
                    await cadence.WaitForNextTickAsync(cancellation.Token).ConfigureAwait(false);
                }
                else await Task.Delay(350, cancellation.Token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 0; }
        catch (IOException) { return 0; } // The desktop closed its capture pipe.
        catch (DllNotFoundException error) { errors.WriteLine(error.Message); return 2; }
        finally { Console.CancelKeyPress -= Stop; }

        void Stop(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            cancellation.Cancel();
        }
    }

    private static Process? ParentProcess(int? id)
    {
        if (!id.HasValue) return null;
        try { return Process.GetProcessById(id.Value); }
        catch (ArgumentException) { return null; }
    }
}
