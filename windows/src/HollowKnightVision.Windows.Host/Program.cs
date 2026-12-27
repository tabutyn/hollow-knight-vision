using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

public sealed record HollowKnightVisionLaunchOptions(
    bool AutoNavigateToGameplay,
    bool AutomationControlEnabled)
{
    public const string AutoNavigateFlag = "--auto-navigate-gameplay";
    public const string AutomationControlFlag = "--enable-automation-control";

    private static readonly HashSet<string> RetiredArguments = new(
        [
            "--replay", "--registration", "--ownership", "--benchmark-capture-pixels",
            "--ground-texture-affine", "--ground-texture-subpixel", "--ground-snap-recovery",
            "--ground-snap-audit-directory", "--capture-owned-bgra", "--capture-core-image",
            "--capture-pixel-audit", "--ground-surface-architecture", "--capture-fixed-refresh",
            "--capture-queue-eight", "--presentation-three-drawables",
            "--interactive-vision-workers", "--capture-user-activity",
            "--global-search-stabilized-rows"
        ],
        StringComparer.Ordinal);

    public static HollowKnightVisionLaunchOptions Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return new HollowKnightVisionLaunchOptions(
            arguments.Contains(AutoNavigateFlag, StringComparer.Ordinal),
            arguments.Contains(AutomationControlFlag, StringComparer.Ordinal));
    }

    public static string? RetiredArgument(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return arguments.FirstOrDefault(argument =>
            RetiredArguments.Contains(argument.Split('=', 2)[0]));
    }
}

public enum GameAutomationButton
{
    Left,
    Right,
    Down,
    Up,
    A,
    Z,
    X,
    Inventory,
    Pause
}

public readonly record struct GameAutomationCommand(
    GameAutomationButton Button,
    double Duration)
{
    public const double DefaultDuration = 1.5;
    public const double MinimumDuration = 0.05;
    public const double MaximumDuration = 10;

    public static GameAutomationCommand? Parse(string? serialized)
    {
        if (serialized is null) return null;
        var components = serialized.Split(':', StringSplitOptions.None);
        if (components.Length is < 1 or > 2
            || !TryParseButton(components[0], out var button))
        {
            return null;
        }
        var duration = components.Length == 1
            ? DefaultDuration
            : double.TryParse(
                components[1],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var requested)
                ? requested
                : double.NaN;
        if (!double.IsFinite(duration)
            || duration < MinimumDuration
            || duration > MaximumDuration)
        {
            return null;
        }
        return new GameAutomationCommand(button, duration);
    }

    private static bool TryParseButton(string value, out GameAutomationButton button)
    {
        button = value switch
        {
            "left" => GameAutomationButton.Left,
            "right" => GameAutomationButton.Right,
            "down" => GameAutomationButton.Down,
            "up" => GameAutomationButton.Up,
            "a" => GameAutomationButton.A,
            "z" => GameAutomationButton.Z,
            "x" => GameAutomationButton.X,
            "inventory" => GameAutomationButton.Inventory,
            "pause" => GameAutomationButton.Pause,
            _ => default
        };
        return value is "left" or "right" or "down" or "up"
            or "a" or "z" or "x" or "inventory" or "pause";
    }
}

internal static class Program
{
    private static readonly JsonSerializerOptions WorldReplayJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static Task<int> Main(string[] arguments) => RunAsync(arguments);

