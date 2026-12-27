using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed class BotClipReviewWindow : Window
{
    private readonly FrameView image = new();
    private readonly Slider scrubber = new() { IsEnabled = false, SmallChange = .1, LargeChange = 1 };
    private readonly Button play = new() { Content = "Play", IsEnabled = false };
    private readonly Button previous = new() { Content = "Previous", IsEnabled = false };
    private readonly Button next = new() { Content = "Next", IsEnabled = false };
    private readonly TextBlock position = new() { Text = "Loading demonstration…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock inputs = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock evidence = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1d / 30) };
    private readonly Stopwatch clock = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly bool receiverSent;
    private BotClipTimeline? clip;
    private int requested = -1;
    private int decoded = -1;
    private double playbackStart;
    private bool movingScrubber;
    private bool decoding;
    private bool closed;

    internal BotClipReviewWindow(string folder, BotCaptureManifest manifest, string inputPaths,
        BotEvaluationArchive? evaluation = null)
    {
        var domain = manifest.BotDomain == "hacker" ? "Hacker" : "Gameplay";
        receiverSent = evaluation is not null && manifest.InputSource == "receiver-sent";
        Title = evaluation is null ? $"Review {domain} demonstration" : $"Review {domain} evaluation";
        var kind = evaluation is null ? "demonstration" : "evaluation";
        position.Text = $"Loading {kind}…";
        Width = 900;
        Height = 630;
        MinWidth = 440;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(scrubber, evaluation is null ? "Demonstration time" : "Evaluation time");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(play);
        actions.Children.Add(previous);
        actions.Children.Add(next);
        var close = new Button { Content = "Close", IsCancel = true };
        actions.Children.Add(close);
        var controls = new StackPanel { Spacing = 5 };
        if (evaluation is not null)
            controls.Children.Add(new TextBlock
            {
                Text = $"{evaluation.Model} · {manifest.StopReason}",
                TextWrapping = TextWrapping.Wrap
            });
        controls.Children.Add(position);
        controls.Children.Add(scrubber);
        controls.Children.Add(actions);
        controls.Children.Add(inputs);
        controls.Children.Add(new ScrollViewer { Height = 54, Content = evidence });
        var layout = new Grid { RowDefinitions = new("*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        Grid.SetRow(controls, 1);
        layout.Children.Add(image);
        layout.Children.Add(controls);
        Content = layout;

        Opened += async (_, _) => await LoadAsync(folder, inputPaths, evaluation);
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            StopPlayback();
            image.ReleaseImage();
        };
        play.Click += (_, _) => TogglePlayback();
        previous.Click += (_, _) => Step(-1);
        next.Click += (_, _) => Step(1);
        close.Click += (_, _) => Close();
        scrubber.ValueChanged += (_, _) =>
        {
            if (movingScrubber || clip is null) return;
            StopPlayback();
            Seek(scrubber.Value);
        };
        timer.Tick += (_, _) =>
        {
            if (!clock.IsRunning || clip is null) return;
            var offset = playbackStart + clock.Elapsed.TotalSeconds;
            Seek(offset);
            if (offset >= clip.Duration) StopPlayback();
        };
    }

    private async Task LoadAsync(string folder, string inputPaths, BotEvaluationArchive? evaluation)
    {
        var token = lifetime.Token;
        try
        {
            var loaded = await Task.Run(() => evaluation is null ? BotClipTimeline.Open(folder, inputPaths, token)
                : BotClipTimeline.OpenEvaluation(evaluation, token), token);
            if (closed) return;
            if (loaded.Count == 0)
            {
                position.Text = "This run has no saved preview images.";
                return;
            }
            clip = loaded;
            scrubber.Maximum = Math.Max(.001, loaded.Duration);
            play.IsEnabled = scrubber.IsEnabled = loaded is { Count: > 1, Duration: > 0 };
            Seek(0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!closed) position.Text = $"Could not open the run. {error.Message}";
        }
    }

    private void TogglePlayback()
    {
        if (clip is not { Count: > 1, Duration: > 0 }) return;
        if (clock.IsRunning)
        {
            StopPlayback();
            return;
        }
        if (scrubber.Value >= clip.Duration) Seek(0);
        playbackStart = scrubber.Value;
        clock.Restart();
        timer.Start();
        play.Content = "Pause";
    }

    private void StopPlayback()
    {
        timer.Stop();
        clock.Stop();
        play.Content = "Play";
    }

    private void Step(int change)
    {
        if (clip is null) return;
        var index = requested + change;
        if (index < 0 || index >= clip.Count) return;
        StopPlayback();
        SelectFrame(index, clip.Offset(index));
    }

    private void Seek(double offset)
    {
        if (clip is null) return;
        offset = Math.Clamp(offset, 0, clip.Duration);
        SelectFrame(clip.FrameAt(offset), offset);
    }

    private void SelectFrame(int index, double offset)
    {
        movingScrubber = true;
        scrubber.Value = offset;
        movingScrubber = false;
        requested = index;
        previous.IsEnabled = index > 0;
        next.IsEnabled = index + 1 < clip!.Count;
        if (!decoding && requested != decoded) _ = ReadFramesAsync(clip);
    }

    private async Task ReadFramesAsync(BotClipTimeline timeline)
    {
        decoding = true;
        try
        {
            while (!closed && requested != decoded)
            {
                var index = requested;
                decoded = index;
                try
                {
                    var (source, still) = await Task.Run(() => ReadFrame(timeline, index));
                    if (closed || (!clock.IsRunning && index != requested))
                    {
                        still?.Dispose();
                        continue;
                    }
                    if (source is not null) image.ShowFrame(source);
                    else image.UseImage(still!);
                    var observation = timeline.Overlay(index);
                    image.SetBotReview(observation);
                    var sourceLabel = timeline.UsesSourceFrames ? "Source frame" : "Saved still";
                    position.Text = $"{timeline.Offset(index):F2} s · {sourceLabel} {index + 1:N0} of {timeline.Count:N0}";
                    inputs.Text = DescribeInput(timeline, index);
                    evidence.Text = BotClipOverlay.Describe(observation);
                }
                catch (Exception error)
                {
                    if (closed || index != requested) continue;
                    StopPlayback();
                    image.ReleaseImage();
                    position.Text = $"Could not read frame {index + 1:N0}. {error.Message}";
                    inputs.Text = evidence.Text = "";
                }
            }
        }
        finally { decoding = false; }
    }

    private static (BgraFrame? Source, Bitmap? Still) ReadFrame(BotClipTimeline timeline, int index)
    {
        if (timeline.UsesSourceFrames) return (timeline.ReadSourceFrame(index), null);
        using var stream = File.OpenRead(timeline.StillPath(index));
        return (null, new Bitmap(stream));
    }

    private string DescribeInput(BotClipTimeline timeline, int index)
    {
        var held = timeline.HeldButtons(index);
        var recorded = receiverSent ? "Sent to receiver" : "Recorded input";
        var description = $"{recorded} · {(held.HasValue ? Buttons(held.Value) : "Unavailable")}";
        if (timeline.Decision(index) is not { } decision) return description;
        var outcome = decision.Queued ? "Queued" : "Rejected before send";
        return description + $"\nPolicy choice · {Buttons(decision.Action)} · {outcome}"
            + $"\nInput at observation · {Buttons(decision.Previous)}";
    }

    private static string Buttons(InputButtons buttons) => buttons == InputButtons.None ? "Released"
        : string.Join(" + ", Enum.GetValues<RecordedGameButton>().Where(button => (buttons & button.ToInputButton()) != 0));
}
