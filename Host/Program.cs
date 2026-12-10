using System.Text;
using Godot;
using Engine = twodog.Engine;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool writeNotices = args.Contains("--write-godot-notices", StringComparer.Ordinal);
        string[] godotArgs = args.Where(arg => arg != "--write-godot-notices").ToArray();
        using var engine = new Engine("VectorTextureComparison", args: godotArgs);
        engine.Start();
        if (writeNotices)
        {
            var scene = engine.Tree.CurrentScene;
            if (scene is null || !scene.HasNode("TILED MSDF") ||
                !scene.HasNode("RASTER") || !scene.HasNode("RAVG") || !scene.HasNode("COMPILED FILLS"))
                throw new InvalidOperationException("The standalone demo did not initialize all four comparison cubes.");
            // Include the copyright attribution and exact license text embedded in this engine build.
            var text = new StringBuilder();
            text.AppendLine("Godot Engine and bundled third-party components")
                .AppendLine("Copyright and attribution:")
                .AppendLine(Json.Stringify(Godot.Engine.GetCopyrightInfo(), "  "))
                .AppendLine("License texts:")
                .AppendLine(Json.Stringify(Godot.Engine.GetLicenseInfo(), "  "))
                .AppendLine("Godot engine license:")
                .AppendLine(Godot.Engine.GetLicenseText());
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "GODOT-NOTICES.txt"), text.ToString());
            return;
        }
        while (engine.Update()) { }
    }
}
