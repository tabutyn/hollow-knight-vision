using static HollowKnightVision.Windows.Core.MenuStencilCalibration;

namespace HollowKnightVision.Windows.Core;

public sealed record MenuStencilCalibrationReport(int SceneCount, int MeasuredStateCount,
    int DerivedStateCount, int AcceptedMatchCount, int RejectedMatchCount, long FullScreenCandidateCount);

public static class MenuStencilCalibrationGenerator
{
    private const string Decoration = "shared.select-decoration";
    private sealed record Source(BgraFrame Frame, Guid? ExampleId, StencilRect? Left, StencilRect? Right);

    public static MenuStencilCalibrationReport Run(string examplesRoot, string outputPath)
    {
        var store = new LabelingExampleStore(examplesRoot);
        var examples = store.Load();
        var catalog = new MenuStencilCatalogBuilder(LabelingContractCatalog.ScreenContexts,
            TryLoadFrame, example => LabelingContractEvaluator.AcceptsMenuExample(example)).Build(examples, calibration: null);
        var captures = new MenuStencilLiveCaptureStore(MenuStencilLiveCaptureStore.RootForExamples(store.RootDirectory)).Load();
        long candidates = 0;
        int accepted = 0, rejected = 0;
        var scenes = new List<Scene>();
        foreach (var scene in catalog.Scenes.OrderBy(s => s.ContextIdentifier, StringComparer.Ordinal))
            scenes.Add(CalibrateScene(scene, examples, captures, ref candidates, ref accepted, ref rejected));

        var calibration = new MenuStencilCalibration(CurrentSchemaVersion, catalog.ReferenceWidth, catalog.ReferenceHeight,
            DateTimeOffset.UtcNow, scenes);
        calibration.Write(outputPath);
        var selectors = scenes.SelectMany(scene => scene.Selectors).ToArray();
        return new(scenes.Count, selectors.Count(s => s.Measured), selectors.Count(s => !s.Measured),
            accepted, rejected, candidates);
    }

    private static Scene CalibrateScene(MenuStencilCatalog.Scene scene, IReadOnlyList<SavedLabelingExample> examples,
        IReadOnlyList<SavedMenuStencilCapture> captures, ref long candidates, ref int accepted, ref int rejected)
    {
        var width = scene.ReferenceWidth;
        var height = scene.ReferenceHeight;
        var selectedExamples = examples.Where(item => item.Manifest.ContextIdentifier == scene.ContextIdentifier
                && item.Manifest.ImageWidth == width && item.Manifest.ImageHeight == height)
            .OrderByDescending(item => item.Manifest.CreatedAt)
            .ToLookup(item => MenuStencilCatalogBuilder.SelectedIdentifier(item, width, height));
        var live = captures.Where(item => item.Capture.ContextIdentifier == scene.ContextIdentifier
                && item.Capture.ResolvedLanguageIdentifier == "en" && item.Capture.ImageWidth == width
                && item.Capture.ImageHeight == height).ToLookup(item => item.Capture.SelectedIdentifier);
        var states = new Dictionary<string, State>(StringComparer.Ordinal);
        foreach (var option in scene.Options)
        {
            var id = option.ClassIdentifier;
            var source = LoadSource(option, scene, live[id].FirstOrDefault(), selectedExamples[id].FirstOrDefault());
            if (source is null) continue;
            var pixels = new ImageStencilPixels(source.Frame, width, height);
            var matches = new List<Match>();
            foreach (var anchor in scene.Anchors)
                if (Search(anchor.ClassIdentifier, "menu-object", anchor.Variants, pixels, anchor.Bounds,
                    MenuStencilTracker.AnchorThreshold, 16, null, ref candidates) is { } match) matches.Add(match);

            var limit = source.ExampleId.HasValue ? 16 : 24;
            Match? left = null;
            if (source.Left is { } expectedLeft)
                left = Search(Decoration, "selector-left", Variants(option.LeftSelector, "left"), pixels,
                    expectedLeft, MenuStencilTracker.SelectorThreshold, limit, null, ref candidates);
            if (left is not null) matches.Add(left);
            if (source.Right is { } expectedRight && Search(Decoration, "selector-right", Variants(option.RightSelector, "right"),
                pixels, expectedRight, MenuStencilTracker.SelectorThreshold, limit, left?.Rect.Bounds, ref candidates) is { } right)
                matches.Add(right);
            states.Add(id, new(id, source.ExampleId, true, matches));
            var acceptedHere = matches.Count(m => m.Accepted);
            accepted += acceptedHere;
            rejected += matches.Count - acceptedHere;
        }
        IEnumerable<MenuStencilCatalog.Variant> Variants(MenuStencilCatalog.PositionedSelector? selector, string side) =>
            (selector?.Variants ?? []).Concat(scene.SelectorVariants.GetValueOrDefault(side) ?? []);

        var anchorMatches = states.Values.SelectMany(state => state.Matches)
            .Where(m => m.Accepted && m.Role == "menu-object").ToLookup(m => m.ClassIdentifier, m => m.Rect.Bounds);
        var anchors = scene.Anchors.Select(anchor =>
        {
            var rects = anchorMatches[anchor.ClassIdentifier].ToArray();
            return new Anchor(anchor.ClassIdentifier,
                new(rects.Length == 0 ? anchor.Bounds : MenuStencilCatalogBuilder.MedianRect(rects)), rects.Length);
        }).ToArray();
        var selectors = new List<Selector>();
        foreach (var option in scene.Options)
        {
            var id = option.ClassIdentifier;
            var state = states.GetValueOrDefault(id);
            var left = state?.Matches.FirstOrDefault(m => m.Accepted && m.Role == "selector-left");
            var right = state?.Matches.FirstOrDefault(m => m.Accepted && m.Role == "selector-right");
            var anchor = anchors.FirstOrDefault(a => a.ClassIdentifier == id)?.Rect.Bounds ?? option.Bounds;
            var fallback = DerivedBounds(option, scene, anchor);
            if ((left?.Rect.Bounds ?? fallback?.Left) is not { } leftRect ||
                (right?.Rect.Bounds ?? fallback?.Right) is not { } rightRect) continue;
            bool measured = left is not null && right is not null;
            selectors.Add(new(id, new(leftRect), new(rightRect), measured, measured ? 1 : 0));
            if (state is not null) states[id] = state with { Measured = measured };
            else
            {
                var derived = anchors.Select(a => new Match(a.ClassIdentifier, "menu-object", a.Rect, 1, 0, true)).ToList();
                derived.Add(new(Decoration, "selector-left", new(leftRect), 0, 0, false));
                derived.Add(new(Decoration, "selector-right", new(rightRect), 0, 0, false));
                states[id] = new(id, null, false, derived);
            }
        }
        return new(scene.ContextIdentifier, anchors, selectors, states.Values.OrderBy(s => s.SelectedIdentifier, StringComparer.Ordinal).ToArray());
    }

