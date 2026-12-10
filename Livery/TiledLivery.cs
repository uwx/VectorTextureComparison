using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Godot;
using NanoSvgSharp;
using Remora.MSDFGen;
using Remora.MSDFGen.Graphics;
using NumericsVector2 = System.Numerics.Vector2;

namespace Livery;

/// <summary>Per-cell painter-ordered MSDF layers, baked once on the Godot main thread.</summary>
public sealed class TiledLivery
{
    public const int Grid = 4;
    public const int TilePixels = 32;
    public const int Gutter = 4;
    // Capacity per tile. Only occupied layers cost anything at runtime (the shader stops at the first empty
    // slot); this is just the ceiling the entry texture is sized for. A hand-drawn emblem can stack a dozen
    // shapes in one tile, so eight was too tight, and raising it costs only the unused entry texels.
    public const int MaxLayers = 32;
    public const int MaxPaints = 256;
    public const float PixelRange = 8f;
    private const int CellPixels = TilePixels + 2 * Gutter;
    private const int MaxTextureSize = 16384;

    public Texture2D Fields { get; }
    public Texture2D Entries { get; }
    public Texture2D Colours { get; }
    public Texture2D GradientParams { get; }
    public Texture2D GradientRamps { get; }
    public Texture2D Fallback { get; }
    public Texture2D? FallbackReflection { get; }
    public readonly record struct ReflectionMask(Color Color, float Tolerance, float Strength);
    public int AtlasColumns { get; }
    public int EntryCount { get; }
    /// <summary>The layers are disjoint masks of a partition, so the shader composites them differently.</summary>

    private TiledLivery(Texture2D fields, Texture2D entries, Texture2D colours, Texture2D gradientParams,
        Texture2D gradientRamps, Texture2D fallback, Texture2D? fallbackReflection, int entryCount, int atlasColumns)
    {
        Fields = fields;
        Entries = entries;
        Colours = colours;
        GradientParams = gradientParams;
        GradientRamps = gradientRamps;
        Fallback = fallback;
        FallbackReflection = fallbackReflection;
        EntryCount = entryCount;
        AtlasColumns = atlasColumns;
    }

