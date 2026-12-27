using Avalonia.Interactivity;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private sealed record PlayerOpsScope(WindowsGameControlForwarder Receiver, DesktopCaptureTarget Target,
        Guid Session, string Scene);

    private PlayerOpsWindow? playerOpsWindow;
    private PlayerOpsScope? playerOpsDraftScope;
    private bool playerOpsBusy;
    private bool closeAfterPlayerOps;
    private PlayerOpsPreferences PlayerOpsSettings => new(options.SupportRoot);

    private PlayerOpsScope? CurrentPlayerOpsScope()
    {
        if (closed || gameControls is not { IsConnected: true, PlayerOpsAvailable: true, IsRecording: false } receiver
            || capture.Sample is not { NativeInput: null } sample || FrameTimestamp(sample.Frame) is null
            || !receiver.TryGetFreshGroundTruth(TrialTelemetryAge, out var truth)
            || !truth.AtlasGameplayActive.GetValueOrDefault() || !truth.HeroAvailable || string.IsNullOrWhiteSpace(truth.SceneName)
            || receiver.PauseState is not (GamePauseState.Ready or GamePauseState.Unavailable)
            || controlsChanging || recordingChanging || replayChanging || BotDemonstrationBusy || transferringLibrary
            || ProfileAtlasHeld
            || botRun is not null || thinkingControlAllowed || thinkingControl is not null || preparingFreshBotTrial
            || trialCheckpointCancellation is not null || pressedGameKeys.Count != 0 || gamePointer is not null) return null;
        return new(receiver, sample.Target, truth.SessionId, truth.SceneName);
    }

    private bool CanResetPlayerRoom(PlayerOpsScope scope) => scope.Receiver.RoomResetAvailable
        && !atlasLive && atlasOperation is null && atlasFrameJob is null && atlasAutosave is null
        && !gameplayMapping && gameplayOperation is null && gameplayFrameJob is null
        && gameplayRecorder is null && !finishingGameplayRecording;

    private async void ShowPlayerOps(object? sender, RoutedEventArgs args)
    {
        if (playerOpsBusy || playerOpsWindow is not null || CurrentPlayerOpsScope() is null) return;
        var window = new PlayerOpsWindow(PlayerOpsSettings.LoadRandomizeAfterLabel(defaultValue: false),
            enabled =>
            {
                try { PlayerOpsSettings.SaveRandomizeAfterLabel(enabled); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ReportPlayerOps(error.Message); }
            }, action => _ = RunPlayerOpsAsync(action));
        playerOpsWindow = window;
        playerOpsDraftScope = null;
        window.Opened += (_, _) => _ = RunPlayerOpsAsync(PlayerToolAction.Query);
        window.Closing += (_, eventArgs) => eventArgs.Cancel = playerOpsBusy;
        try { await window.ShowDialog(this); }
        finally
        {
            playerOpsWindow = null;
            playerOpsDraftScope = null;
        }
    }

    private void RefreshPlayerOpsUi()
    {
        if (workspace != Workspace.Controls && playerOpsWindow is null) return;
        var scope = CurrentPlayerOpsScope();
        PlayerOpsButton.IsEnabled = scope is not null && !playerOpsBusy;
        if (playerOpsWindow is not { } window) return;
        if (scope is not null && playerOpsDraftScope is { } draft && draft != scope)
        {
            playerOpsDraftScope = null;
            window.ResetState();
            window.SetStatus("The gameplay session changed. Load its current state before applying edits.");
        }
        window.SetAvailability(scope is not null, scope is not null && CanResetPlayerRoom(scope), playerOpsBusy);
    }

    private async Task RunPlayerOpsAsync(PlayerToolAction action)
    {
        if (playerOpsBusy || CurrentPlayerOpsScope() is not { } scope) return;
        var window = playerOpsWindow;
        if (action is PlayerToolAction.Apply or PlayerToolAction.Invincibility && playerOpsDraftScope != scope)
        {
            window?.RestoreInvincibility();
            ReportPlayerOps("Load the current player state before editing it.");
            return;
        }
        var draft = action == PlayerToolAction.Apply ? window?.ReadDraft() : null;
        if (action == PlayerToolAction.Apply && draft is null) return;
        if (action == PlayerToolAction.ResetRoom && !CanResetPlayerRoom(scope))
        {
            ReportPlayerOps("Finish recording or mapping before resetting the room.");
            return;
        }

        playerOpsBusy = true;
        RefreshPlayerOpsUi();
        ReportPlayerOps(action == PlayerToolAction.ResetRoom ? "Resetting the room…" : "Waiting for the receiver…");
        try
        {
            ReceiverPlayerOpsAcknowledgement? reply;
            switch (action)
            {
                case PlayerToolAction.Query:
                    reply = await Send(ReceiverPlayerOpsCommand.Query);
                    break;
                case PlayerToolAction.Apply:
                    reply = await Send(session => ReceiverPlayerOpsCommand.Apply(session, draft!));
                    break;
                case PlayerToolAction.Invincibility:
                case PlayerToolAction.Randomize:
                    var enabled = window?.WantsInvincibility == true;
                    var current = await Send(ReceiverPlayerOpsCommand.Query);
                    if (current is not { Accepted: true, State: { } state })
                    {
                        HandleReply(current, action, scope);
                        return;
                    }
                    if (scope != CurrentPlayerOpsScope() || window is not null && !ReferenceEquals(window, playerOpsWindow))
                    {
                        window?.RestoreInvincibility();
                        ReportPlayerOps("The gameplay session changed before the update.");
                        return;
                    }
                    var requested = action == PlayerToolAction.Randomize ? PlayerTestState.Randomized(state.Invincible)
                        : state with { Invincible = enabled };
                    reply = await Send(session => ReceiverPlayerOpsCommand.Apply(session, requested));
                    break;
                case PlayerToolAction.RestoreEnemies:
                    reply = await Send(ReceiverPlayerOpsCommand.RestoreEnemies);
                    break;
                case PlayerToolAction.ResetRoom:
                    scope.Receiver.ReleaseAll();
                    reply = await Send(ReceiverPlayerOpsCommand.ResetRoom);
                    if (reply is { ConfirmsRoomReset: true } && reply.ResetScene == scope.Scene)
                    {
                        controlFrames.Reset();
                        Volatile.Write(ref latestMatched, null);
                        controlCaptureGeneration++;
                        ResetGameTextCapture();
                        var message = await ResetPlayerRoomAtlasesAsync();
                        ReportPlayerOps(message);
                        if (reply.State is { } resetState)
                        {
                            playerOpsDraftScope = scope;
                            window?.SetPlayerState(resetState.Normalized());
                        }
                    }
                    else HandleReply(reply, action, scope);
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
            HandleReply(reply, action, scope);
        }
        catch (Exception error)
        {
            window?.RestoreInvincibility();
            ReportPlayerOps(error.Message);
        }
        finally
        {
            playerOpsBusy = false;
            RefreshPlayerOpsUi();
            if (closeAfterPlayerOps)
            {
                closeAfterPlayerOps = false;
                Close();
            }
        }

        Task<ReceiverPlayerOpsAcknowledgement?> Send(Func<Guid, ReceiverPlayerOpsCommand> command) =>
            scope.Receiver.PerformPlayerOpsAsync(command, requiredSession: scope.Session);
    }

    private void HandleReply(ReceiverPlayerOpsAcknowledgement? reply, PlayerToolAction action, PlayerOpsScope scope)
    {
        if (reply is not { Accepted: true } || action == PlayerToolAction.ResetRoom)
        {
            playerOpsWindow?.RestoreInvincibility();
            ReportPlayerOps(reply?.Failure ?? (action == PlayerToolAction.ResetRoom && reply?.Accepted == true
                ? "The receiver did not confirm the requested room." : "The receiver did not complete the player operation."));
            return;
        }
        if (scope != CurrentPlayerOpsScope())
        {
            playerOpsWindow?.RestoreInvincibility();
            ReportPlayerOps("The gameplay session changed. Load its current state.");
            return;
        }
        if (reply.State is { } state)
        {
            playerOpsDraftScope = scope;
            playerOpsWindow?.SetPlayerState(state.Normalized(), updateDraft: action != PlayerToolAction.Invincibility);
        }
        else if (action != PlayerToolAction.RestoreEnemies)
        {
            playerOpsWindow?.RestoreInvincibility();
            ReportPlayerOps("The receiver returned no player state.");
            return;
        }
        ReportPlayerOps(action == PlayerToolAction.RestoreEnemies
            ? $"Enemies restored{(reply.EnemiesRestored is { } count ? $" ({count:N0})" : "")}."
            : action == PlayerToolAction.Query ? "Loaded player state." : "Player state updated.");
    }

    private void ReportPlayerOps(string message)
    {
        if (playerOpsWindow is { } window) window.SetStatus(message);
        if (!closed) SetStatus(message);
    }

    private async Task<string> ResetPlayerRoomAtlasesAsync()
    {
        var errors = new List<string>();
        string? previousWorld = null;
        string? hackerBackup = null;
        try
        {
            var currentWorld = gameplayMap?.WorldDirectory
                ?? (File.Exists(SelectedGameplayWorldFile) || Directory.Exists(ActiveGameplayWorld) ? SelectedGameplayWorld() : null);
            if (currentWorld is not null && File.Exists(Path.Combine(currentWorld, "manifest.json"))) previousWorld = currentWorld;
            var next = NewGameplayWorld("reset");
            var fresh = await Task.Run(() =>
            {
                Directory.CreateDirectory(next);
                if (currentWorld is not null) SaveProfileAtlas.PreserveOwner(currentWorld, next);
                return CreateGameplayMap(next);
            });
            RememberGameplayWorld(next);
            gameplayGeneration++;
            InstallGameplayMap(fresh);
        }
        catch (Exception error) { errors.Add($"Gameplay Atlas could not restart. {error.Message}"); }

        try
        {
            var current = atlasCapture;
            var offsets = new Dictionary<string, AtlasPoint>(atlasOffsets);
            var profile = atlasProfile;
            var (fresh, backup, owner) = await Task.Run(() =>
            {
                var (previous, owner) = atlasInitialized ? (current.Archive(offsets), profile) : ReadCurrentHackerAtlas();
                string? copy = null;
                if (previous is { Rooms.Count: > 0 })
                {
                    var directory = Path.Combine(options.SupportRoot, "hacker-atlas-v1", "room-reset-backups");
                    copy = Path.Combine(directory, $"hacker-{Guid.NewGuid():N}.zip");
                    HackerAtlasArchiveStore.SaveFile(copy, previous, owner);
                }
                var empty = new HackerAtlasCapture(hud: AutoNavigationRunner.ReadHudStencil(options.SupportRoot));
                WriteCurrentHackerAtlas(empty.Archive(new Dictionary<string, AtlasPoint>()), owner);
                return (empty, copy, owner);
            });
            hackerBackup = backup;
            ReplaceAtlas(fresh, owner, null, fresh.Snapshot(), needsSave: false);
            savedAtlasRevision = atlasRevision;
        }
        catch (Exception error) { errors.Add($"Hacker Atlas could not restart. {error.Message}"); }

        var messages = new List<string> { "Room reset." };
        messages.AddRange(errors);
        if (previousWorld is not null) messages.Add($"Previous Gameplay world is at {previousWorld}.");
        if (hackerBackup is not null) messages.Add($"Hacker backup is at {hackerBackup}.");
        return string.Join(Environment.NewLine, messages);
    }
}