    private static Match? Search(string id, string role, IEnumerable<MenuStencilCatalog.Variant> variants,
        ImageStencilPixels pixels, StencilRect expected, double threshold, double limit, StencilRect? left, ref long candidates)
    {
        if (MenuCalibrationSearch.Find(variants, pixels, expected, left, ref candidates) is not { } hit) return null;
        var distance = MenuCalibrationSearch.Distance(hit.Rect, expected);
        bool accepted = hit.Confidence >= threshold && (distance <= limit || left is { } l && MenuCalibrationSearch.Aligned(l, hit.Rect));
        return new(id, role, new(hit.Rect), hit.Confidence, distance, accepted);
    }

    private static Source? LoadSource(MenuStencilCatalog.Option option, MenuStencilCatalog.Scene scene,
        SavedMenuStencilCapture? live, SavedLabelingExample? example)
    {
        if (live is not null && TryLoadFrame(live.ImagePath) is { } frame)
        {
            var expected = DerivedBounds(option, scene, option.Bounds);
            return new(frame, null, expected?.Left, expected?.Right);
        }
        if (example is null) return null;
        var bounds = MenuStencilCatalogBuilder.Selectors(example).Select(a =>
            MenuStencilCatalogBuilder.PixelBounds(a, scene.ReferenceWidth, scene.ReferenceHeight)).OrderBy(r => r.MidX).ToArray();
        return new(BgraPngReader.Read(example.ImagePath), example.Id, bounds[0], bounds[^1]);
    }

    private static (StencilRect Left, StencilRect Right)? DerivedBounds(MenuStencilCatalog.Option option,
        MenuStencilCatalog.Scene scene, StencilRect anchor)
    {
        if (option.LeftSelector is { } left && option.RightSelector is { } right) return (left.Bounds, right.Bounds);
        return (option.Geometry ?? scene.Geometry) is { } geometry
            ? (geometry.Bounds(anchor, true), geometry.Bounds(anchor, false)) : null;
    }

    private static BgraFrame? TryLoadFrame(string path)
    {
        try { return BgraPngReader.Read(path); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }
}
