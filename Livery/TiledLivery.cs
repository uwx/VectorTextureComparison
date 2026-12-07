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
    public const int MaxLayers = 8;
    public const float PixelRange = 8f;
    private const int Size = Grid * TilePixels;
    private const int CellPixels = TilePixels + 2 * Gutter;
    private const int Columns = 8;

    public Texture2D Fields { get; }
    public Texture2D Entries { get; }
    public Texture2D Colours { get; }
    public Texture2D GradientParams { get; }
    public Texture2D GradientRamps { get; }
    public Texture2D Fallback { get; }
    public int AtlasColumns => Columns;
    public int EntryCount { get; }

    private TiledLivery(Texture2D fields, Texture2D entries, Texture2D colours, Texture2D gradientParams,
        Texture2D gradientRamps, Texture2D fallback, int entryCount)
    {
        Fields = fields;
        Entries = entries;
        Colours = colours;
        GradientParams = gradientParams;
        GradientRamps = gradientRamps;
        Fallback = fallback;
        EntryCount = entryCount;
    }

    public static TiledLivery Bake(string svg)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(svg);
        NSVGimage parsed = NSVG.Parse(svg, "px", 96f);
        if (parsed.width != Size || parsed.height != Size)
            throw new InvalidOperationException($"Tiled livery SVG must be {Size} by {Size} pixels.");

        var shapes = new List<NSVGshape>();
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
            if (shape.fillRule != (sbyte)NSVGfillRule.NSVG_FILLRULE_NONZERO)
                throw new InvalidOperationException($"Tiled livery shape '{shape.id}' uses an unsupported even-odd fill rule.");
            if (shapes.Count == 256)
                throw new InvalidOperationException("Tiled livery supports at most 256 visible shapes.");
            shapes.Add(shape);
        }

        var cells = new List<int>[Grid * Grid];
        int count = 0;
        for (int y = 0; y < Grid; y++)
        for (int x = 0; x < Grid; x++)
        {
            var layers = new List<int>();
            cells[y * Grid + x] = layers;
            float left = x * TilePixels - Gutter;
            float top = y * TilePixels - Gutter;
            float right = (x + 1) * TilePixels + Gutter;
            float bottom = (y + 1) * TilePixels + Gutter;
            for (int i = 0; i < shapes.Count; i++)
            {
                NSVGshape shape = shapes[i];
                if (shape.bounds[2] < left || shape.bounds[0] > right ||
                    shape.bounds[3] < top || shape.bounds[1] > bottom)
                    continue;
                if (layers.Count == MaxLayers)
                    throw new InvalidOperationException($"Tiled livery tile ({x}, {y}) overlaps more than {MaxLayers} shapes.");
                layers.Add(i);
                count++;
            }
        }

        int atlasWidth = Columns * CellPixels;
        int atlasHeight = Math.Max(1, (count + Columns - 1) / Columns) * CellPixels;
        var fieldBytes = new byte[atlasWidth * atlasHeight * 3];
        var entryBytes = new byte[Grid * MaxLayers * Grid * 4];
        var colourBytes = new byte[Math.Max(1, shapes.Count) * 4];
        var gradientParamBytes = new byte[Math.Max(1, shapes.Count) * 2 * 4 * sizeof(float)];
        var ramps = new List<byte[]>();
        var slots = new int[Grid * Grid, MaxLayers];
        int nextSlot = 0;
        for (int cell = 0; cell < cells.Length; cell++)
        for (int layer = 0; layer < cells[cell].Count; layer++)
        {
            int slot = nextSlot++;
            slots[cell, layer] = slot;
            int offset = ((cell / Grid) * Grid * MaxLayers + (cell % Grid) * MaxLayers + layer) * 4;
            entryBytes[offset] = (byte)((slot + 1) & 255);
            entryBytes[offset + 1] = (byte)((slot + 1) >> 8);
            entryBytes[offset + 2] = (byte)cells[cell][layer];
            entryBytes[offset + 3] = shapes[cells[cell][layer]].fill.type switch
            {
                (sbyte)NSVGpaintType.NSVG_PAINT_LINEAR_GRADIENT => 1,
                (sbyte)NSVGpaintType.NSVG_PAINT_RADIAL_GRADIENT => 2,
                _ => 0
            };
        }

        for (int i = 0; i < shapes.Count; i++)
        {
            NSVGshape source = shapes[i];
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
                int offset = i * 8 * sizeof(float);
                for (int j = 0; j < 4; j++)
                    WriteFloat(gradientParamBytes, offset + j * sizeof(float), gradient.xform[j] * Size);
                WriteFloat(gradientParamBytes, offset + 4 * sizeof(float), gradient.xform[4]);
                WriteFloat(gradientParamBytes, offset + 5 * sizeof(float), gradient.xform[5]);
                WriteFloat(gradientParamBytes, offset + 6 * sizeof(float), gradient.spread);
                WriteFloat(gradientParamBytes, offset + 7 * sizeof(float), ramps.Count);
                ramps.Add(BuildRampRow(gradient, source.opacity));
            }

            Shape shape = MakeShape(source);
            shape.Normalize();
            if (shape.Contours.Count == 0 || !shape.Validate())
                throw new InvalidOperationException($"Invalid contours in tiled livery shape '{source.id}'.");
            MSDF.EdgeColoringSimple(shape, 3.0, (ulong)(i + 1));
            var distance = new Pixmap<Color3>(Size, Size);
            MSDF.GenerateMSDF(distance, shape, PixelRange, NumericsVector2.One, NumericsVector2.Zero);
            for (int cell = 0; cell < cells.Length; cell++)
            for (int layer = 0; layer < cells[cell].Count; layer++)
            {
                if (cells[cell][layer] != i)
                    continue;
                int slot = slots[cell, layer];
                int destX = slot % Columns * CellPixels;
                int destY = slot / Columns * CellPixels;
                int originX = cell % Grid * TilePixels;
                int originY = cell / Grid * TilePixels;
                for (int y = 0; y < CellPixels; y++)
                for (int x = 0; x < CellPixels; x++)
                {
                    Color3 sample = distance[Math.Clamp(originX + x - Gutter, 0, Size - 1),
                        Math.Clamp(originY + y - Gutter, 0, Size - 1)];
                    int offset = ((destY + y) * atlasWidth + destX + x) * 3;
                    fieldBytes[offset] = Quantize(sample.R);
                    fieldBytes[offset + 1] = Quantize(sample.G);
                    fieldBytes[offset + 2] = Quantize(sample.B);
                }
            }
        }

        using var fieldImage = Image.CreateFromData(atlasWidth, atlasHeight, false, Image.Format.Rgb8, fieldBytes);
        using var entryImage = Image.CreateFromData(Grid * MaxLayers, Grid, false, Image.Format.Rgba8, entryBytes);
        using var colourImage = Image.CreateFromData(Math.Max(1, shapes.Count), 1, false, Image.Format.Rgba8, colourBytes);
        int rampHeight = Math.Max(1, ramps.Count);
        var rampBytes = new byte[256 * 4 * rampHeight];
        for (int i = 0; i < ramps.Count; i++)
            Buffer.BlockCopy(ramps[i], 0, rampBytes, i * 256 * 4, 256 * 4);
        using var gradientParamImage = Image.CreateFromData(2, Math.Max(1, shapes.Count), false,
            Image.Format.Rgbaf, gradientParamBytes);
        using var gradientRampImage = Image.CreateFromData(256, rampHeight, false, Image.Format.Rgba8, rampBytes);
        using var raster = new Image();
        Error error = raster.LoadSvgFromString(svg, 1f);
        if (error != Error.Ok || raster.GetWidth() != Size || raster.GetHeight() != Size)
            throw new InvalidOperationException($"Cannot rasterize tiled livery SVG at {Size} pixels: {error}.");
        raster.Convert(Image.Format.Rgba8);
        byte[] pixels = raster.GetData();
        for (int p = 0; p < pixels.Length; p += 4)
        {
            float alpha = pixels[p + 3] / 255f;
            pixels[p] = Quantize(SrgbToLinear(pixels[p] / 255f) * alpha);
            pixels[p + 1] = Quantize(SrgbToLinear(pixels[p + 1] / 255f) * alpha);
            pixels[p + 2] = Quantize(SrgbToLinear(pixels[p + 2] / 255f) * alpha);
        }
        using var fallbackImage = Image.CreateFromData(Size, Size, false, Image.Format.Rgba8, pixels);
        error = fallbackImage.GenerateMipmaps();
        if (error != Error.Ok)
            throw new InvalidOperationException($"Cannot generate tiled livery raster mipmaps: {error}.");
        return new TiledLivery(ImageTexture.CreateFromImage(fieldImage), ImageTexture.CreateFromImage(entryImage),
            ImageTexture.CreateFromImage(colourImage), ImageTexture.CreateFromImage(gradientParamImage),
            ImageTexture.CreateFromImage(gradientRampImage), ImageTexture.CreateFromImage(fallbackImage), count);
    }

    public ShaderMaterial CreateMaterial()
    {
        const string path = "res://Shaders/livery_tiled.gdshader";
        Shader shader = GD.Load<Shader>(path)
            ?? throw new InvalidOperationException($"Could not load tiled livery shader {path}.");
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("fields", Fields);
        material.SetShaderParameter("entries", Entries);
        material.SetShaderParameter("colours", Colours);
        material.SetShaderParameter("gradient_params", GradientParams);
        material.SetShaderParameter("gradient_ramps", GradientRamps);
        material.SetShaderParameter("fallback_tex", Fallback);
        material.SetShaderParameter("atlas_columns", AtlasColumns);
        return material;
    }

    private static Shape MakeShape(NSVGshape source)
    {
        var shape = new Shape { InverseYAxis = false };
        foreach (NSVGpath path in source.paths)
        {
            var contour = new Contour();
            for (int point = path.npts - 4; point >= 0; point -= 3)
            {
                NumericsVector2 start = Point(path, point + 3);
                NumericsVector2 c1 = Point(path, point + 2);
                NumericsVector2 c2 = Point(path, point + 1);
                NumericsVector2 end = Point(path, point);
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
