using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HollowKnightVision.Windows.Core;

/// <summary>
/// Windows ground-compute policy. CUDA scores patches on NVIDIA hardware;
/// CPU selection, pose validation and atlas admission remain unchanged.
/// </summary>
public enum GroundComputeBackend
{
    Cpu,
    ParallelCpu,
    Automatic,
    Cuda,
}

public sealed class GroundPatchSearchSource
{
    public GroundPatchSearchSource(int x, int y, IReadOnlyList<byte> pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        X = x;
        Y = y;
        Pixels = pixels.ToArray();
        float sum = 0;
        float squared = 0;
        foreach (var pixel in Pixels)
        {
            sum += pixel;
            squared += pixel * pixel;
        }
        var count = Math.Max(1, Pixels.Length);
        Mean = sum / count;
        Energy = Math.Max(0, squared / count - Mean * Mean);
    }

    public int X { get; }
    public int Y { get; }
    public byte[] Pixels { get; }
    public float Mean { get; }
    public float Energy { get; }
}

public readonly record struct GroundPatchSearchSample(
    int SourceIndex,
    int? TargetOffset);

// Only the solver's bounded candidate builder implements this contract.
// Revalidate the layout if a caller changes image shape or source count.
internal interface IValidatedGroundPatchSamples : IReadOnlyList<GroundPatchSearchSample>
{
    bool IsValidatedFor(int width, int height, int sources);
    object LayoutIdentity { get; }
    bool MatchesSourcePositions(IReadOnlyList<GroundPatchSearchSource> sources);
    uint EligibleSources { get; }
    uint MatchedSources { get; }
    int DisplacementX { get; }
    int DisplacementY { get; }
}

public readonly record struct GroundPatchSearchCandidate(
    int Dx,
    int Dy,
    IReadOnlyList<GroundPatchSearchSample> Samples);

public readonly record struct GroundPatchSearchResult(
    int Dx,
    int Dy,
    double Error,
    int Support);

public sealed record GroundPatchSearchExecution(
    IReadOnlyList<GroundPatchSearchResult> Results,
    GroundComputeBackend Backend,
    int CandidateCount,
    int PatchComparisonCount,
    TimeSpan Elapsed);

public sealed class GroundPatchMatcher
{
    private sealed record TargetPatch(byte[] Pixels, float Mean, float Energy);
    private static readonly Lazy<GroundCudaPatchMatcher> cuda = new(() => new());
    internal static long CudaSceneDispatchCount => cuda.Value.SceneDispatchCount;
    internal static string? CudaSceneFailure => cuda.Value.SceneFailure;
    internal static bool TryScoreScene(CalibratedSceneMotionTracker.Grid source, CalibratedSceneMotionTracker.Grid target,
        IReadOnlyList<AtlasPoint> points, ScenePatchAccelerator.Search search, Span<double> scores) =>
        cuda.Value.TryScoreScene(source, target, points, search, scores);
    private readonly bool enableCuda;
    public GroundPatchMatcher(bool enableCuda = true) => this.enableCuda = enableCuda;
    public bool CudaAvailable => enableCuda && cuda.Value.Available;
    public string? CudaDeviceName => enableCuda ? cuda.Value.DeviceName : null;
    public string? CudaFailure => enableCuda ? cuda.Value.Failure : "CUDA disabled for this matcher";
    public long CudaDispatchCount => enableCuda ? cuda.Value.DispatchCount : 0;
    public void WarmUp() { if (enableCuda) _ = cuda.Value.Available; }

    public void PrepareBroadSearch(int width, int height)
    {
        if (enableCuda) cuda.Value.ReserveSearchCapacity(width, height, 32, Math.Max(28 * (2 * 192 + 1), 193 * 193));
    }

    public static GroundPatchMatcher Shared { get; } = new();

