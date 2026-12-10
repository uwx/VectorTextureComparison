using Godot;

namespace Livery;

/// <summary>A baked tiled MSDF material. Its shader parameters hold the baked textures.</summary>
[Tool]
[GlobalClass]
public partial class TiledMsdfMaterial : ShaderMaterial
{
    public const string ShaderPath = "res://Shaders/livery_tiled.gdshader";

    /// <summary>Render the baked raster fallback instead of the MSDF layers.</summary>
    public bool RasterOnly
    {
        get => GetShaderParameter("raster_only").AsBool();
        set => SetShaderParameter("raster_only", value);
    }
}
