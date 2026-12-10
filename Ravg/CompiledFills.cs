using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BitOperations = System.Numerics.BitOperations;
using System.Text;
using Godot;
using NanoSvgSharp;

namespace Ravg;

public static partial class RavgEncoder
{
    // Each texel describes geometry for the entire cell, including a halo for filtering.
    // Mask bits retain SVG painter order. A hard case costs local shader work, never extra texels.
    const int FillGrid = 64;
    const float Halo = 0.25f / FillGrid;
    const int ComplexCell = 1 << 16;

    public static ShaderMaterial? CreateFillMaterial(string svg)
    {
        NSVGimage image = NSVG.Parse(svg, "px", 96f);
        image.shapes.RemoveAll(shape => shape.opacity <= 0 || (shape.flags & (byte)NSVGflags.NSVG_FLAGS_VISIBLE) == 0);
        var settings = new RavgSettings();
        float span = Math.Max(image.width, image.height);
        if (!(span > 0) || !float.IsFinite(span))
            throw new InvalidOperationException("The SVG needs a finite positive extent.");
        var ramps = new List<byte[]>();
        var layers = BuildLayers(image, span, ramps, settings);
        // Bound both generated code size and the two eight-bit paint masks. Other drawings
        // take the original importer path, including its stroke and open-path semantics.
        if (layers.Count is 0 or > 8 || layers.Sum(layer => layer.Segments.Count) > 128 ||
            layers.Any(layer => (layer.Flags & LayerStroke) != 0 || layer.Segments.Any(NeedsStream)))
            return RavgMaterial.Create(Encode(image, settings), Colors.White);

        Vector2 domain = new(image.width / span, image.height / span);
        var programs = new ProgramTable();
        var visible = new int[1 << layers.Count];
        for (int mask = 1; mask < visible.Length; mask++)
        {
            int top = BitOperations.Log2((uint)mask);
            int bit = 1 << top;
            visible[mask] = layers[top].IsOpaqueFill ? bit : bit | visible[mask ^ bit];
        }
        // Each mip level is independently compiled geometry. The hardware's color
        // downsampling rules do not apply to paint masks or program indices.
        var cells = new List<float>();
        for (int grid = FillGrid; grid > 0; grid /= 2)
        {
            var level = new float[grid * grid * 4];
            Vector2 half = domain / (2 * grid) + Vector2.One * (Halo * FillGrid / grid);
            for (int y = 0; y < grid; y++)
            for (int x = 0; x < grid; x++)
            {
                Vector2 center = new Vector2(x + 0.5f, y + 0.5f) * domain / grid;
                CompileCell(layers, visible, center, half, programs, level.AsSpan(4 * (y * grid + x), 4));
            }
            cells.AddRange(level);
        }

        byte[] data = new byte[cells.Count * sizeof(float)];
        Buffer.BlockCopy(cells.ToArray(), 0, data, 0, data.Length);
        using var field = Image.CreateFromData(FillGrid, FillGrid, true, Image.Format.Rgbaf, data);
        var material = new ShaderMaterial { Shader = new Shader { Code = CompileShader(layers) } };
        material.SetShaderParameter("cells", ImageTexture.CreateFromImage(field));
        var words = programs.Words;
        if (words.Count == 0) words.AddRange(new float[32]);
        var programBytes = new byte[words.Count * sizeof(float)];
        Buffer.BlockCopy(words.ToArray(), 0, programBytes, 0, programBytes.Length);
        using var programImage = Image.CreateFromData(8, words.Count / 32, false, Image.Format.Rgbaf, programBytes);
        material.SetShaderParameter("programs", ImageTexture.CreateFromImage(programImage));
        material.SetShaderParameter("domain", domain);
        material.SetShaderParameter("halo", Halo);
        byte[] rampBytes = new byte[Math.Max(1, ramps.Count) * RampWidth * 4];
        for (int i = 0; i < ramps.Count; i++) ramps[i].CopyTo(rampBytes, i * RampWidth * 4);
        using var ramp = Image.CreateFromData(RampWidth, Math.Max(1, ramps.Count), false, Image.Format.Rgba8, rampBytes);
        material.SetShaderParameter("ramp_tex", ImageTexture.CreateFromImage(ramp));
        return material;
    }

    static bool NeedsStream(Seg s)
    {
        if (s.Kind == SegCrossing) return true;
        if (s.Kind != SegQuad) return false;
        Vector2 b = s.B - s.A, c = s.C - s.A;
        // A collinear quadratic may reverse direction along its chord. The inverse
        // required for canonical parabola coordinates is ill-conditioned here.
        return Math.Abs(b.Cross(c)) <= 1e-5f * b.Length() * c.Length();
    }