    public GroundPatchSearchExecution Search(
        IReadOnlyList<GroundPatchSearchSource> sources,
        IReadOnlyList<byte> pixels,
        int width,
        int height,
        IReadOnlyList<GroundPatchSearchCandidate> candidates,
        GroundComputeBackend requestedBackend, bool allowVerticalSpread = false)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(candidates);
        var started = Stopwatch.GetTimestamp();
        if (enableCuda && (requestedBackend == GroundComputeBackend.Cuda
                || requestedBackend == GroundComputeBackend.Automatic && candidates.Count >= 64)
            && cuda.Value.TrySearch(sources, pixels, width, height, candidates, allowVerticalSpread) is { } gpuResults)
        {
            return new GroundPatchSearchExecution(gpuResults, GroundComputeBackend.Cuda,
                candidates.Count, candidates.Sum(candidate => candidate.Samples.Count),
                Stopwatch.GetElapsedTime(started));
        }
        var selected = requestedBackend switch
        {
            GroundComputeBackend.Automatic or GroundComputeBackend.Cuda when Environment.ProcessorCount > 1
                && candidates.Count >= 64 => GroundComputeBackend.ParallelCpu,
            GroundComputeBackend.Automatic or GroundComputeBackend.Cuda => GroundComputeBackend.Cpu,
            _ => requestedBackend,
        };
        var results = selected == GroundComputeBackend.ParallelCpu
            ? ParallelSearch(sources, pixels, width, height, candidates, allowVerticalSpread)
            : CpuSearch(sources, pixels, width, height, candidates, allowVerticalSpread);
        return new GroundPatchSearchExecution(
            results,
            selected,
            candidates.Count,
            candidates.Sum(candidate => candidate.Samples.Count),
            Stopwatch.GetElapsedTime(started));
    }

    private static IReadOnlyList<GroundPatchSearchResult> CpuSearch(
        IReadOnlyList<GroundPatchSearchSource> sources,
        IReadOnlyList<byte> pixels,
        int width,
        int height,
        IReadOnlyList<GroundPatchSearchCandidate> candidates, bool allowVerticalSpread)
    {
        if (!ValidImage(pixels, width, height)) return [];
        var targets = new Dictionary<int, TargetPatch>();
        var results = new List<GroundPatchSearchResult>();
        Func<int, TargetPatch?> target = offset => Target(offset, pixels, width, height, targets);
        foreach (var candidate in candidates)
        {
            var result = Evaluate(candidate, sources, target, width, height, allowVerticalSpread);
            if (result is { } value) results.Add(value);
        }
        return results;
    }

    private static IReadOnlyList<GroundPatchSearchResult> ParallelSearch(
        IReadOnlyList<GroundPatchSearchSource> sources,
        IReadOnlyList<byte> pixels,
        int width,
        int height,
        IReadOnlyList<GroundPatchSearchCandidate> candidates, bool allowVerticalSpread)
    {
        if (!ValidImage(pixels, width, height)) return [];
        var columns = width - GroundPixels.PatchWidth + 1;
        var rows = height - GroundPixels.PatchHeight + 1;
        if (columns <= 0 || rows <= 0) return [];
        // Candidate offsets cluster in a few image rows. Allocate only the
        // rows this search reaches and publish patches at their pixel offsets.
        var targets = new TargetPatch?[rows][];
        var results = new GroundPatchSearchResult?[candidates.Count];
        Func<int, TargetPatch?> target = offset =>
        {
            if (offset < 0) return null;
            var y = Math.DivRem(offset, width, out var x);
            if (y >= rows || x >= columns) return null;
            var row = Volatile.Read(ref targets[y]);
            if (row is null)
            {
                var empty = new TargetPatch?[columns];
                row = Interlocked.CompareExchange(ref targets[y], empty, null) ?? empty;
            }
            if (Volatile.Read(ref row[x]) is { } cached) return cached;
            var value = ReadTarget(offset, pixels, width, height);
            return value is null ? null : Interlocked.CompareExchange(ref row[x], value, null) ?? value;
        };
        Parallel.For(0, candidates.Count, index =>
        {
            results[index] = Evaluate(candidates[index], sources, target, width, height, allowVerticalSpread);
        });
        return results.Where(result => result.HasValue)
            .Select(result => result!.Value)
            .ToArray();
    }

    private static GroundPatchSearchResult? Evaluate(
        GroundPatchSearchCandidate candidate,
        IReadOnlyList<GroundPatchSearchSource> sources,
        Func<int, TargetPatch?> target, int width, int height, bool allowVerticalSpread)
    {
        var count = 0;
        var support = 0;
        var minimumInlierX = int.MaxValue;
        var maximumInlierX = int.MinValue;
        var minimumInlierY = int.MaxValue; var maximumInlierY = int.MinValue;
        float cost = 0;
        var samples = candidate.Samples;
        var sampleCount = samples.Count;
        if (samples is IValidatedGroundPatchSamples validated && validated.IsValidatedFor(width, height, sources.Count))
        {
            var matched = System.Numerics.BitOperations.PopCount(validated.MatchedSources);
            if (matched < 3 || matched * 2 <= sampleCount) return null;
        }
        for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
        {
            // An unscored sample can improve the majority margin by at most one.
            // Invalid samples are neutral, so the bound holds for any caller.
            var remaining = sampleCount - sampleIndex;
            if (support + remaining < 3 || 2L * support + remaining <= count) return null;
            var sample = samples[sampleIndex];
            if (sample.SourceIndex < 0 || sample.SourceIndex >= sources.Count) continue;
            var source = sources[sample.SourceIndex];
            float error;
            if (sample.TargetOffset is { } targetOffset)
            {
                var patch = target(targetOffset);
                if (patch is null) continue;
                error = PatchError(source, patch);
            }
            else
            {
                error = 32;
            }
            count++;
            cost += Math.Min(32, error);
            if (error > 18) continue;
            support++;
            minimumInlierX = Math.Min(minimumInlierX, source.X);
            maximumInlierX = Math.Max(maximumInlierX, source.X);
            minimumInlierY = Math.Min(minimumInlierY, source.Y); maximumInlierY = Math.Max(maximumInlierY, source.Y);
        }
        if (count < 3 || support < 3 || support * 2 <= count
            || (maximumInlierX - minimumInlierX < 32 && (!allowVerticalSpread || maximumInlierY - minimumInlierY < 32)))
        {
            return null;
        }
        return new GroundPatchSearchResult(
            candidate.Dx,
            candidate.Dy,
            cost / count,
            support);
    }

    private static TargetPatch? Target(
        int offset,
        IReadOnlyList<byte> pixels,
        int width,
        int height,
        IDictionary<int, TargetPatch> cache)
    {
        if (cache.TryGetValue(offset, out var cached)) return cached;
        var value = ReadTarget(offset, pixels, width, height);
        if (value is not null) cache[offset] = value;
        return value;
    }

    private static TargetPatch? ReadTarget(
        int offset,
        IReadOnlyList<byte> pixels,
        int width,
        int height)
    {
        if (!ValidImage(pixels, width, height)
            || offset < 0
            || offset / width + GroundPixels.PatchHeight > height
            || offset % width + GroundPixels.PatchWidth > width
            || (long)offset + (GroundPixels.PatchHeight - 1L) * width
                + GroundPixels.PatchWidth - 1 >= pixels.Count)
        {
            return null;
        }
        var values = new byte[GroundPixels.PatchPixelCount];
        if (pixels is byte[] image)
        {
            for (var row = 0; row < GroundPixels.PatchHeight; row++)
                image.AsSpan(offset + row * width, GroundPixels.PatchWidth)
                    .CopyTo(values.AsSpan(row * GroundPixels.PatchWidth, GroundPixels.PatchWidth));
        }
        else
        {
            for (var row = 0; row < GroundPixels.PatchHeight; row++)
            for (var column = 0; column < GroundPixels.PatchWidth; column++)
                values[row * GroundPixels.PatchWidth + column] = pixels[offset + row * width + column];
        }
        float sum = 0;
        float squared = 0;
        foreach (var value in values)
        {
            sum += value;
            squared += value * value;
        }
        var mean = sum / GroundPixels.PatchPixelCount;
        var energy = Math.Max(
            0,
            squared / GroundPixels.PatchPixelCount - mean * mean);
        return new TargetPatch(values, mean, energy);
    }

    private static float PatchError(
        GroundPatchSearchSource source,
        TargetPatch target)
    {
        if (source.Pixels.Length == 0
            || source.Pixels.Length != target.Pixels.Length
            || target.Energy < Math.Max(1, source.Energy * .1f))
        {
            return float.PositiveInfinity;
        }
        var gain = Math.Clamp(
            MathF.Sqrt(source.Energy / target.Energy),
            .5f,
            2f);
        if (Vector128.IsHardwareAccelerated && source.Pixels.Length == GroundPixels.PatchPixelCount)
            return VectorPatchError(source, target, gain);
        float error = 0;
        var cap = 32f * source.Pixels.Length;
        for (var index = 0; index < source.Pixels.Length; index++)
        {
            error += MathF.Abs(
                source.Pixels[index] - source.Mean
                - (target.Pixels[index] - target.Mean) * gain);
            if (error >= cap) return 32;
        }
        return error / source.Pixels.Length;
    }

    private static float VectorPatchError(GroundPatchSearchSource source, TargetPatch target, float gain)
    {
        var sourceMean = Vector128.Create(source.Mean);
        var targetMean = Vector128.Create(target.Mean);
        var scale = Vector128.Create(gain);
        ref var sourceStart = ref MemoryMarshal.GetArrayDataReference(source.Pixels);
        ref var targetStart = ref MemoryMarshal.GetArrayDataReference(target.Pixels);
        float error = 0;
        for (nuint offset = 0; offset < GroundPixels.PatchPixelCount; offset += 16)
        {
            var a = Vector128.LoadUnsafe(ref sourceStart, offset);
            var b = Vector128.LoadUnsafe(ref targetStart, offset);
            var (aLow, aHigh) = Vector128.Widen(a);
            var (bLow, bHigh) = Vector128.Widen(b);
            AddEight(ref error, aLow, bLow, sourceMean, targetMean, scale);
            AddEight(ref error, aHigh, bHigh, sourceMean, targetMean, scale);
            if (error >= 32f * GroundPixels.PatchPixelCount) return 32;
        }
        return error / GroundPixels.PatchPixelCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddEight(ref float error, Vector128<ushort> a, Vector128<ushort> b,
        Vector128<float> sourceMean, Vector128<float> targetMean, Vector128<float> gain)
    {
        var (aLow, aHigh) = Vector128.Widen(a);
        var (bLow, bHigh) = Vector128.Widen(b);
        var low = Vector128.Abs((Vector128.ConvertToSingle(aLow.AsInt32()) - sourceMean)
            - (Vector128.ConvertToSingle(bLow.AsInt32()) - targetMean) * gain);
        var high = Vector128.Abs((Vector128.ConvertToSingle(aHigh.AsInt32()) - sourceMean)
            - (Vector128.ConvertToSingle(bHigh.AsInt32()) - targetMean) * gain);
        // Keep the scalar addition order so close scores retain their ties and rank.
        error += low.GetElement(0);
        error += low.GetElement(1);
        error += low.GetElement(2);
        error += low.GetElement(3);
        error += high.GetElement(0);
        error += high.GetElement(1);
        error += high.GetElement(2);
        error += high.GetElement(3);
    }

    private static bool ValidImage(
        IReadOnlyList<byte> pixels,
        int width,
        int height) => width > 0 && height > 0
        && pixels.Count >= (long)width * height;
}

