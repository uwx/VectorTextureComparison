#if TOOLS
using System;
using System.Collections.Generic;
using System.IO;
using NanoSvgSharp;
using SkiaSharp;

namespace Livery;

/// <summary>
/// Import-time boolean composition of fully opaque, flat-colour fills into disjoint per-colour masks.
///
/// <para><b>Why.</b> The tiled MSDF baker emits one layer per source shape and the shader composites
/// those layers in paint order. Dense traced artwork stacks a dozen or more shapes in one tile, and
/// grouping layers by paint (rather than by document order) reorders the art wherever shapes overlap.
/// Composition resolves the drawing geometrically at import time, which removes the layer pressure and
/// the ordering question together.</para>
///
/// <para><b>How.</b> Walking the painted shapes back to front, a shape's <i>visible region</i> is the
/// shape minus everything painted above it (<see cref="SKPath.Op(SKPath, SKPathOp)"/> with
/// <see cref="SKPathOp.Difference"/>). Visible regions of different shapes are disjoint by construction
/// — a point belongs to the region of its topmost covering shape — so the regions of one colour are
/// <i>concatenated</i> into a single contour set with <see cref="SKPath.AddPath(SKPath)"/> and never
/// re-unioned. A second <see cref="SKPathOp.Union"/> over masks that are already disjoint only loses
/// hairline slivers where Skia flattened the operands independently, so concatenation is exact and
/// cheaper. Because the masks are disjoint, their order does not change the result; they are emitted
/// bottom-first (by earliest visible region) for determinism.</para>
///
/// <para><b>Winding.</b> <see cref="SKPath.Op(SKPath, SKPathOp)"/> returns an <i>even-odd</i> path whose
/// contours may be wound either way. Interpreting that as nonzero without reorienting loses holes and
/// inverted subpaths, and <see cref="SKPath.ToWinding"/> is not a reliable substitute: the same annulus
/// comes back correctly wound from one boolean result and incorrectly from another (measured: 2,832 vs
/// 7,856 inked pixels). Every contour is therefore oriented deliberately — a probe on its own inside
/// decides whether it is an outer boundary or a hole — and
/// <see cref="SKPath.AddPathReverse(SKPath)"/> flips it when needed. The result is nonzero-wound with
/// outer boundaries positive, the convention <c>TiledLivery.NormalizeOrientation</c> and Remora expect.</para>
///
/// <para><b>Seams.</b> The shader composites layers with premultiplied alpha over
/// (<c>result = source + result * (1 - source.a)</c>). Masks partition the canvas, so at a pixel where
/// two masks meet their coverages sum to one, but the multiplicative composite does not: the lower mask
/// arrives at <c>a·(1-b)</c> instead of <c>a</c>, and the surface's alpha falls below one. Two
/// consequences, both evaluated:
/// <list type="bullet">
/// <item><b>Additive coverage</b> would be exact (<c>a·A + b·B</c>), but it needs a shader change and
/// the shader is not ours to change here.</item>
/// <item><b>An opaque base</b> — the bottom shape kept whole instead of cut — restores alpha to one
/// everywhere under the masks and removes the seam wherever the lower mask is the base colour. It does
/// not remove the <c>a(1-a)·|C_base - C_lower|</c> colour blend between two cut masks, but it keeps the
/// material opaque, which is the property that otherwise turns every interior silhouette into a
/// pinhole (measured on the hatch livery: 8,129 differing pixels without composition's base, 0 pixels
/// with alpha below one when the base is kept). Composition is only attempted when the document's
/// bottom painted shape really does cover the canvas; otherwise it declines and the caller keeps the
/// per-shape painter-order path, which is exact for every paint.</item>
/// </list></para>
///
/// <para><b>Eligibility.</b> Only fills that are a flat colour with alpha 255 and shape opacity 1, with
/// no stroke, are composable. A translucent paint changes colour where two shapes overlap, so it cannot
/// be folded into one mask; a gradient is expressed in its own shape's bounding-box coordinates, so two
/// shapes sharing a colour but not a gradient must stay apart; a stroke is expanded by the rasterizer,
/// not by a fill path. Those shapes split the document into runs, and each run is composed independently
/// between them. A boolean failure (a null
/// <see cref="SKPath.Op(SKPath, SKPathOp)"/> from degenerate or non-finite geometry) throws, so corrupt
/// input is rejected rather than silently repainted.</para>
/// </summary>
internal static class PaintComposition
{
    /// <summary>Composed masks in emission order, or <c>null</c> when composition does not apply.</summary>
    /// <param name="note">Why composition was declined, when it was; null when it did not apply at all.</param>
    internal static List<NSVGshape>? Compose(List<NSVGshape> painted, float width, float height,
        float texel, out string? note)
    {
        note = null;
        if (painted.Count < 2 || _unavailable)
            return null;

        // The whole painting must sit on an opaque cover, and that cover must be the bottom shape:
        // disjoint masks turn every internal silhouette into a partial-coverage pixel, and only an
        // opaque base keeps the material opaque underneath them. Any other bottom shape would either
        // leave the art translucent at those edges or have to be painted over art above it. Not
        // qualifying is the normal case for most art, so it declines silently.
        if (!IsOpaqueCover(painted[0], width, height))
            return null;

        try
        {
            return ComposeRuns(painted, texel);
        }
        catch (Exception exception) when (exception is DllNotFoundException or TypeLoadException
            or FileNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // The editor build references SkiaSharp with PrivateAssets=all, so an assembly that never
            // ships libSkiaSharp (a project reference built for a host or a test) can load this class
            // without its natives. Defer to the painter-order path rather than fail the bake.
            _unavailable = true;
            note = $"Tiled livery composition unavailable ({exception.GetType().Name}); " +
                "painting the shapes in order instead.";
            return null;
        }
    }

