using System.Diagnostics;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource gameLaunchLifetime = new();
    private GameLaunchWindow? gameLaunchWindow;
    private bool launchingGame;
    private int? stockGameProcess;

    private bool StockGameSelected => stockGameProcess is { } pid && capture.Sample?.Target.ProcessId == pid;

    private void InitializeGameLaunch()
    {
        Opened += async (_, _) =>
        {
            if (options.GameMode is { } mode)
                await LaunchGameAsync(() => LinuxGameLaunch.Resolve(mode, options.GamePath, options.Standalone));
            else if (options.GamePath is not null || options.Standalone)
                ShowGameLauncher(this, new());
        };
        Closed += (_, _) =>
        {
            gameLaunchLifetime.Cancel();
            gameLaunchLifetime.Dispose();
        };
    }

    private async void ShowGameLauncher(object? sender, RoutedEventArgs args)
    {
        if (launchingGame) return;
        if (gameLaunchWindow is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new GameLaunchWindow(options.GamePath, options.Standalone);
        gameLaunchWindow = window;
        LinuxGameLaunch? selection;
        try { selection = await window.ShowDialog<LinuxGameLaunch?>(this); }
        finally { gameLaunchWindow = null; }
        if (selection is not null) await LaunchGameAsync(() => selection);
    }

    private async Task LaunchGameAsync(Func<LinuxGameLaunch> resolve)
    {
        if (launchingGame || closed) return;
        if (controlsChanging || recordingChanging || replayChanging || gameControls?.IsRecording == true
            || BotDemonstrationBusy || botRun is not null || thinkingControl is not null || playerOpsBusy
            || profileAtlasChanging || gameplayRecorder is not null)
        {
            SetStatus("Finish the current game operation before launching Hollow Knight.");
            return;
        }
        launchingGame = true;
        try
        {
            SetStatus("Finding the selected Hollow Knight installation…");
            var token = gameLaunchLifetime.Token;
            var (selection, alreadyRunning, steam) = await Task.Run(() =>
            {
                var selection = resolve();
                var running = HollowKnightWindowLocator.FindBest();
                if (running is not null && ProcessExecutable(running.ProcessId) != selection.Executable)
                    throw new InvalidOperationException("A different Hollow Knight is open on this display. Close it before launching this one.");
                return (selection, running is not null,
                    !selection.Standalone && HollowKnightGameLauncher.UsesLinuxSteam(selection.Executable));
            }, token);
            token.ThrowIfCancellationRequested();
            if (gameControls is not null) await DisconnectControlsAsync();
            token.ThrowIfCancellationRequested();
            using var process = alreadyRunning ? null : HollowKnightGameLauncher.Start(selection.Executable, selection.Standalone);
            SetStatus(alreadyRunning ? "Connecting to the running Hollow Knight window…"
                : steam ? "Waiting for Steam to open Hollow Knight…" : "Waiting for the Hollow Knight window…");
            var sample = await WaitForLaunchedGameAsync(selection.Executable, process, steam, token);
            stockGameProcess = selection.Mode == GameRuntimeMode.Normal ? sample.Target.ProcessId : null;
            if (selection.Mode == GameRuntimeMode.Modded) StartGameReceiver();
            var focus = !alreadyRunning || await Task.Run(() => HollowKnightWindowLocator.TryActivateLinuxCaptureTarget(sample.Target), token);
            if (!closed)
                SetStatus(selection.Mode == GameRuntimeMode.Modded
                    ? "Modded Hollow Knight is open. Waiting for the receiver."
                    : focus ? "Normal Hollow Knight is open." : "Normal Hollow Knight is open. Select its game window to play.");
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) { if (!closed) SetStatus(error.Message); }
        finally { launchingGame = false; }
    }

    private async Task<DesktopCaptureSample> WaitForLaunchedGameAsync(string executable, Process? process,
        bool steam, CancellationToken token)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(45 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (capture.Sample is { } sample && FrameTimestamp(sample.Frame) is not null
                && ProcessExecutable(sample.Target.ProcessId) == executable)
                return sample;
            if (!steam && process?.HasExited == true)
                throw new InvalidOperationException($"Hollow Knight exited before opening a window (code {process.ExitCode}). Check the game log.");
            await Task.Delay(200, token);
        }
        throw new InvalidOperationException(steam
            ? "Steam did not open a Hollow Knight window. Check the active account and its game library."
            : "Hollow Knight did not open a capturable window. Check the game log and the Xorg or XWayland session.");
    }

    private static string? ProcessExecutable(int processId)
    {
        try { return File.ResolveLinkTarget($"/proc/{processId}/exe", returnFinalTarget: false)?.FullName; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
