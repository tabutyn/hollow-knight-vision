using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow : Window
{
    private enum Workspace { Live, Controls, Atlas, GameplayAtlas, Labels, Models, Bot }
    private sealed record Choice(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record LibraryItem(SavedLabelingExample Example)
    {
        public override string ToString() => $"{LabelingContractCatalog.ContextName(Example.Manifest.ContextIdentifier)} · "
            + $"{Example.Manifest.CreatedAt.ToLocalTime():g} · {Example.Manifest.Annotations.Count} boxes";
    }

    private sealed record RunItem(LabelingModelCandidate Candidate)
    {
        public override string ToString() => Candidate.Summary.CompletedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    private sealed record EditState(LabelingExampleAnnotation[] Boxes, string[] Empty);
    private sealed record DetectorFrame(BgraFrame Frame, IReadOnlyList<ObjectDetection> Detections, int Generation);

    private readonly DesktopOptions options;
    private readonly LabelingExampleStore store;
    private readonly UserObjectCatalog catalog;
    private readonly LabelingModelLifecycle models;
    private readonly LabelingModelVersionStore modelVersions;
    private readonly string datasetsRoot;
    private readonly string runsRoot;
    private readonly string packageRoot;
    private readonly CaptureProcess capture;
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private readonly Stack<EditState> undo = new();
    private readonly List<LabelingExampleAnnotation> boxes = [];
    private readonly HashSet<string> knownEmpty = new(StringComparer.Ordinal);
    private readonly object detectorGate = new();
    private readonly Choice[] contexts;
    private readonly Choice[] languages;

    private Workspace workspace;
    private BgraFrame? frozen;
    private Guid? frozenCaptureGroup;
    private BgraFrame? shown;
    private SavedLabelingExample? saved;
    private DateTime savedRevision;
    private bool dirty;
    private bool synchronizing;
    private bool closed;
    private CancellationTokenSource? training;
    private OnnxObjectDetectorSet? detector;
    private bool detectorLoaded;
    private int detectorGeneration;
    private Task<DetectorFrame>? inference;
    private BgraFrame? submitted;
    private string detectorIssue = "";

    public MainWindow()
    {
        options = App.Options;
        InitializeComponent();
        store = new(Path.Combine(options.SupportRoot, "labeling-v1", "examples"));
        catalog = new(Path.Combine(options.SupportRoot, "object-catalog-v1.json"));
        datasetsRoot = Path.Combine(options.SupportRoot, "training-v1", "datasets");
        runsRoot = Path.Combine(options.SupportRoot, "training-v1", "runs");
        packageRoot = options.PackageRoot;
        modelVersions = new(Path.Combine(options.SupportRoot, "models-v1"));
        models = new(new LabelingModelReviewStore(runsRoot, datasetsRoot), modelVersions);
        capture = new(options.HostExecutable);
        contexts = LabelingContractCatalog.ScreenContexts.Select(item =>
            new Choice(item.Identifier, LabelingContractCatalog.ContextName(item.Identifier))).ToArray();
        languages = MenuStencilLiveCaptureStore.SupportedLanguages
            .Order(StringComparer.Ordinal).Select(code => new Choice(code, CultureInfo.GetCultureInfo(code).DisplayName)).ToArray();
        ContextPicker.ItemsSource = contexts;
        LanguagePicker.ItemsSource = languages;
        ResetEditor();
        Viewport.AnnotationCommitted += CommitAnnotation;
        Viewport.SelectionChanged += SetAnnotationSelection;
        previewTimer.Tick += (_, _) => RefreshPreview();
        Opened += (_, _) =>
        {
            _ = Task.Run(capture.RunAsync);
            previewTimer.Start();
            Try(RefreshLibrary);
            if (options.AutomationControl) StartTrialControl();
        };
        Closing += (_, args) =>
        {
            if (gymTrainingWindow is { IsRunning: true } gym)
            {
                args.Cancel = true;
                closeAfterGymTraining = true;
                gym.StopAndClose();
                return;
            }
            if (transferringLibrary || deletingBotClip || libraryResetBusy || confirmingLibraryReset)
            {
                args.Cancel = true;
                return;
            }
            if (dirty)
            {
                args.Cancel = true;
                Show(Workspace.Labels);
                SetStatus("Save or discard the current labels before closing.");
                return;
            }
            if (botTraining is { } runningBotTraining)
            {
                args.Cancel = true;
                closeAfterBotTraining = true;
                runningBotTraining.Cancel();
                return;
            }
            if (playerOpsBusy)
            {
                args.Cancel = true;
                closeAfterPlayerOps = true;
                return;
            }
            if (profileAtlasChanging)
            {
                args.Cancel = true;
                closeAfterProfileAtlas = true;
                return;
            }
            if (FinishBotDemonstrationBeforeClose())
            {
                args.Cancel = true;
                return;
            }
            if (gameControls is not null || controlsChanging || recordingChanging)
            {
                args.Cancel = true;
                closeAfterControlsChange = true;
                if (!controlsChanging && !recordingChanging) _ = DisconnectControlsAsync();
                return;
            }
            if (FinishGameplayMapBeforeClose() || FinishAtlasBeforeClose() || FinishBotEvaluationsBeforeClose())
            {
                args.Cancel = true;
                return;
            }
            if (factoryResetRequested)
            {
                args.Cancel = true;
                _ = CompleteFactoryResetAsync();
            }
        };
        Closed += (_, _) =>
        {
            closed = true;
            previewTimer.Stop();
            if (trialControl is { } listener) _ = listener.DisposeAsync();
            capture.Dispose();
            training?.Cancel();
            stencilSetup?.Close();
            stencilDiagnostics?.Close();
            Viewport.ReleaseImage();
            AtlasView.Release();
            GameplayAtlasView.Release();
            // The current CPU inference owns this lock until it releases the model.
            _ = Task.Run(() => { lock (detectorGate) detector?.Dispose(); });
        };
        KeyDown += HandleEditorKey;
        InitializeControls();
        InitializeGameLaunch();
        InitializeAtlas();
        InitializeGameplayAtlas();
        InitializeGameText();
        Show(Workspace.Live);
    }

    private void RefreshPreview()
    {
        if (libraryResetBusy || factoryResetRequested) return;
        var sample = capture.Sample;
        var current = sample?.Frame;
        RefreshLabelGamePause(sample);
        if (sample is not null && workspace != Workspace.Labels) RememberRecentFrame(sample);
        CaptureStatus.Text = capture.Status;
        if (stencilSetup is { } setup) setup.SetCaptureAvailable(current is not null && FrameTimestamp(current) is not null);
        RefreshControls(sample);
        RefreshBotDemonstration(sample);
        if (stepOwner is null && liveReplayJob is null)
        {
            ObserveGameText(sample);
            ActivatePendingAtlasProfile();
        }
        RefreshAtlas();
        RefreshGameplayAtlas(current, sample?.NativeInput);
        if (inference is { IsCompleted: true } completed)
        {
            inference = null;
            if (completed.IsCompletedSuccessfully)
            {
                detectorIssue = "";
                var result = completed.Result;
                if (result.Generation == detectorGeneration)
                    recentCapturedFrames.ReplaceDetections(result.Detections, inferenceCaptureGeneration, result.Frame.CaptureId);
                if (workspace == Workspace.Live && current is not null && ShowDetections.IsChecked == true
                    && result.Generation == detectorGeneration)
                    DisplayLive(result.Frame, result.Detections);
            }
            else detectorIssue = completed.Exception?.GetBaseException().Message ?? "Inference stopped.";
        }

        if (workspace is not (Workspace.Live or Workspace.Controls)) return;
        if (current is null)
        {
            if (shown is not null) Viewport.ReleaseImage();
            shown = null;
            EmptyViewport.IsVisible = true;
            return;
        }
        EmptyViewport.IsVisible = false;
        LiveDetails.Text = detectorIssue.Length > 0
            ? detectorIssue
            : $"Normalized capture · {current.Width} × {current.Height}";

        if (workspace == Workspace.Live && ShowDetections.IsChecked == true && detectorIssue.Length == 0)
        {
            if (shown is null) DisplayLive(current, []);
            if (inference is null && current != submitted)
            {
                submitted = current;
                var generation = detectorGeneration;
                inferenceCaptureGeneration = recentCaptureGeneration;
                inference = Task.Run(() => Detect(current, generation));
            }
        }
        else if (shown != current) DisplayLive(current, []);
    }

    private DetectorFrame Detect(BgraFrame frame, int generation)
    {
        lock (detectorGate)
        {
            if (!detectorLoaded)
            {
                detector = CreateDetector(modelVersions.ActiveModelArtifacts());
                detectorLoaded = true;
            }
            return new(frame, detector!.Detect(frame), generation);
        }
    }

    private OnnxObjectDetectorSet CreateDetector(IReadOnlyList<LabelingActiveModelArtifact> active) =>
        active.Count > 0 ? new(active.Select(artifact => Path.GetDirectoryName(artifact.ModelPath)!), active)
            : new([Path.Combine(packageRoot, "models", "shared-object-model")]);

    private void DisplayLive(BgraFrame frame, IReadOnlyList<ObjectDetection> overlays)
    {
        Viewport.ShowFrame(frame, overlays);
        shown = frame;
    }

    private void ShowLive(object? sender, RoutedEventArgs args) => Show(Workspace.Live);
    private void ShowLabels(object? sender, RoutedEventArgs args) => Show(Workspace.Labels);
    private void ShowModels(object? sender, RoutedEventArgs args)
    {
        Show(Workspace.Models);
        Try(UpdateModels);
    }

    private void Show(Workspace next)
    {
        if (next != workspace && labelGamePause is { } pause
            && (!pause.Captured || next != Workspace.Labels))
            EndLabelGamePause(randomize: pause.Captured);
        if (workspace == Workspace.Controls && next != Workspace.Controls) ReleaseControls();
        if (workspace == Workspace.Atlas && next != Workspace.Atlas)
        {
            if (botRun?.Waypoint is not null) StopBotPlayback("Waypoint seek stopped.", "user-stop");
            AtlasView.CancelPointer();
        }
        if (workspace == Workspace.GameplayAtlas && next != Workspace.GameplayAtlas) GameplayAtlasView.CancelPointer();
        workspace = next;
        LiveTools.IsVisible = next == Workspace.Live;
        ControlTools.IsVisible = next == Workspace.Controls;
        AtlasTools.IsVisible = next == Workspace.Atlas;
        GameplayAtlasTools.IsVisible = next == Workspace.GameplayAtlas;
        LabelTools.IsVisible = next == Workspace.Labels;
        ModelTools.IsVisible = next == Workspace.Models;
        BotTrainingTools.IsVisible = next == Workspace.Bot;
        BotTrainingLibrary.IsVisible = next == Workspace.Bot;
        LiveWorkspace.Classes.Set("primary", next == Workspace.Live);
        ControlWorkspace.Classes.Set("primary", next == Workspace.Controls);
        AtlasWorkspace.Classes.Set("primary", next is Workspace.Atlas or Workspace.GameplayAtlas);
        LabelWorkspace.Classes.Set("primary", next == Workspace.Labels);
        ModelWorkspace.Classes.Set("primary", next == Workspace.Models);
        BotWorkspace.Classes.Set("primary", next == Workspace.Bot);
        Viewport.Editing = next == Workspace.Labels;
        Viewport.IsVisible = next is not (Workspace.Atlas or Workspace.GameplayAtlas or Workspace.Bot);
        AtlasView.IsVisible = next == Workspace.Atlas;
        GameplayAtlasView.IsVisible = next == Workspace.GameplayAtlas;
        Viewport.ShowReferences = next == Workspace.Models;
        shown = null;
        if (next == Workspace.Labels) Try(ShowEditorImage);
        else
        {
            Viewport.ReleaseImage();
            if (next is Workspace.Live or Workspace.Controls)
            {
                EmptyViewport.Text = "Waiting for Hollow Knight";
                RefreshPreview();
            }
            else if (next == Workspace.Atlas) UpdateAtlasUi();
            else if (next == Workspace.GameplayAtlas) UpdateGameplayAtlasUi();
            else if (next == Workspace.Bot) EmptyViewport.IsVisible = false;
            else
            {
                EmptyViewport.Text = "Select a completed detector run";
                EmptyViewport.IsVisible = true;
            }
        }
        RefreshGroundViewer();
    }

    private void CaptureFrame(object? sender, RoutedEventArgs args)
    {
        if (!MayReplaceEditor()) return;
        if (capture.Sample is not { } sample || FrameTimestamp(sample.Frame) is null)
        {
            SetStatus("Open a saved frame or wait for a live Hollow Knight window.");
            return;
        }
        if (BeginLabelGamePause(sample)) return;
        FreezeLabelFrame(sample.Frame);
    }

    private void FreezeLabelFrame(BgraFrame frame)
    {
        ResetEditor();
        frozen = frame;
        Show(Workspace.Labels);
        SetStatus("Frame frozen. Select an object and drag a box around it.");
    }

    private void OpenSaved(object? sender, RoutedEventArgs args)
    {
        if (Library.SelectedItem is not LibraryItem item || !MayReplaceEditor()) return;
        Try(() => OpenSavedLabel(item.Example));
    }

    private void OpenSavedLabel(SavedLabelingExample example)
    {
        var record = example with { Manifest = store.LoadManifest(example.DirectoryPath) };
        if (record.Id != example.Id)
            throw new InvalidOperationException("The saved frame changed on disk. Reload the label library.");
        Viewport.OpenImage(record.ImagePath);
        ResetEditor(record);
        EmptyViewport.IsVisible = false;
        SetStatus($"Opened {LabelingContractCatalog.ContextName(record.Manifest.ContextIdentifier)}.");
    }

    private void ShowEditorImage()
    {
        if (saved is not null) Viewport.OpenImage(saved.ImagePath);
        else if (frozen is not null) Viewport.ShowFrame(frozen);
        else Viewport.ReleaseImage();
        EmptyViewport.Text = "Capture a frame or open one from the library";
        EmptyViewport.IsVisible = frozen is null && saved is null;
        RefreshLabels();
    }

    private void ResetEditor(SavedLabelingExample? record = null)
    {
        guidedStencilMode = null;
        saved = record;
        frozen = null;
        frozenCaptureGroup = null;
        boxes.Clear();
        knownEmpty.Clear();
        undo.Clear();
        Viewport.Select(null);
        synchronizing = true;
        try
        {
            ContextPicker.IsEnabled = saved is null;
            LanguagePicker.IsEnabled = saved is null;
            if (record is null)
            {
                ContextPicker.SelectedItem ??= contexts.First(item => item.Id == "game");
                LanguagePicker.SelectedItem ??= languages.First(item => item.Id == ReadLanguage());
            }
            else
            {
                savedRevision = File.GetLastWriteTimeUtc(Path.Combine(record.DirectoryPath, LabelingExampleStore.ManifestFilename));
                ContextPicker.SelectedItem = contexts.FirstOrDefault(item => item.Id == record.Manifest.ContextIdentifier)
                    ?? new Choice(record.Manifest.ContextIdentifier, record.Manifest.ContextIdentifier);
                LanguagePicker.SelectedItem = languages.FirstOrDefault(item => item.Id == record.Manifest.ResolvedLanguageIdentifier);
                boxes.AddRange(record.Manifest.Annotations);
                if (record.Manifest.ContextIdentifier == "game")
                {
                    var gameplayClasses = LabelingFrameOpeningPolicy.ContextClasses("game", CustomClasses()
                        .Select(item => item.Identifier).ToArray());
                    knownEmpty.UnionWith(record.Manifest.EffectiveKnownClassIdentifiers.Intersect(gameplayClasses)
                        .Except(boxes.Select(box => box.ClassIdentifier)));
                }
            }
        }
        finally { synchronizing = false; }
        dirty = false;
        RefreshClasses();
        RefreshLabels();
    }

    private string ReadLanguage()
    {
        try
        {
            var language = File.ReadAllText(Path.Combine(options.SupportRoot, "initialization-language-v1.txt")).Trim();
            return MenuStencilLiveCaptureStore.SupportedLanguages.Contains(language) ? language : "en";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "en"; }
    }

    private bool MayReplaceEditor()
    {
        if (labelGamePause is { Captured: false })
        {
            SetStatus("Waiting for the labeling pause. Switch workspaces to cancel.");
            return false;
        }
        if (!dirty) return true;
        SetStatus("Save or discard the current labels before opening another frame.");
        return false;
    }

    private string CurrentContext => (ContextPicker.SelectedItem as Choice)?.Id ?? saved?.Manifest.ContextIdentifier ?? "game";

    private IReadOnlyList<MenuStencilLabel> CustomClasses() =>
        catalog.Load().Select(item => new MenuStencilLabel(item.Identifier, item.Name)).ToArray();

    private void RefreshClasses(string? select = null)
    {
        select ??= (ClassPicker.SelectedItem as Choice)?.Id;
        var context = CurrentContext;
        var available = LabelingContractCatalog.Contexts.FirstOrDefault(item => item.Identifier == context)?.Labels ?? [];
        var choices = available.Concat(context == "game" ? CustomClasses() : [])
            .Where(item => LabelingHudStencilPolicy.IsLabelable(context, item.Identifier))
            .Select(item => new Choice(LabelingClassIdentity.CanonicalIdentifier(item.Identifier), item.Name))
            .DistinctBy(item => item.Id).ToArray();
        ClassPicker.ItemsSource = choices;
        ClassPicker.SelectedItem = choices.FirstOrDefault(item => item.Id == select) ?? choices.FirstOrDefault();
        RefreshDrawingMode();
    }

    private void ContextChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (synchronizing) return;
        // Different screens have different vocabularies. Retain the context
        // while it has annotations so its evidence cannot be relabeled by accident.
        if (boxes.Count > 0 || knownEmpty.Count > 0)
        {
            synchronizing = true;
            ContextPicker.SelectedItem = args.RemovedItems.Count == 0 ? null : args.RemovedItems[0];
            synchronizing = false;
            SetStatus("Remove the existing labels before changing the screen context.");
            return;
        }
        RefreshClasses();
        RefreshLabels();
    }

    private void LanguageChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (synchronizing || frozen is null) return;
        dirty = true;
        RefreshLabels();
    }

    private void ClassChanged(object? sender, SelectionChangedEventArgs args) => RefreshDrawingMode();
    private void DrawingModeChanged(object? sender, RoutedEventArgs args) => RefreshDrawingMode();

    private void RefreshDrawingMode()
    {
        if (synchronizing) return;
        var selected = (ClassPicker.SelectedItem as Choice)?.Id;
        Viewport.LabelClass = selected;
        Viewport.DrawNegative = HardNegative.IsChecked == true;
        synchronizing = true;
        try
        {
            KnownEmpty.IsEnabled = selected is not null && CurrentContext == "game" && HasEditorImage
                && !boxes.Any(box => box.ClassIdentifier == selected && !box.IsHardNegative);
            KnownEmpty.IsChecked = selected is not null && knownEmpty.Contains(selected);
        }
        finally { synchronizing = false; }
    }

    private bool HasEditorImage => frozen is not null || saved is not null;

    private void KnownEmptyChanged(object? sender, RoutedEventArgs args)
    {
        if (synchronizing || !KnownEmpty.IsEnabled || ClassPicker.SelectedItem is not Choice selected) return;
        RememberEdit();
        if (KnownEmpty.IsChecked == true) knownEmpty.Add(selected.Id);
        else knownEmpty.Remove(selected.Id);
        dirty = true;
        RefreshLabels();
    }

    private void CommitAnnotation(LabelingExampleAnnotation annotation)
    {
        if (!HasEditorImage) return;
        RememberEdit();
        var index = boxes.FindIndex(box => box.Id == annotation.Id);
        if (index < 0) boxes.Add(annotation);
        else boxes[index] = annotation;
        if (!annotation.IsHardNegative) knownEmpty.Remove(annotation.ClassIdentifier);
        dirty = true;
        RefreshLabels();
    }

    private void RememberEdit() => undo.Push(new(boxes.ToArray(), knownEmpty.ToArray()));

    private void RefreshLabels()
    {
        Viewport.SetAnnotations(boxes.ToArray());
        synchronizing = true;
        try
        {
            Annotations.ItemsSource = boxes.Select(box => new Choice(box.Id.ToString("D"),
                $"{(box.IsHardNegative ? "− " : "")}{LabelName(box.ClassIdentifier)}")).ToArray();
            Annotations.SelectedItem = (Annotations.ItemsSource as IEnumerable<Choice>)?
                .FirstOrDefault(item => item.Id == Viewport.Selected?.ToString("D"));
        }
        finally { synchronizing = false; }
        ContextPicker.IsEnabled = saved is null && boxes.Count == 0 && knownEmpty.Count == 0;
        RefreshDrawingMode();
        var hint = "";
        if (CurrentContext != "game" && HasEditorImage)
        {
            var evaluation = LabelingContractEvaluator.Evaluate(new SavedLabelingExample("", DraftManifest()));
            var missing = evaluation.Count(item => item.IsBreach);
            hint = missing == 0 ? " · Stencil complete" : $" · {missing} stencil requirements remain";
        }
        var instruction = GuideStencilLabels();
        LabelDetails.Text = $"{boxes.Count} boxes · {knownEmpty.Count} absent{hint}{(dirty ? " · Unsaved" : "")}"
            + (instruction is null ? "" : Environment.NewLine + instruction);
    }

    private string LabelName(string identifier) => LabelingContractCatalog.Contexts.SelectMany(context => context.Labels)
        .Concat(CustomClasses()).FirstOrDefault(item => item.Identifier == identifier)?.Name ?? identifier;

    private LabelingExampleManifest DraftManifest() => (saved?.Manifest ?? new LabelingExampleManifest(
        LabelingExampleManifest.CurrentSchemaVersion, Guid.Empty, Guid.Empty, LabelingExampleStore.ImageFilename,
        frozen?.Width ?? FrameGeometry.ReferenceWidth, frozen?.Height ?? FrameGeometry.ReferenceHeight, Guid.Empty,
        CurrentContext, [], [], LabelingExampleCompletion.Draft, DateTimeOffset.UtcNow,
        (LanguagePicker.SelectedItem as Choice)?.Id ?? "en")) with
    { ContextIdentifier = CurrentContext, Annotations = boxes.ToArray(), KnownClassIdentifiers = knownEmpty.ToArray() };

    private void AnnotationSelected(object? sender, SelectionChangedEventArgs args)
    {
        if (!synchronizing)
            Viewport.Select(Annotations.SelectedItem is Choice item ? Guid.Parse(item.Id) : null);
    }

    private void SetAnnotationSelection(Guid? id)
    {
        if (synchronizing) return;
        Annotations.SelectedItem = (Annotations.ItemsSource as IEnumerable<Choice>)?.FirstOrDefault(item => item.Id == id?.ToString("D"));
    }

    private void HandleEditorKey(object? sender, KeyEventArgs args)
    {
        if (workspace != Workspace.Labels || !Viewport.IsFocused) return;
        if (args.Key == Key.Delete) RemoveSelected();
        else if (args.Key == Key.Z && args.KeyModifiers.HasFlag(KeyModifiers.Control)) Undo();
        else return;
        args.Handled = true;
    }

    private void RemoveBox(object? sender, RoutedEventArgs args) => RemoveSelected();

    private void RemoveSelected()
    {
        if (Viewport.Selected is not { } id) return;
        RememberEdit();
        boxes.RemoveAll(box => box.Id == id);
        Viewport.Select(null);
        dirty = true;
        RefreshLabels();
    }

    private void UndoAnnotation(object? sender, RoutedEventArgs args) => Undo();

    private void Undo()
    {
        if (!undo.TryPop(out var prior)) return;
        boxes.Clear();
        boxes.AddRange(prior.Boxes);
        knownEmpty.Clear();
        knownEmpty.UnionWith(prior.Empty);
        dirty = true;
        RefreshLabels();
    }

    private void DiscardEdits(object? sender, RoutedEventArgs args) => Try(() =>
    {
        if (saved is { } record)
        {
            var current = record with { Manifest = store.LoadManifest(record.DirectoryPath) };
            Viewport.OpenImage(current.ImagePath);
            ResetEditor(current);
        }
        else
        {
            var frame = frozen;
            var group = frozenCaptureGroup;
            ResetEditor();
            frozen = frame;
            frozenCaptureGroup = group;
        }
        ShowEditorImage();
        SetStatus("Unsaved edits discarded.");
    });

    private void SaveLabels(object? sender, RoutedEventArgs args) => Try(() =>
    {
        if (!HasEditorImage) throw new InvalidOperationException("Capture or open a frame first.");
        if (saved is null && boxes.Count == 0 && knownEmpty.Count == 0)
            throw new InvalidOperationException("Draw a box or mark an object absent before saving a new frame.");
        var complete = CurrentContext == "game" || LabelingContractEvaluator.AcceptsMenuExample(new("", DraftManifest()));
        var randomizePlayer = dirty && CurrentContext == "game" && PlayerOpsSettings.LoadRandomizeAfterLabel(defaultValue: false);
        var completion = complete ? LabelingExampleCompletion.Ready : LabelingExampleCompletion.Draft;
        if (saved is { } record)
        {
            if (File.GetLastWriteTimeUtc(Path.Combine(record.DirectoryPath, LabelingExampleStore.ManifestFilename)) != savedRevision)
                throw new InvalidOperationException("The saved frame changed on disk. Discard edits to reload it.");
            saved = store.Update(record, CurrentContext, boxes, knownEmpty, completion);
        }
        else saved = store.Save(frozen!, CurrentContext, boxes, knownEmpty, completion,
            captureGroupIdentifier: frozenCaptureGroup,
            languageIdentifier: (LanguagePicker.SelectedItem as Choice)?.Id ?? "en");

        savedRevision = File.GetLastWriteTimeUtc(Path.Combine(saved.DirectoryPath, LabelingExampleStore.ManifestFilename));
        frozen = null;
        frozenCaptureGroup = null;
        undo.Clear();
        dirty = false;
        LanguagePicker.IsEnabled = false;
        RefreshLibrary();
        RefreshLabels();
        if (CurrentContext != "game") ResetGameTextCapture();
        SetStatus(complete ? "Labels saved." : "Saved a stencil draft.");
        if (randomizePlayer)
        {
            if (labelGamePause is { Captured: true } pause) pause.RandomizeOnResume = true;
            else _ = RunPlayerOpsAsync(PlayerToolAction.Randomize);
        }
    });

    private void RefreshLibrary()
    {
        var current = saved?.Id ?? (Library.SelectedItem as LibraryItem)?.Example.Id;
        var files = store.Load().OrderByDescending(example => example.Manifest.CreatedAt).Select(example => new LibraryItem(example)).ToArray();
        Library.ItemsSource = files;
        Library.SelectedItem = files.FirstOrDefault(item => item.Example.Id == current);
        if (stencilSetup is { } setup) _ = RefreshStencilSetupAsync(setup);
    }

    private async void AddClass(object? sender, RoutedEventArgs args)
    {
        if (CurrentContext != "game") { SetStatus("Custom classes are available for gameplay frames."); return; }
        var name = new TextBox { Watermark = "Object name" };
        var groups = new ComboBox { ItemsSource = new Choice[] { new("game", "Gameplay"), new("enemies", "Enemy"), new("world", "World") }, SelectedIndex = 0 };
        var save = new Button { Content = "Add class", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = "Add custom class", Width = 360, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Spacing = 12, Margin = new Thickness(20), Children = { name, groups, save } }
        };
        save.Click += (_, _) => Try(() =>
        {
            var added = catalog.Add(name.Text ?? "", ((Choice)groups.SelectedItem!).Id);
            dialog.Close(added);
        });
        var result = await dialog.ShowDialog<UserObjectDefinition?>(this);
        if (result is null) return;
        RefreshClasses(result.Identifier);
        SetStatus($"Added {result.Name}.");
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception error) { SetStatus(error.Message); }
    }

    private void SetStatus(string message) => Status.Text = message;
}