    /// <summary>
    /// Composes every maximal run of composable shapes. A run's bottom shape is kept whole, so each run is
    /// resolved exactly as painter order would paint it; a barrier between runs (a gradient or a
    /// translucent paint) is untouched and stays a layer of its own.
    /// </summary>
    private static List<NSVGshape>? ComposeRuns(List<NSVGshape> painted, float texel)
    {
        var output = new List<NSVGshape>(painted.Count);
        bool changed = false;
        int index = 0;
        while (index < painted.Count)
        {
            if (!IsComposable(painted[index]))
            {
                output.Add(painted[index++]);
                continue;
            }
            int end = index;
            while (end < painted.Count && IsComposable(painted[end]))
                end++;
            // Composed even when the count does not fall: disjoint masks make the layer order
            // irrelevant, and the cut masks bound smaller tiles than the shapes they came from. Both
            // are worth the extra masks when a run has a colour repeated.
            List<NSVGshape>? masks = end - index >= 2 ? ComposeRun(painted, index, end, texel) : null;
            if (masks is null)
            {
                for (int i = index; i < end; i++)
                    output.Add(painted[i]);
            }
            else
            {
                output.AddRange(masks);
                changed = true;
            }
            index = end;
        }
        return changed ? output : null;
    }

    internal static List<NSVGshape>? ComposeForTest(string svg) => ParseAndCompose(svg);

    internal static List<NSVGshape>? ComposeForTest(string svg, float texel) => ParseAndCompose(svg, texel);

    /// <summary>Number of shapes composition would emit for an eligible drawing, or -1 when it declines.</summary>
    internal static int ProbeComposedCount(string svg) => ParseAndCompose(svg)?.Count ?? -1;

    private static bool _unavailable;

    /// <summary>Prefix on the id of a shape produced by composition, so the baker can flag its layer.</summary>
    internal const string ComposedPrefix = "composed-";

    /// <summary>Floor for the sliver test, in document units, so tiny documents stay stable.</summary>
    private const double MinSliverWidth = 0.05;

    /// <summary>Sliver threshold as a fraction of one field texel.</summary>
    private const double SliverTexels = 0.9;

    private static List<NSVGshape>? ParseAndCompose(string svg)
    {
        return ParseAndCompose(svg, 1f);
    }

    private static List<NSVGshape>? ParseAndCompose(string svg, float texel)
    {
        NSVGimage parsed = NSVG.Parse(svg, "px", 96f);
        var painted = new List<NSVGshape>();
        foreach (NSVGshape shape in parsed.shapes)
        {
            if ((shape.flags & (byte)NSVGflags.NSVG_FLAGS_VISIBLE) == 0 || shape.opacity <= 0f)
                continue;
            if (shape.stroke.type != (sbyte)NSVGpaintType.NSVG_PAINT_NONE)
                continue;
            if (shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_NONE)
                continue;
            if (shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR && (shape.fill.color >> 24) == 0)
                continue;
            painted.Add(shape);
        }
        return Compose(painted, parsed.width, parsed.height, texel, out _);
    }

    /// <summary>
    /// Flat, fully opaque fill with no stroke: the only paint a boolean mask can represent exactly.
    /// </summary>
    private static bool IsComposable(in NSVGshape shape) =>
        shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR &&
        (shape.fill.color >> 24) == 255 &&
        shape.opacity >= 1f &&
        shape.stroke.type == (sbyte)NSVGpaintType.NSVG_PAINT_NONE;

