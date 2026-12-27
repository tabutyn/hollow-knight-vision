using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Desktop;

internal sealed partial class GymTrainingWindow
{
    private sealed record WaypointMode(string Label, string Command, string Action, bool SingleOrder = false)
    {
        public bool Crossing => Command is "train" or "local-gate";
        public override string ToString() => Label;
    }

    private readonly ComboBox workflow = new() { ItemsSource = new[] { "PPO training", "Waypoint practice" }, SelectedIndex = 0 };
    private readonly ComboBox waypointModes = new() { ItemsSource = new WaypointMode[]
    {
        new("One waypoint order", "orders", "Run order", SingleOrder: true),
        new("All waypoint orders (24 trials)", "orders", "Run all orders"),
        new("All waypoint pairs (120 trials)", "pairs", "Run all pairs"),
        new("Local crossing gate", "local-gate", "Run crossing gate"),
        new("Train crossings", "train", "Train crossings"),
    }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox order = new() { Text = "1 2 3 4" };
    private readonly TextBox actor = new() { Watermark = "Bundled Traverse policy" };
    private readonly TextBox resumeReport = new() { Watermark = "Start a new benchmark" };
    private readonly TextBox parent = new();
    private readonly ComboBox stage = new() { ItemsSource = new[] { "Stage 0", "Stage 1" }, SelectedIndex = 0 };
    private readonly TextBox previousGate = new();
    private readonly NumericUpDown crossingSteps = new()
    {
        Minimum = 64, Maximum = int.MaxValue, Value = 512, Increment = 64, FormatString = "0",
        ParsingNumberStyle = NumberStyles.Integer
    };

    private bool IsWaypointWorkflow => workflow.SelectedIndex == 1;

    private void AddWaypointWorkflow()
    {
        var orderField = Field("Waypoint numbers in order", order);
        var actorField = WaypointFileField("Traverse export directory", actor, "Choose the runtime manifest for the Traverse export",
            "runtime-manifest.json", useDirectory: true);
        var resumeField = WaypointFileField("Resume report (optional)", resumeReport, "Choose a waypoint benchmark report to resume", "*.json");
        var parentField = WaypointFileField("Starting Traverse checkpoint", parent, "Choose the starting Traverse PPO checkpoint", "*.zip");
        var stageField = Field("Crossing stage", stage);
        var stepsField = Field("Training decisions", crossingSteps, 1);
        var crossing = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10, Children = { stageField, stepsField } };
        var gateField = WaypointFileField("Stage 0 gate report", previousGate, "Choose the stage 0 gate report", "*.json");
        var settings = new StackPanel { Spacing = 8, Children =
        {
            Field("Waypoint experiment", waypointModes), orderField, actorField, parentField, crossing, gateField, resumeField
        } };
        inputs.Children.Insert(inputs.Children.IndexOf(ppoInputs), Field("Workflow", workflow));
        inputs.Children.Add(settings);
        workflow.SelectionChanged += (_, _) => Update();
        waypointModes.SelectionChanged += (_, _) => Update();
        stage.SelectionChanged += (_, _) => Update();
        Update();

        void Update()
        {
            var waypoint = IsWaypointWorkflow;
            var mode = (WaypointMode)waypointModes.SelectedItem!;
            ppoInputs.IsVisible = worker.IsVisible = !waypoint;
            settings.IsVisible = waypoint;
            orderField.IsVisible = mode.SingleOrder;
            actorField.IsVisible = resumeField.IsVisible = mode.Command != "train";
            parentField.IsVisible = stepsField.IsVisible = mode.Command == "train";
            crossing.IsVisible = mode.Crossing;
            gateField.IsVisible = mode.Crossing && stage.SelectedIndex == 1;
            train.Content = waypoint ? mode.Action : "Start PPO";
        }
    }

    private StackPanel WaypointFileField(string label, TextBox input, string title, string pattern, bool useDirectory = false)
    {
        Avalonia.Automation.AutomationProperties.SetName(input, label);
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            try
            {
                using var file = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = title, FileTypeFilter = [new FilePickerFileType(label) { Patterns = [pattern] }]
                })).SingleOrDefault();
                if (file is null) return;
                var path = file.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local file.");
                input.Text = useDirectory ? Path.GetDirectoryName(path) : path;
            }
            catch (Exception error) { ShowStatus(error.Message, error: true); }
        };
        Grid.SetColumn(browse, 1);
        var pathInput = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { input, browse } };
        return Field(label, pathInput);
    }

    private string AddWaypointArguments(ProcessStartInfo start, string directory)
    {
        var mode = (WaypointMode)waypointModes.SelectedItem!;
        var training = mode.Command == "train";
        var outputPath = Path.Combine(directory, training ? "candidate" : "report.json");
        start.ArgumentList.Add(mode.Command);
        if (!training && !string.IsNullOrWhiteSpace(resumeReport.Text))
        {
            outputPath = Path.GetFullPath(resumeReport.Text.Trim());
            if (!File.Exists(outputPath)) throw new FileNotFoundException("Choose an existing waypoint benchmark report to resume.", outputPath);
            start.ArgumentList.Add("--resume");
        }
        Add("--labels", Path.Combine(support, GroundTruthLineStore.Filename));
        Add("--connections", Path.Combine(support, AtlasPathLinkStore.Filename));
        Add("--output", outputPath);
        if (!mode.Crossing) Add("--pins", Path.Combine(support, AtlasWaypointStore.Filename));
        if (mode.SingleOrder)
        {
            var values = order.Text?.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) ?? [];
            var numbers = new HashSet<int>();
            if (values.Length < 2 || values.Any(value => !int.TryParse(value, out var number) || number <= 0 || !numbers.Add(number)))
                throw new InvalidOperationException("Enter at least two distinct positive waypoint numbers in the order to run.");
            start.ArgumentList.Add("--order");
            foreach (var value in values) start.ArgumentList.Add(value);
        }
        if (training)
        {
            var decisions = (int)(crossingSteps.Value ?? 512);
            if (decisions < 64 || decisions % 64 != 0)
                throw new InvalidOperationException("Choose training decisions in multiples of 64.");
            Add("--parent", RequiredPath(parent, "Choose the starting Traverse PPO checkpoint."));
            Add("--steps", decisions.ToString(CultureInfo.InvariantCulture));
        }
        else if (!string.IsNullOrWhiteSpace(actor.Text)) Add("--actor", actor.Text.Trim());
        if (mode.Crossing && stage.SelectedIndex == 1)
        {
            Add("--stage", "1");
            Add("--previous-gate", RequiredPath(previousGate, "Choose the stage 0 gate report."));
        }
        return outputPath;

        void Add(string option, string value)
        {
            start.ArgumentList.Add(option);
            start.ArgumentList.Add(value);
        }
    }

    private static string RequiredPath(TextBox input, string message) =>
        !string.IsNullOrWhiteSpace(input.Text) ? input.Text.Trim() : throw new InvalidOperationException(message);
}