    static bool Filled(Layer layer, int winding) =>
        (layer.Flags & LayerEvenOdd) != 0 ? (winding & 1) != 0 : winding != 0;

    static void CompileCell(List<Layer> layers, int[] visible, Vector2 center, Vector2 half, ProgramTable programs, Span<float> result)
    {
        int stable = 0, varying = 0, count = 0;
        Seg edge = default;
        int edgeLayer = 0;
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            bool touched = false;
            foreach (Seg s in layers[i].Segments)
            {
                Vector2 lo = s.A.Min(s.B), hi = s.A.Max(s.B);
                if (s.Kind == SegQuad) { lo = lo.Min(s.C); hi = hi.Max(s.C); }
                if (lo.X > center.X + half.X || hi.X < center.X - half.X ||
                    lo.Y > center.Y + half.Y || hi.Y < center.Y - half.Y) continue;
                if (s.Kind == SegLine)
                {
                    Vector2 n = (s.B - s.A).Orthogonal();
                    if (Math.Abs(n.Dot(center - s.A)) > n.Abs().Dot(half)) continue;
                }
                edge = s;
                edgeLayer = i;
                count++;
                touched = true;
            }
            if (touched) varying |= 1 << i;
            else if (Filled(layers[i], GlobalWinding(layers[i], center)))
            {
                stable |= 1 << i;
                if (layers[i].IsOpaqueFill) break;
            }
        }