    /// <summary>
    /// True when the shape is an opaque flat fill covering the whole canvas. Its bounds are only a
    /// screen; the geometry is probed on a grid of texel centres, because a covering path is not the
    /// same thing as covering bounds (a ring or an arch has full bounds and a hole).
    /// </summary>
    private static bool IsOpaqueCover(in NSVGshape shape, float width, float height)
    {
        if (!IsComposable(shape))
            return false;
        if (!(shape.bounds[0] <= width * 0.01f) || !(shape.bounds[1] <= height * 0.01f) ||
            !(shape.bounds[2] >= width * 0.99f) || !(shape.bounds[3] >= height * 0.99f))
            return false;
        using SKPath path = BuildPath(shape);
        const int Steps = 8;
        for (int y = 0; y < Steps; y++)
        for (int x = 0; x < Steps; x++)
        {
            if (!path.Contains(width * (x + 0.5f) / Steps, height * (y + 0.5f) / Steps))
                return false;
        }
        return true;
    }

    /// <summary>Composes <c>painted[start..end)</c>, or returns null when it would not reduce the count.</summary>
    private static List<NSVGshape>? ComposeRun(List<NSVGshape> painted, int start, int end, float texel)
    {
        var own = new SKPath[end - start];
        var regions = new List<(uint Colour, int Order, SKPath Path)>();
        SKPath? claimed = null;
        uint baseColour = painted[start].fill.color;
        try
        {
            for (int i = start + 1; i < end; i++)
                own[i - start] = BuildPath(painted[i]);

            // The run's bottom shape stays whole. Painter order paints it whole, and it is what keeps the
            // material opaque: every cut mask above it composites over full coverage instead of over the
            // page, so the cut silhouettes do not become translucent pinholes.
            regions.Add((baseColour, start, BuildPath(painted[start])));

            for (int i = end - 1; i > start; i--)
            {
                SKPath shape = own[i - start];
                SKPath visible = claimed is null
                    ? new SKPath(shape)
                    : shape.Op(claimed, SKPathOp.Difference) ?? throw new InvalidOperationException(
                        $"Tiled livery composition failed on shape '{painted[i].id}' (index {i}): " +
                        "its geometry is degenerate or not finite.");

                // A shape painted above the base in the base's own colour cannot change a pixel — the base
                // is opaque and covers the canvas — so it is dropped instead of being cut, which would only
                // add an interior silhouette to the mask.
                if (painted[i].fill.color != baseColour)
                {
                    if (visible.IsEmpty)
                        visible.Dispose();
                    else
                        regions.Add((painted[i].fill.color, i, visible));
                }
                else
                {
                    visible.Dispose();
                }

                SKPath mergedClaim = claimed is null ? new SKPath(shape) : claimed.Op(shape, SKPathOp.Union);
                if (mergedClaim is null)
                    throw new InvalidOperationException(
                        $"Tiled livery composition failed while merging shape '{painted[i].id}' (index {i}).");
                claimed?.Dispose();
                claimed = mergedClaim;
            }

            return Build(regions);
        }
        finally
        {
            claimed?.Dispose();
            foreach (SKPath path in own)
                path?.Dispose();
            foreach ((uint _, int _, SKPath path) in regions)
                path.Dispose();
        }
    }

    private static SKPath BuildPath(in NSVGshape shape)
    {
        var path = new SKPath
        {
            FillType = shape.fillRule == (sbyte)NSVGfillRule.NSVG_FILLRULE_EVENODD
                ? SKPathFillType.EvenOdd
                : SKPathFillType.Winding,
        };
        foreach (NSVGpath source in shape.paths)
        {
            int segments = (source.npts - 1) / 3;
            if (segments < 1)
                continue;
            path.MoveTo(source.pts[0], source.pts[1]);
            for (int i = 0; i < segments; i++)
            {
                int o = 2 + 6 * i;
                path.CubicTo(source.pts[o], source.pts[o + 1], source.pts[o + 2], source.pts[o + 3],
                    source.pts[o + 4], source.pts[o + 5]);
            }
            if (source.closed != 0)
                path.Close();
        }
        return path;
    }

