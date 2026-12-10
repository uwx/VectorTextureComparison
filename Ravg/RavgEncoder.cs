using System;
using System.Collections.Generic;
using Godot;
using NanoSvgSharp;

namespace Ravg;

/// <summary>
/// Builds the cell-specialized streams of "Random-Access Rendering of General Vector Graphics"
/// (Nehab &amp; Hoppe 2008) from SVG, using the vendored nanosvg port as the parser.
///
/// The domain is the art normalised so its longest side is 1.0: <c>g = p / max(width, height)</c>.
/// A lattice of <see cref="RavgSettings.Cells"/> cells covers it, each cell extended by
/// <see cref="RavgSettings.Overlap"/> of a cell on every side. A cell stream lists the layers whose
/// geometry reaches that extended cell, in local cell coordinates.
///
/// Two things make the cell-local encoding exact:
///   * Segments are stored <b>unclipped</b>, so distance-to-path is exact inside the cell.
///   * Interior classification is global (a ray to +x sees the whole path), while a cell only holds
///     the crossings with <c>x &lt;= 1</c>. Everything to the right of the extended cell's right edge
///     is folded in as crossing-only verticals at <c>x = 1</c>: one block at the cell's top edge for
///     the winding number just inside, then blocks at every height where that number changes. See
///     <see cref="BuildCorrections"/>.
/// </summary>
public static partial class RavgEncoder
{
    /// <summary>Words per stream row. The shader divides a word index by this.</summary>
    public const int StreamWidthWords = 1024;

    public const int MaxStreamRows = 2048;
    public const int MaxSegmentsPerLayer = 64;
    public const int MaxLayersPerCell = 32;

    /// <summary>Ramp texture width; the ramp is that many linear steps between the stops.</summary>
    public const int RampWidth = 256;

    // Layer flags.
    public const int LayerLast = 1;
    public const int LayerFill = 2;
    public const int LayerStroke = 4;
    public const int LayerFillGradient = 8;
    public const int LayerStrokeGradient = 16;
    public const int LayerEvenOdd = 32;
    /// <summary>Fill covers the whole cell: coverage is 1, no segments follow.</summary>
    public const int LayerFull = 64;

    // Cell header flags.
    public const int CellSample4 = 1;
    public const int CellSample8 = 2;
    public const int CellUniform = 4;
    /// <summary>Set on a cell that carries layers; a header without it is an empty cell.</summary>
    public const int CellContent = 8;

    // Segment kinds.
    public const int SegLine = 0;
    public const int SegQuad = 1;
    /// <summary>Crossing-only segment: contributes to winding, never to distance.</summary>
    public const int SegCrossing = 2;

    const float VertexEpsilon = 1e-6f;
    const int MaxSplitDepth = 16;
    const int MaxStepHeightsPerCell = 512;
    const int MaxCrossingCopies = 8;

    /// <summary>The right edge in cell-local units, included by the shader's crossing predicate.</summary>
    const float CorrectionX = 1f;

    /// <summary>Encodes an SVG document.</summary>
    public static RavgEncoding Encode(string svg, RavgSettings? settings = null)
        => Encode(NSVG.Parse(svg, "px", 96f), settings ?? new RavgSettings());

    /// <summary>Parses an SVG file and encodes it.</summary>
    public static RavgEncoding EncodeFile(string path, RavgSettings? settings = null)
        => Encode(NSVG.ParseFromFile(path, "px", 96f), settings ?? new RavgSettings());

