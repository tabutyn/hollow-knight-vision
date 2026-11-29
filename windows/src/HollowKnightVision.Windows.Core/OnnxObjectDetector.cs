using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace HollowKnightVision.Windows.Core;

public readonly record struct NormalizedBox(double X, double Y, double Width, double Height)
{
    public double IntersectionOverUnion(NormalizedBox other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(X + Width, other.X + other.Width);
        var bottom = Math.Min(Y + Height, other.Y + other.Height);
        var intersection = Math.Max(0, right - left) * Math.Max(0, bottom - top);
        var union = Width * Height + other.Width * other.Height - intersection;
        return union > 0 ? intersection / union : 0;
    }
}

public sealed record ObjectDetection(
    string ClassIdentifier,
    NormalizedBox Box,
    float Confidence)
{
    public long SourceFrameIdentifier { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long? TrackIdentifier { get; init; }
    // A manually selected run need not have a registry version. Do not invent one.
    public LabelingModelSemanticVersion? ModelVersion { get; init; }
}

public static class DetectionDecoder
{
    public const float DefaultConfidenceFloor = 0.05f;
    public const double DefaultNmsOverlap = 0.45;
    public const int DefaultMaximumPerClass = 12;
    public const int DefaultMaximumDetections = 100;

    public static IReadOnlyList<ObjectDetection> Decode(
        ReadOnlySpan<float> scores,
        IReadOnlyList<long> scoreShape,
        ReadOnlySpan<float> boxes,
        IReadOnlyList<long> boxShape,
        IReadOnlyList<string> classIdentifiers,
        float confidenceFloor = DefaultConfidenceFloor,
        double nmsOverlap = DefaultNmsOverlap,
        int maximumPerClass = DefaultMaximumPerClass,
        int maximumDetections = DefaultMaximumDetections,
        bool useLivePolicy = false,
        IReadOnlySet<string>? trainedClassIdentifiers = null,
        float? liveMinimumConfidence = null)
    {
        ArgumentNullException.ThrowIfNull(scoreShape);
        ArgumentNullException.ThrowIfNull(boxShape);
        ArgumentNullException.ThrowIfNull(classIdentifiers);
        if (scoreShape.Count != 4 || scoreShape[0] != 1
            || boxShape.Count != 4 || boxShape[0] != 1 || boxShape[1] != 4
            || scoreShape[1] != classIdentifiers.Count
            || scoreShape[2] != boxShape[2] || scoreShape[3] != boxShape[3])
        {
            throw new InvalidDataException("Detector outputs do not match [1,C,H,W] scores and [1,4,H,W] boxes.");
        }
        if (confidenceFloor is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(confidenceFloor));
        if (nmsOverlap is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(nmsOverlap));
        if (maximumPerClass <= 0) throw new ArgumentOutOfRangeException(nameof(maximumPerClass));
        if (maximumDetections <= 0) throw new ArgumentOutOfRangeException(nameof(maximumDetections));

        var classes = checked((int)scoreShape[1]);
        var height = checked((int)scoreShape[2]);
        var width = checked((int)scoreShape[3]);
        var plane = checked(height * width);
        if (scores.Length != checked(classes * plane) || boxes.Length != checked(4 * plane))
        {
            throw new InvalidDataException("Detector output storage does not match its declared shape.");
        }

        var candidates = new List<ObjectDetection>();
        for (var classIndex = 0; classIndex < classes; classIndex++)
        {
            var identifier = classIdentifiers[classIndex];
            if (trainedClassIdentifiers is not null
                && !trainedClassIdentifiers.Contains(LabelingClassIdentity.CanonicalIdentifier(identifier))) continue;
            var classOffset = classIndex * plane;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var cell = y * width + x;
                    var confidence = scores[classOffset + cell];
                    if (!float.IsFinite(confidence) || confidence < confidenceFloor
                        || !IsLocalMaximum(scores, classOffset, height, width, x, y, confidence))
                    {
                        continue;
                    }
                    var box = new NormalizedBox(
                        boxes[cell],
                        boxes[plane + cell],
                        boxes[2 * plane + cell],
                        boxes[3 * plane + cell]);
                    var candidate = new ObjectDetection(identifier, box, confidence);
                    if (useLivePolicy)
                    {
                        if (LiveObjectDetectionPostprocessor.Prepare(candidate, liveMinimumConfidence) is { } prepared) candidates.Add(prepared);
                    }
                    else if (Valid(box)) candidates.Add(candidate);
                }
            }
        }

        return LiveObjectDetectionPostprocessor.Suppress(candidates, nmsOverlap, maximumPerClass, maximumDetections);
    }

    public static IReadOnlyList<ObjectDetection> DecodeRaw(
        ReadOnlySpan<float> scores,
        IReadOnlyList<long> scoreShape,
        ReadOnlySpan<float> boxes,
        IReadOnlyList<long> boxShape,
        IReadOnlyList<string> classIdentifiers,
        float confidenceFloor = DefaultConfidenceFloor,
        int maximumDetections = 400,
        IReadOnlySet<string>? trainedClassIdentifiers = null)
    {
        ArgumentNullException.ThrowIfNull(scoreShape);
        ArgumentNullException.ThrowIfNull(boxShape);
        ArgumentNullException.ThrowIfNull(classIdentifiers);
        if (scoreShape.Count != 4 || scoreShape[0] != 1
            || boxShape.Count != 4 || boxShape[0] != 1 || boxShape[1] != 4
            || scoreShape[1] != classIdentifiers.Count
            || scoreShape[2] != boxShape[2] || scoreShape[3] != boxShape[3])
        {
            throw new InvalidDataException("Detector outputs do not match [1,C,H,W] scores and [1,4,H,W] boxes.");
        }
        if (confidenceFloor is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(confidenceFloor));
        if (maximumDetections <= 0) throw new ArgumentOutOfRangeException(nameof(maximumDetections));
        var classes = checked((int)scoreShape[1]);
        var height = checked((int)scoreShape[2]);
        var width = checked((int)scoreShape[3]);
        var plane = checked(height * width);
        if (scores.Length != checked(classes * plane) || boxes.Length != checked(4 * plane))
        {
            throw new InvalidDataException("Detector output storage does not match its declared shape.");
        }
        var result = new List<ObjectDetection>();
        for (var classIndex = 0; classIndex < classes; classIndex++)
        {
            var identifier = classIdentifiers[classIndex];
            if (trainedClassIdentifiers is not null
                && !trainedClassIdentifiers.Contains(LabelingClassIdentity.CanonicalIdentifier(identifier))) continue;
            for (var cell = 0; cell < plane; cell++)
            {
                var confidence = scores[classIndex * plane + cell];
                if (!float.IsFinite(confidence) || confidence < confidenceFloor) continue;
                var box = new NormalizedBox(
                    boxes[cell], boxes[plane + cell], boxes[2 * plane + cell], boxes[3 * plane + cell]);
                if (!Valid(box)) continue;
                result.Add(new ObjectDetection(identifier, box, confidence));
            }
        }
        return result
            .OrderByDescending(item => item.Confidence)
            .Take(maximumDetections)
            .ToArray();
    }

    private static bool IsLocalMaximum(
        ReadOnlySpan<float> scores,
        int classOffset,
        int height,
        int width,
        int x,
        int y,
        float value)
    {
        for (var adjacentY = Math.Max(0, y - 1); adjacentY <= Math.Min(height - 1, y + 1); adjacentY++)
        {
            for (var adjacentX = Math.Max(0, x - 1); adjacentX <= Math.Min(width - 1, x + 1); adjacentX++)
            {
                if (scores[classOffset + adjacentY * width + adjacentX] > value) return false;
            }
        }
        return true;
    }

    private static bool Valid(NormalizedBox box) =>
        double.IsFinite(box.X) && double.IsFinite(box.Y)
        && double.IsFinite(box.Width) && double.IsFinite(box.Height)
        && box.X >= 0 && box.Y >= 0 && box.Width > 0 && box.Height > 0
        && box.X <= 1 && box.Y <= 1 && box.Width <= 1 && box.Height <= 1
        && box.X + box.Width <= 1.000_001 && box.Y + box.Height <= 1.000_001;
}

