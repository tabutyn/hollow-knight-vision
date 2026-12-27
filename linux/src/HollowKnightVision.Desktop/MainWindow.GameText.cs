using System.Diagnostics;
using System.Globalization;
using Avalonia.Interactivity;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private ProfileLaunchDetector profileLaunchDetector = new();
    private readonly CancellationTokenSource textLifetime = new();
    private GameTextReader gameTextReader = null!;
    private GameTextWindow? gameTextWindow;
    private Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence>? textStencils;
    private string? textStencilIssue;
    private Task? gameTextContext;
    private DesktopCaptureTarget? gameTextTarget;
    private long gameTextGeneration;
    private long? lastGameTextFrame;
    private string? gameTextScene;
    private string? gameTextMenu;
    private string gameTextLanguage = "en";
    private double nextTextContext;
    private bool textUpHeld;
    private string? notebookTrace;
    private int notebookTraceSequence;

    private string NotebookRoot => Path.Combine(options.SupportRoot, "Notebooks");
    private string GameTextPreference => Path.Combine(options.SupportRoot, "read-game-text-v1.txt");
    private string GameTextLanguagePreference => Path.Combine(options.SupportRoot, "game-text-language-v1.txt");

    private void InitializeGameText()
    {
        if (options.NotebookTrace is { } directory)
            notebookTrace = Path.Combine(directory, "scan-" + Guid.NewGuid().ToString("N"));
        gameTextReader = new(NotebookRoot, notebookTrace is not null);
        var enabled = false;
        gameTextLanguage = ReadLanguage();
        try
        {
            enabled = File.Exists(GameTextPreference) && bool.TryParse(File.ReadAllText(GameTextPreference), out var saved) && saved;
            if (File.Exists(GameTextLanguagePreference))
            {
                var language = File.ReadAllText(GameTextLanguagePreference).Trim();
                if (MenuStencilLiveCaptureStore.SupportedLanguages.Contains(language)) gameTextLanguage = language;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetStatus(error.Message); }
        gameTextReader.SetEnabled(enabled);
        InitializeGameTextReview();
        Closed += (_, _) =>
        {
            textLifetime.Cancel();
            ollama.Dispose();
            textLifetime.Dispose();
            gameTextWindow?.Close();
        };
    }

    private void ShowGameText(object? sender, RoutedEventArgs args)
    {
        if (gameTextWindow is { } active)
        {
            active.Activate();
            return;
        }
        var window = new GameTextWindow(SetGameTextEnabled, SetGameTextLanguage,
            SelectTextSlot, SetGameTextReviewOptions, SetGameTextGoal, ToggleGameTextModel);
        gameTextWindow = window;
        window.Closed += (_, _) => gameTextWindow = null;
        PresentGameText();
        window.Show(this);
    }

    private void SetGameTextEnabled(bool enabled)
    {
        gameTextReader.SetEnabled(enabled);
        ResetGameTextCapture();
        Try(() =>
        {
            Directory.CreateDirectory(options.SupportRoot);
            File.WriteAllText(GameTextPreference, enabled.ToString());
        });
        PresentGameText();
    }

    private void SetGameTextLanguage(string language)
    {
        if (language == gameTextLanguage) return;
        gameTextLanguage = language;
        gameTextReader.ResetFrame();
        Try(() =>
        {
            Directory.CreateDirectory(options.SupportRoot);
            File.WriteAllText(GameTextLanguagePreference, language);
        });
        PresentGameText();
    }

    private void ResetGameTextCapture()
    {
        if (gameTextReader is null) return;
        gameTextGeneration++;
        profileLaunchDetector = new();
        pendingAtlasProfile = null;
        profileAtlasSwitchFailed = false;
        lastGameTextFrame = null;
        textStencils = null;
        textStencilIssue = null;
        gameTextScene = null;
        gameTextMenu = null;
        textUpHeld = false;
        nextTextContext = 0;
        gameTextReader.ResetFrame();
        stencilDiagnostics?.ClearLive();
        ResetThinkingSight();
        PresentGameText();
    }

    private void ObserveGameText(DesktopCaptureSample? sample)
    {
        if (replayChanging || sample is null
            || FrameTimestamp(sample.Frame) is not { } timestamp)
        {
            if (lastGameTextFrame is not null) ResetGameTextCapture();
            return;
        }
        if (sample.Target != gameTextTarget)
        {
            if (gameTextTarget is not null) SelectGameTextProfile(null);
            gameTextTarget = sample.Target;
            ResetGameTextCapture();
        }
        var input = gameTextReader.Enabled ? sample.NativeInput ?? gameControls?.CaptureMovement() ?? InputButtons.None
            : InputButtons.None;
        var up = (input & InputButtons.Up) != 0;
        if (up && !textUpHeld && thinkingControl is null && gameTextReader.LatestReading is { Cues.Count: > 0 } reading
            && timestamp - reading.CapturedAt is >= 0 and <= 2.5)
            gameTextReader.BeginInspection(reading.Context, timestamp, reading.Lines);
        textUpHeld = up;

        var frame = sample.Frame;
        var matched = Volatile.Read(ref latestMatched);
        if (thinkingWindow is not null && matched is { Sample.AtlasGameplayActive: true }
            && timestamp - matched.Capture.CapturedAt is >= 0 and <= .20)
        {
            frame = matched.Capture.Image;
            timestamp = matched.Capture.CapturedAt;
        }
        if (gameTextContext is { IsCompleted: false } || timestamp < nextTextContext
            || lastGameTextFrame is { } prior && frame.CaptureId <= prior)
            return;

        nextTextContext = timestamp + (thinkingControl is null ? .16 : .09);
        lastGameTextFrame = frame.CaptureId;
        gameTextContext = ReadGameTextContextAsync(frame, timestamp, gameTextGeneration, textStencils, matched);
    }

    private async Task ReadGameTextContextAsync(BgraFrame frame, double timestamp, long generation,
        Func<BgraFrame, AutoNavigationRunner.StartupStencilEvidence>? source, HackerMatchedFrame? matched)
    {
        AutoNavigationRunner.StartupStencilEvidence evidence = default;
        string? issue = null;
        try
        {
            (source, evidence) = await Task.Run(() =>
            {
                var load = source ?? AutoNavigationRunner.CreateThinkingStencilSource(options.SupportRoot);
                return (load, load(frame));
            });
        }
        catch (Exception error)
        {
            issue = error.Message;
            Trace.TraceWarning($"Game text context could not be read. {error.Message}");
            source = _ => default;
        }
        if (closed || generation != gameTextGeneration || replayChanging) return;
        textStencils = source;
        textStencilIssue ??= issue;
        stencilDiagnostics?.PresentLive(frame, evidence, textStencilIssue);
        var menu = evidence.Menu is { IsMatch: true } recognized ? recognized : null;
        if (matched?.Capture.Image.CaptureId != frame.CaptureId) matched = Volatile.Read(ref latestMatched);
        if (matched is { Sample.AtlasGameplayActive: true } && matched.Capture.Image.CaptureId == frame.CaptureId)
            gameTextScene = matched.Sample.SceneName;
        if (menu is not null)
        {
            gameTextScene = null;
            if (menu.ContextIdentifier != gameTextMenu && menu.ContextIdentifier is ("main-title" or "select-profile" or "clear-save"))
                SelectGameTextProfile(null);
            gameTextMenu = menu.ContextIdentifier;
        }
        var gameplay = menu is null && (evidence.Hud?.EstablishesGameplay == true || gameTextScene is not null);
        if (gameplay) gameTextMenu = null;
        var imageTime = (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds;
        var profileMenu = menu is not null && imageTime - menu.SourceTimestamp is >= 0 and <= .30 ? menu : null;
        var freshGameplay = menu is null && evidence.Hud is { EstablishesGameplay: true, HoldsHealthMask: false } hud
            && imageTime - hud.SourceTimestamp is >= 0 and <= .25;
        if (profileLaunchDetector.Observe(profileMenu, freshGameplay, timestamp, generation) is { } launch)
        {
            pendingAtlasProfile = launch;
            ActivatePendingAtlasProfile();
        }
        if ((!gameTextReader.Enabled && thinkingWindow is null) || profileAtlasChanging || pendingAtlasProfile.HasValue)
            return;
        var context = menu is not null ? LabelingContractCatalog.ContextName(menu.ContextIdentifier)
            : gameplay ? gameTextScene ?? "Gameplay"
            : profileLaunchDetector.AwaitingGameplay ? GameTextNotebook.OpeningContext
            : "Game capture";
        var previous = gameTextReader.Scan;
        var work = gameTextReader.TryStart(frame, gameTextLanguage, context, timestamp);
        ObserveThinking(frame, timestamp, generation, context, gameplay, menu, evidence.Hud, matched);
        if (!ReferenceEquals(previous, gameTextReader.Scan)) PresentGameText();
        if (work is not null) _ = ReadGameTextAsync(work, textLifetime.Token);
    }

    private string TextSlotDirectory(int slot) => Path.Combine(NotebookRoot, "Profiles", $"slot-{slot}");

    private void RememberTextProfile(SaveProfileAtlas profile)
    {
        var directory = TextSlotDirectory(profile.Slot);
        Directory.CreateDirectory(directory);
        if (SaveProfileAtlas.Read(directory) != profile) profile.Write(directory);
    }

    private void SelectTextSlot(int slot)
    {
        Try(() =>
        {
            if (slot == 0)
            {
                SelectGameTextProfile(null);
                return;
            }
            var profile = SaveProfileAtlas.Read(TextSlotDirectory(slot));
            if (profile is null && SaveProfileAtlas.Read(SelectedGameplayWorld()) is { } active
                && active.Slot == slot) profile = active;
            profile ??= new SaveProfileAtlas(slot, Guid.NewGuid());
            RememberTextProfile(profile);
            SelectGameTextProfile(profile);
        });
        PresentGameText();
    }

    private async Task ReadGameTextAsync(GameTextReader.Work work, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        IReadOnlyList<GameTextLine> lines = [];
        string? issue = null;
        try { lines = await Task.Run(() => LinuxGameTextRecognition.ReadAsync(work.Image, work.Language, token)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { issue = error.GetBaseException().Message; }
        if (closed || !gameTextReader.Complete(work, lines, Stopwatch.GetElapsedTime(start).TotalMilliseconds, ControlClock(), issue))
            return;
        PresentGameText();
        if (notebookTrace is not null && gameTextReader.Scan is not null && gameTextReader.Issue is null)
            TraceGameTextScan(work);
    }

    private void TraceGameTextScan(GameTextReader.Work work)
    {
        var directory = notebookTrace!;
        var sequence = ++notebookTraceSequence;
        var name = sequence.ToString("D6", CultureInfo.InvariantCulture);
        var json = gameTextReader.ScanTrace(sequence, name + ".png", work.CapturedAt);
        // Tracing uses the clean scan image and a complete snapshot from this dispatcher turn.
        try
        {
            Directory.CreateDirectory(directory);
            PngWriter.Write(work.Image, Path.Combine(directory, name + ".png"));
            var path = Path.Combine(directory, name + ".json");
            File.WriteAllBytes(path + ".tmp", json);
            File.Move(path + ".tmp", path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning($"Notebook trace failed. {error.Message}"); }
    }

    private void PresentGameText() => gameTextWindow?.Present(gameTextReader, gameTextLanguage,
        gameTextReviewOptions, gameTextReviewStatus, gameTextModelLoad is not null);
}
