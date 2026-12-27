using System.ComponentModel;
using System.Diagnostics;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class CaptureProcess(string executable) : IDisposable
{
    private readonly CancellationTokenSource stopped = new();
    private DesktopCaptureSample? sample;
    private string status = "Connecting to the capture process…";

    internal DesktopCaptureSample? Sample => Volatile.Read(ref sample);
    internal BgraFrame? Frame => Sample?.Frame;
    internal string Status => Volatile.Read(ref status);

    internal async Task RunAsync()
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--stream-frames");
        start.ArgumentList.Add("--parent");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Could not start the capture process.");
            using var stopChild = stopped.Token.Register(() => Terminate(process));
            var errors = ReadErrors(process.StandardError, stopped.Token);
            try
            {
                while (await DesktopFrameStream.ReadAsync(process.StandardOutput.BaseStream, stopped.Token).ConfigureAwait(false)
                    is { } next)
                {
                    Volatile.Write(ref sample, next);
                    Volatile.Write(ref status, "Hollow Knight · live");
                }
                await process.WaitForExitAsync(stopped.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                if (process.ExitCode == 0) Volatile.Write(ref status, "Capture stopped.");
                else if (Status == "Hollow Knight · live" || Status == "Connecting to the capture process…")
                    Volatile.Write(ref status, $"Capture exited with code {process.ExitCode}.");
            }
            finally { Terminate(process); }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            Volatile.Write(ref status, error.Message);
        }
        finally { Volatile.Write(ref sample, null); }
    }

    private async Task ReadErrors(StreamReader input, CancellationToken token)
    {
        while (await input.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            Volatile.Write(ref sample, null);
            Volatile.Write(ref status, line);
        }
    }

    internal static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    public void Dispose() => stopped.Cancel();
}