    /// <param name="trapTexels">
    /// Grows every shape by this many field texels. Abutting shapes from a vectorizer meet along hairline
    /// gaps, and the distance field also erodes very acute tips; a fraction of a texel closes both.
    /// </param>
    /// <param name="backdropTrapTexels">
    /// Extra growth for an opaque full-canvas background. It lies under everything else, so growing it
    /// only fills gaps between the shapes painted over it and never changes the visible artwork.
    /// </param>
    /// <param name="smoothing">
    /// Smoothing radius in document units; 0 keeps the geometry exactly. Vectorizers trace raster pixels,
    /// so a traced edge is a staircase one source pixel tall that a distance field reproduces faithfully.
    /// A radius around one source pixel removes it. It also rounds sharp corners and thin tips of that size.
    /// </param>
    /// <param name="composeOpaque">
    /// Resolve fully opaque flat-colour fills into disjoint per-colour masks before baking (see
    /// <see cref="PaintComposition"/>). This removes the per-tile layer pressure and the paint-order
    /// question for traced artwork, and is skipped when the drawing does not qualify.
    /// </param>
    public static TiledLivery Bake(string svg, int resolution = Grid * TilePixels, float trapTexels = 0.3f,
        float backdropTrapTexels = 2f, float smoothing = 0f, bool composeOpaque = true,
        ReflectionMask[]? reflectionMasks = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(svg);
        if (resolution != 128 && resolution != 256 && resolution != 512 && resolution != 1024)
            throw new ArgumentOutOfRangeException(nameof(resolution), "Resolution must be 128, 256, 512, or 1024.");
        int grid = resolution / TilePixels;
        NSVGimage parsed = NSVG.Parse(svg, "px", 96f);

        // SVGs are scalable: stretch whatever the document declares to fill the tile grid, with
        // independent X and Y, so UV 0..1 covers the whole drawing exactly as a texture would.
        // A document matching the selected resolution is an identity transform.
        if (!(parsed.width > 0f) || !(parsed.height > 0f) ||
            !float.IsFinite(parsed.width) || !float.IsFinite(parsed.height))
            throw new InvalidOperationException("Tiled livery SVG has no usable width or height.");
        float scaleX = resolution / parsed.width;
        float scaleY = resolution / parsed.height;

        var painted = new List<NSVGshape>();
        foreach (NSVGshape shape in parsed.shapes)
        {
            if ((shape.flags & (byte)NSVGflags.NSVG_FLAGS_VISIBLE) == 0 || shape.opacity <= 0f)
                continue;
            if (shape.stroke.type != (sbyte)NSVGpaintType.NSVG_PAINT_NONE)
                throw new InvalidOperationException($"Tiled livery shape '{shape.id}' has an unsupported stroke.");
            if (shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_NONE)
                continue;
            if (shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR)
            {
                if ((shape.fill.color >> 24) == 0)
                    continue;
            }
            else if (shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_LINEAR_GRADIENT ||
                     shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT)
            {
                if (shape.fill.gradient is not NSVGgradient gradient || gradient.stops == null ||
                    gradient.nstops < 0 || gradient.nstops > gradient.stops.Length)
                    throw new InvalidOperationException($"Tiled livery shape '{shape.id}' has an invalid gradient.");
                if (gradient.spread < (sbyte)NSVGspreadType.NSVG_SPREAD_PAD ||
                    gradient.spread > (sbyte)NSVGspreadType.NSVG_SPREAD_REPEAT)
                    throw new InvalidOperationException($"Tiled livery shape '{shape.id}' has an unsupported gradient spread.");
            }
            else
                throw new InvalidOperationException($"Tiled livery shape '{shape.id}' has an unsupported fill.");
            painted.Add(shape);
        }

        // Bake from the original painter-ordered shapes, before opaque composition mutates their geometry.
        // Both raster textures must be filtered from the same supersamples.
        (byte[] Pixels, byte[] Reflection)? reflectionBake = reflectionMasks is { Length: > 0 }
            ? BakeReflection(painted, resolution, scaleX, scaleY, reflectionMasks) : null;

        // Resolve opaque flat-colour art into disjoint per-colour masks before any of the per-shape
        // preparation below: composition owns the geometry, so border extension, smoothing and winding
        // normalisation run once on the masks rather than once per source shape.
        List<NSVGshape>? composed = null;
        string? note = null;
        if (composeOpaque)
            composed = PaintComposition.Compose(painted, parsed.width, parsed.height, 1f / scaleX, out note);
        if (note is not null)
            GD.PushWarning(note);

        var shapes = new List<NSVGshape>();
        foreach (NSVGshape shape in composed ?? painted)
        {
            if (shape.fillRule != (sbyte)NSVGfillRule.NSVG_FILLRULE_NONZERO)
                throw new InvalidOperationException($"Tiled livery shape '{shape.id}' uses an unsupported even-odd fill rule.");
            // Collinear closed contours enclose no area, but their pseudo-distances can
            // otherwise contaminate the MSDF arbitrarily far beyond the retraced line.
            shape.paths.RemoveAll(IsCollinear);
            if (shape.paths.Count == 0)
                continue;
            shapes.Add(NormalizeOrientation(SmoothShape(
                ExtendBorders(shape, parsed.width, parsed.height, resolution / parsed.width, resolution / parsed.height),
                smoothing)));
        }

        var cells = new List<int>[grid * grid];
        int count = 0;
        for (int y = 0; y < grid; y++)
        for (int x = 0; x < grid; x++)
        {
            var layers = new List<int>();
            cells[y * grid + x] = layers;
            float left = x * TilePixels - Gutter;
            float top = y * TilePixels - Gutter;
            float right = (x + 1) * TilePixels + Gutter;
            float bottom = (y + 1) * TilePixels + Gutter;
            for (int i = 0; i < shapes.Count; i++)
            {
                NSVGshape shape = shapes[i];
                // Bounds are in document units; map them into the selected art space.
                float shapeLeft = shape.bounds[0] * scaleX;
                float shapeRight = shape.bounds[2] * scaleX;
                float shapeTop = shape.bounds[1] * scaleY;
                float shapeBottom = shape.bounds[3] * scaleY;
                if (shapeRight < left || shapeLeft > right ||
                    shapeBottom < top || shapeTop > bottom)
                    continue;
                if (layers.Count == MaxLayers)
                    throw new InvalidOperationException(
                    $"Tiled livery tile ({x}, {y}) overlaps more than {MaxLayers} shapes. " +
                    "Simplify the artwork or use a raster texture; shapes remain separate to preserve paint order.");
                layers.Add(i);
                count++;
            }
        }

        if (shapes.Count > MaxPaints)
            throw new InvalidOperationException(
                $"Tiled livery supports at most {MaxPaints} visible shapes; this drawing has {shapes.Count}.");

        // Entries encode slot + 1 in two bytes; balance the atlas while respecting texture limits.
        if (count > ushort.MaxValue)
            throw new InvalidOperationException("Tiled livery has too many atlas entries for its 16-bit index.");
        int maxColumns = MaxTextureSize / CellPixels;
        int columns = Math.Min(maxColumns, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count))));
        int rows = Math.Max(1, (count + columns - 1) / columns);
        if (rows > MaxTextureSize / CellPixels)
            throw new InvalidOperationException("Tiled livery atlas exceeds the maximum texture dimensions.");
        int atlasWidth = columns * CellPixels;
        int atlasHeight = rows * CellPixels;
        var fieldBytes = new byte[checked(atlasWidth * atlasHeight * 3)];
        var entryBytes = new byte[grid * MaxLayers * grid * 4];
        var colourBytes = new byte[Math.Max(1, shapes.Count) * 4];
        var gradientParamBytes = new byte[Math.Max(1, shapes.Count) * 2 * 4 * sizeof(float)];
        var ramps = new List<byte[]>();
        var slots = new int[grid * grid, MaxLayers];
        int nextSlot = 0;
        for (int cell = 0; cell < cells.Length; cell++)
        for (int layer = 0; layer < cells[cell].Count; layer++)
        {
            int slot = nextSlot++;
            slots[cell, layer] = slot;
            int offset = ((cell / grid) * grid * MaxLayers + (cell % grid) * MaxLayers + layer) * 4;
            entryBytes[offset] = (byte)((slot + 1) & 255);
            entryBytes[offset + 1] = (byte)((slot + 1) >> 8);
            entryBytes[offset + 2] = (byte)cells[cell][layer];
            NSVGshape layerShape = shapes[cells[cell][layer]];
            // Byte 3 low bits: paint kind. Bit 2 marks an import-time composed mask, so the shader knows the
            // run's backdrop-then-cuts structure and can composite it exactly instead of with source-over.
            int paintKind = layerShape.fill.type switch
            {
                (sbyte)NSVGpaintType.NSVG_PAINT_LINEAR_GRADIENT => 1,
                (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT => 2,
                _ => 0
            };
            entryBytes[offset + 3] = (byte)(paintKind |
                (layerShape.id.StartsWith(PaintComposition.ComposedPrefix, StringComparison.Ordinal) ? 4 : 0));
        }

        bool hasBackdrop = false;
        for (int i = 0; i < shapes.Count; i++)
        {
            NSVGshape source = shapes[i];
            // A shape whose bounds span the whole document and that is opaque is the backdrop.
            bool backdrop = source.opacity >= 1f && source.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR &&
                (source.fill.color >> 24) == 255 &&
                source.bounds[0] <= parsed.width * 0.01f && source.bounds[1] <= parsed.height * 0.01f &&
                source.bounds[2] >= parsed.width * 0.99f && source.bounds[3] >= parsed.height * 0.99f;
            float trap = (backdrop ? trapTexels + backdropTrapTexels : trapTexels) / PixelRange;
            hasBackdrop |= backdrop;
            if (source.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_COLOR)
            {
                uint colour = source.fill.color;
                int colourOffset = i * 4;
                colourBytes[colourOffset] = LinearByte((byte)colour);
                colourBytes[colourOffset + 1] = LinearByte((byte)(colour >> 8));
                colourBytes[colourOffset + 2] = LinearByte((byte)(colour >> 16));
                colourBytes[colourOffset + 3] = Quantize((colour >> 24) / 255f * source.opacity);
            }
            else
            {
                NSVGgradient gradient = source.fill.gradient!.Value;
                // The shader evaluates gradients in UV (0..1), while nanosvg's xform maps the document's
                // own units into gradient space. Undo the stretch from document to UV space.
                int offset = i * 8 * sizeof(float);
                WriteFloat(gradientParamBytes, offset, gradient.xform[0] * resolution / scaleX);
                WriteFloat(gradientParamBytes, offset + sizeof(float), gradient.xform[1] * resolution / scaleX);
                WriteFloat(gradientParamBytes, offset + 2 * sizeof(float), gradient.xform[2] * resolution / scaleY);
                WriteFloat(gradientParamBytes, offset + 3 * sizeof(float), gradient.xform[3] * resolution / scaleY);
                WriteFloat(gradientParamBytes, offset + 4 * sizeof(float), gradient.xform[4]);
                WriteFloat(gradientParamBytes, offset + 5 * sizeof(float), gradient.xform[5]);
                WriteFloat(gradientParamBytes, offset + 6 * sizeof(float), gradient.spread);
                WriteFloat(gradientParamBytes, offset + 7 * sizeof(float), ramps.Count);
                ramps.Add(BuildRampRow(gradient, source.opacity));
            }

            Shape shape = MakeShape(source, new NumericsVector2(scaleX, scaleY));
            shape.Normalize();
            if (shape.Contours.Count == 0 || !shape.Validate())
                throw new InvalidOperationException($"Invalid contours in tiled livery shape '{source.id}'.");
            MSDF.EdgeColoringSimple(shape, 3.0, (ulong)(i + 1));

            // Generate every texel that will be copied, not just the paint bounds: a distant
            // contour's pseudo-distance can affect a channel even outside its bounding box.
            int fieldX0 = resolution, fieldY0 = resolution, fieldX1 = 0, fieldY1 = 0;
            for (int cell = 0; cell < cells.Length; cell++)
            {
                if (!cells[cell].Contains(i))
                    continue;
                int x = cell % grid * TilePixels;
                int y = cell / grid * TilePixels;
                // Unclamped: the gutter beyond the canvas edge is computed from the border-extended geometry.
                fieldX0 = Math.Min(fieldX0, x - Gutter);
                fieldY0 = Math.Min(fieldY0, y - Gutter);
                fieldX1 = Math.Max(fieldX1, x + TilePixels + Gutter);
                fieldY1 = Math.Max(fieldY1, y + TilePixels + Gutter);
            }
            if (fieldX1 <= fieldX0 || fieldY1 <= fieldY0)
                continue;
            int fieldW = fieldX1 - fieldX0;
            int fieldH = fieldY1 - fieldY0;
            var distance = new Pixmap<Color3>(fieldW, fieldH);
            // Only a single contour from a boolean-resolved mask has a known non-overlapping
            // boundary. All other shapes retain the overlap-aware contour combiner.
            bool nonOverlapping = shape.Contours.Count == 1 &&
                source.id.StartsWith(PaintComposition.ComposedPrefix, StringComparison.Ordinal);
            MSDF.GenerateMSDF(distance, shape, new System.Drawing.Rectangle(0, 0, fieldW, fieldH),
                PixelRange, NumericsVector2.One, new NumericsVector2(-fieldX0, -fieldY0), nonOverlapping);
            bool[] inside = NonzeroFill(source, scaleX, scaleY, fieldX0, fieldY0, fieldW, fieldH);
            for (int cell = 0; cell < cells.Length; cell++)
            for (int layer = 0; layer < cells[cell].Count; layer++)
            {
                if (cells[cell][layer] != i)
                    continue;
                int slot = slots[cell, layer];
                int destX = slot % columns * CellPixels;
                int destY = slot / columns * CellPixels;
                int originX = cell % grid * TilePixels;
                int originY = cell / grid * TilePixels;
                for (int y = 0; y < CellPixels; y++)
                for (int x = 0; x < CellPixels; x++)
                {
                    int sampleX = Math.Clamp(originX + x - Gutter - fieldX0, 0, fieldW - 1);
                    int sampleY = Math.Clamp(originY + y - Gutter - fieldY0, 0, fieldH - 1);
                    Color3 sample = distance[sampleX, sampleY];
                    float median = MathF.Max(MathF.Min(sample.R, sample.G),
                        MathF.Min(MathF.Max(sample.R, sample.G), sample.B));
                    bool flip = (median > 0.5f) != inside[sampleY * fieldW + sampleX];
                    int offset = ((destY + y) * atlasWidth + destX + x) * 3;
                    fieldBytes[offset] = Quantize((flip ? 1f - sample.R : sample.R) + trap);
                    fieldBytes[offset + 1] = Quantize((flip ? 1f - sample.G : sample.G) + trap);
                    fieldBytes[offset + 2] = Quantize((flip ? 1f - sample.B : sample.B) + trap);
                }
            }
        }

        using var fieldImage = Image.CreateFromData(atlasWidth, atlasHeight, false, Image.Format.Rgb8, fieldBytes);
        using var entryImage = Image.CreateFromData(grid * MaxLayers, grid, false, Image.Format.Rgba8, entryBytes);
        using var colourImage = Image.CreateFromData(Math.Max(1, shapes.Count), 1, false, Image.Format.Rgba8, colourBytes);
        int rampHeight = Math.Max(1, ramps.Count);
        var rampBytes = new byte[256 * 4 * rampHeight];
        for (int i = 0; i < ramps.Count; i++)
            Buffer.BlockCopy(ramps[i], 0, rampBytes, i * 256 * 4, 256 * 4);
        using var gradientParamImage = Image.CreateFromData(2, Math.Max(1, shapes.Count), false,
            Image.Format.Rgbaf, gradientParamBytes);
        using var gradientRampImage = Image.CreateFromData(256, rampHeight, false, Image.Format.Rgba8, rampBytes);
        byte[] pixels;
        if (reflectionBake is { } baked)
            pixels = baked.Pixels;
        else
        {
            // Godot rasterizes uniformly, then the image is fitted to the square UV domain.
            using var fitted = new Image();
            using (var svgImage = new Image())
            {
                Error loadError = svgImage.LoadSvgFromString(svg, scaleX);
                if (loadError != Error.Ok)
                    throw new InvalidOperationException($"Cannot rasterize tiled livery SVG: {loadError}.");
                svgImage.Convert(Image.Format.Rgba8);
                fitted.CopyFrom(svgImage);
            }
            if (fitted.GetWidth() != resolution || fitted.GetHeight() != resolution)
                fitted.Resize(resolution, resolution, Image.Interpolation.Bilinear);
            pixels = fitted.GetData();
            for (int p = 0; p < pixels.Length; p += 4)
            {
                float alpha = hasBackdrop ? 1f : pixels[p + 3] / 255f;
                if (hasBackdrop) pixels[p + 3] = 255;
                pixels[p] = Quantize(SrgbToLinear(pixels[p] / 255f) * alpha);
                pixels[p + 1] = Quantize(SrgbToLinear(pixels[p + 1] / 255f) * alpha);
                pixels[p + 2] = Quantize(SrgbToLinear(pixels[p + 2] / 255f) * alpha);
            }
        }
        using var fallbackImage = Image.CreateFromData(resolution, resolution, false, Image.Format.Rgba8, pixels);
        Error error = fallbackImage.GenerateMipmaps();
        if (error != Error.Ok)
            throw new InvalidOperationException($"Cannot generate tiled livery raster mipmaps: {error}.");
        Texture2D? fallbackReflection = null;
        if (reflectionBake is { } reflectionData)
        {
            using var image = Image.CreateFromData(resolution, resolution, false, Image.Format.Rgba8, reflectionData.Reflection);
            error = image.GenerateMipmaps();
            if (error != Error.Ok)
                throw new InvalidOperationException($"Cannot generate tiled livery reflection mipmaps: {error}.");
            fallbackReflection = ImageTexture.CreateFromImage(image);
        }
        return new TiledLivery(ImageTexture.CreateFromImage(fieldImage), ImageTexture.CreateFromImage(entryImage),
            ImageTexture.CreateFromImage(colourImage), ImageTexture.CreateFromImage(gradientParamImage),
            ImageTexture.CreateFromImage(gradientRampImage), ImageTexture.CreateFromImage(fallbackImage),
            fallbackReflection, count, columns);
    }

    public TiledMsdfMaterial CreateMaterial(Texture2D? reflectionTexture = null)
    {
        Shader shader = GD.Load<Shader>(TiledMsdfMaterial.ShaderPath)
            ?? throw new InvalidOperationException($"Could not load tiled livery shader {TiledMsdfMaterial.ShaderPath}.");
        var material = new TiledMsdfMaterial { Shader = shader };
        material.SetShaderParameter("fields", Fields);
        material.SetShaderParameter("entries", Entries);
        material.SetShaderParameter("colours", Colours);
        material.SetShaderParameter("gradient_params", GradientParams);
        material.SetShaderParameter("gradient_ramps", GradientRamps);
        material.SetShaderParameter("fallback_tex", Fallback);
        if (FallbackReflection != null)
            material.SetShaderParameter("fallback_reflection", FallbackReflection);
        if (reflectionTexture != null)
            material.SetShaderParameter("reflection_tex", reflectionTexture);
        material.SetShaderParameter("atlas_columns", AtlasColumns);
        return material;
    }

    // Composite original paints at subpixel sample positions before resolving either texture.
    // Bounded strips and shape bounds keep dense traced drawings practical.
    private static (byte[] Pixels, byte[] Reflection) BakeReflection(
        List<NSVGshape> shapes, int resolution, float scaleX, float scaleY, ReflectionMask[] masks)
    {
        const int samples = 4;
        const int stripRows = 16;
        int width = resolution * samples;
        var pixels = new byte[resolution * resolution * 4];
        var reflection = new byte[pixels.Length];
        var targets = new ReflectionMask[masks.Length];
        for (int i = 0; i < masks.Length; i++)
            targets[i] = masks[i] with { Color = masks[i].Color.SrgbToLinear() };
        var ramps = new byte[]?[shapes.Count];
        for (int i = 0; i < shapes.Count; i++)
            if (shapes[i].fill.gradient is NSVGgradient gradient)
                ramps[i] = BuildRampRow(gradient, shapes[i].opacity);

        for (int row = 0; row < resolution; row += stripRows)
        {
            int rows = Math.Min(stripRows, resolution - row);
            int height = rows * samples;
            var colors = new Color[width * height];
            var reflected = new Color[colors.Length];
            for (int i = 0; i < shapes.Count; i++)
            {
                NSVGshape shape = shapes[i];
                int x0 = Math.Clamp((int)Math.Floor(shape.bounds[0] * scaleX * samples), 0, width);
                int x1 = Math.Clamp((int)Math.Ceiling(shape.bounds[2] * scaleX * samples), 0, width);
                int y0 = Math.Clamp((int)Math.Floor(shape.bounds[1] * scaleY * samples) - row * samples, 0, height);
                int y1 = Math.Clamp((int)Math.Ceiling(shape.bounds[3] * scaleY * samples) - row * samples, 0, height);
                if (x1 <= x0 || y1 <= y0) continue;
                bool[] inside = NonzeroFill(shape, scaleX * samples, scaleY * samples,
                    x0, row * samples + y0, x1 - x0, y1 - y0);
                for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    if (!inside[(y - y0) * (x1 - x0) + x - x0]) continue;
                    Color source = RasterPaint(shape, ramps[i], (x + 0.5f) / (scaleX * samples),
                        (row * samples + y + 0.5f) / (scaleY * samples));
                    if (source.A <= 0f) continue;
                    float amount = 0f;
                    float r = source.R / source.A, g = source.G / source.A, b = source.B / source.A;
                    foreach (ReflectionMask mask in targets)
                    {
                        float dr = r - mask.Color.R, dg = g - mask.Color.G, db = b - mask.Color.B;
                        float distance = MathF.Sqrt(dr * dr + dg * dg + db * db);
                        float t = Math.Clamp((distance - mask.Tolerance * 0.5f) / (mask.Tolerance * 0.5f), 0f, 1f);
                        amount = Math.Max(amount, mask.Strength * (1f - t * t * (3f - 2f * t)));
                    }
                    int index = y * width + x;
                    float remaining = 1f - source.A;
                    colors[index] = source + colors[index] * remaining;
                    reflected[index] = source * amount + reflected[index] * remaining;
                }
            }
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < resolution; x++)
            {
                Color sum = new(0, 0, 0, 0), sumReflection = new(0, 0, 0, 0);
                for (int sy = 0; sy < samples; sy++)
                for (int sx = 0; sx < samples; sx++)
                {
                    int index = (y * samples + sy) * width + x * samples + sx;
                    sum += colors[index];
                    sumReflection += reflected[index];
                }
                int dest = ((row + y) * resolution + x) * 4;
                Store(pixels, dest, sum * (1f / (samples * samples)));
                Store(reflection, dest, sumReflection * (1f / (samples * samples)));
            }
        }
        return (pixels, reflection);

        static void Store(byte[] data, int offset, Color color)
        {
            data[offset] = Quantize(color.R);
            data[offset + 1] = Quantize(color.G);
            data[offset + 2] = Quantize(color.B);
            data[offset + 3] = Quantize(color.A);
        }
    }

    // Matches the vector shader's linear, premultiplied 256-entry gradient ramp.
    private static Color RasterPaint(NSVGshape shape, byte[]? ramp, float x, float y)
    {
        if (ramp == null)
        {
            uint c = shape.fill.color;
            float alpha = Quantize((c >> 24) / 255f * shape.opacity) / 255f;
            return new Color(LinearByte((byte)c) / 255f * alpha, LinearByte((byte)(c >> 8)) / 255f * alpha,
                LinearByte((byte)(c >> 16)) / 255f * alpha, alpha);
        }
        NSVGgradient gradient = shape.fill.gradient!.Value;
        float gx = gradient.xform[0] * x + gradient.xform[2] * y + gradient.xform[4];
        float gy = gradient.xform[1] * x + gradient.xform[3] * y + gradient.xform[5];
        float t = shape.fill.type == (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT
            ? MathF.Sqrt(gx * gx + gy * gy) : gy;
        if (gradient.spread == (sbyte)NSVGspreadType.NSVG_SPREAD_REPEAT)
            t -= MathF.Floor(t);
        else if (gradient.spread == (sbyte)NSVGspreadType.NSVG_SPREAD_REFLECT)
        {
            t = t * 0.5f - MathF.Floor(t * 0.5f);
            t = t <= 0.5f ? t * 2f : 2f - t * 2f;
        }
        else t = Math.Clamp(t, 0f, 1f);
        float position = t * 255f;
        int a = (int)position, b = Math.Min(a + 1, 255);
        float f = position - a;
        Color first = new(ramp[a * 4] / 255f, ramp[a * 4 + 1] / 255f, ramp[a * 4 + 2] / 255f, ramp[a * 4 + 3] / 255f);
        Color second = new(ramp[b * 4] / 255f, ramp[b * 4 + 1] / 255f, ramp[b * 4 + 2] / 255f, ramp[b * 4 + 3] / 255f);
        return first.Lerp(second, f);
    }

    private readonly record struct ScanCrossing(double X, int Direction);

    // Split cubics at y extrema, then intersect monotone pieces with texel-centre
    // scanlines. Half-open y intervals count shared vertices exactly once.
    private static bool[] NonzeroFill(NSVGshape shape, float scaleX, float scaleY,
        int x0, int y0, int width, int height)
    {
        var rows = new List<ScanCrossing>?[height];
        foreach (NSVGpath path in shape.paths)
        {
            for (int p = 0; p + 3 < path.npts; p += 3)
            {
                int k = p * 2;
                AddCubic(path.pts[k], path.pts[k + 1], path.pts[k + 2], path.pts[k + 3],
                    path.pts[k + 4], path.pts[k + 5], path.pts[k + 6], path.pts[k + 7]);
            }
            if (path.npts > 0)
            {
                int last = 2 * (path.npts - 1);
                double ax = path.pts[last], ay = path.pts[last + 1];
                double bx = path.pts[0], by = path.pts[1];
                AddCubic(ax, ay, (2 * ax + bx) / 3, (2 * ay + by) / 3,
                    (ax + 2 * bx) / 3, (ay + 2 * by) / 3, bx, by);
            }
        }

        var result = new bool[checked(width * height)];
        for (int y = 0; y < height; y++)
        {
            List<ScanCrossing>? crossings = rows[y];
            if (crossings == null) continue;
            crossings.Sort((a, b) => a.X.CompareTo(b.X));
            int winding = 0, index = 0;
            for (int x = 0; x < width; x++)
            {
                double sampleX = (x0 + x + 0.5) / scaleX;
                while (index < crossings.Count && crossings[index].X <= sampleX)
                    winding += crossings[index++].Direction;
                result[y * width + x] = shape.fillRule == (sbyte)NSVGfillRule.NSVG_FILLRULE_EVENODD
                    ? (winding & 1) != 0 : winding != 0;
            }
        }
        return result;

        void AddCubic(double xA, double yA, double xB, double yB,
            double xC, double yC, double xD, double yD)
        {
            double a = -yA + 3 * yB - 3 * yC + yD;
            double b = 2 * (yA - 2 * yB + yC);
            double c = yB - yA;
            Span<double> cuts = stackalloc double[4];
            int count = 0;
            cuts[count++] = 0;
            if (a == 0)
            {
                if (b != 0)
                {
                    double t = -c / b;
                    if (t > 0 && t < 1) cuts[count++] = t;
                }
            }
            else
            {
                double discriminant = b * b - 4 * a * c;
                if (discriminant >= 0)
                {
                    double root = Math.Sqrt(discriminant);
                    double t = (-b - root) / (2 * a);
                    if (t > 0 && t < 1) cuts[count++] = t;
                    t = (-b + root) / (2 * a);
                    if (t > 0 && t < 1) cuts[count++] = t;
                }
            }
            cuts[count++] = 1;
            if (count == 4 && cuts[1] > cuts[2])
                (cuts[1], cuts[2]) = (cuts[2], cuts[1]);
            for (int part = 0; part + 1 < count; part++)
            {
                double t0 = cuts[part], t1 = cuts[part + 1];
                double ya = Cubic(yA, yB, yC, yD, t0);
                double yb = Cubic(yA, yB, yC, yD, t1);
                if (ya == yb) continue;
                bool upward = yb > ya;
                double low = Math.Min(ya, yb), high = Math.Max(ya, yb);
                int first = Math.Max(0, (int)Math.Ceiling(low * scaleY - y0 - 0.5));
                int end = Math.Min(height, (int)Math.Ceiling(high * scaleY - y0 - 0.5));
                for (int row = first; row < end; row++)
                {
                    double target = (y0 + row + 0.5) / scaleY;
                    double left = t0, right = t1;
                    for (int iteration = 0; iteration < 45; iteration++)
                    {
                        double middle = (left + right) * 0.5;
                        if ((Cubic(yA, yB, yC, yD, middle) < target) == upward)
                            left = middle;
                        else
                            right = middle;
                    }
                    double x = Cubic(xA, xB, xC, xD, (left + right) * 0.5);
                    (rows[row] ??= new List<ScanCrossing>()).Add(new ScanCrossing(x, upward ? 1 : -1));
                }
            }
        }
    }

    // A contour that runs along the canvas edge makes the edge look like a shape boundary to the distance
    // field, so coverage falls to half at the border and repeated or magnified art shows a seam and holes where
    // shapes meet it. Each run of segments lying exactly on the border is replaced by a detour outwards, so
    // shapes continue past the canvas (the gutter holds real distances) and the border is no longer an edge.
    private static NSVGshape ExtendBorders(NSVGshape shape, float width, float height, float scaleX, float scaleY)
    {
        const float Epsilon = 0.01f;
        double marginX = (Gutter + 2) / scaleX, marginY = (Gutter + 2) / scaleY;
        for (int i = 0; i < shape.paths.Count; i++)
        {
            NSVGpath path = shape.paths[i];
            int segments = (path.npts - 1) / 3;
            if (segments < 1)
                continue;

            // Bit 1 = left, 2 = right, 4 = top, 8 = bottom, for the sides a point lies on.
            int Sides(int p)
            {
                float x = path.pts[2 * p], y = path.pts[2 * p + 1];
                return (Math.Abs(x) <= Epsilon ? 1 : 0) | (Math.Abs(x - width) <= Epsilon ? 2 : 0) |
                       (Math.Abs(y) <= Epsilon ? 4 : 0) | (Math.Abs(y - height) <= Epsilon ? 8 : 0);
            }
            bool OnBorder(int s) => (Sides(3 * s) & Sides(3 * s + 1) & Sides(3 * s + 2) & Sides(3 * s + 3)) != 0;
            (double X, double Y) Out(int p)
            {
                int sides = Sides(p);
                return (path.pts[2 * p] + ((sides & 1) != 0 ? -marginX : 0) + ((sides & 2) != 0 ? marginX : 0),
                    path.pts[2 * p + 1] + ((sides & 4) != 0 ? -marginY : 0) + ((sides & 8) != 0 ? marginY : 0));
            }

            var border = new bool[segments];
            int first = -1;
            for (int s = 0; s < segments; s++)
            {
                border[s] = OnBorder(s);
                if (!border[s] && first < 0)
                    first = s;
            }
            if (first < 0)
            {
                // The whole contour lies on the border (a shape that fills the canvas): it becomes the
                // extended outline.
                var outline = new (double X, double Y)[segments];
                for (int s = 0; s < segments; s++)
                    outline[s] = Out(3 * s);
                var ring = new List<float> { (float)outline[0].X, (float)outline[0].Y };
                for (int s = 0; s < segments; s++)
                {
                    var a = outline[s];
                    var b = outline[(s + 1) % segments];
                    ring.Add((float)(a.X + (b.X - a.X) / 3)); ring.Add((float)(a.Y + (b.Y - a.Y) / 3));
                    ring.Add((float)(a.X + 2 * (b.X - a.X) / 3)); ring.Add((float)(a.Y + 2 * (b.Y - a.Y) / 3));
                    ring.Add((float)b.X); ring.Add((float)b.Y);
                }
                path.pts = ring.ToArray();
                path.npts = ring.Count / 2;
                path.closed = 1;
                shape.paths[i] = path;
                continue;
            }
            if (Array.IndexOf(border, true) < 0)
                continue;

            var points = new List<float> { path.pts[6 * first], path.pts[6 * first + 1] };
            void Line(double ax, double ay, double bx, double by)
            {
                points.Add((float)(ax + (bx - ax) / 3)); points.Add((float)(ay + (by - ay) / 3));
                points.Add((float)(ax + 2 * (bx - ax) / 3)); points.Add((float)(ay + 2 * (by - ay) / 3));
                points.Add((float)bx); points.Add((float)by);
            }
            for (int j = 0; j < segments; j++)
            {
                int s = (first + j) % segments;
                if (!border[s])
                {
                    for (int k = 2; k < 8; k++)
                        points.Add(path.pts[6 * s + k]);
                    continue;
                }

                // A run of border segments: leave the contour at its first vertex, travel outside along the
                // extended vertices, and return at the last.
                int end = j;
                while (end + 1 < segments && border[(first + end + 1) % segments])
                    end++;
                int startVertex = 3 * s;
                int endVertex = 3 * ((first + end) % segments) + 3;
                (double X, double Y) previous = (path.pts[2 * startVertex], path.pts[2 * startVertex + 1]);
                for (int v = j; v <= end; v++)
                {
                    var outside = Out(3 * ((first + v) % segments));
                    Line(previous.X, previous.Y, outside.X, outside.Y);
                    previous = outside;
                }
                var last = Out(endVertex);
                Line(previous.X, previous.Y, last.X, last.Y);
                Line(last.X, last.Y, path.pts[2 * endVertex], path.pts[2 * endVertex + 1]);
                j = end;
            }

            path.pts = points.ToArray();
            path.npts = points.Count / 2;
            path.closed = 1;
            shape.paths[i] = path;
        }
        return shape;
    }

    // Low-pass filters every contour. Each closed path is flattened, resampled at even spacing and
    // averaged with its neighbours; sampling at half the radius and repeating 2*(radius/spacing)^2 times
    // gives a Gaussian of about that radius. The result replaces the paths, so the distance field and the
    // winding test both see the same smoothed geometry.
    private static NSVGshape SmoothShape(NSVGshape shape, float smoothing)
    {
        if (!(smoothing > 0f))
            return shape;
        double spacing = Math.Max(0.25, smoothing * 0.5);
        int steps = (int)Math.Ceiling(2 * (smoothing / spacing) * (smoothing / spacing));
        for (int i = 0; i < shape.paths.Count; i++)
        {
            NSVGpath path = shape.paths[i];
            double[]? loop = ResampleClosed(path, spacing);
            if (loop == null)
                continue;
            int count = loop.Length / 2;
            var next = new double[loop.Length];
            for (int step = 0; step < steps; step++)
            {
                for (int k = 0; k < count; k++)
                {
                    int before = (k + count - 1) % count, after = (k + 1) % count;
                    next[2 * k] = 0.25 * loop[2 * before] + 0.5 * loop[2 * k] + 0.25 * loop[2 * after];
                    next[2 * k + 1] = 0.25 * loop[2 * before + 1] + 0.5 * loop[2 * k + 1] + 0.25 * loop[2 * after + 1];
                }
                (loop, next) = (next, loop);
            }

            // Fit the filtered samples, not their chords: a long smooth arc needs few cubic spans.
            // The error budget stays at 5% of the smoothing radius; it is not relaxed for speed.
            double tolerance = Math.Max(1e-3, smoothing * 0.05);
            float[] fitted = FitCubics(loop, tolerance);
            path.pts = fitted;
            path.npts = fitted.Length / 2;
            path.closed = 1;
            shape.paths[i] = path;
        }
        return shape;
    }

    // Flattens a path to a polyline and resamples it at even arc length. Contours too short to hold a
    // meaningful loop are left alone (null).
    private static double[]? ResampleClosed(NSVGpath path, double spacing)
    {
        var flat = new List<(double X, double Y)> { (path.pts[0], path.pts[1]) };
        for (int p = 0; p + 3 < path.npts; p += 3)
        {
            int k = p * 2;
            double chord = Math.Abs(path.pts[k + 6] - path.pts[k]) + Math.Abs(path.pts[k + 7] - path.pts[k + 1]);
            double hull = Math.Abs(path.pts[k + 2] - path.pts[k]) + Math.Abs(path.pts[k + 3] - path.pts[k + 1]) +
                Math.Abs(path.pts[k + 4] - path.pts[k + 2]) + Math.Abs(path.pts[k + 5] - path.pts[k + 3]) +
                Math.Abs(path.pts[k + 6] - path.pts[k + 4]) + Math.Abs(path.pts[k + 7] - path.pts[k + 5]);
            int pieces = Math.Clamp((int)Math.Ceiling(Math.Max(chord, hull) / (spacing * 0.5)), 1, 64);
            for (int piece = 1; piece <= pieces; piece++)
            {
                double t = (double)piece / pieces;
                flat.Add((Cubic(path.pts[k], path.pts[k + 2], path.pts[k + 4], path.pts[k + 6], t),
                    Cubic(path.pts[k + 1], path.pts[k + 3], path.pts[k + 5], path.pts[k + 7], t)));
            }
        }
        if (flat.Count > 1 && flat[^1] == flat[0])
            flat.RemoveAt(flat.Count - 1);

        double length = 0;
        for (int k = 0; k < flat.Count; k++)
        {
            var a = flat[k];
            var b = flat[(k + 1) % flat.Count];
            length += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        }
        int samples = (int)Math.Round(length / spacing);
        if (samples < 8)
            return null;

        var result = new double[2 * samples];
        double target = length / samples;
        int segment = 0;
        double segmentStart = 0;
        for (int s = 0; s < samples; s++)
        {
            double at = s * target;
            while (true)
            {
                var a = flat[segment];
                var b = flat[(segment + 1) % flat.Count];
                double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                if (at <= segmentStart + len || segment == flat.Count - 1)
                {
                    double f = len > 0 ? Math.Clamp((at - segmentStart) / len, 0, 1) : 0;
                    result[2 * s] = a.X + (b.X - a.X) * f;
                    result[2 * s + 1] = a.Y + (b.Y - a.Y) * f;
                    break;
                }
                segmentStart += len;
                segment++;
            }
        }
        return result;
    }

    // Least-squares cubic fit with shared endpoint tangents. Split at the worst sample until the
    // emitted curve (not its chord) meets the error budget. Every interval, including single-sample
    // spans and the closing interval, must emit exactly one c1/c2/end triple.
    private static float[] FitCubics(double[] loop, double tolerance)
    {
        int count = loop.Length / 2;
        var lengths = new double[count + 1];
        for (int k = 0; k < count; k++)
        {
            var a = Point(k);
            var b = Point(k + 1);
            lengths[k + 1] = lengths[k] + Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        }
        var points = new List<float> { (float)loop[0], (float)loop[1] };
        // A closed curve has a zero-length chord. Seed four open spans instead.
        for (int part = 0; part < 4; part++)
            FitSpan(part * count / 4, (part + 1) * count / 4, 0);
        return points.ToArray();

        (double X, double Y) Point(int k) => (loop[2 * (k % count)], loop[2 * (k % count) + 1]);

        (double X, double Y) Tangent(int k, double dx, double dy)
        {
            var before = Point((k + count - 1) % count);
            var after = Point(k + 1);
            double x = after.X - before.X, y = after.Y - before.Y;
            double length = Math.Sqrt(x * x + y * y);
            if (length <= 1e-12)
            {
                length = Math.Sqrt(dx * dx + dy * dy);
                return length > 1e-12 ? (dx / length, dy / length) : (0, 0);
            }
            return (x / length, y / length);
        }

        void FitSpan(int first, int last, int depth)
        {
            var a = Point(first);
            var b = Point(last);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double arc = lengths[last] - lengths[first];
            var start = Tangent(first, dx, dy);
            var end = Tangent(last, dx, dy);
            double c00 = 0, c01 = 0, c11 = 0, r0 = 0, r1 = 0;
            for (int k = first + 1; k < last; k++)
            {
                double t = arc > 0 ? (lengths[k] - lengths[first]) / arc : (double)(k - first) / (last - first);
                double u = 1 - t, b1 = 3 * u * u * t, b2 = 3 * u * t * t;
                var p = Point(k);
                double rx = p.X - (a.X * (u * u * u + b1) + b.X * (b2 + t * t * t));
                double ry = p.Y - (a.Y * (u * u * u + b1) + b.Y * (b2 + t * t * t));
                c00 += b1 * b1;
                c01 -= b1 * b2 * (start.X * end.X + start.Y * end.Y);
                c11 += b2 * b2;
                r0 += b1 * (start.X * rx + start.Y * ry);
                r1 -= b2 * (end.X * rx + end.Y * ry);
            }
            double determinant = c00 * c11 - c01 * c01;
            double alpha = arc / 3, beta = alpha;
            if (determinant > 1e-12 * c00 * c11)
            {
                alpha = (r0 * c11 - r1 * c01) / determinant;
                beta = (c00 * r1 - c01 * r0) / determinant;
                if (!(alpha > 0 && beta > 0) || alpha > arc || beta > arc)
                    alpha = beta = arc / 3;
            }
            double c1x = a.X + start.X * alpha, c1y = a.Y + start.Y * alpha;
            double c2x = b.X - end.X * beta, c2y = b.Y - end.Y * beta;
            if (last - first == 1)
            {
                // No interior samples constrain the handles. Preserve the final polyline interval.
                c1x = a.X + dx / 3; c1y = a.Y + dy / 3;
                c2x = a.X + 2 * dx / 3; c2y = a.Y + 2 * dy / 3;
            }
            double worst = tolerance * tolerance;
            int split = -1;
            for (int k = first + 1; k < last; k++)
            {
                double t = arc > 0 ? (lengths[k] - lengths[first]) / arc : (double)(k - first) / (last - first);
                var p = Point(k);
                double ex = Cubic(a.X, c1x, c2x, b.X, t) - p.X;
                double ey = Cubic(a.Y, c1y, c2y, b.Y, t) - p.Y;
                double error = ex * ex + ey * ey;
                if (error > worst)
                {
                    worst = error;
                    split = k;
                }
            }
            if (split >= 0)
            {
                if (depth >= 16)
                    split = (first + last) / 2;
                FitSpan(first, split, depth + 1);
                FitSpan(split, last, depth + 1);
                return;
            }
            points.Add((float)c1x); points.Add((float)c1y);
            points.Add((float)c2x); points.Add((float)c2y);
            points.Add((float)b.X); points.Add((float)b.Y);
        }
    }

    private static double Cubic(double a, double b, double c, double d, double t)
    {
        double u = 1 - t;
        return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
    }

    private static bool IsCollinear(NSVGpath path)
    {
        if (path.npts < 2)
            return true;
        double x = path.pts[0], y = path.pts[1];
        int second = 1;
        while (second < path.npts && path.pts[2 * second] == x && path.pts[2 * second + 1] == y)
            second++;
        if (second == path.npts)
            return true;
        double dx = path.pts[2 * second] - x;
        double dy = path.pts[2 * second + 1] - y;
        for (int i = second + 1; i < path.npts; i++)
        {
            double px = path.pts[2 * i] - x;
            double py = path.pts[2 * i + 1] - y;
            if (dx * py != dy * px)
                return false;
        }
        return true;
    }

    // Reversing all contours preserves the SVG nonzero fill, including holes. Remora expects
    // exterior contours to have positive winding after MakeShape's coordinate conversion.
    // Choose the largest signed-area contour as the exterior for each original SVG shape,
    // before paths from independently painted shapes are combined.
    private static NSVGshape NormalizeOrientation(NSVGshape shape)
    {
        double largest = 0;
        foreach (NSVGpath path in shape.paths)
        {
            double area = PathArea(path);
            if (Math.Abs(area) > Math.Abs(largest))
                largest = area;
        }
        if (largest >= 0)
            return shape;

        for (int i = 0; i < shape.paths.Count; i++)
        {
            NSVGpath path = shape.paths[i];
            var reversed = new float[path.pts.Length];
            for (int point = 0; point < path.npts; point++)
            {
                reversed[2 * point] = path.pts[2 * (path.npts - 1 - point)];
                reversed[2 * point + 1] = path.pts[2 * (path.npts - 1 - point) + 1];
            }
            path.pts = reversed;
            shape.paths[i] = path;
        }
        return shape;
    }

    // Three-point Gauss-Legendre integration is exact for x*y' - y*x' on a cubic.
    private static double PathArea(NSVGpath path)
    {
        double area = 0;
        for (int point = 0; point + 3 < path.npts; point += 3)
        {
            area += (5.0 / 18.0) * CubicAreaIntegrand(path, point, 0.1127016653792583);
            area += (8.0 / 18.0) * CubicAreaIntegrand(path, point, 0.5);
            area += (5.0 / 18.0) * CubicAreaIntegrand(path, point, 0.8872983346207417);
        }
        if (path.npts > 0)
        {
            int last = 2 * (path.npts - 1);
            area += (double)path.pts[last] * path.pts[1] - (double)path.pts[0] * path.pts[last + 1];
        }
        return area;
    }

    private static double CubicAreaIntegrand(NSVGpath path, int point, double t)
    {
        int i = 2 * point;
        double u = 1 - t;
        double x = u * u * u * path.pts[i] + 3 * u * u * t * path.pts[i + 2]
            + 3 * u * t * t * path.pts[i + 4] + t * t * t * path.pts[i + 6];
        double y = u * u * u * path.pts[i + 1] + 3 * u * u * t * path.pts[i + 3]
            + 3 * u * t * t * path.pts[i + 5] + t * t * t * path.pts[i + 7];
        double dx = 3 * (u * u * (path.pts[i + 2] - path.pts[i])
            + 2 * u * t * (path.pts[i + 4] - path.pts[i + 2])
            + t * t * (path.pts[i + 6] - path.pts[i + 4]));
        double dy = 3 * (u * u * (path.pts[i + 3] - path.pts[i + 1])
            + 2 * u * t * (path.pts[i + 5] - path.pts[i + 3])
            + t * t * (path.pts[i + 7] - path.pts[i + 5]));
        return x * dy - y * dx;
    }

    private static Shape MakeShape(NSVGshape source, NumericsVector2 scale)
    {
        NumericsVector2 Map(NumericsVector2 p) => p * scale;

        var shape = new Shape { InverseYAxis = false };
        foreach (NSVGpath path in source.paths)
        {
            var contour = new Contour();
            for (int point = path.npts - 4; point >= 0; point -= 3)
            {
                NumericsVector2 start = Map(Point(path, point + 3));
                NumericsVector2 c1 = Map(Point(path, point + 2));
                NumericsVector2 c2 = Map(Point(path, point + 1));
                NumericsVector2 end = Map(Point(path, point));
                bool straight = NumericsVector2.DistanceSquared(c1, NumericsVector2.Lerp(start, end, 1f / 3f)) < 1e-6f &&
                    NumericsVector2.DistanceSquared(c2, NumericsVector2.Lerp(start, end, 2f / 3f)) < 1e-6f;
                if (straight)
                {
                    if (start != end)
                        contour.Edges.Add(new LinearSegment(start, end, EdgeColor.White));
                }
                else
                    contour.Edges.Add(new CubicSegment(start, c1, c2, end, EdgeColor.White));
            }
            if (contour.Edges.Count == 0)
                continue;
            NumericsVector2 first = contour.Edges[0].GetPoint(0);
            NumericsVector2 last = contour.Edges[^1].GetPoint(1);
            if (last != first)
                contour.Edges.Add(new LinearSegment(last, first, EdgeColor.White));
            shape.Contours.Add(contour);
        }
        return shape;
    }

    private static void WriteFloat(byte[] bytes, int offset, float value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, sizeof(float)), BitConverter.SingleToInt32Bits(value));

    private static byte[] BuildRampRow(NSVGgradient gradient, float opacity)
    {
        var stops = new List<(float Offset, Color Color)>(gradient.nstops);
        for (int i = 0; i < gradient.nstops; i++)
        {
            uint packed = gradient.stops[i].color;
            float alpha = ((packed >> 24) & 0xFF) / 255f * opacity;
            Color linear = new Color((packed & 0xFF) / 255f, ((packed >> 8) & 0xFF) / 255f,
                ((packed >> 16) & 0xFF) / 255f, 1f).SrgbToLinear();
            stops.Add((Mathf.Clamp(gradient.stops[i].offset, 0f, 1f),
                new Color(linear.R * alpha, linear.G * alpha, linear.B * alpha, alpha)));
        }

        var row = new byte[256 * 4];
        if (stops.Count == 0)
        {
            for (int i = 0; i < 256; i++) row[i * 4 + 3] = 255;
            return row;
        }
        stops.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        for (int i = 0; i < 256; i++)
        {
            Color color = SampleStops(stops, i / 255f);
            row[i * 4] = RampByte(color.R);
            row[i * 4 + 1] = RampByte(color.G);
            row[i * 4 + 2] = RampByte(color.B);
            row[i * 4 + 3] = RampByte(color.A);
        }
        return row;
    }

    private static Color SampleStops(List<(float Offset, Color Color)> stops, float t)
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

    private static byte RampByte(float value) => (byte)Mathf.Clamp(Mathf.RoundToInt(value * 255f), 0, 255);

    private static NumericsVector2 Point(in NSVGpath path, int point) =>
        new(path.pts[point * 2], path.pts[point * 2 + 1]);
    private static float SrgbToLinear(float value) =>
        value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
    private static byte LinearByte(byte value) => Quantize(SrgbToLinear(value / 255f));
    private static byte Quantize(float value) => (byte)(Math.Clamp(value, 0f, 1f) * 255f + 0.5f);
}
