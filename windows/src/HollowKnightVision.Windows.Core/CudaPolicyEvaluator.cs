using System.Diagnostics;
using ILGPU;
using ILGPU.Algorithms;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;
using Layer = HollowKnightVision.Windows.Core.BotNativePolicy.Layer;

namespace HollowKnightVision.Windows.Core;

internal sealed class CudaPolicyEvaluator : IDisposable
{
    private const int GroupSize = 64;
    private static readonly object Gate = new();
    private static CudaPolicyEvaluator? device;
    private static bool unavailable;
    private static IReadOnlyList<Layer>? selected;
    private static bool useGpu;
    private static long dispatches;
    internal static long Dispatches => Interlocked.Read(ref dispatches);
    internal static string? Status { get; private set; }
    private readonly Context context;
    private readonly Accelerator accelerator;
    private readonly Action<KernelConfig, ArrayView<float>, ArrayView<float>, ArrayView<float>, ArrayView<float>, int, int> kernel;
    private MemoryBuffer1D<float, Stride1D.Dense>? input, output;
    private readonly List<MemoryBuffer1D<float, Stride1D.Dense>> parameters = [];

    private CudaPolicyEvaluator()
    {
        context = Context.Create(builder => builder.Cuda().EnableAlgorithms());
        try
        {
            accelerator = context.GetCudaDevice(0).CreateAccelerator(context);
            try { kernel = accelerator.LoadStreamKernel<ArrayView<float>, ArrayView<float>, ArrayView<float>, ArrayView<float>, int, int>(Dense); }
            catch { accelerator.Dispose(); throw; }
        }
        catch { context.Dispose(); throw; }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Gate) Dispose(); };
    }

    internal static float[]? TryEvaluate(float[] features, IReadOnlyList<Layer> layers)
    {
        // Small Atlas and skill heads cost less than one device round trip.
        var mode = Environment.GetEnvironmentVariable("HKV_POLICY_BACKEND");
        var force = string.Equals(mode, "cuda", StringComparison.OrdinalIgnoreCase);
        if (!force && (layers[0].Weights.Length < 65536 || string.Equals(mode, "cpu", StringComparison.OrdinalIgnoreCase))) return null;
        if (!Monitor.TryEnter(Gate)) return null;
        try
        {
            if (unavailable) return null;
            if (!ReferenceEquals(selected, layers))
            {
                selected = layers;
                useGpu = false;
                if (force) Qualify(features, layers, true);
                else
                {
                    // Keep device compilation and timing off the live capture thread.
                    var sample = (float[])features.Clone();
                    _ = Task.Run(() =>
                    {
                        lock (Gate)
                        {
                            if (ReferenceEquals(selected, layers)) Qualify(sample, layers, false);
                        }
                    });
                    return null;
                }
            }
            if (useGpu)
            {
                try { return device!.Run(features, layers); }
                catch (Exception error) when (IsDeviceError(error)) { useGpu = false; Status = error.Message; }
            }
            return null;
        }
        finally { Monitor.Exit(Gate); }
    }

    private static void Qualify(float[] features, IReadOnlyList<Layer> layers, bool force)
    {
        try
        {
            device ??= new();
            device.Upload(layers);
            var actual = device.Run(features, layers);
            var expected = BotNativePolicy.ForwardCpu(features, layers);
            if (!actual.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) < .0001))
                throw new InvalidDataException("CUDA policy disagreed with reference logits.");
            var cpu = new long[7];
            var gpu = new long[7];
            for (var i = 0; i < gpu.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                device.Run(features, layers);
                var middle = Stopwatch.GetTimestamp();
                BotNativePolicy.ForwardCpu(features, layers);
                gpu[i] = middle - start;
                cpu[i] = Stopwatch.GetTimestamp() - middle;
            }
            Array.Sort(cpu);
            Array.Sort(gpu);
            // Leave headroom for concurrent capture and game rendering.
            useGpu = force || gpu[3] < cpu[3] * .9;
            Status = $"{device.accelerator.Name}, median CUDA {gpu[3] * 1000d / Stopwatch.Frequency:F3} ms, CPU {cpu[3] * 1000d / Stopwatch.Frequency:F3} ms, selected {(useGpu ? "CUDA" : "CPU")}";
        }
        catch (Exception error) when (IsDeviceError(error))
        {
            unavailable = device is null;
            Status = error.Message;
            useGpu = false;
        }
    }

    private static bool IsDeviceError(Exception error) => error is not (StackOverflowException or AccessViolationException);

    private void Upload(IReadOnlyList<Layer> layers)
    {
        ReleaseBuffers();
        var width = Math.Max(layers[0].InputSize, layers.Max(layer => layer.OutputSize));
        input = accelerator.Allocate1D<float>(width);
        output = accelerator.Allocate1D<float>(width);
        foreach (var layer in layers)
        {
            parameters.Add(accelerator.Allocate1D(layer.Weights));
            parameters.Add(accelerator.Allocate1D(layer.Biases));
        }
    }

    private float[] Run(float[] values, IReadOnlyList<Layer> layers)
    {
        var source = input!.View.BaseView;
        var target = output!.View.BaseView;
        source.SubView(0, values.Length).CopyFromCPU(values);
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            kernel((layer.OutputSize, GroupSize), source, parameters[2 * i].View, parameters[2 * i + 1].View,
                target, layer.InputSize, layer.Activation == "tanh" ? 1 : 0);
            (source, target) = (target, source);
        }
        var result = new float[layers[^1].OutputSize];
        source.SubView(0, result.Length).CopyToCPU(result);
        if (result.Any(value => !float.IsFinite(value))) throw new InvalidDataException("Non-finite CUDA policy output.");
        Interlocked.Add(ref dispatches, layers.Count);
        return result;
    }

    private static void Dense(ArrayView<float> values, ArrayView<float> weights, ArrayView<float> bias,
        ArrayView<float> result, int width, int tanh)
    {
        var row = Grid.IdxX;
        var lane = Group.IdxX;
        var sums = SharedMemory.Allocate<double>(GroupSize);
        double sum = 0;
        for (var c = lane; c < width; c += GroupSize) sum += (double)values[c] * weights[row * width + c];
        sums[lane] = sum;
        Group.Barrier();
        for (var stride = GroupSize / 2; stride > 0; stride /= 2)
        {
            if (lane < stride) sums[lane] += sums[lane + stride];
            Group.Barrier();
        }
        if (lane == 0)
        {
            var value = sums[0] + bias[row];
            // Avoid overflow in exp-based device tanh on saturated activations.
            result[row] = tanh == 0 ? (float)value : value >= 10 ? 1 : value <= -10 ? -1 : XMath.Tanh((float)value);
        }
    }

    private void ReleaseBuffers()
    {
        foreach (var buffer in parameters) buffer.Dispose();
        parameters.Clear();
        input?.Dispose();
        output?.Dispose();
    }

    public void Dispose()
    {
        ReleaseBuffers();
        accelerator.Dispose();
        context.Dispose();
    }
}