public sealed record GroundImageProcessingResult(
    byte[] GroundEdges,
    byte[] GroundPixels,
    GroundComputeBackend Backend,
    TimeSpan Elapsed);

public sealed class GroundImageProcessor
{
    public static GroundImageProcessor Shared { get; } = new();

    public GroundImageProcessingResult? Process(
        IReadOnlyList<byte> luma,
        int width,
        int height,
        IReadOnlyList<byte> validSourcePixels,
        Range? validRows,
        GroundComputeBackend requestedBackend = GroundComputeBackend.Automatic)
    {
        ArgumentNullException.ThrowIfNull(luma);
        ArgumentNullException.ThrowIfNull(validSourcePixels);
        if (width <= 0 || height <= 0
            || luma.Count != (long)width * height
            || validSourcePixels.Count != luma.Count)
        {
            return null;
        }
        var started = Stopwatch.GetTimestamp();
        // Like macOS production, automatic keeps this small preprocessing job
        // on the CPU because dispatch overhead outweighs parallel work.
        var backend = requestedBackend == GroundComputeBackend.ParallelCpu
            ? GroundComputeBackend.ParallelCpu
            : GroundComputeBackend.Cpu;
        var edges = new byte[luma.Count];
        if (height > 1)
        {
            if (backend == GroundComputeBackend.ParallelCpu)
            {
                Parallel.For(0, width * (height - 1), index =>
                {
                    if (validSourcePixels[index] != 0)
                        edges[index] = (byte)Math.Abs(luma[index] - luma[index + width]);
                });
            }
            else
            {
                for (var index = 0; index < width * (height - 1); index++)
                {
                    if (validSourcePixels[index] != 0)
                        edges[index] = (byte)Math.Abs(luma[index] - luma[index + width]);
                }
            }
        }
        var analysis = new GroundEdgeAnalysis(
            width,
            height,
            edges,
            luma.ToArray(),
            validSourcePixels.ToArray(),
            validRows);
        return new GroundImageProcessingResult(
            edges,
            GroundLineDetector.GroundDetectPixels(analysis),
            backend,
            Stopwatch.GetElapsedTime(started));
    }
}
