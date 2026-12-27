using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed class FreshBotStartup(BotDemoSession session,
        Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> stencils)
    {
        internal BotDemoSession Session { get; } = session;
        internal Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence> Stencils { get; } = stencils;
        internal Task<BotDemoFrame>? Pending { get; set; }
        internal long LastFrame { get; set; }
        internal double? GameplayAt { get; set; }
    }

    private bool preparingFreshBotTrial;
    private string? lastBotDemoArchive;
    private string BotDemoArchiveRoot => Path.Combine(BotRoot, "save-archives");

    private bool CanStartBotPlayback => !closed && workspace == Workspace.Controls
        && capture.Sample is { NativeInput: null } && gameControls?.CanBeginBotControl == true
        && !controlsChanging && !recordingChanging && !replayChanging && !transferringLibrary
        && !BotDemonstrationBusy && trialCheckpointCancellation is null && !playerOpsBusy;

    private async void StartFreshBotTrial(object? sender, RoutedEventArgs args)
    {
        if (!CanStartBotPlayback || botRun is not null || preparingFreshBotTrial
            || capture.Sample is not { } sample || gameControls is not { } receiver) return;
        var domain = BotDomain.SelectedIndex == 1 ? BotCaptureDomain.Hacker : BotCaptureDomain.Gameplay;
        preparingFreshBotTrial = true;
        try
        {
            var (saves, stencils) = await Task.Run(() =>
            {
                var path = GameSaveDirectory(sample.Target.ProcessId);
                return (path, AutoNavigationRunner.CreateBotDemoStencilSource(options.SupportRoot));
            });
            if (!SameGame()) return;
            if (!await ConfirmFreshBotTrialAsync(saves)) return;
            if (!SameGame())
            {
                SetStatus("The captured game or its receiver changed. Start the fresh trial again.");
                return;
            }

            var archive = new BotDemoSaveArchive(saves, BotDemoArchiveRoot);
            trialReturnPoint = null;
            await StartBotPlaybackAsync(receiver, sample.Target, domain, new(new(archive, ControlClock()), stencils));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (!closed) SetStatus(error.Message);
        }
        finally { preparingFreshBotTrial = false; }

        bool SameGame() => CanStartBotPlayback && ReferenceEquals(gameControls, receiver)
            && capture.Sample is { } current && current.Target == sample.Target && FrameTimestamp(current.Frame) is not null;
    }

    private static string GameSaveDirectory(int processId)
    {
        // Use the captured game's environment. A separate game may use a private Unity configuration.
        if (processId <= 1) throw new InvalidOperationException("The captured game process is unavailable.");
        var environment = File.ReadAllText($"/proc/{processId}/environ").Split('\0');
        var config = ReadPath("XDG_CONFIG_HOME");
        if (config is null)
        {
            var home = ReadPath("HOME") ?? throw new InvalidOperationException("The captured game's home directory is unavailable.");
            config = Path.Combine(home, ".config");
        }
        var saves = Path.GetFullPath(Path.Combine(config, "unity3d", "Team Cherry", "Hollow Knight"));
        if (!Directory.Exists(saves)) throw new DirectoryNotFoundException($"The captured game's save directory is unavailable. {saves}");
        return saves;

        string? ReadPath(string name)
        {
            var prefix = name + "=";
            var value = environment.FirstOrDefault(entry => entry.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
            return Path.IsPathFullyQualified(value ?? "") ? value : null;
        }
    }

    private Task<bool> ConfirmFreshBotTrialAsync(string saves)
    {
        var confirm = new Button { Content = "Archive and start", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, confirm }
        };
        var dialog = new Window
        {
            Title = "Start a fresh bot trial", Width = 465, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Vision will verify a backup of slot 4 before replacing it with a new save.",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock { Text = saves, TextWrapping = TextWrapping.Wrap },
                    actions
                }
            }
        };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(this);
    }

    private async Task<bool> RestoreFocusAfterTrialConfirmationAsync()
    {
        // Wait for the owner's activation before taking a lease. Closing an owned dialog
        // can deliver its focus changes after the confirmation task completes.
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnActivated(object? sender, EventArgs args) => activated.TrySetResult();
        Activated += OnActivated;
        try
        {
            if (!IsActive) Activate();
            if (await Dispatcher.UIThread.InvokeAsync(() => IsActive, DispatcherPriority.ApplicationIdle)) return true;
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
            return IsActive;
        }
        catch (TimeoutException) { return false; }
        finally { Activated -= OnActivated; }
    }

    private bool AdvanceFreshBotTrial(LiveBotRun run, FreshBotStartup startup, BgraFrame frame)
    {
        var now = ControlClock();
        if (startup.Session.CheckTimeout(now) is { } expired)
        {
            StopBotPlayback(expired.Issue, "trial-startup-timeout");
            return false;
        }
        if (!IsActive) return false;
        if (startup.Pending is { IsCompleted: true } finished)
        {
            startup.Pending = null;
            if (!finished.IsCompletedSuccessfully)
            {
                StopBotPlayback(finished.Exception?.GetBaseException().Message ?? "Trial stencil capture stopped.", "trial-startup-failed");
                return false;
            }
            var measured = finished.Result;
            if (measured.Context is { } menu && (startup.Session.Phase == BotDemoPhase.Opening
                || startup.Session.Phase == BotDemoPhase.LeavingProfile && menu != "select-profile"))
            {
                StopBotPlayback("A menu appeared during the opening. The bot released controls.", "trial-opening-interrupted");
                return false;
            }
            var decision = startup.Session.Observe(measured, now);
            lastBotDemoArchive = startup.Session.Backup?.Directory ?? lastBotDemoArchive;
            run.Update = new(startup.Session.Status);
            if (decision.Phase == BotDemoPhase.Stopped)
            {
                StopBotPlayback(decision.Issue, "trial-startup-failed");
                return false;
            }
            if (decision.Buttons != InputButtons.None)
            {
                var deadline = Math.Min(ControlClock() + .09, measured.CapturedAt + .35);
                var canSend = decision.Buttons is not (InputButtons.Inventory or InputButtons.PauseMenu)
                    || run.Receiver.MenuShortcutsAvailable;
                if (!canSend || !run.Receiver.RenewBotControl(run.Owner, decision.Buttons, deadline))
                {
                    StopBotPlayback("Trial menu input expired or the receiver refused it.", "trial-input-rejected");
                    return false;
                }
            }
        }
        if (startup.Session.Phase == BotDemoPhase.Gameplay)
        {
            startup.GameplayAt ??= now;
            if (run.Receiver.TryGetFreshGroundTruth(TrialTelemetryAge, out var truth) && truth.AtlasGameplayActive == true)
            {
                run.Receiver.NeutralizeBotControl(run.Owner);
                run.Receiver.BotInputSent += run.RecordInput;
                run.Update = new(BotPlaybackUpdate.WaitingForFrame);
                return true;
            }
            if (now - startup.GameplayAt > 25)
                StopBotPlayback("The receiver did not confirm gameplay after the opening.", "trial-handoff-timeout");
            return false;
        }
        if (startup.Pending is null && frame.CaptureId > startup.LastFrame && FrameTimestamp(frame) is { } timestamp)
        {
            startup.LastFrame = frame.CaptureId;
            var match = Volatile.Read(ref latestMatched);
            startup.Pending = Task.Run(() =>
            {
                var evidence = startup.Stencils(frame);
                var frameTime = (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds;
                var gameplay = evidence.Menu is not { IsMatch: true } && (evidence.Hud is { EstablishesGameplay: true } hud
                    && frameTime - hud.SourceTimestamp is >= 0 and <= .25
                    || match is { Sample.AtlasGameplayActive: true } && match.Capture.Image.CaptureId == frame.CaptureId);
                return BotDemoFrame.FromVision(timestamp, frameTime, gameplay, evidence.Menu);
            });
        }
        return false;
    }
}
