using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

internal sealed class GroundDiagnosticsWindow : Window
{
    private enum Layer { Source, Edges, FilterResponse, CandidateRuns, CleanedGround }

    private sealed record AnalysisRequest(int Revision, Func<BgraFrame> LoadFrame, string Caption,
        VisualReplayGroundInput? GroundInput);

    private sealed record GroundReading(BgraFrame Frame, GameplayTerrainAnalysis Terrain, int Exclusions, string Inputs);

    private readonly FrameView image = new();
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock provenance = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "secondary" } };
    private readonly ComboBox layer = new()
    {
        ItemsSource = new[] { "Source image", "Edges", "Filter response", "Candidate runs", "Cleaned ground" },
        SelectedIndex = (int)Layer.CleanedGround, MinWidth = 160
    };
    private readonly Button followButton = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Lazy<HudStencilTemplate?> hudTemplate;
    private readonly Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect;
    private readonly Func<BgraFrame?>? readLive;
    private AnalysisRequest? pending;
    private GroundReading? reading;
    private BgraFrame? lastLiveFrame;
    private int revision;
    private bool following;
    private bool analyzing;
    private bool ended;

    internal GroundDiagnosticsWindow(string supportRoot, Func<BgraFrame, IReadOnlyList<ObjectDetection>> detect,
        Func<BgraFrame?>? readLive = null)
    {
        this.detect = detect;
        this.readLive = readLive;
        hudTemplate = new(() => AutoNavigationRunner.ReadHudStencil(supportRoot));

        Title = "Ground diagnostics";
        Width = 900;
        Height = 605;
        MinWidth = 540;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var open = new Button { Content = "Open PNG…" };
        var close = new Button { Content = "Close", IsCancel = true };
        followButton.IsVisible = readLive is not null;
        var toolbar = new StackPanel
        {
            Spacing = 8, Orientation = Orientation.Horizontal, Children = { followButton, open, layer, close }
        };
        var footer = new StackPanel { Spacing = 3, Children = { status, provenance } };
        var layout = new Grid
        {
            Margin = new Thickness(16), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10,
            Children = { toolbar, image, footer }
        };
        Grid.SetRow(image, 1);
        Grid.SetRow(footer, 2);
        Content = layout;

        layer.SelectionChanged += (_, _) => PresentLayer();
        followButton.Click += (_, _) => FollowLive(!following);
        open.Click += async (_, _) => await OpenImageAsync();
        close.Click += (_, _) => Close();
        if (readLive is not null) Opened += (_, _) => FollowLive(true);
        timer.Tick += (_, _) => RequestLiveFrame();
        Closed += (_, _) =>
        {
            ended = true;
            pending = null;
            timer.Stop();
            image.ReleaseImage();
        };
    }

    internal void InspectRecording(BgraFrame frame, VisualReplayGroundInput? input, string caption)
    {
        FollowLive(false);
        Inspect(() => frame, caption, input);
    }

    private void FollowLive(bool active)
    {
        revision++;
        pending = null;
        following = active;
        lastLiveFrame = null;
        followButton.Content = active ? "Freeze frame" : "Follow live";
        if (active)
        {
            status.Text = "Waiting for a live frame.";
            timer.Start();
            RequestLiveFrame();
        }
        else
        {
            timer.Stop();
            status.Text = reading is { } snapshot ? $"Frozen frame {snapshot.Frame.CaptureId:N0}" : "Open a gameplay PNG.";
        }
    }

    private void RequestLiveFrame()
    {
        if (!following || analyzing || readLive?.Invoke() is not { } frame || ReferenceEquals(frame, lastLiveFrame)) return;
        lastLiveFrame = frame;
        Inspect(() => frame, $"Live frame {frame.CaptureId:N0}");
    }

    private async Task OpenImageAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a gameplay frame",
                FileTypeFilter = [new("PNG image") { Patterns = ["*.png"] }]
            });
            using var file = files.SingleOrDefault();
            if (ended || file?.TryGetLocalPath() is not { } path) return;
            FollowLive(false);
            status.Text = "Reading the saved frame…";
            Inspect(() => CpuBgraNormalizer.Normalize(BgraPngReader.Read(path, captureId: 0,
                maximumDimension: 4096, maximumBytes: 128 * 1024 * 1024)), $"Saved frame · {Path.GetFileName(path)}");
        }
        catch (Exception error) { if (!ended) status.Text = error.Message; }
    }

    private void Inspect(Func<BgraFrame> loadFrame, string caption, VisualReplayGroundInput? input = null)
    {
        pending = new(++revision, loadFrame, caption, input);
        _ = AnalyzePendingAsync();
    }

    private async Task AnalyzePendingAsync()
    {
        if (analyzing) return;
        analyzing = true;
        try
        {
            while (!ended && pending is { } request)
            {
                pending = null;
                try
                {
                    var result = await Task.Run(() => Analyze(request.LoadFrame(), request.GroundInput));
                    if (ended || request.Revision != revision) continue;
                    reading = result;
                    status.Text = request.Caption;
                    PresentLayer();
                }
                catch (Exception error)
                {
                    if (ended || request.Revision != revision) continue;
                    reading = null;
                    image.ReleaseImage();
                    status.Text = error.Message;
                    provenance.Text = "";
                }
            }
        }
        finally { analyzing = false; }
    }

    private GroundReading Analyze(BgraFrame frame, VisualReplayGroundInput? input)
    {
        GameplaySceneMasks masks;
        if (input is not null) masks = VisualReplayGroundInput.RestoreMasks(input, frame);
        else
        {
            var timestamp = (frame.ObservedAt - DateTimeOffset.UnixEpoch).TotalSeconds;
            var hud = new HudStencilTracker(hudTemplate.Value).Observe(frame, gameplay: true, timestamp, generation: 1);
            masks = GameplaySceneMasks.Create(frame, detect(frame), hud);
        }
        var terrain = GameplayTerrainAnalysis.Analyze(frame, masks, input?.Tuning, input?.SemanticTuning,
            includeSemanticRunEvidence: true);
        var inputs = input is null ? "Current detector and HUD references"
            : input.Tuning is not null || input.SemanticTuning is not null ? "Recorded masks and tuning"
            : "Recorded masks · default tuning";
        return new(frame, terrain, masks.GroundExclusions.Count, inputs);
    }

    private void PresentLayer()
    {
        if (reading is not { } result) return;
        var terrain = result.Terrain;
        var selected = (Layer)layer.SelectedIndex;
        var output = selected switch
        {
            Layer.Edges => GroundLineDetector.EdgeImage(terrain.Edges),
            Layer.FilterResponse => GroundLineDetector.GroundDetectImage(terrain.SemanticTheory.Comparison),
            Layer.CandidateRuns => GroundLineDetector.GroundStageImage(terrain.SemanticTheory),
            Layer.CleanedGround => GroundLineDetector.CleanedImage(terrain.Floors, terrain.Edges.Width, terrain.Edges.Height),
            _ => result.Frame
        };
        image.ShowFrame(output);
        provenance.Text = $"Floor segments {terrain.Floors.Count:N0} · Excluded regions {result.Exclusions:N0} · {result.Inputs}"
            + (selected == Layer.CandidateRuns ? "\nCyan meets the response threshold. Green marks eligible runs." : "");
    }
}