    /// <summary>
    /// Concatenates the regions of each colour into one nonzero-wound path and emits them bottom-first.
    /// </summary>
    /// <remarks>
    /// Contour orientation is decided over the whole colour bucket, not per region. A region can sit
    /// inside another region's hole (a colour painted in two separate places, one of them surrounded by
    /// a hole of the first): orienting that inner region against its own contours alone makes it a hole,
    /// so the two cancel and the inner patch disappears. Treating the bucket as one even-odd set —
    /// depth counted against every contour of the colour, sign alternating with that depth — makes the
    /// nonzero winding equal the parity, which is exactly the union because the regions are disjoint.
    /// </remarks>
    private static List<NSVGshape> Build(List<(uint Colour, int Order, SKPath Path)> regions)
    {
        var buckets = new Dictionary<uint, (int Order, List<SKPath> Contours)>();
        var colours = new List<uint>();
        try
        {
            foreach ((uint colour, int order, SKPath region) in regions)
            {
                if (!buckets.TryGetValue(colour, out (int Order, List<SKPath> Contours) bucket))
                {
                    bucket = (int.MaxValue, new List<SKPath>());
                    buckets.Add(colour, bucket);
                    colours.Add(colour);
                }
                bucket.Contours.AddRange(Contours(region));
                if (order < bucket.Order)
                    bucket.Order = order;
                buckets[colour] = bucket;
            }

            colours.Sort((a, b) => buckets[a].Order.CompareTo(buckets[b].Order));
            var shapes = new List<NSVGshape>(colours.Count);
            foreach (uint colour in colours)
            {
                (int _, List<SKPath> contours) = buckets[colour];
                var built = new SKPath { FillType = SKPathFillType.Winding };
                try
                {
                    AppendNonzero(contours, built);
                    List<NSVGpath> paths = ToPaths(built);
                    if (paths.Count == 0)
                        continue;
                    SKRect bounds = built.ComputeTightBounds();
                    var shape = new NSVGshape
                    {
                        id = ComposedPrefix + $"{colour:X8}",
                        fill = new NSVGpaint { type = (sbyte)NSVGpaintType.NSVG_PAINT_COLOR, color = colour },
                        stroke = new NSVGpaint { type = (sbyte)NSVGpaintType.NSVG_PAINT_NONE },
                        opacity = 1f,
                        fillRule = (sbyte)NSVGfillRule.NSVG_FILLRULE_NONZERO,
                        flags = (byte)NSVGflags.NSVG_FLAGS_VISIBLE,
                        paths = paths,
                    };
                    shape.bounds[0] = bounds.Left;
                    shape.bounds[1] = bounds.Top;
                    shape.bounds[2] = bounds.Right;
                    shape.bounds[3] = bounds.Bottom;
                    shapes.Add(shape);
                }
                finally
                {
                    built.Dispose();
                }
            }
            return shapes;
        }
        finally
        {
            foreach ((int _, List<SKPath> contours) in buckets.Values)
                foreach (SKPath contour in contours)
                    contour.Dispose();
        }
    }

    /// <summary>
    /// Appends <paramref name="contours"/> as nonzero-wound geometry: outer boundaries positive, holes
    /// negative, alternating with each contour's nesting depth inside the whole set.
    /// </summary>
    /// <summary>
    /// True when every contour of <paramref name="path"/> is thinner than the distance field can resolve
    /// — a hairline inked shape such as a panel seam. Its thinness is the drawing, not an artefact of a
    /// cut, so slivers produced from it are kept.
    /// </summary>
    private static bool IsHairline(SKPath path, float texel)
    {
        double limit = Math.Max(MinSliverWidth, texel * SliverTexels);
        double thickest = 0;
        using SKPath.RawIterator iterator = path.CreateRawIterator();
        var points = new SKPoint[4];
        SKPoint cursor = default, start = default;
        var contour = new List<SKPoint>();
        while (true)
        {
            SKPathVerb verb = iterator.Next(points);
            if (verb == SKPathVerb.Done)
                break;
            switch (verb)
            {
                case SKPathVerb.Move:
                    if (contour.Count > 1)
                        thickest = Math.Max(thickest, RibbonWidth(contour));
                    contour.Clear();
                    cursor = start = points[0];
                    contour.Add(cursor);
                    break;
                case SKPathVerb.Line:
                case SKPathVerb.Quad:
                case SKPathVerb.Cubic:
                case SKPathVerb.Conic:
                {
                    SKPoint end = points[verb switch
                    {
                        SKPathVerb.Line => 1,
                        SKPathVerb.Quad => 2,
                        SKPathVerb.Conic => 2,
                        _ => 3,
                    }];
                    contour.Add(end);
                    cursor = end;
                    break;
                }
                case SKPathVerb.Close:
                    if (contour.Count > 1)
                        thickest = Math.Max(thickest, RibbonWidth(contour));
                    contour.Clear();
                    cursor = start;
                    break;
            }
        }
        if (contour.Count > 1)
            thickest = Math.Max(thickest, RibbonWidth(contour));
        return thickest > 0 && thickest < limit;
    }