    /// <summary>Encodes an already-parsed document.</summary>
    public static RavgEncoding Encode(NSVGimage image, RavgSettings settings)
    {
        if (settings.Cells < 1) throw new ArgumentOutOfRangeException(nameof(settings), "Cells must be positive.");
        if (settings.Overlap < 0f) throw new ArgumentOutOfRangeException(nameof(settings), "Overlap must not be negative.");

        float span = Mathf.Max(image.width, image.height);
        if (!(span > 0f) || !float.IsFinite(span))
            throw new InvalidOperationException("The SVG has no usable extent (no viewBox and no width/height).");

        var ramps = new List<byte[]>();
        List<Layer> layers = BuildLayers(image, span, ramps, settings);
        if (ramps.Count > 255)
            throw new InvalidOperationException($"The drawing uses {ramps.Count} gradients; the ramp texture holds 255.");

        var encoding = new RavgEncoding
        {
            Overlap = settings.Overlap,
            DomainX = image.width / span,
            DomainY = image.height / span,
            CellSize = 1f / settings.Cells,
            Ramp = new byte[RampWidth * ramps.Count * 4],
            RampRows = ramps.Count,
        };
        for (int r = 0; r < ramps.Count; r++) ramps[r].CopyTo(encoding.Ramp, r * RampWidth * 4);

        float cellSize = encoding.CellSize;
        encoding.CellsX = Mathf.Max(1, (int)MathF.Ceiling(encoding.DomainX / cellSize - 1e-5f));
        encoding.CellsY = Mathf.Max(1, (int)MathF.Ceiling(encoding.DomainY / cellSize - 1e-5f));
        encoding.Indirection = new byte[encoding.CellsX * encoding.CellsY * 4];

        Collect(layers, encoding, settings);

        var words = new List<float>(4096);
        for (int cy = 0; cy < encoding.CellsY; cy++)
        {
            for (int cx = 0; cx < encoding.CellsX; cx++)
            {
                int cell = cy * encoding.CellsX + cx;
                int start = words.Count;
                if (start > 0xFFFFFF)
                    throw new InvalidOperationException($"Cell stream exceeds the 24-bit indirection limit at ({cx},{cy}).");
                EncodeCell(layers, encoding, cx, cy, cell, words, settings);

                int i = cell * 4;
                encoding.Indirection[i] = (byte)start;
                encoding.Indirection[i + 1] = (byte)(start >> 8);
                encoding.Indirection[i + 2] = (byte)(start >> 16);
            }
        }

        encoding.WordCount = words.Count;
        encoding.StreamRows = Mathf.Max(1, (words.Count + StreamWidthWords - 1) / StreamWidthWords);
        if (encoding.StreamRows > MaxStreamRows)
            throw new InvalidOperationException(
                $"Cell stream needs {encoding.StreamRows} rows of {StreamWidthWords} words; the limit is {MaxStreamRows}. Raise Cells.");

        encoding.Stream = new byte[encoding.StreamRows * StreamWidthWords * 4];
        for (int i = 0; i < words.Count; i++)
            BitConverter.TryWriteBytes(encoding.Stream.AsSpan(i * 4, 4), words[i]);

        return encoding;
    }

    // ---------------------------------------------------------------- layers

    /// <summary>A layer's rendering state plus its path segments in geometry space.</summary>
    sealed class Layer
    {
        public int Flags;
        public Color Fill;              // premultiplied linear
        public Color Stroke;            // premultiplied linear
        public float HalfWidth;         // geometry units
        public GradientDesc? FillGradient;
        public GradientDesc? StrokeGradient;
        public readonly List<Seg> Segments = new();
        public List<int>?[] CellSegments = [];

        /// <summary>Constant fills with no stroke are the only layers that can be full-coverage cells.</summary>
        public bool IsSolidFill => (Flags & LayerFill) != 0 && (Flags & (LayerStroke | LayerFillGradient)) == 0;

        public bool IsOpaqueFill => FillGradient?.Opaque ?? Fill.A == 1f;
    }

    /// <summary>A stream-ready gradient: its ramp row and the user->gradient matrix.</summary>
    readonly struct GradientDesc
    {
        public readonly (Color Start, Color End)? LinearRamp;
        public readonly bool Opaque;
        public readonly int Type;    // 0 linear, 1 radial
        public readonly int RampRow;
        public readonly int Spread;  // 0 pad, 1 reflect, 2 repeat
        public readonly float M00, M10, M01, M11, TX, TY;

        public GradientDesc(int type, int rampRow, int spread, float[] xform, float span,
            List<(float Offset, Color Color)> stops)
        {
            LinearRamp = stops.Count == 2 && stops[0].Offset == 0f && stops[1].Offset == 1f
                ? (stops[0].Color, stops[1].Color) : null;
            Opaque = stops.TrueForAll(stop => stop.Color.A == 1f);
            Type = type;
            RampRow = rampRow;
            Spread = spread;
            // g = p/span, so the linear part scales and the translation does not.
            M00 = xform[0] * span;
            M10 = xform[1] * span;
            M01 = xform[2] * span;
            M11 = xform[3] * span;
            TX = xform[4];
            TY = xform[5];
        }
    }