    internal static Task<int> RunAsync(
        string[] arguments,
        Func<IReadOnlyList<string>, LiveWorldReplayReport>? replayRunner = null,
        Func<string[], Task<int>>? normalRunner = null,
        TextWriter? standardOutput = null,
        TextWriter? standardError = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments is ["--stream-frames"])
            return DesktopCaptureWorker.RunAsync(standardError ?? Console.Error);
        if (arguments is ["--stream-frames", "--parent", var parent]
            && int.TryParse(parent, out var parentProcessId) && parentProcessId > 1)
            return DesktopCaptureWorker.RunAsync(standardError ?? Console.Error, parentProcessId);
        if (arguments.Contains(LowResolutionTraceEvaluator.CommandFlag, StringComparer.Ordinal))
        {
            var errors = standardError ?? Console.Error;
            try
            {
                var report = LowResolutionTraceEvaluator.Run(arguments);
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(report, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (LowResolutionTraceEvaluatorException error)
            {
                errors.WriteLine($"Low-resolution trace evaluation failed: {error.Message}");
                return Task.FromResult(error.Error == LowResolutionTraceEvaluatorError.MissingPersistedWorldEvidence ? 1 : 64);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or SceneSessionStoreException or ArgumentException or NotSupportedException or OverflowException)
            {
                errors.WriteLine($"Low-resolution trace evaluation failed: {error.Message}");
                return Task.FromResult(1);
            }
        }
        var evaluationIndex = Array.IndexOf(arguments, "--evaluate-ground-labels");
        if (evaluationIndex >= 0)
            return Task.FromResult(EvaluateGroundLabels(
                arguments, evaluationIndex, standardOutput ?? Console.Out, standardError ?? Console.Error));
        if (arguments.FirstOrDefault() == "--bot-demo-control")
        {
            var errors = standardError ?? Console.Error;
            if (arguments is not [_, var command, HollowKnightVisionLaunchOptions.AutomationControlFlag]
                || BotTrialCommand.Parse(command) is null)
            {
                errors.WriteLine("Expected --bot-demo-control status|stop|mark-return|return|restore-start:PATH --enable-automation-control.");
                return Task.FromResult(64);
            }
            return SendTrialCommandAsync(command, standardOutput ?? Console.Out, errors);
        }
        if (arguments.Contains(OfflineMenuCalibration.Flag, StringComparer.Ordinal))
            return Task.FromResult(OfflineMenuCalibration.Run(arguments, standardOutput ?? Console.Out, standardError ?? Console.Error));
        if (arguments.FirstOrDefault() == MenuCalibrationCapture.Flag)
        {
            if (arguments is not [_, var command, HollowKnightVisionLaunchOptions.AutomationControlFlag]
                || MenuCalibrationCapture.Parse(command) is not { } request)
            {
                (standardError ?? Console.Error).WriteLine(
                    "Expected --menu-calibration COMMAND --enable-automation-control.");
                return Task.FromResult(64);
            }
            var reply = request.CaptureLive();
            (standardOutput ?? Console.Out).WriteLine(reply.Serialize());
            return Task.FromResult(reply.Ok ? 0 : 1);
        }
        if (arguments.Contains("--replay-visual-archive", StringComparer.Ordinal))
        {
            VisualProductionReplayOptions options;
            var errors = standardError ?? Console.Error;
            try { options = VisualProductionReplayOptions.Parse(arguments); }
            catch (ArgumentException error)
            {
                errors.WriteLine(error.Message);
                return Task.FromResult(64);
            }
            try
            {
                var report = VisualProductionReplay.Run(options);
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(report, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or OverflowException or LiveWorldSessionStoreException)
            {
                errors.WriteLine($"Visual replay failed. {error.Message}");
                return Task.FromResult(1);
            }
        }
        if (arguments.Contains("--inspect-visual-replay", StringComparer.Ordinal))
        {
            var output = standardOutput ?? Console.Out;
            var errors = standardError ?? Console.Error;
            if (arguments is not ["--inspect-visual-replay", var path])
            {
                errors.WriteLine("Expected --inspect-visual-replay PATH.");
                return Task.FromResult(64);
            }
            try
            {
                var report = VisualReplayArchiveReader.Inspect(path);
                output.WriteLine(JsonSerializer.Serialize(report, WorldReplayJsonOptions));
                return Task.FromResult(report.Complete ? 0 : 2);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException)
            {
                errors.WriteLine($"Visual replay inspection failed. {error.Message}");
                return Task.FromResult(1);
            }
        }
        if (arguments.FirstOrDefault() == "--recover-bot-blockades")
        {
            var errors = standardError ?? Console.Error;
            if (arguments is not [_, _] and not [_, _, "--register-crossed"])
            {
                errors.WriteLine("Expected --recover-bot-blockades CLIP [--register-crossed].");
                return Task.FromResult(64);
            }
            try
            {
                var recovered = BotBlockadeReplay.Recover(arguments[1]);
                if (arguments.Length == 3)
                {
                    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "HollowKnightVision", "bot-v1");
                    BotBlockadeReplay.WriteCrossed(recovered, root);
                }
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(recovered, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                errors.WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments.FirstOrDefault() == "--rebuild-hacker-atlas")
        {
            var errors = standardError ?? Console.Error;
            if (arguments is not [_, _, _] and not [_, _, _, "--support", _])
            {
                errors.WriteLine("Expected --rebuild-hacker-atlas INPUT_PATH OUTPUT_ZIP [--support DIRECTORY].");
                return Task.FromResult(64);
            }
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += Cancel;
            try
            {
                var support = arguments.Length == 5 ? arguments[4] : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HollowKnightVision");
                var capture = HackerAtlasCapture.Rebuild(arguments[1], AutoNavigationRunner.ReadHudStencil(support), cancellation.Token);
                var archive = capture.Archive(new Dictionary<string, AtlasPoint>());
                cancellation.Token.ThrowIfCancellationRequested();
                HackerAtlasArchiveStore.SaveFile(arguments[2], archive);
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(new
                {
                    output = Path.GetFullPath(arguments[2]),
                    rooms = archive.Rooms.Count,
                    archive.RegistrationCount
                }, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return Task.FromResult(130); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or OverflowException)
            {
                errors.WriteLine($"Hacker Atlas reconstruction failed. {error.Message}");
                return Task.FromResult(1);
            }
            finally { Console.CancelKeyPress -= Cancel; }

            void Cancel(object? sender, ConsoleCancelEventArgs args)
            {
                args.Cancel = true;
                cancellation.Cancel();
            }
        }
        if (arguments.FirstOrDefault() == "--inspect-atlas-road")
        {
            var errors = standardError ?? Console.Error;
            if (arguments is not [_, _] and not [_, _, "--support", _])
            {
                errors.WriteLine("Expected --inspect-atlas-road HACKER_ARCHIVE [--support DIRECTORY].");
                return Task.FromResult(64);
            }
            try
            {
                var root = arguments.Length == 4 ? arguments[3] : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HollowKnightVision");
                var labels = arguments.Length == 4 ? Path.Combine(root, GroundTruthLineStore.Filename) : null;
                var road = AtlasRoadInspection.Inspect(arguments[1], new GroundTruthLineStore(labels).Load(),
                    new AtlasPathLinkStore(Path.Combine(root, AtlasPathLinkStore.Filename)));
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(road, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or GroundTruthLineStoreException)
            {
                errors.WriteLine($"Hacker Atlas road inspection failed. {error.Message}");
                return Task.FromResult(1);
            }
        }
        if (arguments.FirstOrDefault() == "--recover-bot-walls")
        {
            var errors = standardError ?? Console.Error;
            if (arguments is not [_, var clip, var archive])
            {
                errors.WriteLine("Expected --recover-bot-walls CLIP ARCHIVE.");
                return Task.FromResult(64);
            }
            try
            {
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(BotWallReplay.Recover(clip, archive), WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                errors.WriteLine($"Wall replay failed. {error.Message}");
                return Task.FromResult(1);
            }
        }
        if (arguments.FirstOrDefault() is "--recover-bot-atlas-path" or "--recover-bot-exit-path")
        {
            var errors = standardError ?? Console.Error;
            try
            {
                object result;
                if (arguments is ["--recover-bot-atlas-path", var clip])
                    result = BotRecordedAtlasPath.Recover(clip);
                else if (arguments is ["--recover-bot-exit-path", var folder, var replay, var labels, var links, var x, var y]
                    && double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exitX)
                    && double.TryParse(y, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exitY)
                    && double.IsFinite(exitX) && double.IsFinite(exitY))
                    result = BotRecordedExitPath.Recover(folder, replay, labels, links, new(exitX, exitY));
                else
                {
                    errors.WriteLine("Expected --recover-bot-atlas-path CLIP or --recover-bot-exit-path CLIP REPLAY LABELS LINKS X Y.");
                    return Task.FromResult(64);
                }
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(result, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                errors.WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--bot-playback-checkpoint", var botRoot, ("gameplay" or "hacker") and var botDomain, ..]
            && (arguments.Length == 3 || arguments is [.., "--read-only"] && arguments.Length == 4))
        {
            try
            {
                var models = new BotModelStore(botRoot, botDomain == "hacker" ? BotCaptureDomain.Hacker : BotCaptureDomain.Gameplay);
                var selected = arguments.Length == 4 ? models.InspectPlayback() : models.LoadPlayback();
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(selected?.Directory));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--gym-runtime-info", var domain, var gamePath, var supportPath, ..] && arguments.Length <= 7)
        {
            try
            {
                var info = GymRuntimeInfo.Read(domain, gamePath, supportPath,
                    Environment.GetEnvironmentVariable("HKV_GYM_VISUAL_MODEL_DIR"), arguments.Skip(4).ToArray());
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(info, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--gym-authored-inputs", ..] && arguments.Length is 2 or 3)
        {
            try
            {
                var inputs = arguments.Length == 2
                    ? GymRuntimeInfo.ReadAuthoredInputs(arguments[1])
                    : GymRuntimeInfo.ReadAuthoredInputs(arguments[1], arguments[2]);
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(inputs, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or GroundTruthLineStoreException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--waypoint-gym", var labelsFile, var linksFile, var pointsFile, var actorFile, var waypointSeed])
        {
            try
            {
                if (!ulong.TryParse(waypointSeed, out var seed)) throw new InvalidDataException("Invalid waypoint episode seed.");
                WaypointGymEvaluator.Run(labelsFile, linksFile, pointsFile, actorFile, seed, Console.In, standardOutput ?? Console.Out);
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or JsonException or UnauthorizedAccessException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--hacker-gym-observations", "verify" or "verify-atlas-direction", var checkpoint, var fixture])
        {
            try
            {
                var policy = BotNativePolicy.Load(checkpoint);
                var atlas = arguments[1] == "verify-atlas-direction";
                var count = atlas ? policy.VerifyAtlasDirections(fixture) : policy.Verify(fixture);
                (standardOutput ?? Console.Out).WriteLine(atlas
                    ? $"Verified {count} Atlas direction observations." : $"Verified {count} bot policy observations.");
                if (BotNativePolicy.ComputeQualification is { } qualification)
                    (standardOutput ?? Console.Out).WriteLine($"Policy compute: {qualification}. GPU layer dispatches: {BotNativePolicy.AcceleratedLayerDispatches}.");
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--hacker-gym-observations", "verify-inputs", var observations])
        {
            try
            {
                BotObservationParity.Verify(observations, standardOutput ?? Console.Out);
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--hacker-gym-observations", var gymVersion, var gymLabels, ..] && arguments.Length is 3 or 4)
        {
            try
            {
                if (!int.TryParse(gymVersion, out var version))
                    throw new InvalidDataException("Expected the checkpoint observation version and ground labels path.");
                var actorPath = Environment.GetEnvironmentVariable("HKV_GYM_EVALUATION_ACTOR");
                var seedText = Environment.GetEnvironmentVariable("HKV_GYM_EVALUATION_SEED");
                if (!ulong.TryParse(seedText ?? "0", out var actorSeed)) throw new InvalidDataException("Invalid Traverse seed.");
                HackerGymObservationEncoder.Run(version, gymLabels, Console.In, standardOutput ?? Console.Out,
                    Environment.GetEnvironmentVariable("HKV_ATLAS_PATH_CONNECTIONS"),
                    HackerGymObservationEncoder.FixedObjective(Environment.GetEnvironmentVariable("HKV_GYM_EXIT_X"),
                        Environment.GetEnvironmentVariable("HKV_GYM_EXIT_Y")),
                    Environment.GetEnvironmentVariable("HKV_GYM_TRAVERSE_FRAME") == "1",
                    Environment.GetEnvironmentVariable("HKV_GYM_INPUT_FRAME") ?? "routeRelative",
                    actorPath is null ? null : BotTraverseActor.Load(actorPath, actorSeed),
                    Environment.GetEnvironmentVariable("HKV_GYM_FRONTIERS") == "1");
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or GroundTruthLineStoreException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--gameplay-gym-observations", var gameGymVersion, var pixels, var mask, ..]
            && arguments.Length is >= 4 and <= 7)
        {
            try
            {
                if (!int.TryParse(gameGymVersion, out var version) || !bool.TryParse(mask, out var allowMask))
                    throw new InvalidDataException("Expected observation schema, frame path and masked Knight support.");
                var support = Environment.GetEnvironmentVariable("HKV_GYM_VISUAL_SUPPORT_ROOT") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HollowKnightVision");
                var labels = Environment.GetEnvironmentVariable("HKV_GYM_LABELS")
                    ?? throw new InvalidDataException("Missing Gym authored terrain labels.");
                GameplayGymObservationEncoder.Run(version, pixels, allowMask, support, labels, Console.In,
                    standardOutput ?? Console.Out, Environment.GetEnvironmentVariable("HKV_GYM_VISUAL_MODEL_DIR"),
                    arguments.Skip(4).ToArray(), Environment.GetEnvironmentVariable("HKV_ATLAS_PATH_CONNECTIONS"),
                    HackerGymObservationEncoder.FixedObjective(Environment.GetEnvironmentVariable("HKV_GYM_EXIT_X"),
                        Environment.GetEnvironmentVariable("HKV_GYM_EXIT_Y")));
                return Task.FromResult(0);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or GroundTruthLineStoreException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                (standardError ?? Console.Error).WriteLine(error.Message);
                return Task.FromResult(1);
            }
        }
        if (arguments is ["--tracking-step-verify-prefix", var prefixDirectory, var prefixSource])
        {
            try
            {
                var passed = new TrackingStepStore(prefixDirectory).VerifyAccepted(prefixSource,
                    message => (standardOutput ?? Console.Out).WriteLine(message));
                return Task.FromResult(passed ? 0 : 1);
            }
            catch (Exception error) { (standardError ?? Console.Error).WriteLine(error.Message); return Task.FromResult(1); }
        }
        if (arguments is ["--tracking-step-retry", var stepDirectory, var sourcePath])
        {
            try
            {
                var result = new TrackingStepStore(stepDirectory).RetryFailed(sourcePath);
                (standardOutput ?? Console.Out).WriteLine(JsonSerializer.Serialize(result, WorldReplayJsonOptions));
                return Task.FromResult(0);
            }
            catch (Exception error) { (standardError ?? Console.Error).WriteLine(error.Message); return Task.FromResult(1); }
        }
        if (!arguments.Any(argument =>
                argument.StartsWith("--world-replay-", StringComparison.Ordinal)))
        {
            return normalRunner is null
                ? RunNormalAsync(arguments)
                : normalRunner(arguments);
        }

        replayRunner ??= LiveWorldReplayEvaluator.Run;
        standardOutput ??= Console.Out;
        standardError ??= Console.Error;
        try
        {
            var report = replayRunner(arguments);
            standardOutput.WriteLine(JsonSerializer.Serialize(
                report,
                WorldReplayJsonOptions));
            return Task.FromResult(report.Passed ? 0 : 1);
        }
        catch (LiveWorldReplayEvaluatorException error)
        {
            standardError.WriteLine(error.Message);
            return Task.FromResult(
                error.Error == LiveWorldReplayEvaluatorError.InvalidArgument ? 64 : 1);
        }
        catch (Exception error)
        {
            standardError.WriteLine(error);
            return Task.FromResult(1);
        }
    }

    private static int EvaluateGroundLabels(string[] arguments, int index, TextWriter output, TextWriter errors)
    {
        if (index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index + 1])
            || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            errors.WriteLine("Usage: --evaluate-ground-labels DATASET_DIRECTORY [--sweep-ground-labels]");
            return 64;
        }
        if (HollowKnightVisionLaunchOptions.RetiredArgument(arguments) is { } retired)
        {
            errors.WriteLine(retired.StartsWith("--ground-surface-architecture", StringComparison.Ordinal)
                ? "Surface architecture experiments are retired; evaluation uses hysteresis"
                : $"Unsupported argument: {retired}");
            return 64;
        }
        try
        {
            var store = new GroundLabelStore(arguments[index + 1]);
            var parameters = new GroundLabelParameters(GroundTheoryTuning.LaunchTuning(arguments, GroundTheoryTuning.SemanticDefault));
            var report = GroundLabelEvaluator.Run(store, arguments.Contains("--sweep-ground-labels", StringComparer.Ordinal), parameters,
                (completed, total) =>
                {
                    if (completed == total || completed % 16 == 0)
                        errors.WriteLine($"Ground-label evaluation: {completed}/{total}");
                });
            output.WriteLine($"Ground-label evaluation written to {GroundLabelEvaluator.Save(report, store)}");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or GroundLabelException or ArgumentException or NotSupportedException or OverflowException)
        {
            errors.WriteLine($"Ground-label evaluation failed: {error.Message}");
            return 1;
        }
    }

    private static async Task<int> RunNormalAsync(string[] arguments)
    {
        try
        {
            var options = HostOptions.Parse(arguments);
            if (options.ShowHelp)
            {
                PrintHelp();
                return 0;
            }
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            {
                Console.Error.WriteLine("The Vision host requires Windows or Linux.");
                return 2;
            }
            var perMonitorDpiAware = WindowsDpiAwareness.TryEnablePerMonitorV2();

            if (options.ModelProbeRunDirectory is not null)
            {
                using var detector = new OnnxObjectDetector(options.ModelProbeRunDirectory);
                var blank = new BgraFrame(
                    FrameGeometry.ReferenceWidth,
                    FrameGeometry.ReferenceHeight,
                    FrameGeometry.ReferenceWidth * BgraFrame.BytesPerPixel,
                    new byte[FrameGeometry.ReferenceWidth * FrameGeometry.ReferenceHeight * BgraFrame.BytesPerPixel],
                    1,
                    DateTimeOffset.UtcNow);
                var inferenceStopwatch = Stopwatch.StartNew();
                var detections = detector.Detect(blank);
                inferenceStopwatch.Stop();
                var inferenceRan = detector.TrainedClassIdentifiers.Count > 0;
                PrintJson(new
                {
                    ok = inferenceRan,
                    mode = "model-probe",
                    model = detector.ModelPath,
                    classIdentifiers = detector.ClassIdentifiers,
                    trainedClassIdentifiers = detector.TrainedClassIdentifiers.Order(StringComparer.Ordinal),
                    inferenceRan,
                    backend = detector.InferenceBackend,
                    acceleratedFrames = detector.AcceleratedFrames,
                    accelerationFailure = detector.AccelerationFailure,
                    elapsedMilliseconds = inferenceStopwatch.Elapsed.TotalMilliseconds,
                    detections
                });
                return inferenceRan ? 0 : 1;
            }

            if (options.LabelingCommand is not null)
            {
                return options.LabelingCommand.Kind switch
                {
                    LabelingCommandKind.Capture => LabelingCommandRunner.Capture(
                        options.LabelingCommand),
                    LabelingCommandKind.List => LabelingCommandRunner.List(options.LabelingCommand),
                    LabelingCommandKind.Update => LabelingCommandRunner.Update(
                        options.LabelingCommand),
                    LabelingCommandKind.Delete => LabelingCommandRunner.Delete(
                        options.LabelingCommand),
                    LabelingCommandKind.Export => LabelingCommandRunner.Export(
                        options.LabelingCommand),
                    _ => throw new InvalidOperationException("Unknown labeling command.")
                };
            }

            if (options.VisualTrackDurationSeconds is not null)
            {
                return await VisualMotionRunner.RunAsync(
                    options.VisualTrackDurationSeconds.Value,
                    options.IntervalMilliseconds).ConfigureAwait(false);
            }

            if (options.VisualRouteOutputDirectory is not null)
            {
                return await VisualRouteRunner.RecordAsync(
                    options.VisualRouteOutputDirectory,
                    options.VisualRouteDurationSeconds,
                    options.IntervalMilliseconds).ConfigureAwait(false);
            }

            if (options.VisualRouteReplayDirectory is not null)
            {
                return VisualRouteRunner.Replay(
                    options.VisualRouteReplayDirectory,
                    options.VisualRouteRepeatCount,
                    options.VisualRouteMaximumMeanError,
                    options.VisualRouteMaximumStepError,
                    options.VisualRouteReportPath);
            }

            if (options.VisualRouteWorldDirectory is not null)
            {
                return VisualRouteRunner.BuildWorld(
                    options.VisualRouteWorldDirectory,
                    options.WorldOutputDirectory,
                    options.WorldKeyframeInterval);
            }

            if (options.WorldOptimizeDirectory is not null)
            {
                return VisualRouteRunner.OptimizeWorld(options.WorldOptimizeDirectory);
            }

            if (options.InputPathFile is not null)
            {
                return await InputPathPlaybackRunner.RunAsync(
                    options.InputPathFile,
                    options.InputPathRepeatCount,
                    options.RestoreInputPathCheckpoint).ConfigureAwait(false);
            }

            if (options.GroundDetectOnce)
            {
                var groundWindow = HollowKnightWindowLocator.FindBest();
                if (groundWindow is null)
                {
                    Console.Error.WriteLine(
                        "Hollow Knight window not found. Ground detection never launches it.");
                    return 3;
                }
                using var groundCapture = new TargetWindowCapture();
                var groundFrame = CpuBgraNormalizer.Normalize(groundCapture.Capture(groundWindow, 1));
                var groundStopwatch = Stopwatch.StartNew();
                var groundAnalysis = GroundLineDetector.Compare(
                    GroundLineDetector.Analyze(groundFrame));
                var groundLines = GroundLineDetector.SemanticFloorLines(
                    groundAnalysis,
                    options.GroundTuning);
                groundStopwatch.Stop();
                PrintJson(new
                {
                    ok = true,
                    mode = "ground-detect-once",
                    elapsedMilliseconds = groundStopwatch.Elapsed.TotalMilliseconds,
                    tuning = options.GroundTuning,
                    lines = groundLines.Select(line => new
                    {
                        line.Row,
                        start = line.XSpan.Start,
                        endInclusive = line.XSpan.EndInclusive,
                        evidence = line.EvidenceSpans.Select(span => new
                        {
                            span.Start,
                            span.EndInclusive
                        })
                    })
                });
                return 0;
            }

            if (options.AutoNavigateGameplay)
            {
                return await AutoNavigationRunner.RunAsync(
                    options.GameExecutable,
                    options.StartupTimeoutSeconds,
                    options.IntervalMilliseconds).ConfigureAwait(false);
            }

            if (options.AtlasOutputDirectory is not null)
            {
                return await AtlasRecordingRunner.RunAsync(
                    options.AtlasOutputDirectory,
                    options.AtlasDurationSeconds,
                    options.IntervalMilliseconds,
                    options.AtlasPixelsPerWorldUnit).ConfigureAwait(false);
            }

            if (options.ReceiverProbe || options.GroundTruthOnce)
            {
                return await RunReceiverProbe(options.GroundTruthOnce).ConfigureAwait(false);
            }

            var window = HollowKnightWindowLocator.FindBest();
            if (window is null)
            {
                Console.Error.WriteLine("Hollow Knight window not found.");
                return 3;
            }
            if (options.ProbeOnly)
            {
                PrintJson(new
                {
                    ok = true,
                    mode = "probe",
                    processId = window.ProcessId,
                    window.ProcessName,
                    window.Title,
                    window.ClientWidth,
                    window.ClientHeight,
                    window.IsMinimized,
                    perMonitorDpiAware
                });
                return 0;
            }

            if (options.InferenceRunDirectory is not null)
            {
                using var inferenceCapture = new TargetWindowCapture();
                var inferenceFrame = CpuBgraNormalizer.Normalize(inferenceCapture.Capture(window, 1));
                using var detector = new OnnxObjectDetector(options.InferenceRunDirectory);
                var inferenceStopwatch = Stopwatch.StartNew();
                var detections = detector.Detect(inferenceFrame);
                inferenceStopwatch.Stop();
                var inferenceRan = detector.TrainedClassIdentifiers.Count > 0;
                PrintJson(new
                {
                    ok = inferenceRan,
                    mode = "infer-once",
                    model = detector.ModelPath,
                    classIdentifiers = detector.ClassIdentifiers,
                    trainedClassIdentifiers = detector.TrainedClassIdentifiers.Order(StringComparer.Ordinal),
                    inferenceRan,
                    backend = detector.InferenceBackend,
                    acceleratedFrames = detector.AcceleratedFrames,
                    accelerationFailure = detector.AccelerationFailure,
                    elapsedMilliseconds = inferenceStopwatch.Elapsed.TotalMilliseconds,
                    detections
                });
                return inferenceRan ? 0 : 1;
            }

            using var capture = new TargetWindowCapture();
            var slot = new LatestFrameSlot();
            var stopwatch = Stopwatch.StartNew();
            for (var index = 0; index < options.FrameCount; index++)
            {
                slot.Publish(capture.Capture(window, index + 1));
                if (index + 1 < options.FrameCount && options.IntervalMilliseconds > 0)
                {
                    Thread.Sleep(options.IntervalMilliseconds);
                }
            }
            stopwatch.Stop();
            if (!slot.TryTake(out var native) || native is null)
            {
                Console.Error.WriteLine("Capture produced no frame.");
                return 4;
            }

            var frame = options.KeepNativeSize ? native : CpuBgraNormalizer.Normalize(native);
            if (options.OutputPath is not null) BmpWriter.Write(frame, options.OutputPath);
            var hash = Convert.ToHexString(SHA256.HashData(frame.Pixels)).ToLowerInvariant();
            PrintJson(new
            {
                ok = true,
                mode = "capture",
                captureMethod = OperatingSystem.IsLinux() ? "x11-composite-target" : "print-window-target-with-gdi-fallback",
                perMonitorDpiAware,
                nativeWidth = native.Width,
                nativeHeight = native.Height,
                outputWidth = frame.Width,
                outputHeight = frame.Height,
                framesRequested = options.FrameCount,
                elapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                frameSha256 = hash,
                outputPath = options.OutputPath is null
                    ? null
                    : Path.GetFullPath(options.OutputPath),
                slot = slot.Statistics
            });
            return 0;
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            PrintHelp();
            return 64;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void PrintJson(object value) => Console.WriteLine(
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

    private static async Task<int> RunReceiverProbe(bool groundTruthOnce)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using var receiver = new ReceiverClient();
        try
        {
            await receiver.ConnectAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var line = await receiver.ReceiveLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is null) throw new IOException("Receiver closed the connection.");
                var type = ReceiverWireCodec.MessageType(line);
                if (!groundTruthOnce && type == "capabilitiesAck")
                {
                    var acknowledgement =
                        ReceiverWireCodec.DecodeLine<ReceiverCapabilitiesAcknowledgement>(line);
                    PrintJson(new
                    {
                        ok = true,
                        mode = "receiver-probe",
                        sessionID = acknowledgement.SessionId,
                        acknowledgement.Version,
                        acknowledgement.Capabilities,
                        acknowledgement.PauseLeaseMilliseconds
                    });
                    return 0;
                }
                if (groundTruthOnce && type == "groundTruth")
                {
                    var sample = ReceiverWireCodec.DecodeLine<ReceiverGroundTruthSample>(line);
                    if (!sample.HasFiniteCoordinates())
                    {
                        throw new InvalidDataException("Receiver sent invalid ground-truth coordinates.");
                    }
                    PrintJson(new
                    {
                        ok = true,
                        mode = "ground-truth",
                        sample.SceneName,
                        sample.UnityFrame,
                        sample.HeroAvailable,
                        sample.HeroX,
                        sample.HeroY,
                        sample.CameraAvailable,
                        sample.CameraX,
                        sample.CameraY,
                        sample.CameraZ,
                        sample.CameraTargetX,
                        sample.CameraTargetY,
                        sample.OrthographicSize,
                        sample.PixelsPerWorldUnitX,
                        sample.PixelsPerWorldUnitY,
                        sample.ProjectionPixelWidth,
                        sample.ProjectionPixelHeight,
                        sample.ScreenWidth,
                        sample.ScreenHeight
                    });
                    return 0;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.Error.WriteLine(
                groundTruthOnce
                    ? "Timed out waiting for receiver ground truth."
                    : "Timed out waiting for receiver capabilities.");
            return 5;
        }
    }

    private static async Task<int> SendTrialCommandAsync(string command, TextWriter output, TextWriter errors)
    {
        try
        {
            var reply = await BotTrialControl.SendAsync(command).ConfigureAwait(false);
            output.WriteLine(reply.Status?.GetRawText() ?? (reply.Accepted ? "accepted" : "rejected"));
            if (!reply.Accepted && reply.Issue is { } issue) errors.WriteLine(issue);
            return reply.Accepted ? 0 : 1;
        }
        catch (TimeoutException)
        {
            errors.WriteLine("No trial control is listening. Launch Vision with --enable-automation-control.");
            return 1;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ArgumentException or OperationCanceledException)
        {
            errors.WriteLine($"Bot trial control failed. {error.Message}");
            return 1;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Hollow Knight Vision command-line host

            --inspect-visual-replay PATH
                                    Verify a saved input path's exact frame archive offline.
            --replay-visual-archive PATH --visual-replay-output DIRECTORY
                                    Replay archived frames through Windows ground tracking and atlas placement.
            --visual-replay-frame-limit N
                                    Consider only the first N original archive entries.
            --visual-replay-all-frames
                                    Include archived captures that the live vision worker skipped.
            --visual-replay-allow-incomplete
                                    Retain reported gaps and process the remaining images.
            --recover-bot-walls CLIP ARCHIVE
                                    Recover wall features from a clip's exact source frames and ground masks.
            --recover-bot-blockades CLIP [--register-crossed]
                                    Replay wall contacts and optionally store verified crossings for diagnostics.
            --rebuild-hacker-atlas INPUT_PATH OUTPUT_ZIP [--support DIRECTORY]
                                    Build a Hacker Atlas from archived camera telemetry and matching frames.
            --inspect-atlas-road HACKER_ARCHIVE [--support DIRECTORY]
                                    List authored floors and directed paths in the rooms of a saved Hacker Atlas.
            --probe                 Locate the game window without capturing pixels.
            --receiver-probe        Verify the in-game receiver and print its capabilities.
            --ground-truth-once     Print one Hacker camera/hero telemetry sample.
            --auto-navigate-gameplay
                                    Launch Hollow Knight if needed, use the receiver to
                                    select Start Game and profile 1, then verify gameplay.
            --game-exe PATH         Explicit Hollow Knight executable for auto-navigation.
            --startup-timeout-seconds N
                                    Auto-navigation deadline (default 120).
            --infer-once RUN_DIR    Capture one frame and run a trainer-produced
                                    ONNX model on CPU.
            --model-probe RUN_DIR   Load an ONNX run and infer one blank frame;
                                    does not require or launch the game.
            --gym-authored-inputs SUPPORT_DIR | GROUND_JSON CONNECTIONS_JSON
                                    Validate the authored ground and path connections without the game.
            --label-capture ROOT    Capture current game frame as a PNG labeling draft.
            --label-list ROOT       List saved labeling examples.
            --label-update EXAMPLE Replace an example's boxes; image remains unchanged.
            --label-delete EXAMPLE Delete one example directory.
            --label-export ROOT     Export examples to a trainer-ready dataset.
            --label-context ID      Context for label capture/update (for example: game).
            --label-box SPEC        Repeatable normalized top-origin box:
                                    CLASS,X,Y,WIDTH,HEIGHT[,negative]
            --label-known-class ID  Repeatable known-empty/exported class identifier.
            --label-capture-group ID
                                    Optional UUID linking captures that must not split.
            --label-ready           Mark a capture/update ready (eligibility uses labels).
            --dataset-root PATH     Dataset library for --label-export.
            --label-model ID        Export model identifier (default shared-object-model).
            --visual-track-seconds N
                                    CPU-only 64x36 visual camera-motion diagnostic;
                                    attaches to an already-running visible game.
            --ground-detect-once    Capture one already-running frame and print semantic
                                    ground lines using the CPU detector.
            --evaluate-ground-labels DATASET_DIRECTORY [--sweep-ground-labels]
                                    Evaluate saved labels and write a JSON report to evaluations.
                                    Use --ground-threshold=N and the other tuning options with '='.
            --evaluate-low-resolution-trace PATH
                                    Measure saved camera tracking against recorded Unity frames.
            --low-resolution-reference PATH
                                    Read receiver measurements from the original recording.
            --low-resolution-report FILE
                                    Also save the trace report as JSON.
            --low-resolution-world-evidence DIRECTORY
                                    Reconstruct the trace from matching saved Atlas images.
            --low-resolution-minimum-improvement N
                                    Override the motion acceptance threshold (0 to 1).
            --ground-threshold N    Ground response threshold (default 8).
            --ground-minimum-segment N
                                    Minimum semantic evidence pixels (default 40).
            --ground-line-separation N
                                    Vertical NMS distance (default 40).
            --ground-occlusion-gap N
                                    Maximum bridged horizontal gap (default 180).
            --record-visual-route DIR
                                    Save 64x36 luma plus receiver camera truth.
            --route-seconds N       Visual-route duration (default 30).
            --replay-visual-route DIR
                                    Replay saved route against camera truth; no game.
            --route-repeats N       Replay count (default 3).
            --route-mean-error N    Maximum mean camera error px (default 12).
            --route-step-error N    Maximum individual step error px (default 32).
            --route-report PATH     Optional replay report path.
            --build-route-world DIR Build a validated visual room graph from saved route
                                    evidence; receiver truth is not used for poses.
            --world-output DIR      World output (default ROUTE_DIR\world).
            --world-keyframe-interval N
                                    Accepted observations per keyframe (default 10).
            --optimize-world DIR    Atomically optimize a persisted room graph using
                                    motion and loop-closure constraints.
            --world-replay-session DIR
                                    Replay one persisted scene session without launching
                                    or attaching to Hollow Knight.
            --world-replay-report PATH
                                    Optional atomically written replay report.
            --world-replay-repeats N
                                    World replay count (default 3).
            --world-replay-reopen   Reopen the isolated replay snapshot between passes.
            --world-replay-one-way  Explicitly evaluate a one-way recording (default).
            --world-replay-returning
                                    Require return topology and an accepted loop closure.
            --replay-input-path FILE
                                    Replay a mac-compatible recorded input path through
                                    the receiver; requires an already-running game.
            --path-repeats N        Input-path replay count (default 1).
            --skip-path-checkpoint  Do not restore the path's recorded start checkpoint.
            --record-atlas DIR      Record receiver-projected CPU atlas tiles.
            --atlas-seconds N       Atlas recording duration (default 30).
            --atlas-ppu N           Atlas pixels per world unit (default 64).
            --capture-once PATH     Capture and write the newest frame as a BMP.
            --calibrate-menu-stencils [--menu-stencil-examples=PATH] [--menu-stencil-calibration-output=PATH]
                                    Generate selector geometry offline from saved menu examples and captures.
            --menu-calibration COMMAND --enable-automation-control
                                    Read or save a menu stencil frame from a running game.
            --bot-demo-control COMMAND --enable-automation-control
                                    Control an opted-in Vision trial in the current Windows session.
            --frames N              Capture N frames; only the latest is retained (default 1).
            --interval-ms N         Delay between captures (default 133).
            --native                Keep native client size instead of CPU-normalizing to 640x360.
            --help                  Show this help.

            Linux captures X11 and XWayland game windows using X Composite.
            The Windows command-line host captures with GDI.
            """);
    }

    private sealed record HostOptions(
        bool ShowHelp,
        bool ProbeOnly,
        bool ReceiverProbe,
        bool GroundTruthOnce,
        bool AutoNavigateGameplay,
        string? GameExecutable,
        int StartupTimeoutSeconds,
        string? InferenceRunDirectory,
        string? ModelProbeRunDirectory,
        LabelingCommand? LabelingCommand,
        int? VisualTrackDurationSeconds,
        bool GroundDetectOnce,
        GroundTheoryTuning GroundTuning,
        string? VisualRouteOutputDirectory,
        string? VisualRouteReplayDirectory,
        string? VisualRouteWorldDirectory,
        string? WorldOutputDirectory,
        string? WorldOptimizeDirectory,
        int WorldKeyframeInterval,
        string? InputPathFile,
        int InputPathRepeatCount,
        bool RestoreInputPathCheckpoint,
        int VisualRouteDurationSeconds,
        int VisualRouteRepeatCount,
        double VisualRouteMaximumMeanError,
        double VisualRouteMaximumStepError,
        string? VisualRouteReportPath,
        string? AtlasOutputDirectory,
        int AtlasDurationSeconds,
        double AtlasPixelsPerWorldUnit,
        string? OutputPath,
        int FrameCount,
        int IntervalMilliseconds,
        bool KeepNativeSize)
    {
        internal static HostOptions Parse(string[] arguments)
        {
            var launchOptions = HollowKnightVisionLaunchOptions.Parse(arguments);
            if (HollowKnightVisionLaunchOptions.RetiredArgument(arguments) is { } retired)
            {
                throw new ArgumentException(
                    $"Retired option: {retired}. See RETIRED_FEATURES.md for supported workflows.");
            }
            var help = arguments.Length == 0;
            var probe = false;
            var receiverProbe = false;
            var groundTruthOnce = false;
            var autoNavigateGameplay = launchOptions.AutoNavigateToGameplay;
            string? gameExecutable = null;
            var startupTimeoutSeconds = 120;
            string? inferenceRunDirectory = null;
            string? modelProbeRunDirectory = null;
            LabelingCommandKind? labelingKind = null;
            string? labelingTarget = null;
            string? labelingContext = null;
            var labelingBoxes = new List<LabelBox>();
            var labelingKnownClasses = new List<string>();
            Guid? labelingCaptureGroup = null;
            var labelingReady = false;
            string? datasetRoot = null;
            var labelingModel = LabelingDatasetExporter.SharedObjectModelIdentifier;
            int? visualTrackDurationSeconds = null;
            var groundDetectOnce = false;
            var groundThreshold = GroundTheoryTuning.SemanticDefault.GroundThreshold;
            var groundMinimumSegment = GroundTheoryTuning.SemanticDefault.MinimumSegmentLength;
            var groundLineSeparation = GroundTheoryTuning.SemanticDefault.LineSeparation;
            var groundOcclusionGap = GroundTheoryTuning.SemanticDefault.OcclusionMergeGap;
            string? visualRouteOutputDirectory = null;
            string? visualRouteReplayDirectory = null;
            string? visualRouteWorldDirectory = null;
            string? worldOutputDirectory = null;
            string? worldOptimizeDirectory = null;
            var worldKeyframeInterval = 10;
            string? inputPathFile = null;
            var inputPathRepeatCount = 1;
            var restoreInputPathCheckpoint = true;
            var visualRouteDurationSeconds = 30;
            var visualRouteRepeatCount = 3;
            var visualRouteMaximumMeanError = 12.0;
            var visualRouteMaximumStepError = 32.0;
            string? visualRouteReportPath = null;
            string? atlasOutputDirectory = null;
            var atlasDurationSeconds = 30;
            var atlasPixelsPerWorldUnit = 64.0;
            string? output = null;
            var frames = 1;
            var interval = 133;
            var native = false;
            for (var index = 0; index < arguments.Length; index++)
            {
                switch (arguments[index])
                {
                    case "--help" or "-h": help = true; break;
                    case "--probe": probe = true; break;
                    case "--receiver-probe": receiverProbe = true; break;
                    case "--ground-truth-once": groundTruthOnce = true; break;
                    case HollowKnightVisionLaunchOptions.AutoNavigateFlag: break;
                    case HollowKnightVisionLaunchOptions.AutomationControlFlag: break;
                    case "--game-exe": gameExecutable = RequiredValue(arguments, ref index); break;
                    case "--startup-timeout-seconds":
                        startupTimeoutSeconds = PositiveInt(
                            RequiredValue(arguments, ref index), "--startup-timeout-seconds");
                        break;
                    case "--infer-once":
                        inferenceRunDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--model-probe":
                        modelProbeRunDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--label-capture":
                        SetLabelingMode(
                            ref labelingKind,
                            ref labelingTarget,
                            LabelingCommandKind.Capture,
                            RequiredValue(arguments, ref index));
                        break;
                    case "--label-list":
                        SetLabelingMode(
                            ref labelingKind,
                            ref labelingTarget,
                            LabelingCommandKind.List,
                            RequiredValue(arguments, ref index));
                        break;
                    case "--label-update":
                        SetLabelingMode(
                            ref labelingKind,
                            ref labelingTarget,
                            LabelingCommandKind.Update,
                            RequiredValue(arguments, ref index));
                        break;
                    case "--label-delete":
                        SetLabelingMode(
                            ref labelingKind,
                            ref labelingTarget,
                            LabelingCommandKind.Delete,
                            RequiredValue(arguments, ref index));
                        break;
                    case "--label-export":
                        SetLabelingMode(
                            ref labelingKind,
                            ref labelingTarget,
                            LabelingCommandKind.Export,
                            RequiredValue(arguments, ref index));
                        break;
                    case "--label-context":
                        labelingContext = RequiredValue(arguments, ref index);
                        break;
                    case "--label-box":
                        labelingBoxes.Add(ParseLabelBox(RequiredValue(arguments, ref index)));
                        break;
                    case "--label-known-class":
                        labelingKnownClasses.Add(RequiredValue(arguments, ref index));
                        break;
                    case "--label-capture-group":
                        labelingCaptureGroup = GuidValue(
                            RequiredValue(arguments, ref index),
                            "--label-capture-group");
                        break;
                    case "--label-ready": labelingReady = true; break;
                    case "--dataset-root": datasetRoot = RequiredValue(arguments, ref index); break;
                    case "--label-model":
                        labelingModel = RequiredValue(arguments, ref index);
                        break;
                    case "--visual-track-seconds":
                        visualTrackDurationSeconds = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--visual-track-seconds");
                        break;
                    case "--ground-detect-once": groundDetectOnce = true; break;
                    case "--ground-threshold":
                        groundThreshold = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--ground-threshold");
                        if (groundThreshold > 255)
                        {
                            throw new ArgumentException("--ground-threshold must be at most 255.");
                        }
                        break;
                    case "--ground-minimum-segment":
                        groundMinimumSegment = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--ground-minimum-segment");
                        break;
                    case "--ground-line-separation":
                        groundLineSeparation = NonnegativeInt(
                            RequiredValue(arguments, ref index),
                            "--ground-line-separation");
                        break;
                    case "--ground-occlusion-gap":
                        groundOcclusionGap = NonnegativeInt(
                            RequiredValue(arguments, ref index),
                            "--ground-occlusion-gap");
                        break;
                    case "--record-visual-route":
                        visualRouteOutputDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--route-seconds":
                        visualRouteDurationSeconds = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--route-seconds");
                        break;
                    case "--replay-visual-route":
                        visualRouteReplayDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--route-repeats":
                        visualRouteRepeatCount = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--route-repeats");
                        break;
                    case "--route-mean-error":
                        visualRouteMaximumMeanError = PositiveDouble(
                            RequiredValue(arguments, ref index),
                            "--route-mean-error");
                        break;
                    case "--route-step-error":
                        visualRouteMaximumStepError = PositiveDouble(
                            RequiredValue(arguments, ref index),
                            "--route-step-error");
                        break;
                    case "--route-report":
                        visualRouteReportPath = RequiredValue(arguments, ref index);
                        break;
                    case "--build-route-world":
                        visualRouteWorldDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--world-output":
                        worldOutputDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--world-keyframe-interval":
                        worldKeyframeInterval = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--world-keyframe-interval");
                        break;
                    case "--optimize-world":
                        worldOptimizeDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--replay-input-path":
                        inputPathFile = RequiredValue(arguments, ref index);
                        break;
                    case "--path-repeats":
                        inputPathRepeatCount = PositiveInt(
                            RequiredValue(arguments, ref index),
                            "--path-repeats");
                        break;
                    case "--skip-path-checkpoint":
                        restoreInputPathCheckpoint = false;
                        break;
                    case "--record-atlas":
                        atlasOutputDirectory = RequiredValue(arguments, ref index);
                        break;
                    case "--atlas-seconds":
                        atlasDurationSeconds = PositiveInt(
                            RequiredValue(arguments, ref index), "--atlas-seconds");
                        break;
                    case "--atlas-ppu":
                        atlasPixelsPerWorldUnit = PositiveDouble(
                            RequiredValue(arguments, ref index), "--atlas-ppu");
                        break;
                    case "--native": native = true; break;
                    case "--capture-once": output = RequiredValue(arguments, ref index); break;
                    case "--frames": frames = PositiveInt(RequiredValue(arguments, ref index), "--frames"); break;
                    case "--interval-ms":
                        interval = NonnegativeInt(RequiredValue(arguments, ref index), "--interval-ms");
                        break;
                    default: throw new ArgumentException($"Unknown argument: {arguments[index]}");
                }
            }
            var selectedModes = (probe ? 1 : 0)
                + (receiverProbe ? 1 : 0)
                + (groundTruthOnce ? 1 : 0)
                + (autoNavigateGameplay ? 1 : 0)
                + (inferenceRunDirectory is not null ? 1 : 0)
                + (modelProbeRunDirectory is not null ? 1 : 0)
                + (labelingKind is not null ? 1 : 0)
                + (visualTrackDurationSeconds is not null ? 1 : 0)
                + (groundDetectOnce ? 1 : 0)
                + (visualRouteOutputDirectory is not null ? 1 : 0)
                + (visualRouteReplayDirectory is not null ? 1 : 0)
                + (visualRouteWorldDirectory is not null ? 1 : 0)
                + (worldOptimizeDirectory is not null ? 1 : 0)
                + (inputPathFile is not null ? 1 : 0)
                + (atlasOutputDirectory is not null ? 1 : 0)
                + (output is not null || frames != 1 ? 1 : 0);
            if (!help && selectedModes == 0)
            {
                throw new ArgumentException(
                    "Choose one probe, capture, labeling, inference, navigation, or atlas mode.");
            }
            if (!help && selectedModes > 1)
            {
                throw new ArgumentException("Choose only one probe or capture mode.");
            }
            if (visualRouteMaximumStepError < visualRouteMaximumMeanError)
            {
                throw new ArgumentException(
                    "--route-step-error must be at least --route-mean-error.");
            }
            if (worldOutputDirectory is not null && visualRouteWorldDirectory is null)
            {
                throw new ArgumentException("--world-output requires --build-route-world DIR.");
            }
            if (inputPathFile is null
                && (inputPathRepeatCount != 1 || !restoreInputPathCheckpoint))
            {
                throw new ArgumentException(
                    "--path-repeats and --skip-path-checkpoint require --replay-input-path FILE.");
            }
            if (labelingKind == LabelingCommandKind.Capture
                && string.IsNullOrWhiteSpace(labelingContext))
            {
                throw new ArgumentException("--label-capture requires --label-context ID.");
            }
            if (labelingKind == LabelingCommandKind.Export)
            {
                if (string.IsNullOrWhiteSpace(datasetRoot))
                {
                    throw new ArgumentException("--label-export requires --dataset-root PATH.");
                }
                if (labelingKnownClasses.Count == 0)
                {
                    throw new ArgumentException(
                        "--label-export requires at least one --label-known-class ID.");
                }
            }
            if (labelingKind is not (LabelingCommandKind.Capture or LabelingCommandKind.Update)
                && labelingBoxes.Count > 0)
            {
                throw new ArgumentException("--label-box is valid only for capture/update.");
            }
            var labelingCommand = labelingKind is null
                ? null
                : new LabelingCommand(
                    labelingKind.Value,
                    labelingTarget!,
                    labelingContext,
                    labelingBoxes,
                    labelingKnownClasses,
                    labelingCaptureGroup,
                    labelingReady,
                    datasetRoot,
                    labelingModel);
            return new HostOptions(
                help, probe, receiverProbe, groundTruthOnce, autoNavigateGameplay,
                gameExecutable, startupTimeoutSeconds, inferenceRunDirectory,
                modelProbeRunDirectory, labelingCommand, visualTrackDurationSeconds,
                groundDetectOnce,
                new GroundTheoryTuning(
                    groundThreshold,
                    groundMinimumSegment,
                    groundLineSeparation,
                    groundOcclusionGap),
                visualRouteOutputDirectory, visualRouteReplayDirectory,
                visualRouteWorldDirectory, worldOutputDirectory, worldOptimizeDirectory,
                worldKeyframeInterval, inputPathFile, inputPathRepeatCount,
                restoreInputPathCheckpoint,
                visualRouteDurationSeconds, visualRouteRepeatCount,
                visualRouteMaximumMeanError, visualRouteMaximumStepError,
                visualRouteReportPath,
                atlasOutputDirectory, atlasDurationSeconds,
                atlasPixelsPerWorldUnit, output, frames, interval, native);
        }

        private static string RequiredValue(string[] arguments, ref int index)
        {
            if (++index >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index]))
            {
                throw new ArgumentException("Missing argument value.");
            }
            return arguments[index];
        }

        private static int PositiveInt(string value, string option) =>
            int.TryParse(value, out var parsed) && parsed > 0
                ? parsed
                : throw new ArgumentException($"{option} requires a positive integer.");

        private static int NonnegativeInt(string value, string option) =>
            int.TryParse(value, out var parsed) && parsed >= 0
                ? parsed
                : throw new ArgumentException($"{option} requires a nonnegative integer.");

        private static Guid GuidValue(string value, string option) =>
            Guid.TryParse(value, out var parsed)
                ? parsed
                : throw new ArgumentException($"{option} requires a UUID.");

        private static void SetLabelingMode(
            ref LabelingCommandKind? kind,
            ref string? target,
            LabelingCommandKind nextKind,
            string nextTarget)
        {
            if (kind is not null) throw new ArgumentException("Choose one labeling mode.");
            kind = nextKind;
            target = nextTarget;
        }

        private static LabelBox ParseLabelBox(string value)
        {
            var fields = value.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length is not (5 or 6) || string.IsNullOrWhiteSpace(fields[0]))
            {
                throw new ArgumentException(
                    "--label-box requires CLASS,X,Y,WIDTH,HEIGHT[,negative].");
            }
            var values = fields.Skip(1).Take(4).Select(field =>
                double.TryParse(
                    field,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed)
                    ? parsed
                    : throw new ArgumentException("--label-box coordinates must be numbers."))
                .ToArray();
            var negative = fields.Length == 6
                && fields[5].Equals("negative", StringComparison.OrdinalIgnoreCase);
            if (fields.Length == 6 && !negative)
            {
                throw new ArgumentException("--label-box sixth field must be 'negative'.");
            }
            var box = new LabelBox(fields[0], values[0], values[1], values[2], values[3], negative);
            new LabelingExampleAnnotation(
                Guid.Empty,
                box.ClassIdentifier,
                box.X,
                box.Y,
                box.Width,
                box.Height,
                box.IsNegative ? true : null).Validate();
            return box;
        }

        private static double PositiveDouble(string value, string option) =>
            double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
            && double.IsFinite(parsed) && parsed > 0
                ? parsed
                : throw new ArgumentException($"{option} requires a positive number.");
    }
}
