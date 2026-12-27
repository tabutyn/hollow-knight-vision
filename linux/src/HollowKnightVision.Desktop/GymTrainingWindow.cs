using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.App;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed partial class GymTrainingWindow : Window
{
    private enum Operation { CheckLibrary, CheckInputs, CheckWorker, Train }
    private sealed record CheckpointChoice(BotCheckpointVersion? Version)
    {
        public override string ToString() => Version is { } version ? $"{version.Id} · {version.Name}" : "Active checkpoint";
    }

    private readonly BotCaptureDomain domain;
    private readonly string support;
    private readonly string host;
    private readonly string python;
    private readonly string script;
    private readonly TextBox executable = new() { Watermark = "Discover a modded installation" };
    private readonly CheckBox standalone = new() { Content = "Licensed standalone installation" };
    private readonly CheckBox software = new() { Content = "Mesa software rendering" };
    private readonly ComboBox checkpoints = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox exitX = new() { Watermark = "Optional" };
    private readonly TextBox exitY = new() { Watermark = "Optional" };
    private readonly NumericUpDown rounds = new()
        { Minimum = 1, Maximum = int.MaxValue, Value = 1, Increment = 1, FormatString = "0", ParsingNumberStyle = NumberStyles.Integer };
    private readonly NumericUpDown steps = new()
        { Minimum = 128, Maximum = 16384, Value = 512, Increment = 128, FormatString = "0", ParsingNumberStyle = NumberStyles.Integer };
    private readonly NumericUpDown hours = new() { Minimum = .1m, Maximum = 168, Value = 8, Increment = .5m, FormatString = "0.0" };
    private readonly Button checkLibrary = new() { Content = "Check library" };
    private readonly Button check = new() { Content = "Check inputs" };
    private readonly Button worker = new() { Content = "Probe game worker" };
    private readonly Button train = new() { Content = "Start PPO", Classes = { "primary" } };
    private readonly Button stop = new() { Content = "Stop", IsEnabled = false };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox output = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        FontFamily = FontFamily.Parse("monospace") };
    private readonly StackPanel inputs;
    private readonly StackPanel ppoInputs;
    private CancellationTokenSource? job;
    private bool closeWhenIdle;

    internal bool IsRunning => job is not null;

    internal GymTrainingWindow(BotCaptureDomain domain, IReadOnlyList<BotCheckpointVersion> versions,
        string? game, bool useStandalone, string support, string host, string python, string script)
    {
        this.domain = domain;
        this.support = support;
        this.host = host;
        this.python = python;
        this.script = script;
        executable.Text = game;
        standalone.IsChecked = useStandalone;
        software.IsVisible = domain == BotCaptureDomain.Gameplay;
        checkpoints.ItemsSource = new[] { new CheckpointChoice(null) }.Concat(versions
            .Where(version => version.Directory is not null).Select(version => new CheckpointChoice(version)));
        checkpoints.SelectedIndex = 0;
        Title = $"{domain} Gym training";
        Width = 800;
        Height = 670;
        MinWidth = 560;
        MinHeight = 505;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        AutomationProperties.SetName(executable, "Modded Hollow Knight executable");
        AutomationProperties.SetName(checkpoints, "Starting checkpoint");
        AutomationProperties.SetName(output, "Gym output");
        ScrollViewer.SetVerticalScrollBarVisibility(output, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) => await BrowseAsync();
        Grid.SetColumn(browse, 1);
        var path = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { executable, browse } };
        var budget = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 10,
            Children = { Field("Rounds", rounds, 0), Field("Decisions per round", steps, 1), Field("Time limit in hours", hours, 2) } };
        var objective = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10,
            Children = { Field("Tutorial exit world X", exitX, 0), Field("Tutorial exit world Y", exitY, 1) } };
        ppoInputs = new StackPanel { Spacing = 8,
            Children = { new TextBlock { Text = "Starting checkpoint" }, checkpoints, budget, objective } };
        inputs = new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Text = "Modded Hollow Knight" }, path,
            new WrapPanel { ItemSpacing = 10, Children = { standalone, software } },
            ppoInputs
        } };
        if (domain == BotCaptureDomain.Hacker) AddWaypointWorkflow();

        checkLibrary.Click += async (_, _) => await RunAsync(Operation.CheckLibrary);
        check.Click += async (_, _) => await RunAsync(Operation.CheckInputs);
        worker.Click += async (_, _) => await RunAsync(Operation.CheckWorker);
        train.Click += async (_, _) => await RunAsync(Operation.Train);
        stop.Click += (_, _) => Stop();
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => StopAndClose();
        Closing += (_, args) =>
        {
            if (job is null) return;
            args.Cancel = true;
            closeWhenIdle = true;
            Stop();
        };
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { checkLibrary, check, worker, train, stop, close } };
        var heading = new StackPanel { Spacing = 10,
            Children = { inputs, actions, new TextBlock { Text = "Gym uses private no-save game sessions.", Classes = { "secondary" } }, status } };
        Grid.SetRow(output, 1);
        Content = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 8, Margin = new Thickness(18), Children = { heading, output } };
    }

    private static StackPanel Field(string label, Control control, int column = 0)
    {
        AutomationProperties.SetName(control, label);
        var panel = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, control } };
        Grid.SetColumn(panel, column);
        return panel;
    }

    private async Task BrowseAsync()
    {
        try
        {
            using var file = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose the modded Linux Hollow Knight executable",
                FileTypeFilter = [new FilePickerFileType("Native Hollow Knight executable") { Patterns = ["*.x86_64"] }]
            })).SingleOrDefault();
            if (file is not null) executable.Text = file.TryGetLocalPath()
                ?? throw new InvalidOperationException("Choose a local game installation.");
        }
        catch (Exception error) { ShowStatus(error.Message, error: true); }
    }

    internal void StopAndClose()
    {
        if (job is null) Close();
        else
        {
            closeWhenIdle = true;
            Stop();
        }
    }

    private void Stop()
    {
        stop.IsEnabled = false;
        ShowStatus("Stopping Gym and releasing its game worker…");
        job?.Cancel();
    }

    private async Task RunAsync(Operation operation)
    {
        if (job is not null) return;
        var selectedGame = executable.Text;
        var useStandalone = standalone.IsChecked == true;
        var useMesa = software.IsVisible && software.IsChecked == true;
        var startingCheckpoint = (checkpoints.SelectedItem as CheckpointChoice)?.Version?.Directory;
        var roundCount = (int)(rounds.Value ?? 1);
        var decisions = (int)(steps.Value ?? 512);
        var timeLimit = hours.Value ?? 8;
        var waypoint = IsWaypointWorkflow;
        if (!waypoint && operation == Operation.Train && (decisions % 128 != 0 || decisions is < 128 or > 16384))
        {
            ShowStatus("Choose 128 to 16,384 decisions per round in multiples of 128.", error: true);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        job = cancellation;
        SetBusy(true);
        output.Text = "";
        ShowStatus("Checking the selected Gym configuration…");
        var progress = new Progress<string>(line =>
        {
            if (job == cancellation) AppendOutput(line);
        });
        try
        {
            var command = waypoint ? Path.Combine(Path.GetDirectoryName(script)!, "waypoint_practice.py") : script;
            if (!File.Exists(python) || !File.Exists(command) || !File.Exists(host))
                throw new FileNotFoundException("Gym needs the published Linux Vision host and bot runtime. Run training/setup-training.sh bot.");
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var value in new[] { "-B", "-u", command, "--support", support, "--vision", host })
                start.ArgumentList.Add(value);
            if (operation != Operation.CheckLibrary)
            {
                var game = await Task.Run(() => LinuxGameLaunch.Resolve(GameRuntimeMode.Modded, selectedGame, useStandalone), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                start.ArgumentList.Add("--game");
                start.ArgumentList.Add(game.Executable);
                if (useStandalone) start.ArgumentList.Add("--standalone");
            }
            string? logPath;
            string? waypointOutput = null;
            if (waypoint)
            {
                var folder = Path.Combine(support, "bot-v1", "gym", "waypoint-runs", $"run-{Guid.NewGuid():N}");
                waypointOutput = AddWaypointArguments(start, folder);
                logPath = operation == Operation.Train ? Path.Combine(folder, "workbench.log") : null;
                if (operation == Operation.CheckInputs) start.ArgumentList.Add("--check-ready");
                if (operation == Operation.CheckLibrary) start.ArgumentList.Add("--check-library");
            }
            else
            {
                start.ArgumentList.Add("--domain");
                start.ArgumentList.Add(domain.ToString().ToLowerInvariant());
                if (useMesa && operation != Operation.CheckLibrary) start.ArgumentList.Add("--mesa-software");
                if (startingCheckpoint is not null)
                {
                    start.ArgumentList.Add("--base");
                    start.ArgumentList.Add(startingCheckpoint);
                }
                if (!string.IsNullOrWhiteSpace(exitX.Text) || !string.IsNullOrWhiteSpace(exitY.Text))
                {
                    if (!double.TryParse(exitX.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || !double.IsFinite(x)
                        || !double.TryParse(exitY.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) || !double.IsFinite(y))
                        throw new InvalidOperationException("Enter both exit coordinates as finite numbers using a decimal point.");
                    start.ArgumentList.Add("--exit-path-objective");
                    start.ArgumentList.Add(x.ToString("R", CultureInfo.InvariantCulture));
                    start.ArgumentList.Add(y.ToString("R", CultureInfo.InvariantCulture));
                }
                if (operation == Operation.Train)
                {
                    foreach (var value in new[] { "--method", "ppo", "--rounds", roundCount.ToString(CultureInfo.InvariantCulture),
                                 "--training-steps", decisions.ToString(CultureInfo.InvariantCulture),
                                 "--hours", timeLimit.ToString(CultureInfo.InvariantCulture) })
                        start.ArgumentList.Add(value);
                }
                else start.ArgumentList.Add(operation switch
                {
                    Operation.CheckLibrary => "--check-library",
                    Operation.CheckInputs => "--check-ready",
                    _ => "--check-worker"
                });
                logPath = operation == Operation.Train
                    ? Path.Combine(support, "bot-v1", "gym", "desktop-jobs", $"{domain.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}.log")
                    : null;
            }
            ShowStatus(operation switch
            {
                Operation.CheckLibrary when waypoint => "Verifying the waypoint plan and Traverse policy…",
                Operation.CheckLibrary => "Verifying the checkpoint, dataset, and authored route…",
                Operation.CheckInputs when waypoint => "Validating the waypoint plan, authored ground, and Traverse policy…",
                Operation.CheckInputs => "Validating checkpoints, training inputs, and the game installation…",
                Operation.CheckWorker => "Checking a private game worker…",
                _ when waypoint => $"Waypoint run started. Log {logPath}",
                _ => $"PPO training started. Log {logPath}"
            });
            var (code, diagnostics, report) = await RunProcessAsync(start, logPath, progress, cancellation.Token);
            if (cancellation.IsCancellationRequested)
                ShowStatus(waypointOutput is not null && File.Exists(waypointOutput)
                    ? $"Waypoint benchmark stopped. Resume from {waypointOutput}"
                    : "Gym stopped and its worker exited.");
            else if (code != 0) ShowStatus(LastError(diagnostics, report, code), error: true);
            else if (operation == Operation.CheckLibrary) ShowStatus(waypoint
                ? "Waypoint plan verified offline." : "Gym library verified offline.");
            else if (operation == Operation.CheckInputs) ShowStatus(waypoint
                ? "Waypoint inputs verified without starting a game." : "Gym inputs verified without starting a game.");
            else if (operation == Operation.CheckWorker)
            {
                using var document = JsonDocument.Parse(report);
                var measured = document.RootElement.GetProperty("worker");
                if (!measured.GetProperty("ok").GetBoolean() || !measured.GetProperty("noSave").GetBoolean())
                    throw new InvalidDataException("Gym did not confirm a successful no-save worker check.");
                ShowStatus($"Worker verified in {measured.GetProperty("scene").GetString()} · "
                    + $"{measured.GetProperty("decisions").GetInt32()} decisions · "
                    + $"{measured.GetProperty("rightwardDistance").GetDouble():F2} units of movement");
            }
            else ShowStatus(waypoint ? $"Waypoint run finished. Results in {waypointOutput}" : $"PPO run finished. Log {logPath}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { ShowStatus("Gym stopped."); }
        catch (Exception error) { ShowStatus(error.Message, error: true); }
        finally
        {
            job = null;
            SetBusy(false);
            if (closeWhenIdle) Close();
        }
    }

    private void SetBusy(bool busy)
    {
        inputs.IsEnabled = checkLibrary.IsEnabled = check.IsEnabled = worker.IsEnabled = train.IsEnabled = !busy;
        stop.IsEnabled = busy;
    }

    private void ShowStatus(string text, bool error = false)
    {
        status.Text = text;
        status.Foreground = error ? Brushes.LightSalmon : Brushes.LightGray;
    }

    private void AppendOutput(string line)
    {
        const int visibleLimit = 16_384;
        var rendered = output.Text + line + Environment.NewLine;
        output.Text = rendered.Length > visibleLimit ? rendered[^visibleLimit..] : rendered;
        output.CaretIndex = output.Text.Length;
    }

    private static async Task<(int Code, string Diagnostics, string Report)> RunProcessAsync(ProcessStartInfo start, string? logPath,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (logPath is not null) Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        await using var log = logPath is null ? null : new StreamWriter(File.Open(logPath, FileMode.CreateNew)) { AutoFlush = true };
        using var process = Process.Start(start) ?? throw new IOException("Could not start the Gym trainer.");
        var terminationRequested = 0;
        using var stop = token.Register(RequestTermination);
        var errors = process.StandardError.ReadToEndAsync();
        var report = new StringBuilder();
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                progress.Report(line);
                if (log is not null) await log.WriteLineAsync(line).ConfigureAwait(false);
                else report.AppendLine(line);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            var diagnostics = await errors.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(diagnostics))
            {
                progress.Report(diagnostics.Trim());
                if (log is not null) await log.WriteAsync(diagnostics).ConfigureAwait(false);
            }
            return (process.ExitCode, diagnostics, report.ToString());
        }
        catch
        {
            RequestTermination();
            try { await Task.WhenAll(process.WaitForExitAsync(), process.StandardOutput.ReadToEndAsync(), errors).ConfigureAwait(false); }
            catch (IOException) { }
            throw;
        }

        void RequestTermination()
        {
            // Let the Python trainer release its private receiver and game before the dialog closes.
            if (Interlocked.Exchange(ref terminationRequested, 1) == 0 && !process.HasExited)
                SendSignal(process.Id, 15);
        }
    }

    private static string LastError(string diagnostics, string report, int code)
    {
        if (!string.IsNullOrWhiteSpace(report))
        {
            try
            {
                using var document = JsonDocument.Parse(report);
                if (document.RootElement.TryGetProperty("worker", out var worker)
                    && worker.TryGetProperty("error", out var issue) && issue.GetString() is { } message) return message;
            }
            catch (JsonException) { }
        }
        return diagnostics.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            ?? $"Gym exited with code {code}.";
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int processId, int signal);
}
