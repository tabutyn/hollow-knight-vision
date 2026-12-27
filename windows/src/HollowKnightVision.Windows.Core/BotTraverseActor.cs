using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace HollowKnightVision.Windows.Core;

/// <summary>Frozen nine-head actor used for a measured Hacker waypoint episode.</summary>
public sealed class BotTraverseActor
{
    internal static readonly int[] HeadSizes = [3, 3, 2, 2, 2, 2, 2, 2, 2];
    private sealed record Export(int SchemaVersion, int ObservationSchemaVersion, string[] FeatureNames,
        int HistoryLength, int[] ActionSizes, BotNativePolicy.Layer[] Layers, string? TraverseInputFrame, int[]? InputColumns,
        [property: JsonPropertyName("sourceCheckpointSHA256")] string SourceHash);
    private readonly Export model;
    private ulong randomState;
    private double? lastTime;
    private bool mirrored;
    private (string Chart, AtlasPathPoint Feet, double Dx, double Dy, double Time)? anchor;
    private ThinkingRoute? lastRoute;
    private double lastSeen, bestDistance, lastProgress;
    public bool Sampling { get; private set; }
    public int Version => model.ObservationSchemaVersion;
    public string InputFrame => model.TraverseInputFrame ?? "routeRelative";
    public string SourceCheckpointSha256 => model.SourceHash;

    private BotTraverseActor(Export model, ulong seed) { this.model = model; randomState = seed; }