    readonly struct Seg
    {
        public readonly int Kind;
        public readonly Vector2 A, B, C;

        public Seg(int kind, Vector2 a, Vector2 b, Vector2 c)
        {
            Kind = kind;
            A = a;
            B = b;
            C = c;
        }

        /// <summary>Where the segment ends (C for a quadratic, B otherwise).</summary>
        public Vector2 End => Kind == SegQuad ? C : B;
    }

    static List<Layer> BuildLayers(NSVGimage image, float span, List<byte[]> ramps, RavgSettings settings)
    {
        var layers = new List<Layer>();
        foreach (NSVGshape shape in image.shapes)
        {
            bool hasFill = IsPaint(shape.fill.type);
            bool hasStroke = IsPaint(shape.stroke.type) && shape.strokeWidth > VertexEpsilon;
            if (!hasFill && !hasStroke) continue;

            var layer = new Layer();
            float opacity = shape.opacity <= 0f ? 1f : shape.opacity;

            if (hasFill)
            {
                layer.Flags |= LayerFill;
                if (shape.fillRule == (sbyte)NSVGfillRule.NSVG_FILLRULE_EVENODD) layer.Flags |= LayerEvenOdd;
                if (shape.fill.gradient is { } fg)
                {
                    layer.Flags |= LayerFillGradient;
                    layer.FillGradient = Gradient(fg, shape.fill.type, span, opacity, ramps);
                }
                else
                {
                    layer.Fill = Premultiply(shape.fill.color, opacity);
                }
            }

            if (hasStroke)
            {
                layer.Flags |= LayerStroke;
                layer.HalfWidth = shape.strokeWidth * 0.5f / span;
                if (shape.stroke.gradient is { } sg)
                {
                    layer.Flags |= LayerStrokeGradient;
                    layer.StrokeGradient = Gradient(sg, shape.stroke.type, span, opacity, ramps);
                }
                else
                {
                    layer.Stroke = Premultiply(shape.stroke.color, opacity);
                }
            }

            foreach (NSVGpath path in shape.paths)
                AppendPath(layer, path, span, hasFill, settings);

            if (layer.Segments.Count == 0) continue;
            layers.Add(layer);
        }

        return layers;
    }