/// <summary>Evaluates trained ONNX detectors, with the portable CPU session available for fallback.</summary>
public sealed class OnnxObjectDetector : IDisposable
{
    private const int InputWidth = FrameGeometry.ReferenceWidth;
    private const int InputHeight = FrameGeometry.ReferenceHeight;
    private readonly InferenceSession? session;
    private readonly OnnxActorCalibration? calibration;
#if WINDOWS
    private readonly object gpuGate = new();
    private DirectXDetector? directX;
#endif
    private long acceleratedFrames;
    public long AcceleratedFrames => Interlocked.Read(ref acceleratedFrames);
    public string? AccelerationFailure { get; private set; }
    public string InferenceBackend => session is null ? "skipped" : AcceleratedFrames > 0 && AccelerationFailure is null ? "windows-ml-directx" : "onnxruntime-cpu";
    private static readonly IReadOnlySet<string> CrawlidClass = new HashSet<string>([LiveActorConfirmation.Crawlid]);

    public OnnxObjectDetector(string runDirectory, LabelingModelSemanticVersion? modelVersion = null,
        IReadOnlySet<string>? trainedClassIdentifiers = null, Guid? sourceRunIdentifier = null, bool useActorCalibrations = true,
        IReadOnlyDictionary<string, string?>? calibrationOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(runDirectory)) throw new ArgumentException("Run directory is required.", nameof(runDirectory));
        RunDirectory = ResolveRunDirectory(runDirectory);
        ModelVersion = modelVersion;
        var manifestPath = Path.Combine(RunDirectory, "training.json");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var root = manifest.RootElement;
        if (!root.TryGetProperty("modelFormat", out var format)
            || !string.Equals(format.GetString(), "onnx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Training run is not an ONNX export.");
        }
        var filename = root.GetProperty("modelFilename").GetString();
        if (string.IsNullOrWhiteSpace(filename)) throw new InvalidDataException("Training manifest has no model filename.");
        (ClassIdentifiers, TrainedClassIdentifiers) = ReadClasses(RunDirectory, root, trainedClassIdentifiers);
        ModelPath = Path.Combine(RunDirectory, filename);
        if (!File.Exists(ModelPath)) throw new FileNotFoundException("ONNX model is missing.", ModelPath);
        if (TrainedClassIdentifiers.Count == 0) return;

