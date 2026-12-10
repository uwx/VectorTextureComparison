#if TOOLS
using Godot;
using Godot.Collections;

/// <summary>Bakes closed SVG fills into a cell lookup and an artwork-specific paint shader.</summary>
[Tool]
public partial class CompiledFillImporter : RavgImporter
{
    public override string _GetImporterName() => "vector_texture.compiled_fills";
    public override int _GetFormatVersion() => 1;
    public override string _GetVisibleName() => "Vector Material (Compiled Fills)";

    public override Error _Import(string sourceFile, string savePath, Dictionary options,
        Array<string> platformVariants, Array<string> genFiles) =>
        VectorMaterialImport.Import(sourceFile, savePath, "Compiled Fills", svg =>
        {
            ShaderMaterial? result = Ravg.RavgEncoder.CreateFillMaterial(svg);
            if (result is Ravg.RavgMaterial)
                GD.Print($"Compiled Fills: '{sourceFile}' uses the general RAVG renderer.");
            return result;
        });
}
#endif