    static bool IsPaint(sbyte type) =>
        type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR
        || type == (sbyte)NSVGpaintType.NSVG_PAINT_LINEAR_GRADIENT
        || type == (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT;

    /// <summary>Converts one nanosvg path (cubics) into lines and quadratics in geometry space.</summary>
    static void AppendPath(Layer layer, NSVGpath path, float span, bool filled, RavgSettings settings)
    {
        int npts = path.npts;
        if (npts < 2) return;

        Vector2 Point(int i) => new(path.pts[i * 2] / span, path.pts[i * 2 + 1] / span);

        Vector2 start = Point(0);
        Vector2 previous = start;
        for (int i = 1; i + 2 < npts; i += 3)
        {
            Vector2 end = Point(i + 2);
            AppendCubic(layer, previous, Point(i), Point(i + 1), end, settings.CurveTolerance, 0);
            previous = end;
        }

        // A filled path is implicitly closed. A closed path already carries the closing point, so this
        // only fires for open paths — and as a crossing-only edge, so a fill+stroke shape's stroke
        // does not appear along the gap.
        if (filled && previous.DistanceTo(start) > VertexEpsilon)
            layer.Segments.Add(new Seg(SegCrossing, start, previous, Vector2.Zero));
    }

    /// <summary>Approximates one cubic by quadratics, splitting until the error is under tolerance.</summary>
    static void AppendCubic(Layer layer, Vector2 b0, Vector2 c1, Vector2 c2, Vector2 b3, float tolerance, int depth)
    {
        // Degree elevation of the approximating quadratic: control points (b0 + 2q)/3 and (2q + b3)/3.
        // Straight cubics — which is what nanosvg emits for every line — give exactly zero here.
        Vector2 q1 = 0.75f * (c1 + c2) - 0.25f * (b0 + b3);
        float error = Mathf.Max(
            (c1 - (b0 + 2f * q1) / 3f).Length(),
            (c2 - (2f * q1 + b3) / 3f).Length()) * 0.75f;

        if (error > tolerance && depth < MaxSplitDepth)
        {
            // de Casteljau at t = 1/2
            Vector2 a = (b0 + c1) * 0.5f;
            Vector2 b = (c1 + c2) * 0.5f;
            Vector2 c = (c2 + b3) * 0.5f;
            Vector2 d = (a + b) * 0.5f;
            Vector2 e = (b + c) * 0.5f;
            Vector2 f = (d + e) * 0.5f;
            AppendCubic(layer, b0, a, d, f, tolerance, depth + 1);
            AppendCubic(layer, f, e, c, b3, tolerance, depth + 1);
            return;
        }

        if (b3.DistanceTo(b0) <= VertexEpsilon) return;

        layer.Segments.Add(DistanceToChord(q1, b0, b3) < 1e-6f
            ? new Seg(SegLine, b0, b3, Vector2.Zero)
            : new Seg(SegQuad, b0, q1, b3));
    }

    static float DistanceToChord(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 d = b - a;
        float len2 = d.LengthSquared();
        if (len2 <= 1e-24f) return p.DistanceTo(a);
        float t = Mathf.Clamp((p - a).Dot(d) / len2, 0f, 1f);
        return p.DistanceTo(a + d * t);
    }

    /// <summary>nanosvg colour (0xAABBGGRR, sRGB) to premultiplied linear.</summary>
    static Color Premultiply(uint packed, float opacity)
    {
        float a = ((packed >> 24) & 0xFF) / 255f * opacity;
        Color linear = new Color(
            (packed & 0xFF) / 255f,
            ((packed >> 8) & 0xFF) / 255f,
            ((packed >> 16) & 0xFF) / 255f,
            1f).SrgbToLinear();
        return new Color(linear.R * a, linear.G * a, linear.B * a, a);
    }

    /// <remarks>
    /// The port's <c>xform</c> is already inverted, so it maps user space into gradient space: the
    /// linear gradient runs along +y (0 at the start point, 1 at the end) and the radial one is a unit
    /// circle. Verified against <c>nsvg__createGradient</c> / <c>nsvg__xformInverse</c> in NanoSvg.cs.
    /// </remarks>
    static GradientDesc Gradient(NSVGgradient gradient, sbyte paintType, float span, float opacity, List<byte[]> ramps)
    {
        var stops = new List<(float Offset, Color Color)>(gradient.nstops);
        for (int i = 0; i < gradient.nstops; i++)
            stops.Add((Mathf.Clamp(gradient.stops[i].offset, 0f, 1f), Premultiply(gradient.stops[i].color, opacity)));

        var xform = new float[6];
        for (int i = 0; i < 6; i++) xform[i] = gradient.xform[i];

        ramps.Add(BuildRampRow(stops));
        int type = paintType == (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT ? 1 : 0;
        return new GradientDesc(type, ramps.Count - 1, gradient.spread, xform, span, stops);
    }

    /// <summary>One 256-entry row of premultiplied linear colour, interpolated between the stops.</summary>
    static byte[] BuildRampRow(List<(float Offset, Color Color)> stops)
    {
        var row = new byte[RampWidth * 4];
        if (stops.Count == 0)
        {
            for (int i = 0; i < RampWidth; i++) row[i * 4 + 3] = 255;
            return row;
        }

        stops.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        for (int i = 0; i < RampWidth; i++)
        {
            Color c = SampleStops(stops, i / (RampWidth - 1f));
            row[i * 4] = Byte(c.R);
            row[i * 4 + 1] = Byte(c.G);
            row[i * 4 + 2] = Byte(c.B);
            row[i * 4 + 3] = Byte(c.A);
        }

        return row;
    }

    static Color SampleStops(List<(float Offset, Color Color)> stops, float t)
    {
        if (t <= stops[0].Offset) return stops[0].Color;
        for (int i = 1; i < stops.Count; i++)
        {
            if (t > stops[i].Offset) continue;
            float a = stops[i - 1].Offset, b = stops[i].Offset;
            if (b - a <= 1e-6f) return stops[i].Color;
            return stops[i - 1].Color.Lerp(stops[i].Color, (t - a) / (b - a));
        }

        return stops[^1].Color;
    }

    static byte Byte(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

    // -------------------------------------------------------------- collect

    /// <summary>
    /// Adds each segment to every cell whose extended rect its bounding box reaches, grown by half the
    /// stroke width so a stroke whose centreline is outside the cell but whose band reaches in is kept.
    /// </summary>
    static void Collect(List<Layer> layers, RavgEncoding encoding, RavgSettings settings)
    {
        float cellSize = encoding.CellSize;
        float margin = cellSize * settings.Overlap;
        float extent = cellSize + 2f * margin;

        foreach (Layer layer in layers)
        {
            layer.CellSegments = new List<int>?[encoding.CellsX * encoding.CellsY];
            float grow = margin + ((layer.Flags & LayerStroke) != 0 ? layer.HalfWidth : 0f);

            for (int s = 0; s < layer.Segments.Count; s++)
            {
                Seg seg = layer.Segments[s];
                Vector2 min = seg.A, max = seg.A;
                Include(ref min, ref max, seg.B);
                if (seg.Kind == SegQuad) Include(ref min, ref max, seg.C);
                min -= new Vector2(grow, grow);
                max += new Vector2(grow, grow);

                int cx0 = Mathf.Max(0, (int)MathF.Floor((min.X + margin) / cellSize) - 1);
                int cx1 = Mathf.Min(encoding.CellsX - 1, (int)MathF.Ceiling((max.X - margin) / cellSize));
                int cy0 = Mathf.Max(0, (int)MathF.Floor((min.Y + margin) / cellSize) - 1);
                int cy1 = Mathf.Min(encoding.CellsY - 1, (int)MathF.Ceiling((max.Y - margin) / cellSize));

                for (int cy = cy0; cy <= cy1; cy++)
                {
                    float oy = cy * cellSize - margin;
                    if (max.Y < oy || min.Y > oy + extent) continue;

                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        float ox = cx * cellSize - margin;
                        if (max.X < ox || min.X > ox + extent) continue;

                        int cell = cy * encoding.CellsX + cx;
                        List<int>? list = layer.CellSegments[cell];
                        if (list is null) layer.CellSegments[cell] = list = new List<int>();
                        list.Add(s);
                    }
                }
            }
        }
    }

    static void Include(ref Vector2 min, ref Vector2 max, Vector2 p)
    {
        min = new Vector2(Mathf.Min(min.X, p.X), Mathf.Min(min.Y, p.Y));
        max = new Vector2(Mathf.Max(max.X, p.X), Mathf.Max(max.Y, p.Y));
    }

    // ----------------------------------------------------------------- emit

    sealed class CellLayer
    {
        public Layer Layer = null!;
        public readonly List<Seg> Local = new();
        public bool Full;
    }

    static void EncodeCell(List<Layer> layers, RavgEncoding encoding, int cx, int cy, int cellIndex,
                           List<float> words, RavgSettings settings)
    {
        float cellSize = encoding.CellSize;
        float margin = cellSize * encoding.Overlap;
        float stride = cellSize + 2f * margin;
        var origin = new Vector2(cx * cellSize - margin, cy * cellSize - margin);
        float inv = 1f / stride;

        var emitted = new List<CellLayer>();
        foreach (Layer layer in layers)
        {
            List<int>? indices = layer.CellSegments[cellIndex];
            var entry = new CellLayer { Layer = layer };

            if (indices is not null)
            {
                foreach (int s in indices)
                {
                    Seg seg = layer.Segments[s];
                    entry.Local.Add(new Seg(seg.Kind,
                        (seg.A - origin) * inv,
                        (seg.B - origin) * inv,
                        seg.Kind == SegQuad ? (seg.C - origin) * inv : Vector2.Zero));
                }

                if ((layer.Flags & LayerFill) != 0)
                    BuildCorrections(layer, entry.Local, origin, inv, cx, cy);

                if (entry.Local.Count > MaxSegmentsPerLayer)
                    throw new InvalidOperationException(
                        $"{entry.Local.Count} segments in cell ({cx},{cy}); the limit is {MaxSegmentsPerLayer}. Raise Cells.");
            }
            else if ((layer.Flags & LayerFill) != 0 && InsideWholeCell(layer, origin, inv))
            {
                // Nothing of this layer reaches the cell, so every sample in it sees the same answer.
                entry.Full = true;
            }
            else
            {
                continue;
            }

            emitted.Add(entry);
        }

        if (emitted.Count == 0)
        {
            words.Add(0f);
            return;
        }

        if (emitted.Count > MaxLayersPerCell)
            throw new InvalidOperationException(
                $"{emitted.Count} layers in cell ({cx},{cy}); the limit is {MaxLayersPerCell}. Raise Cells.");

        // A cell with nothing but full-coverage constant fills is a single colour at any magnification.
        bool uniform = true;
        Color composite = default;
        foreach (CellLayer entry in emitted)
        {
            if (!entry.Full || !entry.Layer.IsSolidFill)
            {
                uniform = false;
                break;
            }

            Color src = entry.Layer.Fill;
            composite = new Color(
                src.R + composite.R * (1f - src.A),
                src.G + composite.G * (1f - src.A),
                src.B + composite.B * (1f - src.A),
                src.A + composite.A * (1f - src.A));
        }

        if (uniform)
        {
            words.Add(CellUniform);
            WriteColor(words, composite);
            return;
        }

        // Supersampling is adaptive: one sample where the cell is a constant, four in a cell with a
        // single plain layer, eight where layers or gradients interact.
        int samples = emitted.Count > 1 || (emitted[0].Layer.Flags & (LayerStroke | LayerFillGradient)) != 0
            ? 8
            : 4;
        samples = Mathf.Min(samples, settings.MaxSamples);
        int header = CellContent | (samples >= 8 ? CellSample8 : samples >= 4 ? CellSample4 : 0);
        words.Add(header);

        for (int i = 0; i < emitted.Count; i++)
        {
            CellLayer entry = emitted[i];
            Layer layer = entry.Layer;

            int flags = 0;
            if (i == emitted.Count - 1) flags |= LayerLast;
            if ((layer.Flags & LayerEvenOdd) != 0) flags |= LayerEvenOdd;
            if (entry.Full)
            {
                // Nothing of this layer reached the cell, so its stroke cannot reach it either (the
                // segment collection grows the bounds by half the width). Only the fill is written.
                flags |= LayerFill | LayerFull;
                if ((layer.Flags & LayerFillGradient) != 0) flags |= LayerFillGradient;
            }
            else
            {
                if ((layer.Flags & LayerFill) != 0) flags |= LayerFill;
                if ((layer.Flags & LayerStroke) != 0) flags |= LayerStroke;
                if ((layer.Flags & LayerFillGradient) != 0) flags |= LayerFillGradient;
                if ((layer.Flags & LayerStrokeGradient) != 0) flags |= LayerStrokeGradient;
            }

            words.Add(flags);
            words.Add(entry.Local.Count);

            if ((flags & LayerFill) != 0 && (flags & LayerFillGradient) == 0) WriteColor(words, layer.Fill);
            if ((flags & LayerStroke) != 0) words.Add(layer.HalfWidth);
            if ((flags & LayerStroke) != 0 && (flags & LayerStrokeGradient) == 0) WriteColor(words, layer.Stroke);
            if ((flags & LayerFillGradient) != 0) WriteGradient(words, layer.FillGradient!.Value);
            if ((flags & LayerStrokeGradient) != 0) WriteGradient(words, layer.StrokeGradient!.Value);

            foreach (Seg seg in entry.Local)
            {
                words.Add(seg.Kind);
                words.Add(seg.A.X); words.Add(seg.A.Y);
                words.Add(seg.B.X); words.Add(seg.B.Y);
                words.Add(seg.C.X); words.Add(seg.C.Y);
            }
        }

        // Terminator: the shader also stops after the layer marked Last.
        words.Add(0f);
    }

    static void WriteColor(List<float> words, Color c)
    {
        words.Add(c.R);
        words.Add(c.G);
        words.Add(c.B);
        words.Add(c.A);
    }

    static void WriteGradient(List<float> words, GradientDesc g)
    {
        words.Add(g.Type);
        words.Add(g.RampRow);
        words.Add(g.Spread);
        words.Add(g.M00); words.Add(g.M10); words.Add(g.M01); words.Add(g.M11);
        words.Add(g.TX); words.Add(g.TY);
    }

    /// <summary>
    /// Folds everything to the right of the extended cell into crossing-only verticals on the
    /// cell's right edge, so the shader's +x ray only has to consider the cell itself.
    ///
    /// The layer's winding number to the right of that edge is a step function of y. One block of
    /// verticals carries the value at the cell's top edge, and one more block is added at each height
    /// where the value changes, running down to the cell's bottom edge — so the sum at any scanline is
    /// the winding number there, and the shader only adds its own in-cell crossings.
    /// </summary>
    static void BuildCorrections(Layer layer, List<Seg> local, Vector2 origin, float inv, int cx, int cy)
    {
        // Project each portion strictly right of x=1 onto the right edge. Its signed ray crossings equal
        // those of the vertical between its endpoint heights, even when the curve turns in y.
        // Shared path endpoints cancel; only actual boundary intersections survive. Keeping their
        // heights (rather than sampling C(y)) avoids false inside/outside bands at high magnification.
        var events = new List<(float Y, int Delta)>();
        foreach (Seg seg in layer.Segments)
            AddCorrectionEvents(ToLocal(seg, origin, inv), events);
        events.Sort(static (a, b) => a.Y.CompareTo(b.Y));

        int steps = 0;
        for (int i = 0; i < events.Count;)
        {
            float y = events[i].Y;
            int change = 0;
            do { change += events[i++].Delta; }
            while (i < events.Count && events[i].Y == y);
            if (change == 0 || y == 1f) continue;

            if (y > 0f && ++steps > MaxStepHeightsPerCell)
                throw new InvalidOperationException(
                    $"{steps} winding steps in cell ({cx},{cy}); the limit is {MaxStepHeightsPerCell}. Raise Cells.");
            if (Mathf.Abs(change) > MaxCrossingCopies)
                throw new InvalidOperationException(
                    $"Winding jump {change} at y={y:0.0000} in cell ({cx},{cy}); the limit is {MaxCrossingCopies}.");

            AddVerticals(local, change, y, 1f);
        }
    }

    static void AddCorrectionEvents(Seg q, List<(float Y, int Delta)> events)
    {
        if (q.A.X <= 1f && q.B.X <= 1f && (q.Kind != SegQuad || q.C.X <= 1f)) return;
        double ax = q.Kind == SegQuad ? q.A.X - 2.0 * q.B.X + q.C.X : 0.0;
        double bx = q.Kind == SegQuad ? 2.0 * ((double)q.B.X - q.A.X) : (double)q.B.X - q.A.X;
        double cx = q.A.X;
        Span<double> cuts = stackalloc double[4];
        int roots = EdgeRoots(ax, bx, cx - 1.0, cuts[1..3]);
        cuts[0] = 0.0;
        int count = 1;
        for (int i = 0; i < roots; i++)
        {
            double t = cuts[i + 1];
            if (t > 0.0 && t < 1.0) cuts[count++] = t;
        }
        cuts[count++] = 1.0;

        double Y(double t)
        {
            double it = 1.0 - t;
            return q.Kind == SegQuad
                ? it * it * q.A.Y + 2.0 * it * t * q.B.Y + t * t * q.C.Y
                : it * q.A.Y + t * q.B.Y;
        }

        for (int i = 1; i < count; i++)
        {
            double from = cuts[i - 1], to = cuts[i];
            if (from == to) continue;
            double mid = (from + to) * 0.5;
            // The shader owns x<=1; corrections carry only the complementary x>1 crossings.
            if ((ax * mid + bx) * mid + cx <= 1.0) continue;
            float y0 = Math.Clamp((float)Y(from), 0f, 1f);
            float y1 = Math.Clamp((float)Y(to), 0f, 1f);
            if (y0 == y1) continue;
            events.Add((y0, 1));
            events.Add((y1, -1));
        }
    }

    // Double intermediates keep nearly linear curves and two close intersections distinct.
    // A caller-owned span avoids allocating root arrays for every segment of every cell.
    static int EdgeRoots(double a, double b, double c, Span<double> roots)
    {
        if (a == 0.0)
        {
            if (b == 0.0) return 0;
            roots[0] = -c / b;
            return 1;
        }

        double disc = b * b - 4.0 * a * c;
        if (disc < 0.0) return 0;
        double root = Math.Sqrt(disc);
        double q = -0.5 * (b + Math.CopySign(root, b));
        if (q == 0.0)
        {
            roots[0] = -b / (2.0 * a);
            return 1;
        }
        double t0 = q / a, t1 = c / q;
        roots[0] = Math.Min(t0, t1);
        roots[1] = Math.Max(t0, t1);
        return disc == 0.0 ? 1 : 2;
    }

    static Seg ToLocal(Seg seg, Vector2 origin, float inv) => new(
        seg.Kind,
        (seg.A - origin) * inv,
        (seg.B - origin) * inv,
        seg.Kind == SegQuad ? (seg.C - origin) * inv : Vector2.Zero);

    /// <summary>
    /// Appends |count| verticals on the right edge, from y down to yEnd. The shader counts a
    /// crossing by its direction, so a negative count reverses the segment rather than being ignored.
    /// </summary>
    static void AddVerticals(List<Seg> local, int count, float y, float yEnd)
    {
        if (count == 0) return;
        Vector2 a = new(CorrectionX, y);
        Vector2 b = new(CorrectionX, yEnd);
        if (count < 0) (a, b) = (b, a);
        for (int i = 0; i < Mathf.Abs(count); i++)
            local.Add(new Seg(SegCrossing, a, b, Vector2.Zero));
    }

    /// <summary>True when the layer covers the whole extended cell, so no sample in it can see an edge.</summary>
    static bool InsideWholeCell(Layer layer, Vector2 origin, float inv)
    {
        bool Inside(float y)
        {
            int winding = WindingAt(layer.Segments, origin, inv, y);
            return (layer.Flags & LayerEvenOdd) != 0 ? (winding & 1) != 0 : winding != 0;
        }

        return Inside(1e-4f) && Inside(1f - 1e-4f);
    }

    // ------------------------------------------------------------ winding

    /// <summary>
    /// Signed +x ray crossings at local scanline y, counting only crossings to the right of the cell's
    /// right edge. The shader counts everything inside the cell, so the two are complementary.
    /// </summary>
    static int WindingAt(List<Seg> segments, Vector2 origin, float inv, float y)
    {
        int winding = 0;
        foreach (Seg seg in segments)
        {
            Seg q = ToLocal(seg, origin, inv);
            winding += q.Kind == SegQuad ? QuadWindingAt(q, y) : LineWindingAt(q.A, q.B, y);
        }

        return winding;
    }

    /// <summary>
    /// Half-open crossing test: a segment counts when the scanline touches its start but not its end.
    /// That is what keeps a shared vertex between two segments from counting twice, so a quadratic
    /// and the line after it agree at the junction.
    /// </summary>
    static int LineWindingAt(Vector2 a, Vector2 b, float y)
    {
        if ((a.Y <= y) == (b.Y <= y)) return 0;
        float t = (y - a.Y) / (b.Y - a.Y);
        float x = a.X + t * (b.X - a.X);
        if (x <= 1f) return 0;
        return b.Y > a.Y ? 1 : -1;
    }

    static int QuadWindingAt(Seg q, float y)
    {
        Span<float> roots = QuadraticRoots(q.A.Y - 2f * q.B.Y + q.C.Y, 2f * (q.B.Y - q.A.Y), q.A.Y - y);
        int winding = 0;
        foreach (float t in roots)
        {
            if (t < 0f || t >= 1f) continue;
            float it = 1f - t;
            float x = it * it * q.A.X + 2f * it * t * q.B.X + t * t * q.C.X;
            if (x <= 1f) continue;
            float dy = 2f * (it * (q.B.Y - q.A.Y) + t * (q.C.Y - q.B.Y));
            if (Mathf.Abs(dy) <= 1e-12f) continue;
            winding += dy > 0f ? 1 : -1;
        }

        return winding;
    }

    /// <summary>Roots of <c>a t² + b t + c</c>; near-zero a falls back to the linear root.</summary>
    static Span<float> QuadraticRoots(float a, float b, float c)
    {
        if (Mathf.Abs(a) < 1e-7f)
        {
            if (Mathf.Abs(b) < 1e-12f) return Span<float>.Empty;
            return new[] { -c / b };
        }

        float disc = b * b - 4f * a * c;
        if (disc < 0f) return Span<float>.Empty;
        float root = MathF.Sqrt(disc);
        return new[] { (-b - root) / (2f * a), (-b + root) / (2f * a) };
    }
}
