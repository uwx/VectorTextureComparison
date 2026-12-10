using Godot;

namespace Ravg;

/// <summary>
/// Turns a <see cref="RavgEncoding"/> into the <see cref="ShaderMaterial"/> that renders it.
///
/// The three textures are created here: the cell stream and the lattice indirection are byte buffers
/// as they came out of the encoder, and the ramp atlas is a lookup table. Uniform names are the
/// contract with <c>Shaders/ravg.gdshader</c>.
///
/// Must be called on the main thread: it creates Godot resources.
/// </summary>
[Tool]
[GlobalClass]
public partial class RavgMaterial : ShaderMaterial
{
    public const string ShaderPath = "res://Shaders/ravg.gdshader";

    /// <summary>Builds the material, or returns null (with a log line) when the shader will not load.</summary>
    public static RavgMaterial? Create(RavgEncoding encoding, Color tint, float opacity = 1f, int sampleLimit = 8)
    {
        Shader? shader = GD.Load<Shader>(ShaderPath);
        if (shader is null)
        {
            GD.PushError($"RAVG: could not load {ShaderPath}.");
            return null;
        }

        var material = new RavgMaterial { Shader = shader };
        material.SetShaderParameter("cell_stream", Texture(encoding.Stream, RavgEncoder.StreamWidthWords, encoding.StreamRows));
        material.SetShaderParameter("indirection",
            Texture(encoding.Indirection, encoding.CellsX, encoding.CellsY));
        // A drawing with no gradients still needs a texture, or the sampler is unbound.
        material.SetShaderParameter("ramp_tex", encoding.RampRows > 0
            ? Texture(encoding.Ramp, RavgEncoder.RampWidth, encoding.RampRows)
            : Texture(new byte[4], 1, 1));

        material.SetShaderParameter("stream_size", new Vector2I(RavgEncoder.StreamWidthWords, encoding.StreamRows));
        material.SetShaderParameter("cell_grid", new Vector2I(encoding.CellsX, encoding.CellsY));
        material.SetShaderParameter("cell_size", encoding.CellSize);
        material.SetShaderParameter("overlap", encoding.Overlap);
        material.SetShaderParameter("domain", new Vector2(encoding.DomainX, encoding.DomainY));
        material.SetShaderParameter("sample_limit", sampleLimit);
        material.SetShaderParameter("tint", tint);
        material.SetShaderParameter("opacity", opacity);
        return material;
    }

    static ImageTexture Texture(byte[] bytes, int width, int height)
    {
        Image image = Image.CreateFromData(width, height, false, Image.Format.Rgba8, bytes);
        return ImageTexture.CreateFromImage(image);
    }
}
