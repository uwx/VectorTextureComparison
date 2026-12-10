#if TOOLS
using System;
using Godot;
using FileAccess = Godot.FileAccess;

internal static class VectorMaterialImport
{
    public static Error Import(string sourceFile, string savePath, string label, Func<string, ShaderMaterial?> bake)
    {
        using var file = FileAccess.Open(sourceFile, FileAccess.ModeFlags.Read);
        if (file is null)
        {
            Error error = FileAccess.GetOpenError();
            GD.PushError($"{label}: cannot open '{sourceFile}': {error}.");
            return error == Error.Ok ? Error.FileCantOpen : error;
        }

        string svg = file.GetAsText();
        Error readError = file.GetError();
        if (readError != Error.Ok && readError != Error.FileEof)
        {
            GD.PushError($"{label}: cannot read '{sourceFile}': {readError}.");
            return readError;
        }

        try
        {
            ShaderMaterial? material = bake(svg);
            if (material is null)
            {
                GD.PushError($"{label}: cannot create material for '{sourceFile}'.");
                return Error.CantCreate;
            }

            Error error = ResourceSaver.Save(material, $"{savePath}.res");
            if (error != Error.Ok)
                GD.PushError($"{label}: cannot save '{sourceFile}': {error}.");
            return error;
        }
        catch (Exception exception)
        {
            GD.PushError($"{label}: cannot import '{sourceFile}': {exception.Message}");
            return Error.InvalidData;
        }
    }
}
#endif
