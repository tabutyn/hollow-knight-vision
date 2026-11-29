using System.Text.Json;
using HollowKnightVision.Windows.Core;

internal static class PolicyGpuTests
{
    internal static void TestFallbackAndSaturation()
    {
        var previous = Environment.GetEnvironmentVariable("HKV_POLICY_BACKEND");
        try
        {
            BotNativePolicy.Layer[] layers = [new(2, 3, "tanh", [100, 100, -100, -100, 1, -1], [0, 0, 0]),
                new(3, 2, "linear", [1, 0, 0, 0, 1, 0], [0, 0])];
            float[] input = [3, 3];
            Environment.SetEnvironmentVariable("HKV_POLICY_BACKEND", "cuda");
            var actual = BotNativePolicy.Forward(input, layers);
            if (!actual.SequenceEqual(new float[] { 1, -1 })) throw new InvalidDataException("Saturated policy changed actions.");
            if (Environment.GetEnvironmentVariable("HKV_REQUIRE_CUDA") == "1" && CudaPolicyEvaluator.Dispatches == 0)
                throw new InvalidOperationException(CudaPolicyEvaluator.Status);
            var count = CudaPolicyEvaluator.Dispatches;
            Environment.SetEnvironmentVariable("HKV_POLICY_BACKEND", "cpu");
            if (!BotNativePolicy.Forward(input, layers).SequenceEqual(actual) || CudaPolicyEvaluator.Dispatches != count)
                throw new InvalidOperationException("CPU override dispatched a CUDA policy.");
        }
        finally { Environment.SetEnvironmentVariable("HKV_POLICY_BACKEND", previous); }
    }

    // Exercise the same dense-layer evaluator used by the live controller,
    // including exports whose motor has more action heads than the legacy bot.
    internal static void VerifyExport(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var layers = root.GetProperty("layers").Deserialize<BotNativePolicy.Layer[]>(
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        var heads = root.GetProperty("actionSizes").Deserialize<int[]>()!;
        BotNativePolicy.ValidateLayers(layers, layers[0].InputSize, heads.Sum(), 2048);
        var random = new Random(202);
        var previousMode = Environment.GetEnvironmentVariable("HKV_POLICY_BACKEND");
        try
        {
            Environment.SetEnvironmentVariable("HKV_POLICY_BACKEND", "cuda");
            double error = 0;
            for (var frame = 0; frame < 128; frame++)
            {
                var input = new float[layers[0].InputSize];
                for (var i = 0; i < input.Length; i++) input[i] = frame == 0 ? 0 : (float)(8 * random.NextDouble() - 4);
                var before = CudaPolicyEvaluator.Dispatches;
                var actual = BotNativePolicy.Forward(input, layers);
                if (CudaPolicyEvaluator.Dispatches - before < layers.Length)
                    throw new InvalidOperationException($"No GPU dispatch on input {frame}: {CudaPolicyEvaluator.Status}");
                var reference = BotNativePolicy.ForwardCpu(input, layers);
                foreach (var pair in reference.Zip(actual))
                    error = Math.Max(error, Math.Abs(pair.First - pair.Second));
                int offset = 0;
                foreach (var width in heads)
                {
                    if (BotNativePolicy.ArgMax(reference, offset, width) != BotNativePolicy.ArgMax(actual, offset, width))
                        throw new InvalidDataException($"Policy action differs at input {frame}, head offset {offset}.");
                    offset += width;
                }
            }
            if (!(error < .001)) throw new InvalidDataException($"Maximum logit error {error}.");
            Console.WriteLine($"128 inputs, {heads.Length} action heads, max logit difference {error:G5}, {CudaPolicyEvaluator.Dispatches} layer dispatches. {CudaPolicyEvaluator.Status}");
        }
        finally { Environment.SetEnvironmentVariable("HKV_POLICY_BACKEND", previousMode); }
    }
}