        // A single directed line divides the entire extended cell into just two paint stacks.
        // Evaluate winding far from the line to avoid ambiguous points on its boundary.
        if (count == 1 && edge.Kind == SegLine)
        {
            Vector2 d = edge.B - edge.A;
            Vector2 n = new Vector2(-d.Y, d.X).Normalized();
            float offset = -n.Dot(edge.A);
            bool positive = n.Dot(center) + offset >= 0;
            Vector2 probe = center + n.Sign() * half * (positive ? 1f : -1f);
            int w = GlobalWinding(layers[edgeLayer], probe);
            int negativeWinding = positive ? w - 1 : w;
            int negative = stable | (Filled(layers[edgeLayer], negativeWinding) ? varying : 0);
            int plus = stable | (Filled(layers[edgeLayer], negativeWinding + 1) ? varying : 0);
            result[0] = n.X;
            result[1] = n.Y;
            result[2] = offset;
            result[3] = visible[negative] | (visible[plus] << 8);
        }
        else
        {
            result[3] = count == 0 ? stable | (stable << 8) : ComplexCell | stable | (varying << 8);
            if (count > 0) CompileLocalProgram(layers, visible, stable, varying, center, half, programs, result);
        }
    }

    // A predicate is v(p) >= u(p)^2. Straight half-planes have u = 0. Centering the
    // coefficients on the cell keeps the implicit parabola well conditioned under zoom.
    readonly record struct Predicate(Vector2 V, Vector2 Origin, Vector2 U = default)
    {
        public (float Min, float Max) Range(Vector2 center, Vector2 half)
        {
            Vector2 p = center - Origin;
            float v0 = V.Dot(p), u0 = U.Dot(p);
            float dv = V.Abs().Dot(half), du = U.Abs().Dot(half);
            float maxU = Math.Abs(u0) + du, minU = Math.Max(0, Math.Abs(u0) - du);
            return (v0 - dv - maxU * maxU, v0 + dv - minU * minU);
        }
    }

    // Neighboring cells and different grid levels often use exactly the same predicates
    // and paint stacks. Share their row, retaining the original local coordinate system.
    sealed class ProgramTable
    {
        readonly record struct Key(Predicate A, Predicate B, Predicate C, Predicate D, ulong Low, ulong High);
        readonly Dictionary<Key, (int Row, Vector2 Origin)> _rows = new();
        public List<float> Words { get; } = new();

        public void Store(List<Predicate> tests, int[] masks, Vector2 center, Span<float> cell)
        {
            Span<Predicate> predicates = stackalloc Predicate[4];
            predicates.Clear();
            for (int j = 0; j < tests.Count; j++) predicates[j] = tests[j];
            Span<byte> palette = stackalloc byte[16];
            for (int j = 0; j < palette.Length; j++) palette[j] = (byte)masks[j % masks.Length];
            var key = new Key(predicates[0], predicates[1], predicates[2], predicates[3],
                BitConverter.ToUInt64(palette), BitConverter.ToUInt64(palette[8..]));
            if (!_rows.TryGetValue(key, out var entry))
            {
                // Stay within the original 4096-row texture budget. A crowded coarse
                // cell can keep its already-encoded general winding descriptor.
                if (_rows.Count >= FillGrid * FillGrid) return;
                entry = (Words.Count / 32, center);
                _rows.Add(key, entry);
                var row = new float[32];
                for (int j = 0; j < tests.Count; j++)
                {
                    Predicate t = tests[j];
                    Vector2 p = center - t.Origin;
                    row[j] = t.V.X; row[4 + j] = t.V.Y; row[8 + j] = t.V.Dot(p);
                    row[12 + j] = t.U.X; row[16 + j] = t.U.Y; row[20 + j] = t.U.Dot(p);
                }
                for (int j = 0; j < 8; j++) row[24 + j] = palette[2 * j] | (palette[2 * j + 1] << 8);
                Words.AddRange(row);
            }
            Vector2 delta = center - entry.Origin;
            cell[0] = delta.X;
            cell[1] = delta.Y;
            cell[3] = -(entry.Row + 1);
        }
    }

    readonly record struct Factor(Predicate Test, bool Invert = false);
    readonly record struct Term(int Layer, int Weight, int Required, int Forbidden);

    static void CompileLocalProgram(List<Layer> layers, int[] visible, int stable, int varying, Vector2 center,
        Vector2 half, ProgramTable programs, Span<float> cell)
    {
        var tests = new List<Predicate>();
        var terms = new List<Term>();
        var bias = new int[layers.Count];
        Span<Factor> factors = stackalloc Factor[3];
        for (int i = 0; i < layers.Count; i++)
        {
            if ((varying & (1 << i)) == 0) continue;
            foreach (Seg s in layers[i].Segments)
            {
                Vector2 d = s.End - s.A;
                Vector2 n = ChordNormal(d);
                if (d.Y != 0)
                {
                    float low = Math.Min(s.A.Y, s.End.Y), high = Math.Max(s.A.Y, s.End.Y);
                    // The ray crosses to the right when p.x < x_edge(p.y).
                    factors[0] = new(new(Vector2.Down, new Vector2(0, low)));
                    factors[1] = new(new(Vector2.Down, new Vector2(0, high)), true);
                    factors[2] = new(new(n, s.A), true);
                    AddTerm(factors, i, Math.Sign(d.Y));
                }
                if (s.Kind != SegQuad) continue;
                Vector2 lo = s.A.Min(s.B).Min(s.C), hi = s.A.Max(s.B).Max(s.C);
                if (lo.X > center.X + half.X || hi.X < center.X - half.X ||
                    lo.Y > center.Y + half.Y || hi.Y < center.Y - half.Y) continue;
                var (u, v) = Parabola(s);
                // v >= u^2 and v < u. The latter is the chord half-plane.
                factors[0] = new(new(v, s.A, u));
                int orientation = Math.Sign((s.B - s.A).Cross(d));
                factors[1] = new(new(n, s.A), !BulgeOnPositiveSide(d, orientation));
                AddTerm(factors[..2], i, orientation);
            }
            if (tests.Count > 8) return;
        }

        // Truth tables also fold cancellations at shared vertices and within overlapping
        // nonzero contours. Removing an irrelevant bit halves the table.
        int[] masks = new int[1 << tests.Count];
        Span<int> winding = stackalloc int[layers.Count];
        for (int bits = 0; bits < masks.Length; bits++)
        {
            bias.CopyTo(winding);
            foreach (var term in terms)
                if ((bits & term.Required) == term.Required && (bits & term.Forbidden) == 0)
                    winding[term.Layer] += term.Weight;
            int mask = stable;
            for (int i = 0; i < layers.Count; i++)
                if (Filled(layers[i], winding[i])) mask |= 1 << i;
            masks[bits] = visible[mask];
        }
        for (int k = tests.Count - 1; k >= 0; k--)
        {
            int bit = 1 << k;
            if (Enumerable.Range(0, masks.Length).Any(j => masks[j] != masks[j ^ bit])) continue;
            masks = masks.Where((_, j) => (j & bit) == 0).ToArray();
            tests.RemoveAt(k);
        }
        if (tests.Count > 4) return;
        if (tests.Count == 0)
        {
            cell[3] = masks[0] | (masks[0] << 8);
            return;
        }
        if (tests.Count == 1 && tests[0].U == Vector2.Zero)
        {
            Predicate line = tests[0];
            cell[0] = line.V.X;
            cell[1] = line.V.Y;
            cell[2] = -line.V.Dot(line.Origin);
            cell[3] = masks[0] | (masks[1] << 8);
            return;
        }
        programs.Store(tests, masks, center, cell);

        void AddTerm(ReadOnlySpan<Factor> inputs, int layer, int weight)
        {
            if (tests.Count > 8) return;
            Span<Factor> unknown = stackalloc Factor[3];
            int used = 0;
            foreach (Factor f in inputs)
            {
                var (min, max) = f.Test.Range(center, half);
                if (f.Invert ? min > 0 : max < 0) return;
                if (f.Invert ? max < 0 : min > 0) continue;
                unknown[used++] = f;
            }
            if (used == 0) { bias[layer] += weight; return; }
            int required = 0, forbidden = 0;
            foreach (Factor f in unknown[..used])
            {
                int j = tests.IndexOf(f.Test);
                if (j < 0) { j = tests.Count; tests.Add(f.Test); }
                if (f.Invert) forbidden |= 1 << j;
                else required |= 1 << j;
            }
            terms.Add(new(layer, weight, required, forbidden));
        }
    }

    // A quadratic equals its oriented chord plus the parabolic region between chord and curve.
    // In canonical Bezier coordinates that region is exactly u*u <= v <= u.
    static (Vector2 U, Vector2 V) Parabola(Seg s)
    {
        Vector2 b = s.B - s.A, c = s.C - s.A;
        float inv = 1f / b.Cross(c);
        Vector2 beta = new(c.Y * inv, -c.X * inv);
        Vector2 v = new(-b.Y * inv, b.X * inv);
        return (0.5f * beta + v, v);
    }

    // Use one half-open predicate for the chord crossing and its parabolic correction.
    // This also lets the cell compiler cancel the artificial chord in its truth table.
    static Vector2 ChordNormal(Vector2 d) =>
        d.Y == 0 ? Vector2.Down : new Vector2(d.Y, -d.X) * Math.Sign(d.Y);

    static bool BulgeOnPositiveSide(Vector2 d, int orientation) =>
        d.Y == 0 ? d.X * orientation < 0 : d.Y * orientation > 0;

    static int GlobalWinding(Layer layer, Vector2 p)
    {
        int w = 0;
        foreach (Seg s in layer.Segments)
        {
            Vector2 d = s.End - s.A, q = p - s.A;
            bool positive = ChordNormal(d).Dot(q) >= 0;
            if ((s.A.Y <= p.Y) != (s.End.Y <= p.Y) && !positive)
                w += d.Y > 0 ? 1 : -1;
            if (s.Kind != SegQuad) continue;
            var (axisU, axisV) = Parabola(s);
            float u = axisU.Dot(q), v = axisV.Dot(q);
            int orientation = Math.Sign((s.B - s.A).Cross(d));
            if (v >= u * u && positive == BulgeOnPositiveSide(d, orientation)) w += orientation;
        }
        return w;
    }

    static string F(float f) => f.ToString("0.0########E+0", CultureInfo.InvariantCulture);
    static string V(Vector2 v) => $"vec2({F(v.X)}, {F(v.Y)})";

    static string C(Color c) => $"vec4({F(c.R)}, {F(c.G)}, {F(c.B)}, {F(c.A)})";

    static string CompileShader(List<Layer> layers)
    {
        var code = new StringBuilder("shader_type spatial;\nrender_mode unshaded, blend_premul_alpha;\n");
        code.AppendLine("#include \"res://Shaders/compiled_fills.gdshaderinc\"");
        for (int i = 0; i < layers.Count; i++)
        {
            code.AppendLine($"bool inside_{i}(vec2 p) {{\n int w = 0;");
            foreach (Seg s in layers[i].Segments)
            {
                Vector2 d = s.End - s.A;
                string side = $"dot({V(ChordNormal(d))}, p - {V(s.A)})";
                if (d.Y != 0)
                {
                    code.AppendLine($" w += int(p.y >= {F(Math.Min(s.A.Y, s.End.Y))} && p.y < {F(Math.Max(s.A.Y, s.End.Y))} && {side} < 0.0) * {Math.Sign(d.Y)};");
                }
                if (s.Kind != SegQuad) continue;
                var (u, v) = Parabola(s);
                int orientation = Math.Sign((s.B - s.A).Cross(d));
                string compare = BulgeOnPositiveSide(d, orientation) ? ">=" : "<";
                code.AppendLine($" w += int({side} {compare} 0.0 && above_parabola(p - {V(s.A)}, {V(u)}, {V(v)})) * {orientation};");
            }
            code.AppendLine((layers[i].Flags & LayerEvenOdd) != 0 ? " return (w & 1) != 0;\n}" : " return w != 0;\n}");
        }
        code.AppendLine("int resolve_mask(vec2 p, int base, int candidates) {\n int mask = 0;");
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            int bit = 1 << i;
            code.AppendLine($" if ((base & {bit}) != 0 || ((candidates & {bit}) != 0 && inside_{i}(p))) {{");
            code.AppendLine($"  mask |= {bit};");
            if (layers[i].IsOpaqueFill) code.AppendLine("  return mask;");
            code.AppendLine(" }");
        }
        code.AppendLine(" return mask;\n}\nvec4 paint(vec2 p, int mask) {\n vec4 dst = vec4(0.0);");
        for (int i = layers.Count - 1; i >= 0; i--)
        {
            Layer layer = layers[i];
            string color;
            if (layer.FillGradient is { } g)
            {
                string point = $"mat2({V(new(g.M00, g.M10))}, {V(new(g.M01, g.M11))}) * p + {V(new(g.TX, g.TY))}";
                string t = g.Type == 1 ? $"length({point})" : $"({point}).y";
                string coordinate = $"spread_coordinate({t}, {g.Spread})";
                color = g.LinearRamp is { } ramp
                    ? $"mix({C(ramp.Start)}, {C(ramp.End)}, {coordinate})"
                    : $"gradient({coordinate}, {g.RampRow})";
            }
            else
            {
                color = C(layer.Fill);
            }
            bool opaque = layer.IsOpaqueFill;
            code.AppendLine($" if ((mask & {1 << i}) != 0) {{ dst += (1.0 - dst.a) * {color};");
            if (opaque) code.AppendLine("  return dst;");
            code.AppendLine(" }");
        }
        code.AppendLine(" return dst;\n}");
        // A repeated gradient may jump between its end stops inside an otherwise uniform
        // cell. Evaluate the actual subpixel paints across that discontinuity.
        code.AppendLine("bool filter_paint(vec2 p, mat2 j, int mask) {");
        for (int i = 0; i < layers.Count; i++)
        {
            if (layers[i].FillGradient is not { } g) continue;
            Vector2 axis = new(g.M10, g.M11);
            string rate = g.Type == 0
                ? $"vec2(dot({V(axis)}, j[0]), dot({V(axis)}, j[1]))"
                : $"vec2(length(m * j[0]), length(m * j[1]))";
            code.AppendLine($" if ((mask & {1 << i}) != 0) {{");
            string t;
            if (g.Type == 0) t = $"dot({V(axis)}, p) + {F(g.TY)}";
            else
            {
                code.AppendLine($"  mat2 m = mat2({V(new(g.M00, g.M10))}, {V(new(g.M01, g.M11))});");
                t = $"length(m * p + {V(new(g.TX, g.TY))})";
            }
            code.AppendLine($"  float t = {t}; float radius = dot(abs({rate}), vec2(0.5));");
            if (g.Spread == 2)
                code.AppendLine("  if (floor(t - radius) != floor(t + radius)) return true;");
            float threshold = g.LinearRamp.HasValue ? 0.05f : 0.5f / (RampWidth - 1);
            code.AppendLine($"  if (radius > {F(threshold)}) return true;\n }}");
        }
        code.AppendLine(" return false;\n}");
        if (layers.Any(layer => layer.FillGradient is { Type: 0, Spread: 2, LinearRamp: not null }))
        {
            code.AppendLine("#define HAS_REPEAT_INTEGRAL");
            code.AppendLine("bool integrated_repeat(vec2 p, mat2 j, int mask, out vec4 color) {");
            code.AppendLine(" color = vec4(0.0);");
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].FillGradient is not { Type: 0, Spread: 2, LinearRamp: { } ramp } g) continue;
                string axis = V(new(g.M10, g.M11));
                code.AppendLine($" if (mask == {1 << i}) {{");
                code.AppendLine($"  float t = repeat_average(dot({axis}, p) + {F(g.TY)}, vec2(dot({axis}, j[0]), dot({axis}, j[1])));");
                code.AppendLine($"  color = mix({C(ramp.Start)}, {C(ramp.End)}, t); return true;\n }}");
            }
            code.AppendLine(" return false;\n}");
        }
        code.AppendLine("#include \"res://Shaders/compiled_fill_fragment.gdshaderinc\"");
        return code.ToString();
    }
}
