#if TOOLS
using Godot;
using Godot.Collections;

/// <summary>Opt-in SVG importer for tiled MSDF materials and their raster fallback.</summary>
[Tool]
public partial class TiledMsdfImporter : EditorImportPlugin
{
    public override string _GetImporterName() => "vector_texture.tiled_msdf";
    public override string _GetVisibleName() => "Vector Material (Tiled MSDF)";
    public override string[] _GetRecognizedExtensions() => ["svg"];
    public override string _GetSaveExtension() => "res";
    public override string _GetResourceType() => "ShaderMaterial";
    public override float _GetPriority() => 0.0f;
    public override int _GetPresetCount() => 1;
    public override string _GetPresetName(int presetIndex) => "Default";
    public override bool _CanImportThreaded() => false;
    public override Array<Dictionary> _GetImportOptions(string path, int presetIndex)
    {
        Array<Dictionary> options =
        [
        new Dictionary
        {
            ["name"] = "resolution", ["default_value"] = 128,
            ["property_hint"] = (int)PropertyHint.Enum,
            ["hint_string"] = "128×128:128,256×256:256,512×512:512,1024×1024:1024",
        },
        new Dictionary { ["name"] = "trap_texels", ["default_value"] = 0.3f,
            ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0,2,0.05" },
        new Dictionary { ["name"] = "backdrop_trap_texels", ["default_value"] = 2.0f,
            ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0,8,0.25" },
        new Dictionary { ["name"] = "smoothing", ["default_value"] = 0.0f,
            ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0,4,0.25" },
        // Opaque flat-colour fills are resolved into disjoint per-colour masks at import time, which
        // removes the per-tile layer pressure and the paint-order question. Editor-only: exports bake
        // from the saved .res, and the SkiaSharp reference behind it is Debug-only.
        // Composed masks are flagged per layer, and the shader composites a composed run exactly
        // (backdrop*(1-sum(cuts)) + sum(cuts)) rather than with source-over, so no seam is left at the cut
        // silhouettes. On by default because it is what keeps dense traced art inside the layer budget.
        new Dictionary { ["name"] = "compose_opaque", ["default_value"] = true },
        new Dictionary { ["name"] = "uv1_scale", ["default_value"] = Vector3.One },
        new Dictionary { ["name"] = "uv1_offset", ["default_value"] = Vector3.Zero },
        new Dictionary { ["name"] = "double_sided", ["default_value"] = false },
        new Dictionary { ["name"] = "reflection_enabled", ["default_value"] = false },
        new Dictionary { ["name"] = "reflection_texture", ["default_value"] = "res://Meshes/urban_street_04.jpg",
            ["property_hint"] = (int)PropertyHint.File, ["hint_string"] = "*.webp,*.png,*.jpg,*.jpeg,*.hdr,*.exr" },
        new Dictionary { ["name"] = "reflection_strength", ["default_value"] = 0.38f,
            ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0,1,0.01" },
        new Dictionary { ["name"] = "reflection_mask_color", ["default_value"] = new Color(0f, 19f / 255f, 127f / 255f) },
        new Dictionary { ["name"] = "reflection_mask_tolerance", ["default_value"] = 0.12f,
            ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0.001,1,0.001" },
        ];
        for (int i = 2; i <= 4; i++)
        {
            options.Add(new Dictionary { ["name"] = $"reflection_strength_{i}", ["default_value"] = 0f,
                ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0,1,0.01" });
            options.Add(new Dictionary { ["name"] = $"reflection_mask_color_{i}", ["default_value"] = Colors.Black });
            options.Add(new Dictionary { ["name"] = $"reflection_mask_tolerance_{i}", ["default_value"] = 0.12f,
                ["property_hint"] = (int)PropertyHint.Range, ["hint_string"] = "0.001,1,0.001" });
        }
        return options;
    }

    public override Error _Import(string sourceFile, string savePath, Dictionary options,
        Array<string> platformVariants, Array<string> genFiles) =>
        VectorMaterialImport.Import(sourceFile, savePath, "Tiled MSDF", svg =>
        {
            int resolution = options.ContainsKey("resolution") ? options["resolution"].AsInt32() : 128;
            float trap = options.ContainsKey("trap_texels") ? options["trap_texels"].AsSingle() : 0.3f;
            float backdropTrap = options.ContainsKey("backdrop_trap_texels")
                ? options["backdrop_trap_texels"].AsSingle() : 2.0f;
            float smoothing = options.ContainsKey("smoothing") ? options["smoothing"].AsSingle() : 0f;
            bool compose = !options.ContainsKey("compose_opaque") || options["compose_opaque"].AsBool();
            bool reflectionEnabled = options.ContainsKey("reflection_enabled") && options["reflection_enabled"].AsBool();
            Texture2D? reflection = null;
            if (reflectionEnabled)
            {
                string reflectionPath = options.ContainsKey("reflection_texture")
                    ? options["reflection_texture"].AsString() : "res://Meshes/urban_street_04.jpg";
                reflection = GD.Load<Texture2D>(reflectionPath)
                    ?? throw new System.InvalidOperationException($"Cannot load reflection texture '{reflectionPath}'.");
            }
            Livery.TiledLivery.ReflectionMask[]? masks = null;
            if (reflectionEnabled)
            {
                masks = new Livery.TiledLivery.ReflectionMask[4];
                for (int i = 0; i < masks.Length; i++)
                {
                    string suffix = i == 0 ? "" : $"_{i + 1}";
                    string color = $"reflection_mask_color{suffix}";
                    string tolerance = $"reflection_mask_tolerance{suffix}";
                    string strength = $"reflection_strength{suffix}";
                    masks[i] = new Livery.TiledLivery.ReflectionMask(
                        options.ContainsKey(color) ? options[color].AsColor()
                            : i == 0 ? new Color(0f, 19f / 255f, 127f / 255f) : Colors.Black,
                        options.ContainsKey(tolerance) ? options[tolerance].AsSingle() : 0.12f,
                        options.ContainsKey(strength) ? options[strength].AsSingle() : i == 0 ? 0.38f : 0f);
                }
            }
            var material = Livery.TiledLivery.Bake(svg, resolution, trap, backdropTrap, smoothing, compose, masks)
                .CreateMaterial(reflection);
            material.SetShaderParameter("uv1_scale", options["uv1_scale"].AsVector3());
            material.SetShaderParameter("uv1_offset", options["uv1_offset"].AsVector3());
            if (options.ContainsKey("double_sided"))
                material.SetShaderParameter("double_sided", options["double_sided"].AsBool());
            material.SetShaderParameter("reflection_enabled", reflectionEnabled);
            if (options.ContainsKey("reflection_strength"))
                material.SetShaderParameter("reflection_strength", options["reflection_strength"].AsSingle());
            if (options.ContainsKey("reflection_mask_color"))
                material.SetShaderParameter("reflection_mask_color", options["reflection_mask_color"].AsColor());
            if (options.ContainsKey("reflection_mask_tolerance"))
                material.SetShaderParameter("reflection_mask_tolerance", options["reflection_mask_tolerance"].AsSingle());
            for (int i = 2; i <= 4; i++)
            {
                string strength = $"reflection_strength_{i}";
                string color = $"reflection_mask_color_{i}";
                string tolerance = $"reflection_mask_tolerance_{i}";
                if (options.ContainsKey(strength))
                    material.SetShaderParameter(strength, options[strength].AsSingle());
                if (options.ContainsKey(color))
                    material.SetShaderParameter(color, options[color].AsColor());
                if (options.ContainsKey(tolerance))
                    material.SetShaderParameter(tolerance, options[tolerance].AsSingle());
            }
            return material;
        });
}
#endif
