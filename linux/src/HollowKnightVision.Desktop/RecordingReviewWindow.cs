using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed partial class RecordingReviewWindow : Window
{
    private readonly VisualReplayArchiveReader archive;
    private readonly VisualReplayFrame[] frames;
    private readonly FrameView image = new();
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Slider timeline;
    private readonly Button previous = new() { Content = "Previous" };
    private readonly Button next = new() { Content = "Next" };
    private readonly Button label = new() { Content = "Label frame", IsEnabled = false, Classes = { "primary" } };
    private readonly Button ground = new() { Content = "Inspect ground…", IsEnabled = false };
    private BgraFrame? displayed;
    private bool loading;
    private bool closed;

    internal RecordingReviewWindow(VisualReplayArchiveReader archive, string recordingPath, string replayRoot, string scorer,
        Action<Window, BgraFrame, VisualReplayGroundInput?, string> inspectGround)
    {
        this.archive = archive;
        this.recordingPath = recordingPath;
        this.replayRoot = replayRoot;
        this.scorer = scorer;
        frames = archive.Manifest.Frames.Where(frame => frame.FileName is not null).ToArray();
        if (frames.Length == 0) throw new InvalidDataException("The recording has no saved frame images.");

        Title = "Review recorded frames";
        Width = 900;
        Height = 630;
        MinWidth = 420;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        timeline = new Slider
        {
            Minimum = 0, Maximum = Math.Max(1, frames.Length - 1), SmallChange = 1, LargeChange = 10,
            TickFrequency = 1, IsSnapToTickEnabled = true, IsEnabled = frames.Length > 1
        };
        AutomationProperties.SetName(timeline, "Recorded frame index");
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        actions.Children.Add(previous);
        actions.Children.Add(next);
        actions.Children.Add(label);
        actions.Children.Add(ground);
        var controls = new StackPanel { Spacing = 6 };
        controls.Children.Add(details);
        controls.Children.Add(timeline);
        controls.Children.Add(actions);
        controls.Children.Add(BuildTrackingControls());
        var layout = new Grid { RowDefinitions = new("*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        Grid.SetRow(controls, 1);
        layout.Children.Add(new Border { Background = Brushes.Black, Child = image });
        layout.Children.Add(controls);
        Content = layout;

        previous.Click += (_, _) => timeline.Value--;
        next.Click += (_, _) => timeline.Value++;
        timeline.ValueChanged += (_, _) => RequestFrame();
        label.Click += (_, _) =>
        {
            if (displayed is not { } selected) return;
            labelFrameAfterTracking = selected;
            Close(selected);
        };
        ground.Click += (_, _) =>
        {
            if (displayed is not { } selected) return;
            var frame = frames[SelectedIndex];
            var input = archive.Manifest.GroundInputs.LastOrDefault(item => item is not null
                && item.CaptureGeneration == frame.CaptureGeneration && item.CaptureTimestamp == frame.CaptureTimestamp);
            inspectGround(this, selected, input, $"Recorded frame {frame.Index + 1:N0}");
        };
        Opened += (_, _) => RequestFrame();
        Closing += (_, args) =>
        {
            if (trackingCancellation is not { } pending) return;
            args.Cancel = true;
            closeAfterTracking = true;
            pending.Cancel();
        };
        Closed += (_, _) =>
        {
            closed = true;
            displayed = null;
            image.ReleaseImage();
        };
    }

    private int SelectedIndex => Math.Clamp((int)Math.Round(timeline.Value), 0, frames.Length - 1);

    private async void RequestFrame()
    {
        previous.IsEnabled = SelectedIndex > 0;
        next.IsEnabled = SelectedIndex < frames.Length - 1;
        displayed = null;
        label.IsEnabled = false;
        ground.IsEnabled = false;
        ShowTrackingFrame();
        if (loading || closed) return;

        loading = true;
        try
        {
            while (!closed)
            {
                var index = SelectedIndex;
                var frame = frames[index];
                details.Text = $"Loading frame {frame.Index + 1:N0}…";
                BgraFrame loaded;
                try { loaded = await Task.Run(() => archive.ReadImage(frame)); }
                catch (Exception error)
                {
                    if (closed) break;
                    if (index != SelectedIndex) continue;
                    image.ReleaseImage();
                    details.Text = error.Message;
                    break;
                }
                if (closed) break;
                if (index != SelectedIndex) continue;

                image.ShowFrame(loaded);
                var offset = frame.CaptureTimestamp - frames[0].CaptureTimestamp;
                var count = archive.Manifest.Frames.Count;
                var missing = frames.Length < count ? $" · {count - frames.Length:N0} unavailable" : "";
                details.Text = $"Frame {frame.Index + 1:N0} of {count:N0} · {offset:F2} s{missing}";
                displayed = loaded;
                label.IsEnabled = true;
                ground.IsEnabled = true;
                ShowTrackingFrame();
                break;
            }
        }
        finally { loading = false; }
    }
}