        using var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
            InterOpNumThreads = 1
        };
        // Capture, tracking, rendering and the game share this CPU. Sleeping
        // between inference jobs avoids spending five extra cores waiting for
        // the next frame; the installed-model benchmark preserves exact output.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        session = new InferenceSession(ModelPath, options);
        if (!session.InputNames.Contains("image")
            || !session.OutputNames.Contains("scores")
            || !session.OutputNames.Contains("boxes"))
        {
            session.Dispose();
            throw new InvalidDataException("ONNX model does not expose image, scores, and boxes.");
        }
        if (useActorCalibrations)
            calibration = OnnxActorCalibration.Load(RunDirectory, SourceRun(root, sourceRunIdentifier),
                TrainedClassIdentifiers, calibrationOverrides);
#if WINDOWS
        if (!string.Equals(Environment.GetEnvironmentVariable("HKV_DETECTOR_BACKEND"), "cpu", StringComparison.OrdinalIgnoreCase))
        {
            try { directX = new DirectXDetector(ModelPath); }
            catch (Exception error) when (RecoverableProviderError(error)) { AccelerationFailure = error.Message; }
        }
#endif
    }

    public string RunDirectory { get; }
    public string ModelPath { get; }
    public LabelingModelSemanticVersion? ModelVersion { get; }
    public IReadOnlyList<string> ClassIdentifiers { get; }
    public IReadOnlySet<string> TrainedClassIdentifiers { get; }

    // Preserve every component below the library when opening a training run or
    // restore point directly. Older models may need their sibling training data.
    public static string ResolveRunDirectory(string runDirectory)
    {
        var run = new DirectoryInfo(runDirectory);
        var parent = run.Parent;
        if (parent?.Parent is not { } store || store.Parent is not { } support) return run.FullName;
        var trainingRun = store.Name.Equals("training-v1", StringComparison.OrdinalIgnoreCase)
            && parent.Name.Equals("runs", StringComparison.OrdinalIgnoreCase);
        if (!trainingRun && !store.Name.Equals("models-v1", StringComparison.OrdinalIgnoreCase)) return run.FullName;
        return Path.Combine(LabelingModelLifecycle.ResolveSupportRoot(support.FullName), store.Name, parent.Name, run.Name);
    }

    internal bool HasActorCalibration(string identifier) => calibration?.HasActor(identifier) == true;

    public static string[] ActorCalibrationFingerprints(string runDirectory, JsonElement manifest,
        IReadOnlySet<string> trainedClassIdentifiers, Guid? sourceRunIdentifier,
        IReadOnlyDictionary<string, string?>? calibrationOverrides = null) =>
        OnnxActorCalibration.Fingerprints(Path.GetFullPath(runDirectory), SourceRun(manifest, sourceRunIdentifier),
            trainedClassIdentifiers, calibrationOverrides);

    private static Guid SourceRun(JsonElement manifest, Guid? registeredRun) =>
        registeredRun ?? (manifest.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && id.TryGetGuid(out var run) ? run : Guid.Empty);

    public static (IReadOnlyList<string> Declared, IReadOnlySet<string> Trained) ReadClasses(
        string runDirectory, JsonElement manifest, IReadOnlySet<string>? trainedClassIdentifiers = null)
    {
        var declared = manifest.GetProperty("classIdentifiers").EnumerateArray()
            .Select(value => value.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
        if (declared.Length == 0) throw new InvalidDataException("Training manifest has no classes.");
        var run = new DirectoryInfo(runDirectory);
        var parent = run.Parent;
        var trainingRoot = string.Equals(parent?.Name, "runs", StringComparison.OrdinalIgnoreCase) ? parent?.Parent?.FullName : null;
        var trained = trainedClassIdentifiers ?? LabelingTrainingEvidence.FromManifest(manifest, trainingRoot)
            ?? RegisteredClasses() ?? LabelingTrainingEvidence.Canonical([]);
        return (declared, LabelingTrainingEvidence.Canonical(declared).Where(trained.Contains).ToHashSet(StringComparer.Ordinal));

        IReadOnlySet<string>? RegisteredClasses()
        {
            if (parent?.Parent is not { } models || !models.Name.Equals("models-v1", StringComparison.OrdinalIgnoreCase))
                return null;
            var source = SourceRun(manifest, null);
            if (source == Guid.Empty) return null;
            var identifier = manifest.TryGetProperty("classIdentifier", out var id) ? id.GetString() : parent.Name;
            if (!string.Equals(identifier, parent.Name, StringComparison.OrdinalIgnoreCase)) return null;
            return new LabelingModelVersionStore(models.FullName).RegisteredTrainingClasses(identifier!, run.Name,
                source, manifest.GetProperty("modelFilename").GetString());
        }
    }

    public IReadOnlyList<ObjectDetection> Detect(BgraFrame source, bool raw = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (session is not { } loaded) return [];
        var frame = source.Width == InputWidth && source.Height == InputHeight
            ? source
            : CpuBgraNormalizer.Normalize(source, InputWidth, InputHeight);
        var input = ToRgbTensor(frame);
        using var inputValue = OrtValue.CreateTensorValueFromMemory(
            input,
            [1, 3, InputHeight, InputWidth]);
        var inputs = new Dictionary<string, OrtValue> { ["image"] = inputValue };
        using var runOptions = new RunOptions();
#if WINDOWS
        (float[] Scores, long[] ScoreShape, float[] Boxes, long[] BoxShape)? gpuOutput = null;
        lock (gpuGate)
        {
            if (directX is not null)
            {
                try
                {
                    var output = directX.Evaluate(input);
                    if (acceleratedFrames == 0)
                    {
                        using var reference = loaded.Run(runOptions, inputs, ["scores", "boxes"]);
                        if (!Matches(reference[0], output.Scores, output.ScoreShape)
                            || !Matches(reference[1], output.Boxes, output.BoxShape))
                            throw new InvalidDataException("The accelerated detector disagreed with the CPU reference.");
                    }
                    gpuOutput = output;
                    Interlocked.Increment(ref acceleratedFrames);
                }
                catch (Exception error) when (RecoverableProviderError(error))
                {
                    AccelerationFailure = error.Message;
                    directX.Dispose();
                    directX = null;
                }
            }
        }
        if (gpuOutput is { } gpu)
            return Decode(gpu.Scores, gpu.ScoreShape, gpu.Boxes, gpu.BoxShape, source.CaptureId, raw, inputs, runOptions);
#endif
        using var outputs = loaded.Run(runOptions, inputs, ["scores", "boxes"]);
        return Decode(outputs[0].GetTensorDataAsSpan<float>(), outputs[0].GetTensorTypeAndShape().Shape,
            outputs[1].GetTensorDataAsSpan<float>(), outputs[1].GetTensorTypeAndShape().Shape, source.CaptureId, raw, inputs, runOptions);
    }

    private IReadOnlyList<ObjectDetection> Decode(ReadOnlySpan<float> scores, long[] scoreShape,
        ReadOnlySpan<float> boxes, long[] boxShape, long captureId, bool raw, Dictionary<string, OrtValue> inputs, RunOptions runOptions)
    {
        var detections = raw
            ? DetectionDecoder.DecodeRaw(
                scores, scoreShape, boxes, boxShape, ClassIdentifiers, trainedClassIdentifiers: TrainedClassIdentifiers)
            : DetectionDecoder.Decode(
                scores, scoreShape, boxes, boxShape, ClassIdentifiers, useLivePolicy: true,
                trainedClassIdentifiers: TrainedClassIdentifiers);
        if (!raw && calibration is not null)
        {
            var weakCrawlids = calibration.CrawlidWeakConfidence is { } floor
                ? DetectionDecoder.Decode(scores, scoreShape, boxes, boxShape, ClassIdentifiers,
                    confidenceFloor: floor, useLivePolicy: true, trainedClassIdentifiers: CrawlidClass,
                    liveMinimumConfidence: floor)
                : [];
            detections = calibration.Apply(detections, weakCrawlids, inputs, runOptions);
        }
        return detections.Select(item => item with
        {
            SourceFrameIdentifier = captureId, ModelVersion = ModelVersion
        }).ToArray();
    }

#if WINDOWS
    private static bool Matches(OrtValue reference, float[] values, long[] shape)
    {
        if (!reference.GetTensorTypeAndShape().Shape.SequenceEqual(shape)) return false;
        var expected = reference.GetTensorDataAsSpan<float>();
        if (expected.Length != values.Length) return false;
        for (var i = 0; i < expected.Length; i++)
            if (!(Math.Abs(expected[i] - values[i]) <= 0.001f)) return false;
        return true;
    }

    private static bool RecoverableProviderError(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
#endif
    public void Dispose()
    {
#if WINDOWS
        lock (gpuGate) { directX?.Dispose(); directX = null; }
#endif
        calibration?.Dispose();
        session?.Dispose();
    }

    private static float[] ToRgbTensor(BgraFrame frame)
    {
        var plane = checked(frame.Width * frame.Height);
        var tensor = new float[checked(3 * plane)];
        for (var y = 0; y < frame.Height; y++)
        {
            var row = frame.Row(y);
            for (var x = 0; x < frame.Width; x++)
            {
                var pixel = x * BgraFrame.BytesPerPixel;
                var index = y * frame.Width + x;
                tensor[index] = row[pixel + 2] / 255f;
                tensor[plane + index] = row[pixel + 1] / 255f;
                tensor[2 * plane + index] = row[pixel] / 255f;
            }
        }
        return tensor;
    }
}
