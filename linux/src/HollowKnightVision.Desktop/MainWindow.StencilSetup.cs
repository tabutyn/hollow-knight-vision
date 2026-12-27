using Avalonia.Interactivity;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private StencilSetupWindow? stencilSetup;
    private GameRuntimeMode? stencilSetupMode;
    private GameRuntimeMode? guidedStencilMode;
    private int stencilSetupRevision;

    private void ShowStencilSetup(object? sender, RoutedEventArgs args)
    {
        if (stencilSetup is { } existing)
        {
            existing.Activate();
            return;
        }
        var mode = stencilSetupMode ?? (gameControls?.IsConnected == true ? GameRuntimeMode.Modded : GameRuntimeMode.Normal);
        var window = new StencilSetupWindow(ReadLanguage(), mode, OpenStencilReference);
        stencilSetup = window;
        window.SettingsChanged += () => ChangeStencilSetup(window);
        window.ResetRequested += async () => await ResetStencilsAsync(window);
        window.InspectRequested += async example => await InspectStencilReferenceAsync(example);
        window.Closed += (_, _) =>
        {
            stencilSetupMode = window.Mode;
            stencilSetup = null;
        };
        window.Show(this);
        _ = RefreshStencilSetupAsync(window);
    }

    private void ChangeStencilSetup(StencilSetupWindow window)
    {
        try
        {
            if (window.Language != ReadLanguage())
            {
                Directory.CreateDirectory(options.SupportRoot);
                File.WriteAllText(Path.Combine(options.SupportRoot, "initialization-language-v1.txt"), window.Language);
                ResetGameTextCapture();
            }
            _ = RefreshStencilSetupAsync(window);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            stencilSetupRevision++;
            window.SetError(error.Message);
        }
    }

    private async Task RefreshStencilSetupAsync(StencilSetupWindow window)
    {
        var revision = ++stencilSetupRevision;
        var mode = window.Mode;
        var language = window.Language;
        window.SetLoading(true);
        try
        {
            var rows = await Task.Run(() => ReadStencilScreens(mode, language));
            if (ReferenceEquals(stencilSetup, window) && revision == stencilSetupRevision)
                window.SetScreens(rows);
        }
        catch (Exception error)
        {
            if (ReferenceEquals(stencilSetup, window) && revision == stencilSetupRevision)
                window.SetError(error.Message);
        }
    }

    private StencilSetupWindow.Screen[] ReadStencilScreens(GameRuntimeMode mode, string language)
    {
        var examples = store.Load();
        var nextSteps = StencilInitializationPolicy.MissingSteps(examples, language, mode)
            .GroupBy(step => step.ContextIdentifier).ToDictionary(group => group.Key, group => group.First());
        var hasHud = AutoNavigationRunner.ReadHudStencil(options.SupportRoot) is not null;
        return StencilInitializationPolicy.Contexts(mode, examples, language).Select(context =>
        {
            var id = context.Identifier;
            var example = StencilInitializationPolicy.RepresentativeExample(examples, id, language, mode);
            var step = nextSteps.GetValueOrDefault(id);
            var complete = id == "gameplay-hud" ? hasHud
                : step is null && example is not null && File.Exists(example.ImagePath)
                    && LabelingContractEvaluator.AcceptsMenuExample(example);
            var name = StencilGuidanceText.Text(language, context.Name);
            var status = complete ? "Ready" : example is null ? "Missing" : "Needs labels";
            var guidance = complete ? "Review the reference or capture a replacement if the game display has changed."
                : example is null ? $"Open {name} in Hollow Knight and capture a reference."
                : step?.LocalizedInstruction(language) ?? (id == "gameplay-hud"
                    ? StencilGuidanceText.Text(language, "invalidHUD") : "Review the label requirements on this reference.");
            if (id == "select-profile" && !complete)
                guidance += " Highlight an occupied slot that shows Clear Save.";
            if (id == "clear-save" && !complete)
                guidance += " Capture the confirmation dialog, then choose No.";
            return new StencilSetupWindow.Screen(id, name, status, guidance, example, complete);
        }).ToArray();
    }

    private void OpenStencilReference(StencilSetupWindow.Screen screen, bool useSavedReference)
    {
        if (stencilSetup is not { } window || !MayReplaceEditor()) return;
        if (useSavedReference && screen.Example is { } example)
        {
            try
            {
                var record = example with { Manifest = store.LoadManifest(example.DirectoryPath) };
                Viewport.OpenImage(record.ImagePath);
                ResetEditor(record);
            }
            catch (Exception error)
            {
                window.SetError(error.Message);
                return;
            }
        }
        else
        {
            if (capture.Frame is not { } frame || FrameTimestamp(frame) is null)
            {
                window.SetCaptureAvailable(false);
                return;
            }
            ResetEditor();
            frozen = frame;
            ContextPicker.SelectedItem = contexts.First(context => context.Id == screen.Identifier);
            synchronizing = true;
            try { LanguagePicker.SelectedItem = languages.First(language => language.Id == window.Language); }
            finally { synchronizing = false; }
        }
        guidedStencilMode = window.Mode;
        window.Close();
        Show(Workspace.Labels);
        Activate();
        Viewport.Focus();
        SetStatus(useSavedReference ? $"Opened {screen.Name} reference." : $"Captured {screen.Name} for stencil labeling.");
    }

    private string? GuideStencilLabels()
    {
        if (guidedStencilMode is not { } mode || !HasEditorImage || CurrentContext == "game") return null;
        var language = (LanguagePicker.SelectedItem as Choice)?.Id ?? ReadLanguage();
        var draft = new SavedLabelingExample("", DraftManifest());
        var step = StencilInitializationPolicy.MissingSteps([draft], language, mode)
            .FirstOrDefault(candidate => candidate.ContextIdentifier == CurrentContext);
        if (step is null) return null;
        if (ClassPicker.ItemsSource is IEnumerable<Choice> classes
            && classes.FirstOrDefault(item => item.Id == step.ClassIdentifier) is { } selected)
            ClassPicker.SelectedItem = selected;
        return step.LocalizedInstruction(language);
    }
}