    /// <summary>Area over half-perimeter: the mean width of a closed contour.</summary>
    private static double RibbonWidth(SKPath contour) => RibbonWidth(Points(contour));

    private static double RibbonWidth(List<SKPoint> polygon)
    {
        double area = 0, perimeter = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            SKPoint a = polygon[i], b = polygon[(i + 1) % polygon.Count];
            area += (double)a.X * b.Y - (double)b.X * a.Y;
            perimeter += Distance(a, b);
        }
        return perimeter > 0 ? Math.Abs(area) / (perimeter / 2) : 0;
    }

    /// <summary>Every on-curve vertex of a contour, for area and perimeter estimates.</summary>
    private static List<SKPoint> Points(SKPath contour)
    {
        var points = new List<SKPoint>();
        using SKPath.RawIterator iterator = contour.CreateRawIterator();
        var buffer = new SKPoint[4];
        while (true)
        {
            SKPathVerb verb = iterator.Next(buffer);
            if (verb == SKPathVerb.Done)
                break;
            switch (verb)
            {
                case SKPathVerb.Move:
                case SKPathVerb.Line:
                    points.Add(buffer[verb == SKPathVerb.Move ? 0 : 1]);
                    break;
                case SKPathVerb.Quad:
                    points.Add(buffer[2]);
                    break;
                case SKPathVerb.Cubic:
                    points.Add(buffer[3]);
                    break;
                case SKPathVerb.Conic:
                    points.Add(buffer[2]);
                    break;
            }
        }
        return points;
    }

    private static double Distance(SKPoint a, SKPoint b)
    {
        double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static void AppendNonzero(List<SKPath> contours, SKPath destination)
    {
        // Nesting depth decides the sign: a contour whose interior is enclosed by an odd number of the
        // set's other contours is a hole. Treating the set as one even-odd figure is what makes a region
        // nested in another region's hole come out filled instead of cancelling it.
        var depth = new int[contours.Count];
        var seeds = new SKPoint[contours.Count];
        for (int i = 0; i < contours.Count; i++)
            seeds[i] = InteriorPoint(contours[i]);
        for (int i = 0; i < contours.Count; i++)
        for (int j = 0; j < contours.Count; j++)
        {
            if (i != j && contours[j].Contains(seeds[i].X, seeds[i].Y))
                depth[i]++;
        }

        for (int i = 0; i < contours.Count; i++)
            AppendContour(contours[i], depth[i], destination);
    }

    private static void AppendContour(SKPath contour, int depth, SKPath destination)
    {
        {
            bool outer = depth % 2 == 0;
            if ((SignedArea(contour) > 0) == outer)
                destination.AddPath(contour);
            else
                destination.AddPathReverse(contour);
        }
    }

    /// <summary>
    /// A point strictly inside the area <paramref name="contour"/> encloses. Probes just off the contour's
    /// longest chords on both sides; whichever side the contour itself contains is its interior. The
    /// probe offsets span four orders of magnitude so a short chord on a coarse scale still resolves.
    /// </summary>
    private static SKPoint InteriorPoint(SKPath contour)
    {
        foreach ((SKPoint point, SKPoint tangent) in Probes(contour))
        {
            double length = Math.Sqrt((double)tangent.X * tangent.X + (double)tangent.Y * tangent.Y);
            if (length <= 1e-9)
                continue;
            // Left normal of the tangent: in y-down coordinates a positively wound contour is the one
            // that encloses its left side, so testing both sides covers either input direction.
            double nx = -tangent.Y / length, ny = tangent.X / length;
            SKRect bounds = contour.TightBounds;
            double scale = Math.Max(Math.Abs(bounds.Width), Math.Abs(bounds.Height));
            if (!(scale > 0))
                scale = 1;
            foreach (double fraction in new[] { 0.0005, 0.002, 0.01, 0.1 })
            {
                float epsilon = (float)Math.Clamp(scale * fraction, 1e-5, 1e4);
                var left = new SKPoint(point.X + (float)(nx * epsilon), point.Y + (float)(ny * epsilon));
                var right = new SKPoint(point.X - (float)(nx * epsilon), point.Y - (float)(ny * epsilon));
                bool inLeft = contour.Contains(left.X, left.Y);
                bool inRight = contour.Contains(right.X, right.Y);
                if (inLeft != inRight)
                    return inLeft ? left : right;
            }
        }
        SKRect box = contour.TightBounds;
        return new SKPoint(box.MidX, box.MidY);
    }

    /// <summary>On-curve point and tangent of a contour's three longest chords, longest first.</summary>
    private static List<(SKPoint Point, SKPoint Tangent)> Probes(SKPath contour)
    {
        var probes = new List<(double Length, SKPoint Point, SKPoint Tangent)>();
        using SKPath.RawIterator iterator = contour.CreateRawIterator();
        var points = new SKPoint[4];
        SKPoint start = default;
        SKPoint cursor = default;
        while (true)
        {
            SKPathVerb verb = iterator.Next(points);
            if (verb == SKPathVerb.Done)
                break;
            switch (verb)
            {
                case SKPathVerb.Move:
                    start = cursor = points[0];
                    break;
                case SKPathVerb.Line:
                    Add(cursor, points[1], Midpoint(cursor, points[1]),
                        new SKPoint(points[1].X - cursor.X, points[1].Y - cursor.Y));
                    cursor = points[1];
                    break;
                case SKPathVerb.Quad:
                    Add(cursor, points[2], At(cursor, points[1], points[2], 0.5f),
                        Tangent(cursor, points[1], points[2], 0.5f));
                    cursor = points[2];
                    break;
                case SKPathVerb.Cubic:
                    Add(cursor, points[3], At(cursor, points[1], points[2], points[3], 0.5f),
                        Tangent(cursor, points[1], points[2], points[3], 0.5f));
                    cursor = points[3];
                    break;
                case SKPathVerb.Conic:
                {
                    SKPoint[] quads = SKPath.ConvertConicToQuads(cursor, points[1], points[2],
                        iterator.ConicWeight(), 2);
                    int middle = quads.Length / 2;
                    var mid = new SKPoint(
                        (quads[middle - 1].X + 2 * quads[middle].X + quads[middle + 1].X) / 4,
                        (quads[middle - 1].Y + 2 * quads[middle].Y + quads[middle + 1].Y) / 4);
                    Add(cursor, points[2], mid,
                        new SKPoint(quads[middle + 1].X - quads[middle - 1].X,
                            quads[middle + 1].Y - quads[middle - 1].Y));
                    cursor = points[2];
                    break;
                }
                case SKPathVerb.Close:
                    if (cursor != start)
                        Add(cursor, start, Midpoint(cursor, start),
                            new SKPoint(start.X - cursor.X, start.Y - cursor.Y));
                    cursor = start;
                    break;
            }
        }
        probes.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        var result = new List<(SKPoint, SKPoint)>(Math.Min(probes.Count, 3));
        for (int i = 0; i < probes.Count && i < 3; i++)
            result.Add((probes[i].Point, probes[i].Tangent));
        return result;

        void Add(SKPoint from, SKPoint to, SKPoint point, SKPoint tangent)
        {
            double dx = (double)to.X - from.X, dy = (double)to.Y - from.Y;
            probes.Add((dx * dx + dy * dy, point, tangent));
        }
    }

    private static SKPoint Midpoint(SKPoint a, SKPoint b) =>
        new((a.X + b.X) / 2f, (a.Y + b.Y) / 2f);

    private static SKPoint At(SKPoint a, SKPoint b, SKPoint c, float t)
    {
        float u = 1 - t;
        return new SKPoint(u * u * a.X + 2 * u * t * b.X + t * t * c.X,
            u * u * a.Y + 2 * u * t * b.Y + t * t * c.Y);
    }

    private static SKPoint At(SKPoint a, SKPoint b, SKPoint c, SKPoint d, float t)
    {
        float u = 1 - t;
        return new SKPoint(
            u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X,
            u * u * u * a.Y + 3 * u * u * t * b.Y + 3 * u * t * t * c.Y + t * t * t * d.Y);
    }

    private static SKPoint Tangent(SKPoint a, SKPoint b, SKPoint c, float t)
    {
        float u = 1 - t;
        return new SKPoint(2 * u * (b.X - a.X) + 2 * t * (c.X - b.X),
            2 * u * (b.Y - a.Y) + 2 * t * (c.Y - b.Y));
    }

    private static SKPoint Tangent(SKPoint a, SKPoint b, SKPoint c, SKPoint d, float t)
    {
        float u = 1 - t;
        return new SKPoint(
            3 * (u * u * (b.X - a.X) + 2 * u * t * (c.X - b.X) + t * t * (d.X - c.X)),
            3 * (u * u * (b.Y - a.Y) + 2 * u * t * (c.Y - b.Y) + t * t * (d.Y - c.Y)));
    }

    /// <summary>
    /// Exact signed area of a closed contour: three-point Gauss-Legendre, exact for the cubic integrand
    /// <c>x·y' − y·x'</c>. Quads and conics are degree-elevated; lines are cubics with controls on thirds.
    /// </summary>
    private static double SignedArea(SKPath contour)
    {
        double area = 0;
        using SKPath.RawIterator iterator = contour.CreateRawIterator();
        var points = new SKPoint[4];
        SKPoint cursor = default;
        while (true)
        {
            SKPathVerb verb = iterator.Next(points);
            if (verb == SKPathVerb.Done)
                break;
            switch (verb)
            {
                case SKPathVerb.Move:
                    cursor = points[0];
                    break;
                case SKPathVerb.Line:
                    area += CubicArea(cursor, Third(cursor, points[1], 1), Third(cursor, points[1], 2),
                        points[1]);
                    cursor = points[1];
                    break;
                case SKPathVerb.Quad:
                    area += QuadArea(cursor, points[1], points[2]);
                    cursor = points[2];
                    break;
                case SKPathVerb.Cubic:
                    area += CubicArea(cursor, points[1], points[2], points[3]);
                    cursor = points[3];
                    break;
                case SKPathVerb.Conic:
                {
                    SKPoint[] quads = SKPath.ConvertConicToQuads(cursor, points[1], points[2],
                        iterator.ConicWeight(), 3);
                    for (int q = 0; 2 * q + 2 < quads.Length; q++)
                        area += QuadArea(quads[2 * q], quads[2 * q + 1], quads[2 * q + 2]);
                    cursor = points[2];
                    break;
                }
            }
        }
        return area;
    }

    private static double QuadArea(SKPoint a, SKPoint control, SKPoint b) =>
        CubicArea(a, new SKPoint(a.X + 2f * (control.X - a.X) / 3f, a.Y + 2f * (control.Y - a.Y) / 3f),
            new SKPoint(b.X + 2f * (control.X - b.X) / 3f, b.Y + 2f * (control.Y - b.Y) / 3f), b);

    private static SKPoint Third(SKPoint a, SKPoint b, int part) =>
        new(a.X + (b.X - a.X) * part / 3f, a.Y + (b.Y - a.Y) * part / 3f);

    private static double CubicArea(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3)
    {
        ReadOnlySpan<double> weights = [5.0 / 18.0, 8.0 / 18.0, 5.0 / 18.0];
        ReadOnlySpan<double> knots = [0.1127016653792583, 0.5, 0.8872983346207417];
        double sum = 0;
        for (int i = 0; i < 3; i++)
        {
            double t = knots[i], u = 1 - t;
            double x = u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X;
            double y = u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y;
            double dx = 3 * (u * u * (p1.X - p0.X) + 2 * u * t * (p2.X - p1.X) + t * t * (p3.X - p2.X));
            double dy = 3 * (u * u * (p1.Y - p0.Y) + 2 * u * t * (p2.Y - p1.Y) + t * t * (p3.Y - p2.Y));
            sum += weights[i] * (x * dy - y * dx);
        }
        return sum / 2;
    }

    private static List<SKPath> Contours(SKPath path)
    {
        var contours = new List<SKPath>();
        using SKPath.RawIterator iterator = path.CreateRawIterator();
        var points = new SKPoint[4];
        SKPath? current = null;
        while (true)
        {
            SKPathVerb verb = iterator.Next(points);
            if (verb == SKPathVerb.Done)
                break;
            if (verb == SKPathVerb.Move)
            {
                if (current is not null)
                    contours.Add(current);
                current = new SKPath { FillType = SKPathFillType.EvenOdd };
                current.MoveTo(points[0]);
                continue;
            }
            if (current is null)
                continue;
            switch (verb)
            {
                case SKPathVerb.Line: current.LineTo(points[1]); break;
                case SKPathVerb.Quad: current.QuadTo(points[1], points[2]); break;
                case SKPathVerb.Cubic: current.CubicTo(points[1], points[2], points[3]); break;
                case SKPathVerb.Conic:
                    current.ConicTo(points[1], points[2], iterator.ConicWeight());
                    break;
                case SKPathVerb.Close:
                    current.Close();
                    contours.Add(current);
                    current = null;
                    break;
            }
        }
        if (current is not null)
        {
            current.Close();
            contours.Add(current);
        }
        return contours;
    }

    /// <summary>
    /// Converts a Skia path to the cubic-triple layout nanosvg produces and the baker consumes:
    /// <c>pts</c> is <c>x0,y0, [c1x,c1y,c2x,c2y,x1,y1] * N</c> with <c>npts == 3N+1</c>, and a closed
    /// contour carries a final point equal to its first. Lines become cubics whose controls sit on the
    /// chord thirds (the baker turns those back into linear segments), quads are degree-elevated exactly,
    /// and conics are split by <see cref="SKPath.ConvertConicToQuads"/> first.
    /// </summary>
    private static List<NSVGpath> ToPaths(SKPath path)
    {
        var result = new List<NSVGpath>();
        using SKPath.RawIterator iterator = path.CreateRawIterator();
        var points = new SKPoint[4];
        var contour = new List<float>();
        SKPoint start = default;
        SKPoint cursor = default;

        void Add(SKPoint point)
        {
            contour.Add(point.X);
            contour.Add(point.Y);
        }

        void Cubic(SKPoint c1, SKPoint c2, SKPoint end)
        {
            Add(c1);
            Add(c2);
            Add(end);
        }

        void Line(SKPoint a, SKPoint b) => Cubic(Third(a, b, 1), Third(a, b, 2), b);

        void Quad(SKPoint a, SKPoint control, SKPoint b) =>
            Cubic(new SKPoint(a.X + 2f * (control.X - a.X) / 3f, a.Y + 2f * (control.Y - a.Y) / 3f),
                new SKPoint(b.X + 2f * (control.X - b.X) / 3f, b.Y + 2f * (control.Y - b.Y) / 3f), b);

        void Flush()
        {
            // Two points plus controls is the shortest contour the pts layout can express; anything
            // smaller has no area and would only confuse the distance field.
            if (contour.Count >= 8)
            {
                float minX = float.MaxValue, minY = float.MaxValue;
                float maxX = float.MinValue, maxY = float.MinValue;
                for (int i = 0; i < contour.Count; i += 2)
                {
                    minX = MathF.Min(minX, contour[i]);
                    maxX = MathF.Max(maxX, contour[i]);
                    minY = MathF.Min(minY, contour[i + 1]);
                    maxY = MathF.Max(maxY, contour[i + 1]);
                }
                var built = new NSVGpath
                {
                    pts = contour.ToArray(),
                    npts = contour.Count / 2,
                    closed = 1,
                };
                built.bounds[0] = minX;
                built.bounds[1] = minY;
                built.bounds[2] = maxX;
                built.bounds[3] = maxY;
                result.Add(built);
            }
            contour.Clear();
        }

        while (true)
        {
            SKPathVerb verb = iterator.Next(points);
            if (verb == SKPathVerb.Done)
                break;
            switch (verb)
            {
                case SKPathVerb.Move:
                    Flush();
                    start = cursor = points[0];
                    Add(start);
                    break;
                case SKPathVerb.Line:
                    Line(cursor, points[1]);
                    cursor = points[1];
                    break;
                case SKPathVerb.Quad:
                    Quad(cursor, points[1], points[2]);
                    cursor = points[2];
                    break;
                case SKPathVerb.Cubic:
                    Cubic(points[1], points[2], points[3]);
                    cursor = points[3];
                    break;
                case SKPathVerb.Conic:
                {
                    SKPoint[] quads = SKPath.ConvertConicToQuads(cursor, points[1], points[2],
                        iterator.ConicWeight(), 2);
                    for (int q = 0; 2 * q + 2 < quads.Length; q++)
                        Quad(quads[2 * q], quads[2 * q + 1], quads[2 * q + 2]);
                    cursor = points[2];
                    break;
                }
                case SKPathVerb.Close:
                    if (cursor != start)
                        Line(cursor, start);
                    Flush();
                    cursor = start;
                    break;
            }
        }
        Flush();
        return result;
    }
}
#endif

#if !TOOLS
using System.Collections.Generic;
using NanoSvgSharp;

namespace Livery;

/// <summary>
/// Composition needs SkiaSharp's native boolean path operations, which only the editor build ships
/// (the <c>TOOLS</c> define is what the Godot SDK sets for the Debug configuration, and the
/// SkiaSharp reference in the project file is gated on that same configuration).
/// Every other target — export, standalone, web, NativeAOT — gets this stub, so the baker keeps the
/// per-shape painter-order path and no native Skia binary is ever a runtime or export dependency.
/// </summary>
internal static class PaintComposition
{
    internal const string ComposedPrefix = "composed-";

    internal static List<NSVGshape>? Compose(List<NSVGshape> painted, float width, float height,
        float texel, out string? note)
    {
        note = null;
        return null;
    }
}
#endif
