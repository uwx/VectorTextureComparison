#if TOOLS
using Godot;
using Godot.Collections;

/// <summary>Opt-in SVG importer for random-access vector materials.</summary>
[Tool]
public partial class RavgImporter : EditorImportPlugin
{
    public override string _GetImporterName() => "vector_texture.ravg";
    public override string _GetVisibleName() => "Vector Material (RAVG)";
    public override string[] _GetRecognizedExtensions() => ["svg"];
    public override string _GetSaveExtension() => "res";
    public override string _GetResourceType() => "ShaderMaterial";
    public override float _GetPriority() => 0.0f;
    public override int _GetPresetCount() => 1;
    public override string _GetPresetName(int presetIndex) => "Default";
    public override bool _CanImportThreaded() => false;
    public override Array<Dictionary> _GetImportOptions(string path, int presetIndex) => [];

    public override Error _Import(string sourceFile, string savePath, Dictionary options,
        Array<string> platformVariants, Array<string> genFiles) =>
        VectorMaterialImport.Import(sourceFile, savePath, "RAVG", svg =>
            Ravg.RavgMaterial.Create(Ravg.RavgEncoder.Encode(svg), Colors.White));
}
#endif