    public static BotTraverseActor Load(string path, ulong seed)
    {
        string? checkpointHash = null;
        var bundled = path == "bundled";
        if (bundled) path = Path.Combine(AppContext.BaseDirectory, "traverse-batch-202.json");
        var data = Directory.Exists(path) ? BotNativePolicy.ReadVerifiedExport(path, out checkpointHash)
            : BotNativePolicy.ReadBounded(path, 16 * 1024 * 1024);
        if (bundled && !Convert.ToHexString(SHA256.HashData(data)).Equals(
            "a1faf409d952c267207cb92b8eba078d79136da0bca1ee3429dc55b776445285", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Bundled Traverse batch 202 failed verification.");
        var export = BotNativePolicy.Decode<Export>(data);
        if (checkpointHash is not null && export.SourceHash != checkpointHash
            || export.ObservationSchemaVersion is not (14 or 17)
            || BotPolicyContract.Names(export.ObservationSchemaVersion) is not { } names
            || export.FeatureNames is null || !export.FeatureNames.SequenceEqual(names)
            || export.HistoryLength != BotRecordingContract.HistoryLength || export.ActionSizes is null
            || !export.ActionSizes.SequenceEqual(HeadSizes) || export.SourceHash is not { Length: 64 }
            || !export.SourceHash.All(Uri.IsHexDigit)
            || export.TraverseInputFrame is not (null or "frontierRelative" or "routeRelative"))
            throw new InvalidDataException("Incompatible Traverse actor export.");
        var inputWidth = BotNativePolicy.InputWidth(export.SchemaVersion, export.InputColumns, names.Count * export.HistoryLength);
        BotNativePolicy.ValidateLayers(export.Layers, inputWidth, HeadSizes.Sum(), 512);
        return new(export, seed);
    }

    public static bool ValidButtons(int[]? heads) => heads is { Length: 9 } &&
        heads.Select((value, head) => value >= 0 && value < HeadSizes[head]).All(valid => valid);

    public void Reset()
    {
        lastTime = null;
        anchor = null;
        lastRoute = null;
        Sampling = mirrored = false;
    }

    public int[] Decide(float[] features, ThinkingRoute route, string chart, AtlasPathPoint feet, int radius, double now)
    {
        RequireObservation(features);
        var hint = route.Road;
        var magnitude = Math.Sqrt(hint.Dx * hint.Dx + hint.Dy * hint.Dy);
        if (!(magnitude > 0 && double.IsFinite(magnitude))) throw new InvalidDataException("Missing waypoint direction.");
        var dx = hint.Dx / magnitude;
        var dy = hint.Dy / magnitude;
        var continuous = lastTime is { } last && now - last is > 0 and <= BotRecordingContract.MaximumCaptureAge;
        var reflect = ShouldReflect(hint, InputFrame, continuous, mirrored);
        if (!continuous || mirrored != reflect || anchor is { } a && a.Dx * dx + a.Dy * dy < .5) anchor = null;
        lastTime = now;
        mirrored = reflect;
        if (anchor is not { } origin || origin.Chart != chart
            || (feet.X - origin.Feet.X) * origin.Dx + (feet.Y - origin.Feet.Y) * origin.Dy > Math.Max(3,radius))
            anchor = (chart,feet,dx,dy,now);
        var stall = now - anchor.Value.Time;
        Sampling = stall >= .7;
        if (hint.Distance < 1)
        {
            if (now - lastSeen is < 0 or > BotRecordingContract.MaximumCaptureAge || lastRoute?.Matches(route) != true
                || hint.Distance < bestDistance - .005)
            {
                bestDistance = hint.Distance;
                lastProgress = now;
            }
            lastRoute = route;
            lastSeen = now;
            if (now - lastProgress >= 6) { stall = Math.Max(stall, now - lastProgress - 6 + .7); Sampling = true; }
        }
        else lastRoute = null;

        var oriented = reflect ? Reflect(features, Version) : features;
        var scores = BotNativePolicy.Forward(Project(oriented), model.Layers);
        var heads = new int[HeadSizes.Length];
        var offset = 0;
        for (var i = 0; i < heads.Length; i++)
        {
            var size = HeadSizes[i];
            heads[i] = Sampling && i < 4 ? Draw(scores.AsSpan(offset,size), Math.Clamp((stall - 1.5) / 2, 0, 1))
                : BotNativePolicy.ArgMax(scores,offset,size);
            offset += size;
        }
        if (reflect && heads[0] != 0) heads[0] = 3 - heads[0];
        return heads;
    }

    private int Draw(ReadOnlySpan<float> scores, double warmup)
    {
        var highest = scores[0];
        var lowest = scores[0];
        foreach (var score in scores) { highest = Math.Max(highest,score); lowest = Math.Min(lowest,score); }
        var temperature = 1 + warmup * (Math.Max(2,(highest - lowest) / Math.Log(12)) - 1);
        Span<double> weights = stackalloc double[scores.Length];
        double sum = 0;
        for (var i = 0; i < weights.Length; i++) sum += weights[i] = Math.Exp((scores[i] - highest) / temperature);
        // SplitMix64 matches the seeded cross-platform physical action draws.
        ulong z = unchecked(randomState += 0x9e3779b97f4a7c15UL);
        z = unchecked((z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94d049bb133111ebUL);
        var draw = ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53)) * sum;
        for (var i = 0; i < weights.Length; i++) { draw -= weights[i]; if (draw < 0) return i; }
        return weights.Length - 1;
    }

    public int[] Greedy(float[] features)
    {
        RequireObservation(features);
        Reset();
        var scores = BotNativePolicy.Forward(Project(features), model.Layers);
        var heads = new int[HeadSizes.Length];
        var offset = 0;
        for (var index = 0; index < heads.Length; index++)
        {
            heads[index] = BotNativePolicy.ArgMax(scores, offset, HeadSizes[index]);
            offset += HeadSizes[index];
        }
        return heads;
    }

    private void RequireObservation(float[] features)
    {
        if (features.Length != model.FeatureNames.Length * model.HistoryLength
            || features.Any(value => !float.IsFinite(value) || Math.Abs(value) > 4))
            throw new InvalidDataException("Invalid Traverse observation history.");
    }

    private float[] Project(float[] features) =>
        model.InputColumns is { } columns ? columns.Select(index => features[index]).ToArray() : features;

    public static bool ShouldReflect(BotRoadHint? hint, string inputFrame, bool continuous, bool mirrored) =>
        hint is not null && (hint.Dx != 0 || hint.Dy != 0) && (inputFrame == "routeRelative" || hint.Frontier)
        && (hint.Dx < 0 || hint.Dx == 0 && continuous && mirrored);

    private static readonly string[] Names = BotPolicyContract.Names(14)!.ToArray();
    private static int Field(string name) => Array.IndexOf(Names, name);
    private static readonly int KnightX = Field("knight_x"), KnightWidth = Field("knight_width"),
        AtlasLeft = Field("atlas_left"), AtlasRight = Field("atlas_right"), GridStart = Field("atlas_missing_0");
    private static readonly int[] Directional = new[] { "previous_horizontal", "blockade_dx", "blockade_direction",
        "geo_cache_dx", "road_dx", "shared_path_dx", "lifeblood_cocoon_dx" }
        .Concat(Enumerable.Range(0, 8).Select(i => $"enemy_{i}_x")).Select(Field).ToArray();
    private static readonly int[] Markings = Enumerable.Range(0, 16).Select(i => Field($"marking_{i}_start_dx")).ToArray();

    public static float[] Reflect(float[] source, int version)
    {
        var result = (float[])source.Clone();
        var stride = BotPolicyContract.Names(version)!.Count;
        for (var b = 0; b < source.Length; b += stride)
        {
            if (version == BotPolicyContract.CameraVelocityVersion) result[b + Names.Length] = -source[b + Names.Length];
            if (source[b + KnightWidth] > 0) result[b + KnightX] = 1 - source[b + KnightX];
            foreach (var field in Directional) result[b + field] = -source[b + field];
            void Swap(int i,int j) => (result[b + i],result[b + j]) = (result[b + j],result[b + i]);
            Swap(AtlasLeft, AtlasRight);
            for (var r = 0; r < 3; r++)
            {
                var g = GridStart + 5 * r;
                Swap(g,g+4); Swap(g+1,g+3);
            }
            foreach (var start in Markings)
            {
                var i = b + start;
                result[i] = -source[i+2];
                result[i+2] = -source[i];
            }
        }
        return result;
    }
}
